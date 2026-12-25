#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using WStation.Core.Common;
using WStation.Core.Download;

namespace WStation.Core
{
    /// <summary>
    /// A munkaterület biztonsági mentése (3.6, PLAN-3.0 10.5): készítés és forgatás, másolat a felhasználó által választott helyre, visszaállítás.
    /// Ami a munkaterületet írja, az a <see cref="WorkspaceLock"/> alatt fut, így letöltés közben nem indul, és közben más nem ír
    /// (a Feladatütemezőhöz nem kell nyúlni: az ütemezett letöltő a zárnál vár). A mentesek mappában lévő mentés teljes, a másolat alapból kulcs nélküli.
    /// </summary>
    static class BackupService
    {
        // ------------------------------------------------------------------ készítés

        /// <summary>Mentés, ha esedékes, vagy ha <paramref name="force"/>. Az elkészült fájl, vagy <c>null</c>.</summary>
        public static string Create(WorkspaceLock held, DlLog log, string dlApp, string dataDir, int days, int keep, bool force)
        {
            if (held == null) throw new ArgumentNullException(nameof(held));
            if (days <= 0 && !force) return null;
            string dir = Path.Combine(dlApp, "mentesek");
            Guard.CreateDirectory(dir);
            // félbeszakadt korábbi mentés maradéka (a zár alatt más most nem írhatja)
            foreach (var t in Directory.GetFiles(dir, "mentes_*.zip.tmp")) try { Guard.Delete(t); } catch (IOException) { }
            var zips = Zips(dir);
            if (!force && zips.Count > 0 && (Clock.UtcNow - zips[0].LastWriteTimeUtc).TotalDays < days) return null;

            string stem = Path.Combine(dir, "mentes_" + Clock.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture)), name = stem + ".zip";
            for (int i = 2; File.Exists(name); i++) name = stem + "_" + i.ToString(CultureInfo.InvariantCulture) + ".zip";
            string tmp = name + ".tmp";
            string viewApp = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir))), Layout.AppName);
            using (var fs = Guard.OpenWrite(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var f in Directory.GetFiles(dataDir, "*.csv")) Add(zip, f, Layout.DataName + "/");
                foreach (var f in Directory.GetFiles(dlApp).Where(Config)) Add(zip, f, Path.GetFileName(dlApp) + "/");
                if (Directory.Exists(viewApp)) foreach (var f in Directory.GetFiles(viewApp).Where(Config)) Add(zip, f, Layout.AppName + "/");
                string pre = Path.Combine(viewApp, "presetek");
                if (Directory.Exists(pre)) foreach (var f in Directory.GetFiles(pre)) Add(zip, f, Layout.AppName + "/presetek/");
            }
            Guard.Move(tmp, name);
            foreach (var z in Zips(dir).Skip(Math.Max(1, keep))) Guard.Delete(z.FullName);
            log.Ok("Biztonsági mentés kész: mentesek\\" + Path.GetFileName(name) + " (" + (new FileInfo(name).Length / 1024) + " KB).");
            return name;
        }

        /// <summary>A mentés beállításai a <c>beallitasok.ini</c>-ből: gyakoriság (nap, 0: ki) és a megtartott darabszám.</summary>
        public static void Config(string dlIni, out int days, out int keep)
        {
            string v; int n;
            var ini = Settings.ReadIni(dlIni);
            days = ini.TryGetValue("MentesNaponta", out v) && int.TryParse(v, out n) ? Math.Max(0, n) : 7;
            keep = ini.TryGetValue("MentesekSzama", out v) && int.TryParse(v, out n) ? Math.Min(52, Math.Max(1, n)) : 8;
        }

        static bool Config(string f) { return f.EndsWith(".ini", StringComparison.Ordinal) || f.EndsWith(".json", StringComparison.Ordinal); }

        static void Add(ZipArchive zip, string file, string folder)
        {
            var e = zip.CreateEntry(folder + Path.GetFileName(file), CompressionLevel.Optimal);
            e.LastWriteTime = File.GetLastWriteTime(file);
            using (var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = e.Open()) src.CopyTo(dst);
        }

        /// <summary>A mentések, a legújabb elöl.</summary>
        static List<FileInfo> Zips(string dir) { return new DirectoryInfo(dir).GetFiles("mentes_*.zip").OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.Ordinal).ToList(); }

        // ------------------------------------------------------------------ másolat

        public static string Dir { get { return Path.Combine(AppState.L.DlApp, "mentesek"); } }
        public static FileInfo Latest()
        {
            return Directory.Exists(Dir) ? Zips(Dir).FirstOrDefault() : null;
        }

        /// <summary>A másolat neve: a kulcs nélkülié más, így a mentesek mappába téve sem számít a mentések közé.</summary>
        public static string CopyName(FileInfo z, bool full) { return full ? z.Name : "masolat_" + z.Name.Substring("mentes_".Length); }

        /// <summary>A másolat tartalma. <paramref name="full"/> nélkül titkok nélküli (<see cref="WithoutSecrets"/>).</summary>
        public static byte[] CopyBytes(FileInfo z, bool full)
        {
            using (var fs = new FileStream(z.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))   // közben a forgatás törölheti
            using (var ms = new MemoryStream())
            {
                if (full) fs.CopyTo(ms); else WithoutSecrets(fs, ms);
                return ms.ToArray();
            }
        }

        // az ini ApiKey sora (megjegyzésbe tett régi is); a bájtok Latin-1-ként olvasva változatlanok maradnak, ezért a BOM három betű a sor elején
        static readonly Regex KeyLine = new Regex(@"^((?:\u00EF\u00BB\u00BF)?[ \t#;]*ApiKey[ \t]*=)([^\r\n]*)", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// Ugyanaz a mentés titkok nélkül: az <c>ApiKey</c> értéke üres, a <c>titkok.json</c> kimarad. Ha a kulcs más beállításfájlban is előfordul
        /// (pl. egy cím részeként), onnan is kikerül. Minden más bájtra azonos.
        /// </summary>
        internal static void WithoutSecrets(Stream source, Stream target)
        {
            using (var src = new ZipArchive(source, ZipArchiveMode.Read, true))
            using (var dst = new ZipArchive(target, ZipArchiveMode.Create, true))
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in src.Entries.Where(e => IsIni(e)))
                    foreach (Match m in KeyLine.Matches(Text(e))) { string k = m.Groups[2].Value.Trim(); if (k.Length >= 8) keys.Add(k); }
                foreach (var e in src.Entries)
                {
                    if (e.Name.Equals(SecretsFile, StringComparison.OrdinalIgnoreCase)) continue;
                    var n = dst.CreateEntry(e.FullName, CompressionLevel.Optimal);
                    n.LastWriteTime = e.LastWriteTime;
                    using (var o = n.Open())
                    {
                        if (e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) { using (var i = e.Open()) i.CopyTo(o); continue; }
                        string t = Text(e);
                        if (IsIni(e)) t = KeyLine.Replace(t, "$1");
                        foreach (var k in keys) t = t.Replace(k, "", StringComparison.OrdinalIgnoreCase);
                        var b = Encoding.Latin1.GetBytes(t);
                        o.Write(b, 0, b.Length);
                    }
                }
            }
        }

        const string SecretsFile = SecretStore.FileName;
        static bool IsIni(ZipArchiveEntry e) { return e.Name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase); }
        static string Text(ZipArchiveEntry e) { using (var r = new StreamReader(e.Open(), Encoding.Latin1, false)) return r.ReadToEnd(); }

        /// <param name="full">Az API-kulccsal együtt (a felület külön megerősítteti).</param>
        public static string CopyLatest(bool full)
        {
            var z = Latest();
            if (z == null) return "{\"error\":\"Még nincs biztonsági mentés – előbb készíts egyet.\"}";
            var win = Host.Desktop;   // 1.5: a párbeszédablak a gazdától
            if (win == null || !win.HasWindow) return "{\"download\":true}";
            string saved = null, error = null;
            string fn = win.SaveFileDialog("Biztonsági mentés másolása (pl. pendrive-ra vagy OneDrive-ba)", "Zip (*.zip)|*.zip", CopyName(z, full), null);
            if (fn != null)
            {
                try { File.WriteAllBytes(fn, CopyBytes(z, full)); saved = fn; }   // kivétel az őr alól: a felhasználó választotta a helyet
                catch (Exception ex) { error = ex.Message; }
            }
            var w = new JW().Obj();
            if (saved != null) { w.P("saved", true).P("path", saved); ChangeLog.Add("Biztonsági mentés", full ? "teljes másolat (API-kulccsal)" : "másolat (API-kulcs nélkül)", null, saved, null); }
            else if (error != null) w.P("error", "A másolat nem készült el: " + error);
            else w.P("cancelled", true);
            return w.End().ToString();
        }

        // ------------------------------------------------------------------ visszaállítás

        // a zip melyik bejegyzése hova kerülhet vissza (más nem: se mappán kívülre, se programfájl)
        internal static string Target(string entry)
        {
            string t = TargetOf(entry);
            if (t == null) return null;
            // második védvonal (3.3): a kész, feloldott útvonal is a munkaterületen belül legyen
            string root = Path.GetFullPath(AppState.L.Base).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(t);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }

        static string TargetOf(string entry)
        {
            string e = entry.Replace('\\', '/');
            if (e.Contains("..") || e.StartsWith("/") || e.Contains(":")) return null;
            var parts = e.Split('/');
            if (parts.Length == 2 && parts[0] == "data" && e.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) return Path.Combine(AppState.L.Data, parts[1]);
            bool cfg = e.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) || e.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            if (parts.Length == 2 && parts[0] == Layout.DlAppName && cfg) return Path.Combine(AppState.L.DlApp, parts[1]);
            if (parts.Length == 2 && parts[0] == Layout.AppName && cfg) return Path.Combine(AppState.L.App, parts[1]);
            // a presetek közé csak .json kerülhet (más, pl. .exe nem – 2.2.7.1)
            if (parts.Length == 3 && parts[0] == Layout.AppName && parts[1] == "presetek" && parts[2].Length > 5 && parts[2].EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return Path.Combine(AppState.L.App, "presetek", parts[2]);
            return null;
        }

        public static string Restore()
        {
            var win = Host.Desktop;   // 1.5: a párbeszédablak a gazdától
            if (win == null || !win.HasWindow) return "{\"error\":\"A visszaállítás a program ablakában érhető el (böngészős módban nem).\"}";
            string src = win.OpenFileDialog("Visszaállítás biztonsági mentésből", "WStation biztonsági mentés (*.zip)|*.zip", Directory.Exists(Dir) ? Dir : AppState.L.Base);
            return src == null ? "{\"cancelled\":true}" : RestoreFrom(src);
        }

        /// <summary>Visszaállítás a megadott zipből a belépett munkaterületre. Hiba esetén a mostani állapot marad.</summary>
        internal static string RestoreFrom(string src)
        {
            // munkapéldányból dolgozunk: a visszaállítás előtti mentés a mentesek mappa legrégebbi zipjét törölheti,
            // ami épp a kiválasztott fájl is lehet
            string work = Path.Combine(AppState.L.App, "visszaallitas_munka.zip");
            WorkspaceLock wsLock = null;   // végig nálunk van: letöltés közben nem indul, és közben senki más nem írja a munkaterületet
            var plan = new List<string[]>();   // [cél, ideiglenes, régi példány]
            try
            {
                wsLock = WorkspaceLock.Acquire(AppState.L.DlApp, TimeSpan.FromSeconds(5));
                if (wsLock == null) return "{\"error\":\"Épp fut egy letöltés. Várd meg a végét, majd próbáld újra.\"}";
                Guard.CreateDirectory(AppState.L.App);
                Guard.Copy(src, work, true);
                using (var zfs = File.OpenRead(work))
                using (var zip = new ZipArchive(zfs, ZipArchiveMode.Read))
                {
                    var items = zip.Entries.Where(en => en.Length > 0).Select(en => new { en, t = Target(en.FullName) }).Where(x => x.t != null && !(Path.GetFileName(x.t).Equals(SecretsFile, StringComparison.OrdinalIgnoreCase) && File.Exists(x.t))).ToList();   // a helyi titkok maradnak
                    if (!items.Any(x => x.t.StartsWith(Path.GetFullPath(AppState.L.Data), StringComparison.OrdinalIgnoreCase)))
                        return "{\"error\":\"Ez nem a WStation biztonsági mentése (nincs benne mérési adat).\"}";
                    // méretkorlát: egy hibás vagy szándékosan felfújt zip ne töltse meg a lemezt
                    if (items.Any(x => x.en.Length > MaxEntry) || items.Sum(x => x.en.Length) > MaxTotal)
                        return "{\"error\":\"A mentésben túl nagy fájl van – ez nem egy WStation-mentés.\"}";
                    // előbb a mostani állapotról is mentés készül, hogy a visszaállítás visszavonható legyen
                    int days, keep;
                    Config(AppState.L.DlIni, out days, out keep);
                    Guard.CreateDirectory(AppState.L.Data);
                    // régi mentést ilyenkor nem töröl: a legrégebbi épp az lehet, amelyikből visszaállítunk (a következő rendes mentés forgat)
                    Create(wsLock, new DlLog(Path.Combine(AppState.L.DlApp, "lekerdezes_naplo.log"), null), AppState.L.DlApp, AppState.L.Data, days, int.MaxValue, true);
                    // 1. kibontás ideiglenes fájlokba (a mostani fájlokhoz még nem nyúlunk)
                    long total = 0;
                    foreach (var x in items)
                    {
                        Guard.CreateDirectory(Path.GetDirectoryName(x.t));
                        string tmp = x.t + ".visszaallit";
                        plan.Add(new[] { x.t, tmp, null });
                        using (var es = x.en.Open()) using (var fs = Guard.Create(tmp))
                        {
                            var buf = new byte[81920]; int k;
                            while ((k = es.Read(buf, 0, buf.Length)) > 0)
                            {
                                total += k;
                                if (total > MaxTotal) throw new IOException("a mentés kibontva túl nagy");
                                fs.Write(buf, 0, k);
                            }
                        }
                        // a Letöltő beállításfájljából az API-kulcs és az állomás a mostani marad, az ApiBaseUrl nem jön át
                        if (x.t.Equals(Path.GetFullPath(AppState.L.DlIni), StringComparison.OrdinalIgnoreCase)) KeepSecrets(tmp, x.t);
                        // a kerti napló és a futónapló hibás tételei már visszaállításkor kimaradnak (2.2.8)
                        string bn = Path.GetFileName(x.t).ToLowerInvariant();
                        if (bn == "naplo.json" || bn == "futas.json") CleanStore(tmp, bn.Substring(0, bn.Length - 5));
                    }
                    // 2. csere egyenként, a régi példány megtartásával; hiba esetén minden visszaáll
                    try
                    {
                        foreach (var pl in plan)
                        {
                            if (File.Exists(pl[0])) { pl[2] = pl[0] + ".visszaallit_regi"; if (File.Exists(pl[2])) Guard.Delete(pl[2]); Guard.ReplaceRetry(pl[1], pl[0], pl[2]); }
                            else Guard.Move(pl[1], pl[0]);
                            pl[1] = null;   // kész
                        }
                    }
                    catch
                    {
                        for (int i = plan.Count - 1; i >= 0; i--)
                        {
                            var pl = plan[i];
                            if (pl[1] != null)   // ez még nem cserélődött; ha a csere félúton állt meg, a régi példány vissza a helyére
                            {
                                try { if (pl[2] != null && !File.Exists(pl[0]) && File.Exists(pl[2])) Guard.Move(pl[2], pl[0]); } catch { }
                                continue;
                            }
                            try { if (pl[2] != null) Guard.ReplaceRetry(pl[2], pl[0]); else Guard.Delete(pl[0]); } catch { }
                        }
                        throw;
                    }
                    foreach (var pl in plan) if (Path.GetFileName(pl[0]).Equals(SecretsFile, StringComparison.OrdinalIgnoreCase)) PrivateFile.Restrict(pl[0]);
                    foreach (var pl in plan) if (pl[2] != null) try { Guard.Delete(pl[2]); } catch { }
                }
                ChangeLog.Add("Biztonsági mentés", "visszaállítás", null, Path.GetFileName(src) + " (" + plan.Count + " fájl)", null);
                AppState.RefreshAsync(false);
                return new JW().Obj().P("restored", plan.Count).P("file", Path.GetFileName(src)).P("noKey", !HasValue(Settings.ReadIni(AppState.L.DlIni), "ApiKey")).End().ToString();
            }
            catch (Exception ex) { return new JW().Obj().P("error", "A visszaállítás nem sikerült, a mostani állapot megmaradt: " + ex.Message).End().ToString(); }
            finally
            {
                foreach (var pl in plan) if (pl[1] != null) try { if (File.Exists(pl[1])) Guard.Delete(pl[1]); } catch { }
                if (wsLock != null) wsLock.Dispose();
                try { if (File.Exists(work)) Guard.Delete(work); } catch { }
            }
        }

        const long MaxEntry = 500L * 1024 * 1024, MaxTotal = 2048L * 1024 * 1024;

        // a visszaállított beallitasok.ini-ben a mostani ApiKey / StationId marad (ha van), az ApiBaseUrl a mostani (vagy semmi)
        // egy visszaállított napló / futónapló tételenkénti ellenőrzése (ugyanaz a szabály, mint betöltéskor);
        // ha nem lista vagy nem olvasható, üres listát hagy (a betöltés is így tenne)
        internal static void CleanStore(string tmp, string name)
        {
            object[] arr;
            try { arr = Json.DeserializeObject(File.ReadAllText(tmp, Encoding.UTF8)) as object[]; } catch { arr = null; }
            int dropped;
            var clean = JsonStore.Clean(name, arr ?? new object[0], out dropped);
            if (arr != null && dropped == 0) return;
            Guard.WriteAllText(tmp, Json.Serialize(clean), new UTF8Encoding(false));
            AppState.Log("Visszaállítás: a " + name + ".json " + (arr == null ? "nem volt érvényes lista" : dropped + " hibás tétele kimaradt") + ".");
        }

        internal static void KeepSecrets(string tmp, string current)
        {
            var cur = Settings.ReadIniStrict(current);   // ha most nem olvasható, kivétel: különben a mostani kulcs helyére a mentésbeli kerülne (2.2.9)
            var keep = new[] { "ApiKey", "StationId", "ApiBaseUrl" };
            var lines = File.ReadAllLines(tmp, Encoding.UTF8).Where(l =>
            {
                string t = l.TrimStart(); int eq = t.IndexOf('=');
                if (eq <= 0) return true;
                string k = t.Substring(0, eq).Trim();
                return !(k.Equals("ApiBaseUrl", StringComparison.OrdinalIgnoreCase) || ((k.Equals("ApiKey", StringComparison.OrdinalIgnoreCase) || k.Equals("StationId", StringComparison.OrdinalIgnoreCase)) && HasValue(cur, k)));
            }).ToList();
            foreach (var k in keep) if (HasValue(cur, k)) lines.Add(Guard.IniLine(k, cur[k]));
            Guard.WriteAllLines(tmp, lines, new UTF8Encoding(true));
        }
        static bool HasValue(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) && !string.IsNullOrWhiteSpace(v); }
    }
}
