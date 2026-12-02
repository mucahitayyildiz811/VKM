using System;

namespace VKM.App
{
    // ─────────────────────────────────────────────────────────────────────────────
    //  UFS tarzı KÖK (root) SAĞLIK IŞIĞI
    //  Dizi/birim kurulduktan sonra dosya sisteminin KÖKÜ okunuyor mu diye bakar.
    //  Bu, RAID geometrisinden ayrı bir şey: dizi doğru kurulmuş olsa da FS kökü
    //  bozuk (silinmiş/format/ransomware) olabilir. Renk mantığı:
    //    🟢 2 = sağlam   → bağlandı + kök okunuyor, dosyalar listelenebilir
    //    🟠 1 = kısmi    → bağlandı ama kök tam okunamıyor (ya da eksik diskli/pariteden)
    //    🔴 0 = bozuk kök → FS imzası var ama bağlanmıyor / kök açılmıyor → kayıp FS tara
    //   -1    = FS tanınmadı (ham/şifreli/boş)
    // ─────────────────────────────────────────────────────────────────────────────
    public static class VolumeHealth
    {
        public static (int level, string status) Check(RaidNode n)
        {
            if (n.Open == null) return (-1, "");
            try
            {
                using var s = n.Open();
                var fs = VolumeMount.Open(s, out string name, out _, out _);
                if (fs != null)
                {
                    try
                    {
                        var infos = fs.Root.GetFileSystemInfos();
                        int cnt = infos == null ? 0 : System.Linq.Enumerable.Count(infos);
                        try { fs.Dispose(); } catch { }
                        return (2, $"sağlam · {name} · kökte {cnt} öğe");
                    }
                    catch
                    {
                        try { fs.Dispose(); } catch { }
                        return (1, $"{name} bağlandı · kök sınırlı okunuyor");
                    }
                }
                // bağlanmadı: imza var mı?
                if (n.Fs.Length > 0) return (0, $"bozuk kök ({n.Fs}) — kayıp dosya sistemi tara");
                return (-1, "dosya sistemi tanınmadı");
            }
            catch
            {
                return n.Fs.Length > 0 ? (0, "bozuk kök — kayıp dosya sistemi tara") : (-1, "okunamadı");
            }
        }
    }
}
