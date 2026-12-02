using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VKM.App
{
    // ─────────────────────────────────────────────────────────────────────────────
    //  SAHTE RAID AYIKLAYICI
    //
    //  Problem: parite/ayna İLİŞKİSİ olmayan diskler için çözücü RAID0/RAID10
    //  "uydurabiliyor" — çünkü her NTFS diskte MFT kayıtları var ve RAID0'ın
    //  yedekliliği olmadığından çürütecek kanıt yok. Üstelik NTFS "açılıyor" gibi
    //  görünüyor: dizilim tesadüfen disk0'ın boot sektörünü sanal 0 adresine denk
    //  getirince aslında TEK diski okuyoruz.
    //
    //  Ayırt edici gerçekler:
    //   • Gerçek RAID0/5/6'da üyeler TEK BAŞINA açılmaz (veri şeritlenmiş). Yalnız
    //     disk0'ın başında bölüm tablosu olur ama onun bölümleri de tek diskte
    //     bağlanmaz (şeritli). → Üyelerden İKİSİ birden tek başına bağlanıyorsa
    //     bunlar BAĞIMSIZ disklerdir, RAID değil.
    //   • Gerçek dizide birleşen birim ya tanınan bir FS içerir ve bu FS tek diskin
    //     boyutunu AŞAR (diskleri kapsıyor). Tek diskin boyutunu aşmıyorsa muhtemelen
    //     tek disk yanlışlıkla dizi sanılmıştır.
    //
    //  Parite olan diziler (RAID5/6) ve gerçek aynalar (RAID1) güçlü kanıttır —
    //  onlara dokunulmaz.
    // ─────────────────────────────────────────────────────────────────────────────
    public static class RaidValidate
    {
        public static bool PlausibleArray(RaidConfig c, out string reason)
        {
            reason = "";
            // parite/ayna: güçlü kanıt, kabul
            if (c.Kind is RaidKind.Raid5 or RaidKind.Raid6 or RaidKind.Raid1) return true;

            // RAID0 / RAID10 / JBOD: yedeklilik yok → doğrula
            var mem = c.Members.Where(m => m != null).Cast<RaidMember>().ToList();
            if (mem.Count < 2) { reason = "üye sayısı yetersiz"; return false; }

            int standalone = 0;
            foreach (var m in mem)
                if (IndividuallyMountable(m)) { if (++standalone >= 2) break; }
            if (standalone >= 2) { reason = "üyeler tek başına da açılıyor → bağımsız diskler (RAID değil)"; return false; }

            long maxLen = mem.Max(m => m.Length);
            return AssembledSpans(c, maxLen, out reason);
        }

        // Bir disk/üye TEK BAŞINA bir dosya sistemi bağlıyor mu?
        static bool IndividuallyMountable(RaidMember m)
        {
            try
            {
                using (var s = m.Open())
                {
                    var fs0 = VolumeMount.Open(s, out _, out _, out _);
                    if (fs0 != null) { try { fs0.Dispose(); } catch { } return true; }
                }
                List<DiskPartition> parts;
                using (var s2 = m.Open()) parts = PartitionReader.Read(s2, 512);
                foreach (var p in parts)
                {
                    long len = Math.Min(p.Length, m.Length - p.Offset);
                    if (len <= 1 << 20) continue;
                    try
                    {
                        using var sub = new SubStream(m.Open(), p.Offset, len);
                        var fsp = VolumeMount.Open(sub, out _, out _, out _);
                        if (fsp != null) { try { fsp.Dispose(); } catch { } return true; }
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        // Birleşen birimde, tek diskin boyutunu AŞAN tanınan bir dosya sistemi var mı?
        static bool AssembledSpans(RaidConfig c, long maxMemberLen, out string reason)
        {
            reason = "birleşince tanınan bir dosya sistemi yok (boş / ham / yanlış ayar — muhtemelen RAID değil)";
            try
            {
                long cap = c.Capacity();
                long sz;
                using (var s = new RaidStream(c)) sz = MountedSize(s, cap);
                if (sz < 0)
                {
                    using var s2 = new RaidStream(c);
                    foreach (var p in PartitionReader.Read(s2, 512))
                    {
                        long len = Math.Min(p.Length, cap - p.Offset);
                        if (len <= 1 << 20) continue;
                        using var sub = new SubStream(new RaidStream(c), p.Offset, len);
                        long psz = MountedSize(sub, len);
                        if (psz > sz) sz = psz;
                    }
                }
                if (sz < 0) return false;                       // hiç bağlanmadı → sahte
                if (sz > (long)(maxMemberLen * 1.15)) { reason = ""; return true; }   // diskleri aşıyor → gerçek
                reason = "birleşen birim tek diskin boyutunu aşmıyor — tek disk yanlışlıkla dizi sanılmış olabilir";
                return false;
            }
            catch { return false; }
        }

        static long MountedSize(Stream s, long fallback)
        {
            try
            {
                var fs = VolumeMount.Open(s, out _, out _, out _);
                if (fs == null) return -1;
                long sz;
                try { sz = fs.Size; } catch { sz = fallback; }
                try { fs.Dispose(); } catch { }
                return sz > 0 ? sz : fallback;
            }
            catch { return -1; }
        }
    }
}
