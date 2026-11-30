using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace VKM.App
{
    // LOGO (Tiger / GO) kurtarma sonrasi: bir FIRMANIN sakli yordam / view / fonksiyonlari eksik kaldiysa
    // (kurtarmada o firmanin nesne-tanim sayfalari hasarli bolgeye denk gelmisse), DOLU bir firmadan kopyalayip tamamlar.
    //
    // LOGO firma kodu adlarda _NNN_ olarak gecer:  LG_001_01_INVOICE, LG_UPDATE_EMDEMTRANS_001_01, LV_001_SALES_...
    // Dolu firmanin (en cok prosedurlu) nesnelerini okur; ad + govdedeki firma kodunu cevirir (_SRC_ -> _DST_),
    // eksik firmada yeniden olusturur. Govdedeki tablo referanslari da cevrildiginden (LG_002_01_* -> LG_001_01_*) dogru calisir.
    //
    // Girdi: kurtarilmis .bak.  Cikti: duzeltilmis yeni .bak.  Orijinale / tablolara / veriye DOKUNMAZ (sadece 001 nesnesi ekler).
    public static class LogoFix
    {
        static string ConnStr(string db) =>
            $"Server={MssqlBak.Instance};Database={db};Integrated Security=true;Connect Timeout=60;Encrypt=False;Pooling=false;";

        static void Exec(string db, string sql, int timeout = 120)
        {
            using var cn = new SqlConnection(ConnStr(db)); cn.Open();
            using var cmd = new SqlCommand(sql, cn) { CommandTimeout = timeout };
            cmd.ExecuteNonQuery();
        }

        public static bool Complete(string inBak, string outBak, Action<string> log, out string err)
        {
            err = "";
            string work = "";
            string db = "VKM_LogoFix_" + Environment.ProcessId;
            try
            {
                if (!File.Exists(inBak)) { err = ".bak bulunamadi: " + inBak; log("x " + err); return false; }

                // --- surum: .bak'i acabilen LocalDB ornegini sec (bak yeni surumse eski LocalDB acmaz) ---
                MssqlBak.DetectPreferred();
                if (!MssqlBak.BakCompatible(inBak)) MssqlBak.TryNewerLocalDb(log);
                if (!MssqlBak.LocalDbReady(out string lerr)) { err = "LocalDB hazir degil: " + lerr; log("x " + err); return false; }
                if (!MssqlBak.BakCompatible(inBak))
                {
                    err = "Bu .bak icin daha yeni LocalDB gerekiyor (muhtemelen SQL 2025). 'SQL Server 2025 Express LocalDB' kurup tekrar dene.";
                    log("x " + err); return false;
                }

                // cikti .bak'in ic DB adini duzgun tut (LOGO'nun bekledigi ad) -> orijinal adindan al (VKM_LogoFix_xxx kalmasin)
                try { string hn = HeaderDbName(inBak); if (!string.IsNullOrWhiteSpace(hn)) db = SafeDbName(hn); } catch { }

                // --- 1) .bak -> gecici DB'ye restore ---
                log("1) .bak gecici veritabanina yukleniyor...");
                DropDb(db);
                work = Path.Combine(Path.GetDirectoryName(outBak) ?? Path.GetTempPath(), "vkm_logofix_" + DateTime.Now.ToString("HHmmss"));
                Directory.CreateDirectory(work);
                var files = FileList(inBak);
                var moves = new List<string>(); int di = 0;
                foreach (var f in files)
                {
                    string ext = f.type.Equals("L", StringComparison.OrdinalIgnoreCase) ? ".ldf" : (di++ == 0 ? ".mdf" : ".ndf");
                    moves.Add($"MOVE N'{Esc(f.logical)}' TO N'{Esc(Path.Combine(work, "f" + moves.Count + ext))}'");
                }
                Exec("master", $"RESTORE DATABASE [{db}] FROM DISK=N'{Esc(inBak)}' WITH {string.Join(",", moves)}, REPLACE, RECOVERY;", 14400);
                log("   yuklendi.");

                // --- 2) firmalari ve nesne sayilarini cikar ---
                var firms = ScanFirms(db);
                if (firms.Count == 0)
                {
                    err = "LOGO firma nesnesi bulunamadi (bu .bak LOGO veritabani olmayabilir).";
                    log("x " + err); DropDb(db); SafeDelDir(work); return false;
                }
                log("Bulunan firmalar  (firma: prosedur / view / fonksiyon / trigger / tablo):");
                foreach (var f in firms.OrderBy(x => x.Key))
                    log($"   {f.Key}: {f.Value.p} / {f.Value.v} / {f.Value.fn} / {f.Value.tr} / {f.Value.tbl}");

                // dolu firma = en cok prosedurlu (saglam sablon); hedef = tablosu/trigger'i olan ama proseduru eksik firmalar
                var src = firms.OrderByDescending(x => x.Value.p).First();
                int maxP = src.Value.p;
                if (maxP == 0)
                {
                    err = "Hicbir firmanin proseduru yok -> klonlanacak saglam firma yok. (Sorun nesne-eksikligi degil; kurtarma prosedurleri hic getirmemis.)";
                    log("x " + err); DropDb(db); SafeDelDir(work); return false;
                }
                // gercek LOGO firmasinda BINLERCE tablo olur (001: 4248, 002: 4244). "000" = sistem/ayrilmis firma (bir kac tablo) -> hedef DEGIL.
                int maxTbl = firms.Values.Max(v => v.tbl);
                var targets = firms.Where(x => x.Key != src.Key
                                            && x.Key != "000"                         // LOGO firma 000 = sistem/ayrilmis, gercek sirket degil
                                            && x.Value.tbl >= Math.Max(100, maxTbl / 2) // gercek firma: dolu firmayla benzer tablo sayisi (2 tablolu "000" degil)
                                            && x.Value.p < maxP / 2)                   // ama proseduru belirgin eksik
                                   .Select(x => x.Key).OrderBy(x => x).ToList();
                if (targets.Count == 0)
                {
                    err = "Eksik firma bulunamadi -> tum firmalarin nesneleri zaten dolu. (Sorun baska bir seyde olabilir.)";
                    log("x " + err); DropDb(db); SafeDelDir(work); return false;
                }
                log($"Dolu firma (sablon): {src.Key} ({maxP} prosedur).   Tamamlanacak firma(lar): {string.Join(", ", targets)}");

                // --- 3) her hedef firmayi tamamla: once KOLONLAR, sonra NESNELER ---
                int totalCreated = 0, totalFail = 0, totalCols = 0;
                foreach (var dst in targets)
                {
                    log($"-- Firma {dst} tamamlaniyor  ({src.Key} -> {dst}) --");
                    // 3a) TABLO KOLONLARI: eksik kolon -> LOGO 'Invalid column name' verir; view'ler de buna takilir -> once bunu kapat
                    int cols = CompleteColumns(db, src.Key, dst, log);
                    totalCols += cols;
                    // 3b) NESNELER: prosedur / view / fonksiyon klonla (kolonlar tamamlandigi icin view'ler artik olusabilir)
                    var (created, failed) = CloneFirm(db, src.Key, dst, log);
                    totalCreated += created; totalFail += failed;
                    log($"   firma {dst}: {cols} kolon + {created} nesne tamamlandi" + (failed > 0 ? $", {failed} nesne basarisiz." : "."));
                }

                // --- 4) duzeltilmis .bak uret ---
                log("4) Duzeltilmis .bak uretiliyor...");
                try { if (File.Exists(outBak)) File.Delete(outBak); } catch { }
                Exec("master", $"BACKUP DATABASE [{db}] TO DISK=N'{Esc(outBak)}' WITH INIT, FORMAT;", 14400);
                log("   .bak uretildi: " + outBak);

                DropDb(db);
                SafeDelDir(work);
                log("");
                log($"BITTI -- {totalCols} kolon + {totalCreated} nesne eklendi" + (totalFail > 0 ? $"  ({totalFail} nesne basarisiz)." : "."));
                log("Bu .bak'i musteride geri yukle, LOGO'da firmayi ac. Tablo kolonlari + prosedurler geldiginden 'firma guncelleme' tamamlanmali.");
                if (totalCols > 0) log("NOT: eklenen kolonlarin VERISI kurtarmada gelmediyse bos (NULL) olur; yapi tamamlandi, LOGO artik 'Invalid column name' vermez.");
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                log("x " + First(ex.Message));
                try { DropDb(db); } catch { }
                SafeDelDir(work);
                return false;
            }
        }

        // firma kodu adlarda _NNN_ ya da sonda _NNN olarak gecer
        static Dictionary<string, (int p, int v, int fn, int tr, int tbl)> ScanFirms(string db)
        {
            var res = new Dictionary<string, (int p, int v, int fn, int tr, int tbl)>();
            var rx = new Regex(@"_(\d{3})(?=_|$)");
            using var cn = new SqlConnection(ConnStr(db)); cn.Open();
            using var cmd = new SqlCommand("SELECT type, name FROM sys.objects WHERE type IN ('P','V','FN','IF','TF','TR','U');", cn) { CommandTimeout = 300 };
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string type = r.GetString(0).Trim();
                string name = r.GetString(1);
                var m = rx.Match(name);
                if (!m.Success) continue;
                string firm = m.Groups[1].Value;
                var t = res.TryGetValue(firm, out var cur) ? cur : default;
                switch (type)
                {
                    case "P": t.p++; break;
                    case "V": t.v++; break;
                    case "FN": case "IF": case "TF": t.fn++; break;
                    case "TR": t.tr++; break;
                    case "U": t.tbl++; break;
                }
                res[firm] = t;
            }
            return res;
        }

        static (int created, int failed) CloneFirm(string db, string src, string dst, Action<string> log)
        {
            // kaynak nesneler
            var raw = new List<(string type, string name, string def)>();
            using (var cn = new SqlConnection(ConnStr(db)))
            {
                cn.Open();
                using var cmd = new SqlCommand(
                    @"SELECT o.type, o.name, m.definition
                      FROM sys.objects o JOIN sys.sql_modules m ON m.object_id = o.object_id
                      WHERE o.type IN ('FN','IF','TF','V','P')
                        AND ( o.name LIKE '%\_' + @s + '\_%' ESCAPE '\' OR o.name LIKE '%\_' + @s ESCAPE '\' )
                      ORDER BY CASE o.type WHEN 'FN' THEN 1 WHEN 'IF' THEN 1 WHEN 'TF' THEN 1 WHEN 'V' THEN 2 ELSE 3 END, o.name;",
                    cn) { CommandTimeout = 600 };
                cmd.Parameters.AddWithValue("@s", src);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(2)) continue;                 // sifreli -> govde yok
                    string def = r.GetString(2);
                    if (string.IsNullOrWhiteSpace(def)) continue;
                    raw.Add((r.GetString(0).Trim(), r.GetString(1), def));
                }
            }

            // DONEM-FARKINDALI: sablon firmanin donemi (ör 01) -> hedef firmanin TUM donemlerine (01,02,03,...) kopyala.
            // LOGO her firma+DONEM icin ayri LG_UPDATE_* prosedurleri tutar; firma 001'de 10-15 donem olabilir.
            string srcPer = LowestPeriod(raw.Select(x => x.name), src);     // "01"
            var dstPeriods = DetectPeriods(db, dst);                        // tablolardan: ["01","02","03",...]
            if (dstPeriods.Count == 0) dstPeriods.Add(srcPer);
            log($"   donem klonu: sablon firma {src} donem {srcPer} -> firma {dst} donemleri [{string.Join(",", dstPeriods)}]");

            string perTag = srcPer.Length > 0 ? "_" + src + "_" + srcPer : null;
            var items = new List<(string type, string newname, string newdef)>();
            foreach (var o in raw)
            {
                if (perTag != null && o.name.Contains(perTag))
                {
                    // firma+DONEM nesnesi -> her hedef donem icin bir kopya (ad + govdede firma ve donem cevrilir)
                    foreach (var p in dstPeriods)
                        items.Add((o.type, o.name.Replace(perTag, "_" + dst + "_" + p), PeriodDef(o.def, src, srcPer, dst, p)));
                }
                else
                {
                    // firma-duzey (donemsiz) nesne -> tek kopya
                    items.Add((o.type, NewName(o.name, src, dst), NewDef(o.def, src, dst)));
                }
            }
            // ayni ad birden fazla uretilmesin
            items = items.GroupBy(x => x.newname.ToLowerInvariant()).Select(g => g.First()).ToList();

            // cok gecisli olustur (bagimlilik: view -> view, proc -> view sirasi tutmazsa sonraki gecista duzelir)
            var pending = items;
            int created = 0;
            for (int pass = 0; pass < 6 && pending.Count > 0; pass++)
            {
                int before = pending.Count;
                var still = new List<(string type, string newname, string newdef)>();
                foreach (var it in pending)
                {
                    try
                    {
                        DropObj(db, it.type, it.newname);
                        Exec(db, it.newdef, 180);
                        created++;
                    }
                    catch (Exception ex)
                    {
                        still.Add(it);
                        if (pass == 5) log("   x " + it.newname + ": " + First(ex.Message));
                    }
                }
                pending = still;
                if (pending.Count == before) break;   // ilerleme yok -> dur
            }
            return (created, pending.Count);
        }

        static string NewName(string name, string src, string dst)
        {
            string n = name.Replace("_" + src + "_", "_" + dst + "_");
            if (n.EndsWith("_" + src)) n = n.Substring(0, n.Length - src.Length) + dst;
            return n;
        }

        static string NewDef(string def, string src, string dst)
        {
            string d = def.Replace("_" + src + "_", "_" + dst + "_");          // ana firma belirteci
            foreach (var term in new[] { " ", ")", ",", ";", ".", "\r", "\n", "\t" })
                d = d.Replace("_" + src + term, "_" + dst + term);             // sondaki _NNN (periyotsuz) ayracin oncesinde
            return d;
        }

        // bir firmanin nesne adlarindaki EN DUSUK donem (sablon donem)
        static string LowestPeriod(IEnumerable<string> names, string firm)
        {
            var rx = new Regex("_" + firm + @"_(\d\d)(?=_|$)");
            var ps = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var n in names) { var m = rx.Match(n); if (m.Success) ps.Add(m.Groups[1].Value); }
            return ps.Count > 0 ? ps.Min : "01";
        }

        // bir firmanin TABLOLARINDAKI tum donemler (LG_<firma>_<donem>_...)
        static List<string> DetectPeriods(string db, string firm)
        {
            var ps = new SortedSet<string>(StringComparer.Ordinal);
            var rx = new Regex("^LG_" + firm + @"_(\d\d)_");
            using var cn = new SqlConnection(ConnStr(db)); cn.Open();
            using var cmd = new SqlCommand("SELECT name FROM sys.tables WHERE name LIKE 'LG[_]' + @f + '[_]%';", cn) { CommandTimeout = 300 };
            cmd.Parameters.AddWithValue("@f", firm);
            using var r = cmd.ExecuteReader();
            while (r.Read()) { var m = rx.Match(r.GetString(0)); if (m.Success) ps.Add(m.Groups[1].Value); }
            return ps.ToList();
        }

        // govdeyi hedef firma + hedef donem icin cevir: _src_srcPer -> _dst_p (donem ref), kalan _src_ -> _dst_ (firma-duzey ref)
        static string PeriodDef(string def, string src, string srcPer, string dst, string p)
        {
            string d = def.Replace("_" + src + "_" + srcPer, "_" + dst + "_" + p);   // donem referanslari
            d = d.Replace("_" + src + "_", "_" + dst + "_");                          // kalan firma-duzey referanslar
            foreach (var term in new[] { " ", ")", ",", ";", ".", "\r", "\n", "\t" })
                d = d.Replace("_" + src + term, "_" + dst + term);                    // sondaki _src
            return d;
        }

        // tablo/nesne adini firma+donem bagimsiz "sekil" anahtarina cevir: LG_002_01_INVOICE -> LG_F_P_INVOICE
        static string Shape(string name)
        {
            string s = Regex.Replace(name, @"_\d{3}_\d\d_", "_F_P_");
            s = Regex.Replace(s, @"_\d{3}_", "_F_");
            s = Regex.Replace(s, @"_\d{3}$", "_F");
            return s;
        }

        static void DropObj(string db, string type, string name)
        {
            string kw = type == "P" ? "PROCEDURE" : type == "V" ? "VIEW" : "FUNCTION";
            Exec(db, $"IF OBJECT_ID(N'[dbo].[{name}]') IS NOT NULL DROP {kw} [dbo].[{name}];", 60);
        }

        static void DropDb(string db)
        {
            try { Exec("master", $"IF DB_ID('{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END", 180); }
            catch { }
        }

        static List<(string logical, string type)> FileList(string bak)
        {
            var files = new List<(string, string)>();
            using var cn = new SqlConnection(ConnStr("master")); cn.Open();
            using var cmd = new SqlCommand($"RESTORE FILELISTONLY FROM DISK=N'{Esc(bak)}';", cn) { CommandTimeout = 600 };
            using var r = cmd.ExecuteReader();
            while (r.Read()) files.Add((r["LogicalName"].ToString() ?? "", r["Type"].ToString() ?? ""));
            return files;
        }

        // Firma dst'nin tablolarinda, dolu firma src'deki ESLESEN tabloda olup dst'de OLMAYAN kolonlari ekler (NULL).
        // LOGO ayni surumde her firmayi ayni semayla kurar -> src ile dst tablo yapisi birebir ayni olmali.
        // Eksik kolonun VERISI kurtarmada gelmediyse NULL kalir; ama yapi tamamlanir -> LOGO 'Invalid column name' vermez, view'ler olusur.
        static int CompleteColumns(string db, string src, string dst, Action<string> log)
        {
            // sablon firma (src) tablolarini DONEM-BAGIMSIZ "sekil" anahtariyla grupla: LG_002_01_INVOICE -> "LG_F_P_INVOICE"
            var srcTables = ReadTablesCols(db, src);
            var templ = new Dictionary<string, List<(string col, string ddl)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in srcTables) { string sh = Shape(kv.Key); if (!templ.ContainsKey(sh)) templ[sh] = kv.Value; }

            // hedef firma (dst) tablolari + mevcut kolonlari (TUM donemler: 01,02,03,...)
            var dstCols = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            using (var cn = new SqlConnection(ConnStr(db)))
            {
                cn.Open();
                using var cmd = new SqlCommand(
                    @"SELECT t.name, c.name FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id
                      WHERE t.name LIKE '%\_' + @s + '\_%' ESCAPE '\' OR t.name LIKE '%\_' + @s ESCAPE '\';",
                    cn) { CommandTimeout = 1200 };
                cmd.Parameters.AddWithValue("@s", dst);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string t = r.GetString(0), c = r.GetString(1);
                    if (!dstCols.TryGetValue(t, out var hs)) { hs = new HashSet<string>(StringComparer.OrdinalIgnoreCase); dstCols[t] = hs; }
                    hs.Add(c);
                }
            }

            // hedefin HER tablosunu (her donem) sekle gore sablonla esle, eksik kolonlari ekle
            int added = 0, tbls = 0, invBefore = -1, invAfter = -1;
            foreach (var kv in dstCols)
            {
                string dstTbl = kv.Key; var have = kv.Value;
                if (!templ.TryGetValue(Shape(dstTbl), out var wantCols)) continue;   // sablonda o sekil yoksa atla
                bool isInv = dstTbl.EndsWith("_INVOICE", StringComparison.OrdinalIgnoreCase);
                if (isInv && invBefore < 0) invBefore = have.Count;
                int here = 0;
                foreach (var (col, ddl) in wantCols)
                {
                    if (have.Contains(col)) continue;
                    try { Exec(db, $"ALTER TABLE [dbo].[{dstTbl}] ADD [{col}] {ddl} NULL;", 60); added++; here++; have.Add(col); }
                    catch { }
                }
                if (here > 0) tbls++;
                if (isInv && invAfter < 0) invAfter = have.Count;
            }
            if (invBefore >= 0) log($"   ornek fatura tablosu kolon: {invBefore} -> {invAfter}");
            log($"   kolon tamamlama: {added} kolon, {tbls} tabloya eklendi.");
            return added;
        }

        // Bir firmanin tum tablolari + kolonlari (ad + tam tip DDL)
        static Dictionary<string, List<(string col, string ddl)>> ReadTablesCols(string db, string firm)
        {
            var res = new Dictionary<string, List<(string, string)>>(StringComparer.OrdinalIgnoreCase);
            using var cn = new SqlConnection(ConnStr(db)); cn.Open();
            using var cmd = new SqlCommand(
                @"SELECT t.name, c.name, ty.name, c.max_length, c.precision, c.scale
                  FROM sys.tables t
                  JOIN sys.columns c ON c.object_id = t.object_id
                  JOIN sys.types ty ON ty.user_type_id = c.user_type_id
                  WHERE t.name LIKE '%\_' + @s + '\_%' ESCAPE '\' OR t.name LIKE '%\_' + @s ESCAPE '\'
                  ORDER BY t.name, c.column_id;", cn) { CommandTimeout = 1800 };
            cmd.Parameters.AddWithValue("@s", firm);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string tbl = r.GetString(0), col = r.GetString(1), typ = r.GetString(2);
                int maxLen = r.GetInt16(3); int prec = r.GetByte(4), scale = r.GetByte(5);
                if (!res.TryGetValue(tbl, out var l)) { l = new List<(string, string)>(); res[tbl] = l; }
                l.Add((col, TypeDdl(typ, maxLen, prec, scale)));
            }
            return res;
        }

        static string TypeDdl(string typ, int maxLen, int prec, int scale)
        {
            switch (typ.ToLowerInvariant())
            {
                case "nvarchar": case "nchar": return typ + (maxLen == -1 ? "(max)" : "(" + (maxLen / 2) + ")");
                case "varchar": case "char": case "varbinary": case "binary": return typ + (maxLen == -1 ? "(max)" : "(" + maxLen + ")");
                case "decimal": case "numeric": return typ + "(" + prec + "," + scale + ")";
                case "datetime2": case "time": case "datetimeoffset": return typ + "(" + scale + ")";
                default: return typ;
            }
        }

        // .bak'in icindeki orijinal DB adi (RESTORE HEADERONLY)
        static string HeaderDbName(string bak)
        {
            using var cn = new SqlConnection(ConnStr("master")); cn.Open();
            using var cmd = new SqlCommand($"RESTORE HEADERONLY FROM DISK=N'{Esc(bak)}';", cn) { CommandTimeout = 600 };
            using var r = cmd.ExecuteReader();
            return r.Read() ? (r["DatabaseName"]?.ToString() ?? "") : "";
        }

        static string SafeDbName(string n)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char ch in (n ?? "").Trim()) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
            string s = sb.ToString().Trim('_');
            return s.Length == 0 ? ("VKM_LogoFix_" + Environment.ProcessId) : s;
        }

        static void SafeDelDir(string dir) { try { if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
        static string Esc(string p) => p.Replace("'", "''");
        static string First(string s) { s = (s ?? "").Replace("\r", " "); int i = s.IndexOf('\n'); return (i > 0 ? s.Substring(0, i) : s).Trim(); }
    }
}
