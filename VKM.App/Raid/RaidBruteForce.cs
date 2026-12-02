using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace VKM.App
{
    // ─────────────────────────────────────────────────────────────────────────────
    //  FAZ 2 — RAID OTO-KOMBİNASYON MOTORU (brute-force)
    //
    //  Kullanıcının istediği "en iyinin en iyisi" davranış:
    //   1) Önce akıllı çözücü (RaidSolver) denenir — çapalardan sıra/yerleşim bulur.
    //   2) FAZLA / ESKİ DİSK otomatik elenir: her disk sırayla 'eksik' sayılıp sonuç
    //      ölçülür; yalnız biri çıkınca veri düzeliyorsa o disk otomatik hariç tutulur
    //      (onun 8 diskli RAID5 vakası: 1 disk hariçken veri düzeliyordu).
    //   3) Çözücü zayıf kalırsa (tanınan dosya sistemi yok / sıra oturmadı) TÜM
    //      kombinasyonlar denenir: disk sırası × blok boyutu × sol/sağ yerleşim.
    //      Her aday, sanal diskin başındaki bölüm tablosu + dosya sistemi imzalarıyla
    //      puanlanır. Diskler bir kez RAM'e alınır → binlerce sıra hızlı denenir.
    //   4) Veri bağlanmasa bile EN İYİ GEOMETRİ (seviye / blok / sıra / yerleşim)
    //      her zaman yazılır — kullanıcı elle ince ayar yapabilsin.
    //
    //  İlerleme canlı raporlanır (progress), istenince durdurulur (cancel).
    //  Kaynak diskler HER ZAMAN salt okunur.
    // ─────────────────────────────────────────────────────────────────────────────

    public class BfCandidate
    {
        public RaidConfig Config = null!;
        public double Score;
        public string How = "";
    }

    public class BfResult
    {
        public RaidConfig? Best;
        public double Score;
        public readonly List<BfCandidate> Top = new();
        public string Report = "";
    }

    public static class RaidBruteForce
    {
        const int MB = 1 << 20;
        static readonly long[] StdChunks = { 16L << 10, 32L << 10, 64L << 10, 128L << 10, 256L << 10, 512L << 10, 1L << 20 };

        public static BfResult Run(IList<RaidMember> members, Action<string> log, Action<double, string> progress, Func<bool> cancel)
        {
            var res = new BfResult();
            int n = members.Count;
            if (n < 2) { res.Report = "En az 2 disk gerekir."; return res; }

            var cands = new List<BfCandidate>();
            void Consider(RaidConfig? c, string how)
            {
                if (c == null || cancel()) return;
                double sc = Evaluate(c, 16 * MB, cancel);
                cands.Add(new BfCandidate { Config = c, Score = sc, How = how });
                log($"  aday: {c.Summary()} · puan {sc:0} ({how})");
            }

            // ---- 1) akıllı çözücü (tam küme) ----
            progress(0.03, "akıllı çözücü (çapa + parite)…");
            log($"Brute-force: {n} disk. Önce akıllı çözücü deneniyor…");
            var sol = RaidSolver.Solve(members, null, s => { }, cancel);
            if (sol.Config != null) Consider(sol.Config, "akıllı çözücü");
            if (cancel()) return Finish(res, cands, "İptal edildi.");

            // ---- 2) FAZLA/ESKİ DİSK otomatik eleme ----
            //    a) tam kümede sıra oturduysa: FindStale ile eski üyeyi bul, onu eksik sayıp kur
            progress(0.25, "fazla / eski disk aranıyor…");
            var full = sol.Config;
            if (full != null && full.Kind is RaidKind.Raid5 or RaidKind.Raid6 && full.Missing == 0)
            {
                string txt = RaidProps.FindStale(full, s => { }, cancel, out int stale);
                if (stale >= 0)
                {
                    log($"Eski/uyumsuz disk bulundu: {stale + 1}. üye ({full.Members[stale]!.Name}) → hariç tutuluyor.");
                    var culled = full.Clone();
                    culled.Members[stale] = null;
                    culled.Notes = (culled.Notes + $"\n{stale + 1}. disk eski/uyumsuz olduğu için hariç tutuldu.").Trim();
                    Consider(culled, "eski disk hariç (pariteden)");
                }
                else log("Eski disk testi: tüm üyeler tutarlı görünüyor.");
            }

            //    b) YABANCI disk (diziye hiç ait olmayan) — her diski tek tek çıkarıp yeniden çöz.
            //       Çözücü güveni düşükse (sıra oturmadı) ve disk sayısı makulse dene.
            bool weak = cands.Count == 0 || cands.Max(c => c.Score) < 120;
            if (weak && n >= 3 && n <= 10)
            {
                for (int d = 0; d < n && !cancel(); d++)
                {
                    progress(0.25 + 0.20 * d / n, $"yabancı disk testi {d + 1}/{n}…");
                    var subset = members.Where((_, i) => i != d).ToList();
                    var s2 = RaidSolver.Solve(subset, null, s => { }, cancel);
                    if (s2.Config != null) Consider(s2.Config, $"{d + 1}. disk hariç (yabancı olabilir)");
                }
            }
            if (cancel()) return Finish(res, cands, "İptal edildi.");

            // ---- 3) TÜM KOMBİNASYONLAR (disk sırası × blok × yerleşim) ----
            //    Çözücü hâlâ zayıfsa (ya da kullanıcı ham sonuç istiyorsa) kaba kuvvet.
            bool stillWeak = cands.Count == 0 || cands.Max(c => c.Score) < 120;
            if (stillWeak && n <= 7)
            {
                progress(0.46, "diskler RAM'e alınıyor (kombinasyon taraması)…");
                var best = OrderBruteForce(members, log, progress, cancel);
                foreach (var c in best) Consider(c, "kombinasyon taraması");
            }
            else if (stillWeak)
            {
                log($"Not: {n} disk için tam sıra taraması çok geniş ({n}! olasılık). Akıllı çözücü + eski-disk sonucu kullanıldı; elle ince ayar için 'Ayarları değiştir'.");
            }

            return Finish(res, cands, cancel() ? "İptal edildi." : "");
        }

        static BfResult Finish(BfResult res, List<BfCandidate> cands, string note)
        {
            var ranked = cands.OrderByDescending(c => c.Score).ToList();
            // aynı geometriyi iki kez gösterme
            var seen = new HashSet<string>();
            foreach (var c in ranked)
            {
                string key = c.Config.Summary() + "|" + string.Join(",", c.Config.Members.Select(m => m?.Key ?? "-"));
                if (seen.Add(key)) res.Top.Add(c);
                if (res.Top.Count >= 6) break;
            }
            if (res.Top.Count > 0) { res.Best = res.Top[0].Config; res.Score = res.Top[0].Score; }
            res.Report = BuildReport(res, note);
            return res;
        }

        static string BuildReport(BfResult res, string note)
        {
            var sb = new StringBuilder();
            if (note.Length > 0) sb.AppendLine(note);
            if (res.Best == null) { sb.AppendLine("Uygun bir RAID geometrisi bulunamadı. Diskleri ve blok boyutunu elle deneyin ('⚙ Elle RAID kur')."); return sb.ToString(); }
            sb.AppendLine($"EN İYİ: {res.Best.Summary()}");
            sb.AppendLine($"Puan: {res.Score:0}  (yüksek = başta geçerli bölüm tablosu + dosya sistemi bulundu)");
            sb.AppendLine(res.Score >= 120 ? "→ Veri büyük olasılıkla doğru bağlandı; çift tıkla Veri Kurtarma'da aç." :
                          res.Score >= 40 ? "→ Kısmen oturdu; içeriği kontrol edin, gerekirse 'Ayarları değiştir' ile blok/yerleşim deneyin." :
                          "→ Tanınan yapı az (şifreli / ham veri / VMFS-ZFS olabilir). Yine de en olası geometri aşağıda — veri bağlanmasa bile.");
            sb.AppendLine();
            sb.AppendLine("Sıralı adaylar (geometri her zaman gösterilir):");
            int i = 1;
            foreach (var c in res.Top)
            {
                sb.AppendLine($"{i++}. {c.Config.Summary()}   · puan {c.Score:0}   · {c.How}");
                sb.AppendLine("   sıra: " + string.Join(" → ", c.Config.Members.Select((m, k) => (k + 1) + ":" + (m == null ? "EKSİK" : Short(m.Name)))));
            }
            return sb.ToString();
        }

        static string Short(string s) { int i = s.IndexOf(" · ", StringComparison.Ordinal); var t = i > 0 ? s[..i] : s; return t.Length > 22 ? t[..21] + "…" : t; }

        // ───────────────── tüm sıra × blok × yerleşim taraması (RAM'den) ─────────────────
        static List<RaidConfig> OrderBruteForce(IList<RaidMember> members, Action<string> log, Action<double, string> progress, Func<bool> cancel)
        {
            int n = members.Count;
            const int CACHE = 24 * MB;      // her diskin başından RAM'e alınan bölge
            var cache = new byte[n][];
            long minLen = members.Min(m => m.Length);
            int cb = (int)Math.Min(CACHE, minLen);
            for (int i = 0; i < n; i++)
            {
                cache[i] = new byte[cb];
                try { using var s = members[i].Open(); s.Position = 0; int got = 0; while (got < cb) { int r = s.Read(cache[i], got, cb - got); if (r <= 0) break; got += r; } }
                catch { }
            }
            // RAM destekli üye (gerçek diskin yerine, sadece baş bölge)
            RaidMember Cm(int idx) => new RaidMember
            {
                Name = members[idx].Name, DeviceId = members[idx].DeviceId, Length = cb, Sector = members[idx].Sector,
                Open = () => new MemoryStream(cache[idx], false), OpenStrict = () => new MemoryStream(cache[idx], false)
            };

            // hangi seviyeler: disk sayısına göre
            var kinds = new List<RaidKind> { RaidKind.Raid0 };
            if (n >= 3) kinds.Add(RaidKind.Raid5);
            if (n >= 4) kinds.Add(RaidKind.Raid6);

            // kombinasyon sayısını sınırla: gerekirse blok kümesini daralt
            long perms = Fact(n);
            long layouts = 5, chunks = StdChunks.Length;
            long total = perms * kinds.Count * layouts * chunks;
            long[] useChunks = StdChunks;
            if (total > 80000) { useChunks = new[] { 64L << 10, 128L << 10, 256L << 10, 512L << 10 }; }
            if (perms * kinds.Count * layouts * useChunks.Length > 120000) useChunks = new[] { 128L << 10, 256L << 10 };

            var order = Enumerable.Range(0, n).ToArray();
            long done = 0, totalC = perms * CountLayouts(kinds) * useChunks.Length;
            var winners = new List<(RaidConfig real, double sc)>();
            double bestSc = -1;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            foreach (var perm in Perms(order))
            {
                if (cancel()) break;
                foreach (var kind in kinds)
                {
                    foreach (var lay in LayoutsFor(kind))
                        foreach (long ch in useChunks)
                        {
                            if (cancel()) break;
                            var cfg = new RaidConfig
                            {
                                Kind = kind, Layout = lay, Groups = 1, DisksPerGroup = n, Chunk = ch,
                                Members = perm.Select(Cm).Cast<RaidMember?>().ToArray(),
                                DataStart = new long[n], Source = "Kombinasyon taraması"
                            };
                            double sc = Evaluate(cfg, Math.Min(1L * MB, cfg.Capacity()), cancel);
                            done++;
                            if (sc > bestSc + 0.5)
                            {
                                bestSc = sc;
                                // kazananı GERÇEK disklerle yeniden kur (tüm diski açsın)
                                var realCfg = new RaidConfig
                                {
                                    Kind = kind, Layout = lay, Groups = 1, DisksPerGroup = n, Chunk = ch,
                                    Members = perm.Select(k => (RaidMember?)members[k]).ToArray(),
                                    DataStart = new long[n], Source = "Kombinasyon taraması", Confidence = Math.Min(1, sc / 160)
                                };
                                winners.Add((realCfg, sc));
                                log($"  yeni en iyi: {realCfg.Summary()} · sıra {string.Join("-", perm.Select(k => k + 1))} · puan {sc:0}");
                            }
                            if ((done & 1023) == 0) progress(0.46 + 0.5 * done / Math.Max(1, totalC), $"kombinasyon {done:N0}/{totalC:N0} · en iyi {bestSc:0} · {sw.Elapsed:mm\\:ss}");
                        }
                }
            }
            log($"Kombinasyon taraması bitti: {done:N0} olasılık denendi · süre {sw.Elapsed:mm\\:ss}.");
            // en iyi birkaç farklı geometriyi döndür
            return winners.OrderByDescending(w => w.sc).Take(4).Select(w => w.real).ToList();
        }

        static RaidLayout[] LayoutsFor(RaidKind k) => k switch
        {
            RaidKind.Raid5 => new[] { RaidLayout.LeftSym, RaidLayout.LeftAsym, RaidLayout.RightSym, RaidLayout.RightAsym, RaidLayout.ParityLast },
            RaidKind.Raid6 => new[] { RaidLayout.LeftSym, RaidLayout.LeftAsym, RaidLayout.RightSym, RaidLayout.RightAsym },
            _ => new[] { RaidLayout.LeftSym }   // RAID0: tek
        };
        static long CountLayouts(List<RaidKind> ks) => ks.Sum(k => (long)LayoutsFor(k).Length);

        static long Fact(int n) { long f = 1; for (int i = 2; i <= n; i++) f *= i; return f; }

        // Heap algoritması — tüm permütasyonlar (kopya dizi döndürür)
        static IEnumerable<int[]> Perms(int[] a)
        {
            int n = a.Length;
            var c = new int[n];
            yield return (int[])a.Clone();
            int i = 0;
            while (i < n)
            {
                if (c[i] < i)
                {
                    int j = i % 2 == 0 ? 0 : c[i];
                    (a[i], a[j]) = (a[j], a[i]);
                    yield return (int[])a.Clone();
                    c[i]++; i = 0;
                }
                else { c[i] = 0; i++; }
            }
        }

        // ───────────────── puanlama: sanal diskin başında geçerli yapı var mı ─────────────────
        //  Dosya sistemine/markaya bakmaz; bölüm tablosu + boot sektörü + MFT/ext/xfs imzaları sayar.
        public static double Evaluate(RaidConfig cfg, long probeBytes, Func<bool> cancel)
        {
            double score = 0;
            try
            {
                using var s = new RaidStream(cfg);
                long cap = s.Length;
                if (cap < 512) return 0;
                int hb = (int)Math.Min(probeBytes, cap);
                byte[] head = Fmt.ReadAt(s, 0, hb);

                // 1) V=0'da bölüm tablosu
                bool gpt = hb > 520 && Encoding.ASCII.GetString(head, 512, 8) == "EFI PART";
                bool mbr = head[510] == 0x55 && head[511] == 0xAA && SaneMbr(head, 0);
                if (gpt) score += 60; else if (mbr) score += 35;

                // 2) bölümlerin başındaki dosya sistemi boot sektörü
                try
                {
                    var parts = PartitionReader.Read(s, 512);
                    foreach (var p in parts.Take(16))
                    {
                        if (cancel()) break;
                        if (p.Offset <= 0 || p.Length < MB || p.Offset + 512 > cap) continue;
                        byte[] bs = p.Offset + 2048 <= hb ? head.AsSpan((int)p.Offset, 2048).ToArray() : Fmt.ReadAt(s, p.Offset, 2048);
                        if (IsFsBoot(bs)) score += 50;
                    }
                }
                catch { }

                // 3) baş bölgedeki ham imzalar (bölüm tablosu olmasa da)
                score += Math.Min(40, CountMft(head) * 2);
                if (HasExt(head)) score += 15;
                if (HasMagic(head, 0x42534658)) score += 15;   // "XFSB" (Fmt.U32 ile küçük-endian okunur)
            }
            catch { }
            return score;
        }

        static bool IsFsBoot(byte[] b)
        {
            if (b.Length < 512) return false;
            string oem = Encoding.ASCII.GetString(b, 3, 8);
            if (oem == "NTFS    " || oem == "EXFAT   ") return true;
            if (b.Length > 0x57 && Encoding.ASCII.GetString(b, 0x52, 5) == "FAT32") return true;
            if (Encoding.ASCII.GetString(b, 0x36, 5) == "FAT16" || Encoding.ASCII.GetString(b, 0x36, 5) == "FAT12") return true;
            // ext süper blok: bölüm başından 1024. baytta 0xEF53
            if (b.Length >= 0x440 && Fmt.U16(b, 0x438) == 0xEF53) return true;
            return false;
        }

        static bool SaneMbr(byte[] b, int o)
        {
            int ok = 0;
            for (int e = 0; e < 4; e++)
            {
                int eo = o + 0x1BE + e * 16; if (eo + 16 > b.Length) return false;
                byte st = b[eo], t = b[eo + 4];
                if (t == 0) { if (Fmt.U32(b, eo + 8) != 0) return false; continue; }
                if (st != 0 && st != 0x80) return false;
                uint start = Fmt.U32(b, eo + 8), cnt = Fmt.U32(b, eo + 12);
                if (start == 0 || cnt == 0) return false;
                ok++;
            }
            return ok > 0;
        }

        static int CountMft(byte[] b)
        {
            int c = 0;
            for (int o = 0; o + 0x30 <= b.Length; o += 512)
                if (Fmt.U32(b, o) == 0x454C4946)   // "FILE"
                {
                    int usa = Fmt.U16(b, o + 4); int alloc = (int)Fmt.U32(b, o + 0x1C);
                    if (usa == 0x30 && (alloc == 1024 || alloc == 4096)) c++;
                }
            return c;
        }

        static bool HasExt(byte[] b)
        {
            for (int o = 0; o + 0x440 <= b.Length; o += 4096)
                if (Fmt.U16(b, o + 0x438) == 0xEF53) return true;
            return false;
        }

        static bool HasMagic(byte[] b, uint magic)
        {
            for (int o = 0; o + 4 <= b.Length && o < 2 * MB; o += 512)
                if (Fmt.U32(b, o) == magic) return true;
            return false;
        }
    }
}
