// WStation – telepítő
// Abba a mappába telepít, ahonnan elindították (<ott>\Időjárás\), vagy helyben frissít, ha egy telepítésen belül indul.
// 3.0 (PLAN-3.0 9.4, 1.8): a mappa gyökerébe a két indító kerül (nyelvfüggő néven), a .NET 10-es programok a futtatókörnyezettel
// az app\ almappába (a beágyazott app.zip-ből, ideiglenes mappán át, a többi fájllal együtt „egyben cserélve”).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using WStation.Core.Common;   // Guard, Langs (forrásként befordítva – WStation.Installer.csproj)
using WStation.Desktop;       // Utemezes (forrásként befordítva)

// a verzió és a termék neve a Directory.Build.props-ból (egy verziószám van – PLAN-3.0 4.4)

namespace Telepito
{
    static class Names
    {
        public const string Root = "WStation";
        public const string LegacyRoot = "Időjárás";                  // 2.2.1-ig ez volt az alapmappa neve
        public const string LegacyShortcut = "Budaörsi időjárás.lnk"; // 2.2.1-ig ez volt a parancsikon neve
        // a programfájlok neve a telepítő nyelvén (TERV_4 2. pont: pl. angolul Viewer.exe / Downloader.exe)
        public static string Downloader { get { return Langs.FileName("downloader", Langs.Current); } }
        public static string Viewer { get { return Langs.FileName("viewer", Langs.Current); } }
        public const string Data = "data";
        public const string DlApp = "appdata_letöltő";
        public const string ViewApp = "appdata_megjelenítő";
        public const string Shortcut = "WStation.lnk";
        public const string Changelog = "Változások.txt";
        // 3.0: a programok és a futtatókörnyezet almappája, a beágyazott tartalma, és a benne lévő programok (a gyökérben az indítóik)
        public const string App = "app";
        public const string AppZip = "app.zip";
        public const string AppViewer = "WStation.Desktop.exe";
        public const string AppDownloader = "WStation.Downloader.exe";

        // beágyazott erőforrás -> fájlnév a telepített mappában (a programok neve nyelvfüggő; 3.0: ezek az indítók)
        public static string[][] Files
        {
            get
            {
                return new[]
                {
                    new[] { "bin/Letolto.exe", Downloader },
                    new[] { "bin/Megjelenito.exe", Viewer },
                    new[] { "docs/OLVASS_EL.txt", "OLVASS_EL.txt" },
                    new[] { "docs/Letolto_leiras.txt", "Letöltő – leírás.txt" },
                    new[] { "docs/Megjelenito_leiras.txt", "Megjelenítő – leírás.txt" },
                    new[] { "docs/VALTOZASOK.txt", Changelog },
                };
            }
        }

        // az első meglévő WStation-program a mappában, bármelyik nyelvi néven (null, ha nincs). Egy azonos nevű
        // idegen program (pl. egy másik „Downloader.exe” a Letöltések mappában) nem számít (2.2.7.1)
        public static string FindExe(string dir, string kind)
        {
            foreach (var n in Langs.AllFileNames(kind)) { string p = Path.Combine(dir, n); if (IsOurs(p)) return p; }
            return null;
        }

        // a fájl a WStation (ill. a régi „Budaörsi időjárás”) programja-e – a termékneve alapján. Ez a véletlen
        // névegyezés ellen véd (a terméknév nem bizalmi alap, de egy idegen programé nem ez)
        public static bool IsOurs(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                string pn = (FileVersionInfo.GetVersionInfo(path).ProductName ?? "").Trim();
                return pn.StartsWith("WStation", StringComparison.Ordinal) || pn.StartsWith("Budaörsi időjárás", StringComparison.Ordinal);
            }
            catch { return false; }
        }

        // a WStation-leírások első (címsor)sora minden nyelven, a régi „Budaörsi időjárás” címekkel együtt:
        // egy ilyen nevű fájlt (pl. README.txt) csak akkor tekintünk a mienknek, ha ezzel kezdődik
        static readonly HashSet<string> DocTitles = new HashSet<string>(StringComparer.Ordinal)
        {
            "WSTATION", "WSTATION – VÁLTOZÁSOK", "WSTATION – CHANGES", "WSTATION – ÄNDERUNGEN", "WSTATION – CAMBIOS",
            "LETÖLTŐ – LEÍRÁS", "MEGJELENÍTŐ – LEÍRÁS", "DOWNLOADER – GUIDE", "VIEWER – GUIDE", "DOWNLOADER – ANLEITUNG",
            "ANZEIGE – ANLEITUNG", "DESCARGADOR – GUÍA", "VISOR – GUÍA",
            "BUDAÖRSI IDŐJÁRÁS", "BUDAÖRSI IDŐJÁRÁS – VÁLTOZÁSOK", "BUDAÖRS WEATHER", "BUDAÖRS WEATHER – CHANGES",
            "WETTER BUDAÖRS", "WETTER BUDAÖRS – ÄNDERUNGEN", "TIEMPO EN BUDAÖRS", "TIEMPO EN BUDAÖRS – CAMBIOS"
        };
        public static bool IsOurDoc(string path)
        {
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > 2 * 1024 * 1024) return false;
                using (var sr = new StreamReader(path, Encoding.UTF8, true))
                {
                    string l;
                    for (int i = 0; i < 20 && (l = sr.ReadLine()) != null; i++)
                        if (l.Trim().Length > 0) return DocTitles.Contains(l.Trim());
                }
            }
            catch { }
            return false;
        }

        // korábbi verziók gyökérben hagyott fájljai -> hova kerülnek
        public static readonly string[] OldDownloaderFiles = { "WU_Letolto.exe", "OLVASS_EL.md", "Letolto.exe" };
        public static readonly string[] OldViewerFiles = { "Idojaras.exe", "Megjelenito.exe", "OLVASS_EL_megjelenito.md", "Microsoft.Web.WebView2.Core.dll",
                                                           "Microsoft.Web.WebView2.WinForms.dll", "WebView2Loader.dll", "WebView2_LICENSE.txt" };
        // 3.0: az app\ mappában futó programok is (az indítóik mellett)
        static readonly string[] LegacyProcessNames = { "Megjelenito", "Letolto", "Idojaras", "WU_Letolto", "WStation.Desktop", "WStation.Downloader" };
        public static IEnumerable<string> ProcessNames
        {
            get { return Langs.AllFileNames("viewer").Concat(Langs.AllFileNames("downloader")).Select(Path.GetFileNameWithoutExtension).Concat(LegacyProcessNames).Distinct(StringComparer.OrdinalIgnoreCase); }
        }
    }

    enum Found { Empty, Current, Older, Newer, OldLayout }

    class Survey
    {
        public Found Kind;
        public Version Installed;     // null, ha nincs (vagy nem állapítható meg)
        public bool HasData, HasApiKey;
        public int ScheduleMinutes;   // a meglévő ütemezés
        public string Text = "";
    }

    class Result
    {
        public bool Ok, Updated, HasApiKey;
        public string Target, Error, ScheduleMessage;
        public Version From;
        public List<string> Log = new List<string>();
    }

    static class Installer
    {
        public static readonly Version Me = Assembly.GetExecutingAssembly().GetName().Version;
        // --utemezes-nelkul (csak csendes módban, próbához): a Feladatütemezőhöz egyáltalán nem nyúl – nem kérdezi le, nem
        // szünetelteti, nem állítja. A feladat felhasználónként egy, így egy próbamappába telepítés is a valódit érintené.
        public static bool NoScheduler;

        public static bool IsInstallDir(string d)
        {
            try
            {
                return Names.FindExe(d, "viewer") != null || Names.FindExe(d, "downloader") != null
                    || (Directory.Exists(Path.Combine(d, Names.Data)) && Directory.Exists(Path.Combine(d, Names.DlApp)))
                    || (Names.IsOurs(Path.Combine(d, "Idojaras.exe")) && File.Exists(Path.Combine(d, "WebView2Loader.dll")));
            }
            catch { return false; }
        }

        static Version ExeVersion(string path)
        {
            try
            {
                if (!Names.IsOurs(path)) return null;   // egy idegen exe verziója nem számít (pl. „Newer 10.0”)
                var v = FileVersionInfo.GetVersionInfo(path);
                return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart);
            }
            catch { return null; }
        }

        static bool IsObsCsv(string f)
        {
            try
            {
                using (var sr = new StreamReader(f, Encoding.UTF8, true))
                {
                    string h = sr.ReadLine() ?? "";
                    return h.Contains("stationID") && (h.Contains("epoch") || h.Contains("datum"));
                }
            }
            catch { return false; }
        }

        public static Survey Look(string target)
        {
            var s = new Survey();
            if (!Directory.Exists(target)) { s.Kind = Found.Empty; s.Text = "Új telepítés: létrejön az „" + Path.GetFileName(target) + "” mappa a programokkal, leírásokkal és a data, " + Names.DlApp + ", " + Names.ViewApp + " mappákkal."; }
            else
            {
                var vv = ExeVersion(Names.FindExe(target, "viewer") ?? Path.Combine(target, Names.Viewer));
                var vd = ExeVersion(Names.FindExe(target, "downloader") ?? Path.Combine(target, Names.Downloader));
                var v1 = ExeVersion(Path.Combine(target, "Idojaras.exe"));
                s.Installed = new[] { vv, vd, v1 }.Where(v => v != null).OrderByDescending(v => v).FirstOrDefault();
                bool oldExe = ProvenOld(target), rootCsv = RootCsvs(target, oldExe).Any();
                s.HasData = rootCsv || (Directory.Exists(Path.Combine(target, Names.Data)) && Directory.GetFiles(Path.Combine(target, Names.Data), "*.csv").Length > 0);

                if (vv == null && vd == null && (oldExe || OldDataOnly(target)))
                {
                    s.Kind = Found.OldLayout;
                    s.Text = "Régi elrendezést találtam (a CSV-k és a programok egy mappában). Átrendezem: az adatok a data, a beállítások az appdata mappákba kerülnek; semmi nem vész el.";
                }
                else if (s.Installed == null)
                {
                    s.Kind = Found.Empty;
                    s.Text = Directory.EnumerateFileSystemEntries(target).Any()
                        ? "A mappa nem üres, és nincs benne WStation. A meglévő fájlokhoz nem nyúlok: a programok egy új „" + Names.Root + "” almappába kerülnek."
                        : "Új telepítés az üres mappába.";
                }
                else
                {
                    int cmp = V4(s.Installed).CompareTo(V4(Me));   // négy tagú (2.2.7.1 → 2.2.7.2 is frissítés)
                    s.Kind = cmp < 0 ? Found.Older : cmp == 0 ? Found.Current : Found.Newer;
                    string vi = VersionText(s.Installed), vm = VersionText(Me);
                    s.Text = s.Kind == Found.Older ? "Régebbi verzió van itt (" + vi + "). Frissítem " + vm + "-re; az adatok és a beállítások megmaradnak."
                           : s.Kind == Found.Current ? "Ez a verzió (" + vm + ") már telepítve van. Újratelepítem (javításhoz); az adatok és a beállítások megmaradnak."
                           : "Figyelem: itt egy ÚJABB verzió van (" + vi + "), mint ez a telepítő (" + vm + "). Csak akkor folytasd, ha vissza akarsz állni.";
                    if (rootCsv || oldExe) s.Text += " A gyökérben maradt régi fájlokat is elrendezem.";
                }
                s.HasApiKey = HasApiKey(Path.Combine(target, Names.DlApp, "beallitasok.ini")) || HasApiKey(Path.Combine(target, "beallitasok.ini"));
            }
            string exe;
            if (!NoScheduler) try { s.ScheduleMinutes = Utemezes.Query(out exe); } catch { }
            return s;
        }

        public static string VersionText(Version v)
        {
            if (v == null) return "?";
            if (v.Revision > 0) return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build) + "." + v.Revision;
            return v.Build > 0 ? v.Major + "." + v.Minor + "." + v.Build : v.Major + "." + v.Minor;
        }
        public static Version V4(Version v) { return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision)); }

        // nem üres, de nem WStation-mappa: ide közvetlenül nem telepítünk (a fájljai megmaradnak)
        public static bool IsForeignNonEmpty(string target)
        {
            try { return Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any() && !IsInstallDir(target) && Look(target).Kind == Found.Empty; }
            catch { return false; }
        }

        // a régi (egy mappás) elrendezés bizonyítéka: egy régi nevű, de WStation-termékű exe
        static bool ProvenOld(string target)
        {
            return Names.OldDownloaderFiles.Concat(Names.OldViewerFiles).Where(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                .Any(n => Names.IsOurs(Path.Combine(target, n)));
        }

        // Régi elrendezés, amiből a programok már hiányoznak: a Letöltő mérésfájlja ÉS mellette a Letöltő saját állapota vagy beállítása.
        // Egy WU-fejlécű CSV önmagában kevés: az bármelyik mappában (pl. Letöltések) lehet a felhasználó saját exportja.
        static bool OldDataOnly(string target)
        {
            return IsObsCsv(Path.Combine(target, "idojaras_adatok.csv"))
                && (File.Exists(Path.Combine(target, "lekerdezes_allapot.json")) || HasApiKey(Path.Combine(target, "beallitasok.ini")));
        }

        // a gyökérből a data mappába való mérésfájlok. A régi, egy mappás Megjelenítő a mellette lévő összes mérés-CSV-t olvasta, ezért ott
        // mind átkerül; egyébként csak a Letöltő saját nevű fájljai – más CSV a felhasználóé, és a mérések közé sem keveredhet.
        static IEnumerable<string> RootCsvs(string target, bool oldExe)
        {
            return Directory.GetFiles(target, "*.csv").Where(f => (oldExe || DataFiles.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)) && IsObsCsv(f));
        }
        static readonly string[] DataFiles = { "idojaras_adatok.csv", "napi_osszesito.csv", "pillanatnyi_allapot.csv" };

        // Az app, app.uj, app.regi mappa a mienk-e: saját program van benne, vagy a telepítő jelzőfájlja (félig kibontott, ill. félig törölt mappa).
        const string AppMark = "wstation_telepites.txt";
        static bool OwnedApp(string dir)
        {
            return Names.IsOurs(Path.Combine(dir, Names.AppViewer)) || Names.IsOurs(Path.Combine(dir, Names.AppDownloader)) || File.Exists(Path.Combine(dir, AppMark));
        }
        static void MarkApp(string dir) { Guard.WriteAllText(Path.Combine(dir, AppMark), "WStation\r\n", new UTF8Encoding(false)); }

        // egy korábbi telepítés app.uj / app.regi mappája: a mienk törlődik, az idegen más néven megmarad
        static void ClearLeftover(string dir, Result r)
        {
            if (!Directory.Exists(dir)) return;
            if (OwnedApp(dir)) { DeleteApp(dir); return; }
            string to = dir + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            MoveDir(dir, to);
            r.Log.Add("egy nem WStation-mappa megmaradt: " + Path.GetFileName(to));
        }
        // a jelzőfájl a törlés előtt kerül bele: ha a törlés félbeszakad, a maradék a következő telepítésnél is felismerhető
        static void DeleteApp(string dir) { MarkApp(dir); Guard.DeleteDirectory(dir, true); }

        // a telepített fájlok jegyzéke (2.2.7.1-től): frissítéskor csak a jegyzékben szereplő leírást töröljük
        const string ManifestName = "telepitett_fajlok.txt";
        static HashSet<string> ReadManifest(string target)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string f = Path.Combine(target, Names.ViewApp, ManifestName);
                if (File.Exists(f)) foreach (var l in File.ReadAllLines(f, Encoding.UTF8)) if (l.Trim().Length > 0 && l.IndexOfAny(new[] { '\\', '/', ':' }) < 0) set.Add(l.Trim());
            }
            catch { }
            return set;
        }

        // egy célmappabeli fájl a WStationé-e: exe a terméknév alapján; leírás a jegyzék, ill. (régi telepítésnél) a címsora alapján
        static bool OwnedFile(string path, HashSet<string> manifest, bool proven)
        {
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return Names.IsOurs(path);
            return manifest.Contains(Path.GetFileName(path)) || (proven && Names.IsOurDoc(path));
        }

        // Régi adatok keresése: a telepítő mappája és közvetlen almappái (régi egy mappás vagy új elrendezés)
        public static string FindOldData(string startDir, string target)
        {
            var cands = new List<string> { startDir };
            try { cands.AddRange(Directory.GetDirectories(startDir)); } catch { }
            string best = null; long bestLen = 0;
            string t = Norm(target);
            foreach (var d in cands)
            {
                if (Norm(d) == t) continue;
                string csv = MainCsv(d);
                if (csv == null) continue;
                long len = new FileInfo(csv).Length;
                if (len > bestLen) { best = d; bestLen = len; }
            }
            return best;
        }

        public static string Norm(string p)
        {
            try { return Path.GetFullPath(p).TrimEnd('\\').ToLowerInvariant(); } catch { return (p ?? "").ToLowerInvariant(); }
        }

        static string MainCsv(string dir)
        {
            foreach (var p in new[] { Path.Combine(dir, "idojaras_adatok.csv"), Path.Combine(dir, Names.Data, "idojaras_adatok.csv") })
                if (File.Exists(p)) return p;
            return null;
        }

        public static string RunningIn(string target)
        {
            string t = Norm(target), ta = Norm(Path.Combine(target, Names.App));   // 3.0: az app\ mappából futók is
            foreach (var name in Names.ProcessNames)
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        string path = p.MainModule.FileName, d = Norm(Path.GetDirectoryName(path));
                        if (d == t || d == ta) return Path.GetFileName(path);
                    }
                    catch { }
                }
            return null;
        }

        // az ütemező épp elindíthatta a Letöltőt (pl. közvetlenül a feladat létrehozása után): egy háttérben futó
        // letöltést legfeljebb 90 másodpercig megvárunk, a Megjelenítőt nem (azt a felhasználónak kell bezárnia)
        static string RunningWaitDownloader(string target, Action<string, int> progress, int pct)
        {
            var dl = new HashSet<string>(Langs.AllFileNames("downloader").Concat(new[] { "Letolto.exe", "WU_Letolto.exe", Names.AppDownloader }), StringComparer.OrdinalIgnoreCase);
            var sw = Stopwatch.StartNew();
            string running;
            while ((running = RunningIn(target)) != null && dl.Contains(running) && sw.Elapsed.TotalSeconds < 90)
            {
                progress("A háttérben futó letöltés befejezésére várok...", pct);
                System.Threading.Thread.Sleep(500);
            }
            return running;
        }

        static Exception InUse(string name)
        {
            return new Exception("A(z) " + name + " most használatban van, ezért nem cserélhető. Zárd be a Megjelenítőt és a Letöltőt, majd próbáld újra.");
        }

        public static Result Install(string target, string importFrom, bool shortcut, int scheduleMinutes, Action<string, int> progress)
        {
            var r = new Result { Target = target };
            try
            {
                // egy nem üres, idegen mappába (pl. Letöltések, Dokumentumok) közvetlenül nem telepítünk: a felület ilyenkor
                // a WStation almappát adja meg, a csendes mód hibával áll meg – így a „gyökér” sem lehet egy idegen mappa
                if (IsForeignNonEmpty(target))
                    throw new Exception("A célmappa nem üres, és nincs benne WStation:\n" + target + "\n\nVálassz egy üres mappát, vagy egy " + Names.Root + " nevű almappát.");
                // 3.0: a tartalom megléte, mielőtt bármihez hozzányúlnánk (egy tartalom nélkül fordított telepítő – pl. a CI-é –
                // ne rendezzen át és ne mentsen semmit, ha utána úgysem tud telepíteni)
                var have = Assembly.GetExecutingAssembly().GetManifestResourceNames();
                foreach (var need in Names.Files.Select(f => f[0]).Where(n => n.StartsWith("bin/")).Concat(new[] { Names.AppZip }))
                    if (!have.Contains(need)) throw new Exception("Hiányzik a telepítőből: " + need);
                Guard.SetRoot(target);   // a telepítő csak a célmappába ír (kivétel: asztali parancsikon, ütemezett feladat)
                var survey = Look(target);
                // ami bizonyosan WStation-telepítés (saját exe, ill. régi elrendezés saját exe-vel)
                bool proven = survey.Kind == Found.Older || survey.Kind == Found.Current || survey.Kind == Found.Newer || survey.Kind == Found.OldLayout;
                var manifest = ReadManifest(target);
                r.From = survey.Installed;
                r.Updated = survey.Kind == Found.Older || survey.Kind == Found.Current || survey.Kind == Found.Newer || survey.Kind == Found.OldLayout;

                string running = RunningWaitDownloader(target, progress, 2);
                if (running != null)
                    throw new Exception("A(z) " + running + " most fut ebből a mappából. Zárd be (a Megjelenítőt és a Letöltőt is), majd próbáld újra.");

                progress("Mappák létrehozása...", 5);
                Guard.CreateDirectory(target);
                string data = Path.Combine(target, Names.Data), dlApp = Path.Combine(target, Names.DlApp), viewApp = Path.Combine(target, Names.ViewApp);
                Guard.CreateDirectory(data);
                Guard.CreateDirectory(dlApp);
                Guard.CreateDirectory(viewApp);

                if (r.Updated)
                {
                    progress("Biztonsági mentés a beállításokról...", 10);
                    BackupSettings(dlApp, r);
                    BackupSettings(viewApp, r);
                }

                progress("Régi fájlok elrendezése...", 15);
                if (proven) MigrateInPlace(target, r);   // csak bizonyított régi telepítésen

                // a programfájlok mindig frissülnek, az adatok és a beállítások soha nem íródnak felül.
                // Egyben cserél (16.7): előbb minden új fájl .uj-ként, és csak ha mind megvan, jönnek a cserék; ha egy csere
                // nem sikerül (pl. közben elindult az ütemezett Letöltő), a már kicseréltek visszaállnak – nem marad félig frissített állapot.
                var asm = Assembly.GetExecutingAssembly();
                var plan = new List<string[]>();   // [cél, .uj, név, erőforrás]
                // 3.0: az app\ mappa (programok + futtatókörnyezet) ugyanígy: előbb app.uj, a cserénél app → app.regi, app.uj → app
                string app = Path.Combine(target, Names.App), appNew = app + ".uj", appOld = app + ".regi";
                int i = 0;
                try
                {
                // egy korábbi, félbeszakadt telepítés maradéka: ha a csere két lépése között állt le, a régi programok az app.regi-ben vannak
                if (!Directory.Exists(app) && Directory.Exists(appOld) && OwnedApp(appOld)) MoveDir(appOld, app);
                ClearLeftover(appNew, r);
                ClearLeftover(appOld, r);
                foreach (var f in Names.Files)
                {
                    // a leírások a választott nyelven (docs/<kód>/…), ha van ilyen; különben magyarul
                    string res = LocalDoc(asm, f[0]), name = res != f[0] ? Langs.T(f[1]) : f[1];
                    progress("Másolás: " + name, 20 + 20 * i++ / Names.Files.Length);
                    string dest = Path.Combine(target, name);
                    string tmp = dest + ".uj";
                    using (var s = asm.GetManifestResourceStream(res))
                    {
                        if (s == null) throw new Exception("Hiányzik a telepítőből: " + f[0]);
                        using (var fs = Guard.OpenWrite(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) s.CopyTo(fs);
                    }
                    plan.Add(new[] { dest, tmp, f[1], f[0] });
                }
                progress("A programok kibontása...", 40);
                ExtractApp(asm, appNew, progress);
                }
                catch
                {
                    // pl. megtelt a lemez: a már kiírt .uj fájlok (és a félig kibontott app.uj) ne maradjanak a mappában
                    foreach (var x in plan) try { if (File.Exists(x[1])) Guard.Delete(x[1]); } catch { }
                    try { if (Directory.Exists(appNew) && OwnedApp(appNew)) DeleteApp(appNew); } catch { }
                    throw;
                }
                progress("A programfájlok cseréje...", 62);
                // közben ne induljon el az ütemezett Letöltő
                var pause = new SchedulePause(Path.Combine(dlApp, "utemezes_szunetel.txt"), Utemezes.Pause, System.Threading.Thread.Sleep);
                bool resumed = true;
                if (!NoScheduler) { Guard.CreateDirectory(dlApp); pause.Begin(); }
                var done = new List<string[]>();
                string appKept = null;    // ahová a meglévő app mappa félrekerült (a mienk: a végén törlődik; idegen: megmarad)
                bool appOwned = true, appSwapped = false;
                try
                {
                    running = RunningWaitDownloader(target, progress, 62);
                    if (running != null) throw new Exception("A(z) " + running + " közben elindult ebből a mappából. Zárd be, majd próbáld újra.");
                    try
                    {
                        if (Directory.Exists(app))
                        {
                            // egy azonos nevű, de nem a WStationtől származó mappa nem vész el: más néven megmarad
                            appOwned = OwnedApp(app);
                            appKept = appOwned ? appOld : app + "_regi_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                            MoveDir(app, appKept);   // egy futó (zárolt) program miatt itt áll meg, még minden változatlan
                        }
                        MoveDir(appNew, app);
                        appSwapped = true;
                    }
                    catch (IOException) { throw InUse(Names.App + "\\"); }
                    catch (UnauthorizedAccessException) { throw InUse(Names.App + "\\"); }
                    foreach (var x in plan)
                    {
                        string bak = x[0] + ".regi";
                        try
                        {
                            // egy korábbi telepítéskor félretett idegen fájl lehet (lásd lent): az is megmarad, más néven
                            if (File.Exists(bak)) { if (Names.IsOurs(bak)) Guard.Delete(bak); else Guard.Move(bak, bak + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")); }
                            // egy azonos nevű, de nem a WStationtől származó fájl (pl. a felhasználó saját README.txt-je)
                            // nem vész el: a régi példány .regi néven megmarad (a végén sem töröljük)
                            bool own = !File.Exists(x[0]) || OwnedFile(x[0], manifest, proven);
                            if (File.Exists(x[0])) Guard.Replace(x[1], x[0], bak); else Guard.Move(x[1], x[0]);
                            done.Add(new[] { x[0], File.Exists(bak) ? bak : null, own ? "" : "megtart", x[3] });
                        }
                        catch (IOException) { throw InUse(x[2]); }
                        catch (UnauthorizedAccessException) { throw InUse(x[2]); }   // zárolt exe-nél ez is jöhet
                    }
                }
                catch
                {
                    // visszaállítás: a már kicserélt fájlok a régire, az újonnan létrehozottak törlődnek; a maradék .uj-k is
                    for (int k = done.Count - 1; k >= 0; k--)
                        try { if (done[k][1] != null) Guard.Replace(done[k][1], done[k][0], null); else Guard.Delete(done[k][0]); } catch { }
                    // az app mappa: az új vissza az ideiglenes helyére (lent törlődik), a régi vissza a helyére
                    try { if (appSwapped) MoveDir(app, appNew); } catch { }
                    try { if (appKept != null && Directory.Exists(appKept) && !Directory.Exists(app)) MoveDir(appKept, app); } catch { }
                    foreach (var x in plan) try { if (File.Exists(x[1])) Guard.Delete(x[1]); } catch { }
                    try { if (Directory.Exists(appNew) && OwnedApp(appNew)) DeleteApp(appNew); } catch { }
                    throw;
                }
                finally
                {
                    resumed = pause.End();
                    if (!resumed) r.Log.Add("Az automatikus letöltés kikapcsolva maradt, mert a visszakapcsolása nem sikerült. Kapcsold be a Megjelenítő beállításai között.");
                }
                foreach (var x in done)
                {
                    if (x[1] == null) continue;
                    if (x[2] == "megtart") { r.Log.Add("egy nem WStation-fájl megmaradt: " + Path.GetFileName(x[1])); continue; }
                    // 2.x → 3.0: a régi programfájl nem törlődik, hanem félrekerül (appdata_*\regi_fajlok), mint a régi elrendezésnél
                    if (IsOld2x(x[1])) { Retire(x[1], Path.GetFileName(x[0]), x[3] == "bin/Letolto.exe" ? dlApp : viewApp, r); continue; }
                    try { Guard.Delete(x[1]); } catch { }
                }
                if (appKept != null)
                {
                    if (!appOwned) r.Log.Add("egy nem WStation-mappa megmaradt: " + Path.GetFileName(appKept));
                    else try { DeleteApp(appKept); }
                        catch (Exception ex) { r.Log.Add("a korábbi programmappa nem törölhető (" + Path.GetFileName(appKept) + "): " + ex.Message); }
                }
                r.Log.Add("programok és leírások: " + (r.Updated ? "frissítve" : "telepítve"));

                // más nyelvű nevek eltávolítása (nyelvváltás, ill. a 2.2.1-es magyar nevekről), hogy ne legyen két Megjelenítő.
                // Csak a bizonyosan WStation-fájlokat (2.2.7.1): exe a terméknév, leírás a jegyzék / címsor alapján
                foreach (var kind in new[] { "viewer", "downloader" })
                {
                    string keep = kind == "viewer" ? Names.Viewer : Names.Downloader;
                    foreach (var n in Langs.AllFileNames(kind))
                    {
                        string p = Path.Combine(target, n);
                        if (n.Equals(keep, StringComparison.OrdinalIgnoreCase) || !File.Exists(p) || !Names.IsOurs(p)) continue;
                        // egy más nyelvű 2.x-es program is félrekerül (nem törlődik)
                        if (IsOld2x(p)) { Retire(p, n, kind == "viewer" ? viewApp : dlApp, r); continue; }
                        try { Guard.Delete(p); r.Log.Add("más nyelvű program törölve: " + n); } catch { }
                    }
                }
                foreach (var f in Names.Files.Where(x => x[0].StartsWith("docs/")))
                {
                    string cur = LocalDoc(asm, f[0]) != f[0] ? Langs.T(f[1]) : f[1];
                    foreach (var c in new[] { "hu" }.Concat(Langs.Codes()))
                    {
                        string other = c == "hu" ? f[1] : Langs.T(f[1], c);
                        string p = Path.Combine(target, other);
                        if (other.Equals(cur, StringComparison.OrdinalIgnoreCase) || !File.Exists(p) || !OwnedFile(p, manifest, proven)) continue;
                        try { Guard.Delete(p); r.Log.Add("régi leírás törölve: " + other); } catch { }
                    }
                }

                // 2.x → 3.0: a 2.x Megjelenítő által kibontott WebView2-könyvtárak félre (a 3.0 a sajátját az app\ mappából tölti be)
                string oldLib = Path.Combine(viewApp, "lib");
                if (Directory.Exists(oldLib) && File.Exists(Path.Combine(oldLib, "Microsoft.Web.WebView2.Core.dll")))
                {
                    string to = Path.Combine(viewApp, "regi_fajlok", "lib");
                    if (Directory.Exists(to)) to += "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    try { Guard.CreateDirectory(Path.GetDirectoryName(to)); MoveDir(oldLib, to); r.Log.Add("a régi WebView2-könyvtárak félretéve: " + Names.ViewApp + "\\regi_fajlok\\" + Path.GetFileName(to)); }
                    catch (Exception ex) { r.Log.Add("a régi WebView2-könyvtárak a helyükön maradtak: " + ex.Message); }
                }

                if (!string.IsNullOrEmpty(importFrom) && Norm(importFrom) != Norm(target))
                {
                    progress("Meglévő adatok átvétele...", 75);
                    Import(importFrom, target, r);
                }

                if (shortcut)
                {
                    progress("Parancsikon...", 85);
                    try
                    {
                        string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                        // egy másik telepítésre mutató „WStation” parancsikont nem írunk felül (2.2.8): ilyenkor
                        // „WStation (2)”, „(3)”… – egy már ide mutató számozottat újrahasznosítunk
                        string lnk = Path.Combine(desk, Names.Shortcut);
                        if (File.Exists(lnk) && !ShortcutTargetsDir(lnk, target))
                        {
                            string stem = Path.GetFileNameWithoutExtension(Names.Shortcut), alt = null;
                            for (int k = 2; k <= 9 && alt == null; k++)
                            {
                                string c = Path.Combine(desk, stem + " (" + k + ").lnk");
                                if (!File.Exists(c) || ShortcutTargetsDir(c, target)) alt = c;
                            }
                            lnk = alt ?? lnk;
                        }
                        CreateShortcut(lnk, Path.Combine(target, Names.Viewer), target);
                        r.Log.Add(Path.GetFileName(lnk) == Names.Shortcut ? "asztali parancsikon" : "asztali parancsikon: " + Path.GetFileNameWithoutExtension(lnk) + " (a „" + Path.GetFileNameWithoutExtension(Names.Shortcut) + "” egy másik telepítésre mutat)");
                        // a régi nevű (2.2.1-ig „Budaörsi időjárás”) parancsikon törlése – csak ha ebbe a mappába mutat
                        string oldLnk = Path.Combine(desk, Names.LegacyShortcut);
                        if (File.Exists(oldLnk) && ShortcutTargetsDir(oldLnk, target)) { File.Delete(oldLnk); r.Log.Add("a régi nevű parancsikon törölve"); }
                    }
                    catch (Exception ex) { r.Log.Add("A parancsikon nem jött létre: " + ex.Message); }
                }

                progress("Automatikus letöltés...", 92);
                string msg;
                if (NoScheduler) msg = "Automatikus letöltés: a telepítő nem nézte meg és nem módosította (--utemezes-nelkul).";
                else
                try
                {
                    if (scheduleMinutes < 0)
                    {
                        // marad az ütemezés, de ha a feladat egy (most törölt) más nevű Letöltőre mutat, átirányítjuk
                        var spec = Utemezes.QuerySpec();
                        string dl = Path.Combine(target, Names.Downloader);
                        if (spec.kind != "off" && (spec.exe == null || Norm(spec.exe) != Norm(dl)) && (spec.exe == null || Norm(Path.GetDirectoryName(spec.exe)) == Norm(target)))
                            Utemezes.SetSpec(dl, spec, out msg);
                        else msg = "Automatikus letöltés: változatlan (" + Utemezes.Text(spec) + ").";
                    }
                    else if (scheduleMinutes > 0) Utemezes.Set(Path.Combine(target, Names.Downloader), scheduleMinutes, out msg);
                    else if (survey.ScheduleMinutes > 0) Utemezes.Remove(out msg);
                    else msg = "Automatikus letöltés: kikapcsolva.";
                }
                catch (Exception ex) { msg = "Az ütemezés nem sikerült: " + ex.Message; }
                if (!resumed && scheduleMinutes < 0) msg = "Az automatikus letöltés kikapcsolva maradt, mert a visszakapcsolása nem sikerült. Kapcsold be a Megjelenítő beállításai között.";
                r.ScheduleMessage = msg;

                Guard.WriteAllText(Path.Combine(viewApp, "verzio.txt"), VersionText(Me) + "\r\n" + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "\r\n", Encoding.UTF8);
                // a telepített fájlok jegyzéke: a következő frissítés csak ezeket (és a régi, címsorral felismert leírásokat) törli
                Guard.WriteAllLines(Path.Combine(viewApp, ManifestName), plan.Select(x => Path.GetFileName(x[0])), new UTF8Encoding(false));
                r.HasApiKey = HasApiKey(Path.Combine(dlApp, "beallitasok.ini"));
                progress("Kész.", 100);
                r.Ok = true;
            }
            catch (UnauthorizedAccessException)
            {
                r.Error = "Ebbe a mappába nincs írási jogod:\n" + target + "\n\nVálassz egy saját mappát (pl. Dokumentumok).";
            }
            catch (Exception ex) { r.Error = ex.Message; }
            return r;
        }

        static void BackupSettings(string appDir, Result r)
        {
            var files = Directory.GetFiles(appDir).Where(f => f.EndsWith(".ini") || f.EndsWith(".json")).ToList();
            string presets = Path.Combine(appDir, "presetek");
            if (files.Count == 0 && !Directory.Exists(presets)) return;
            string root = Path.Combine(appDir, "mentes_beallitasok");
            string dir = Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd_HHmmss"));
            Guard.CreateDirectory(dir);
            foreach (var f in files) Guard.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
            if (Directory.Exists(presets))
            {
                Guard.CreateDirectory(Path.Combine(dir, "presetek"));
                foreach (var f in Directory.GetFiles(presets)) Guard.Copy(f, Path.Combine(dir, "presetek", Path.GetFileName(f)), true);
            }
            // a legutóbbi 5 mentés marad meg
            var old = new DirectoryInfo(root).GetDirectories().OrderByDescending(d => d.Name).Skip(5).ToList();
            foreach (var d in old) try { Guard.DeleteDirectory(d.FullName, true); } catch { }
            r.Log.Add("beállítások mentve: " + Path.GetFileName(appDir) + "\\mentes_beallitasok");
        }

        // a korábbi (egy mappás, ill. 1.0-s) verziók gyökérben hagyott fájljainak elrendezése
        static void MigrateInPlace(string target, Result r)
        {
            string data = Path.Combine(target, Names.Data), dlApp = Path.Combine(target, Names.DlApp), viewApp = Path.Combine(target, Names.ViewApp);
            int moved = 0;
            bool old = ProvenOld(target);
            foreach (var f in RootCsvs(target, old).ToList())
                moved += MoveSafe(f, Path.Combine(data, Path.GetFileName(f)), r);
            foreach (var n in new[] { "beallitasok.ini", "lekerdezes_allapot.json", "lekerdezes_naplo.log", "lekerdezes_naplo.log.regi" })
                moved += MoveSafe(Path.Combine(target, n), Path.Combine(dlApp, n), r);
            foreach (var n in new[] { "megjelenito.ini", "megjelenito_hiba.log", "teszt_eredmeny.txt" })
                moved += MoveSafe(Path.Combine(target, n), Path.Combine(viewApp, n), r);
            // a régi programfájlokat (és a WebView2 DLL-eket) csak akkor tesszük félre, ha egy régi exe bizonyosan a mienk
            if (old)
            {
                foreach (var n in Names.OldDownloaderFiles)
                    moved += MoveSafe(Path.Combine(target, n), Path.Combine(dlApp, "regi_fajlok", n), r);
                foreach (var n in Names.OldViewerFiles)
                    moved += MoveSafe(Path.Combine(target, n), Path.Combine(viewApp, "regi_fajlok", n), r);
            }
            string oldCache = Path.Combine(target, "cache");
            if (old && Directory.Exists(oldCache) && File.Exists(Path.Combine(oldCache, "meresek.bin")))
            {
                try { Guard.DeleteDirectory(oldCache, true); moved++; } catch { }
            }
            if (moved > 0) r.Log.Add("régi elrendezés átalakítva (" + moved + " elem a helyére került)");
        }

        // 3.0: a beágyazott app.zip kibontása egy (még nem létező) ideiglenes mappába – csak a mappán belülre
        static void ExtractApp(Assembly asm, string dir, Action<string, int> progress)
        {
            using (var s = asm.GetManifestResourceStream(Names.AppZip))
            {
                if (s == null) throw new Exception("Hiányzik a telepítőből: " + Names.AppZip);
                using (var zip = new System.IO.Compression.ZipArchive(s, System.IO.Compression.ZipArchiveMode.Read))
                {
                    string root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
                    Guard.CreateDirectory(dir);
                    MarkApp(dir);
                    int n = 0, total = Math.Max(1, zip.Entries.Count);
                    foreach (var e in zip.Entries)
                    {
                        // egy hibás (vagy hamisított) bejegyzés se írhasson a mappán kívülre („..\”, meghajtóbetű)
                        string full = Path.GetFullPath(Path.Combine(root, e.FullName.Replace('/', '\\')));
                        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new Exception("Hibás bejegyzés a telepítőben: " + e.FullName);
                        if (e.FullName.EndsWith("/", StringComparison.Ordinal)) { Guard.CreateDirectory(full); continue; }
                        Guard.CreateDirectory(Path.GetDirectoryName(full));
                        using (var src = e.Open())
                        using (var fs = Guard.OpenWrite(full, FileMode.CreateNew, FileAccess.Write, FileShare.None)) src.CopyTo(fs);
                        if (++n % 25 == 0) progress("A programok kibontása...", 40 + 20 * n / total);
                    }
                    Guard.Delete(Path.Combine(dir, AppMark));   // kész: innentől a benne lévő programok azonosítják
                }
            }
        }

        // mappa átnevezése a célmappán belül (a fájlőr ellenőrzésével)
        static void MoveDir(string from, string to) { Directory.Move(Guard.P(from), Guard.P(to)); }

        // egy 2.x-es WStation-program (a terméknév és a verzió alapján)
        static bool IsOld2x(string path) { var v = ExeVersion(path); return v != null && v.Major < 3; }

        // 2.x → 3.0: a régi program nem törlődik, hanem az appdata_*\regi_fajlok mappába kerül (mint a régi elrendezésnél – MigrateInPlace);
        // ha ez nem sikerül, a helyén marad (a végén sem töröljük)
        static void Retire(string path, string name, string appDir, Result r)
        {
            try
            {
                MoveSafe(path, Path.Combine(appDir, "regi_fajlok", name), r);
                r.Log.Add("régi program félretéve: " + Path.GetFileName(appDir) + "\\regi_fajlok\\" + name);
            }
            catch (Exception ex) { r.Log.Add("régi program a helyén maradt: " + Path.GetFileName(path) + " (" + ex.Message + ")"); }
        }

        static int MoveSafe(string from, string to, Result r)
        {
            if (!File.Exists(from)) return 0;
            Guard.CreateDirectory(Path.GetDirectoryName(to));
            if (File.Exists(to))
            {
                // ütközésnél egyik sem vész el: a régi külön néven kerül mellé
                to = Path.Combine(Path.GetDirectoryName(to), Path.GetFileNameWithoutExtension(to) + "_regi_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + Path.GetExtension(to));
            }
            Guard.Move(from, to);
            return 1;
        }

        // CSV-k a data mappába, a letöltő beállításai/állapota az appdata_letöltő mappába – meglévőt nem ír felül
        static void Import(string src, string target, Result r)
        {
            string data = Path.Combine(target, Names.Data), dlApp = Path.Combine(target, Names.DlApp);
            var srcData = new[] { src, Path.Combine(src, Names.Data) };
            var srcApp = new[] { src, Path.Combine(src, Names.DlApp) };
            int n = 0;
            foreach (var name in DataFiles)
            {
                string from = srcData.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
                if (from == null) continue;
                string to = Path.Combine(data, name);
                if (File.Exists(to))
                {
                    if (name != "idojaras_adatok.csv") continue;
                    if (new FileInfo(to).Length == new FileInfo(from).Length && SameStart(to, from)) continue; // ugyanaz a fájl
                    // a megjelenítő minden CSV-t egyesít és kiszűri a duplikátumokat, így külön néven is átvehető
                    to = Path.Combine(data, "idojaras_adatok_atvett_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
                }
                Guard.Copy(from, to);
                r.Log.Add("átvéve: " + name);
                n++;
            }
            string ini = Path.Combine(dlApp, "beallitasok.ini");
            string srcIni = srcApp.Select(d => Path.Combine(d, "beallitasok.ini")).FirstOrDefault(File.Exists);
            if (srcIni != null && (!File.Exists(ini) || !HasApiKey(ini)) && HasApiKey(srcIni))
            {
                Guard.Copy(srcIni, ini, true);
                r.Log.Add("átvéve: beallitasok.ini (API kulcs, állomás)");
                foreach (var name in new[] { "lekerdezes_allapot.json", "lekerdezes_naplo.log" })
                {
                    string from = srcApp.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
                    string to = Path.Combine(dlApp, name);
                    if (from != null && !File.Exists(to)) { Guard.Copy(from, to); r.Log.Add("átvéve: " + name); }
                }
            }
            if (n == 0) r.Log.Add("A megadott helyen nem találtam új átvehető adatot.");
        }

        static bool SameStart(string a, string b)
        {
            var ba = new byte[65536]; var bb = new byte[65536];
            using (var fa = File.OpenRead(a)) using (var fb = File.OpenRead(b))
            {
                int na = fa.Read(ba, 0, ba.Length), nb = fb.Read(bb, 0, bb.Length);
                return na == nb && ba.Take(na).SequenceEqual(bb.Take(nb));
            }
        }

        public static bool HasApiKey(string ini)
        {
            try
            {
                if (!File.Exists(ini)) return false;
                foreach (var line in File.ReadAllLines(ini, Encoding.UTF8))
                {
                    string l = line.Trim();
                    if (l.StartsWith("ApiKey=", StringComparison.OrdinalIgnoreCase) && l.Length > 7) return true;
                }
            }
            catch { }
            return false;
        }

        // a telepítőben választott nyelv a programoknak is: felulet.json (lang) és – ha már van – a Letöltő beállítása (Nyelv)
        public static void SaveLanguage(string target, string code)
        {
            if (string.IsNullOrEmpty(code)) return;
            try
            {
                var js = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                string dir = Path.Combine(target, Names.ViewApp), ui = Path.Combine(dir, "felulet.json");
                Dictionary<string, object> d = null;
                string t = StoreFile.Read(ui);   // ha most nem olvasható, a nyelv nem mentődik – de a beállítások megmaradnak (2.2.9)
                if (t != null) { try { d = js.DeserializeObject(t) as Dictionary<string, object>; } catch { } if (d == null) StoreFile.KeepCopy(ui); }
                if (d == null) d = new Dictionary<string, object>();
                if (code != "hu" || d.ContainsKey("lang"))
                {
                    d["lang"] = code;
                    Guard.CreateDirectory(dir);
                    Guard.WriteAllText(ui, js.Serialize(d), new UTF8Encoding(false));
                }
                string ini = Path.Combine(target, Names.DlApp, "beallitasok.ini");
                if (File.Exists(ini))
                {
                    var lines = File.ReadAllLines(ini, Encoding.UTF8).ToList();
                    int i = lines.FindIndex(l => l.TrimStart().StartsWith("Nyelv=", StringComparison.OrdinalIgnoreCase));
                    string line = Guard.IniLine("Nyelv", code);
                    if (i >= 0) lines[i] = line; else lines.Add(line);
                    Guard.WriteAllText(ini, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(true));
                }
            }
            catch { }
        }

        // "docs/X.txt" -> "docs/<nyelv>/X.txt", ha a telepítőben van ilyen fordítás
        public static string LocalDoc(Assembly asm, string res)
        {
            if (!res.StartsWith("docs/") || Langs.Current == "hu") return res;
            string loc = "docs/" + Langs.Current + "/" + res.Substring(5);
            return asm.GetManifestResourceNames().Contains(loc) ? loc : res;
        }

        // a változásnapló azon szakaszai, amik a "from" verziónál újabbak
        public static string NewsSince(Version from)
        {
            string text;
            var asm0 = Assembly.GetExecutingAssembly();
            using (var s = asm0.GetManifestResourceStream(LocalDoc(asm0, "docs/VALTOZASOK.txt")))
            using (var sr = new StreamReader(s, Encoding.UTF8)) text = sr.ReadToEnd();
            var sb = new StringBuilder();
            bool take = false;
            foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')))
            {
                var m = Regex.Match(line, @"^== (\d+\.\d+(?:\.\d+){0,2})");
                if (m.Success)
                {
                    var v = new Version(m.Groups[1].Value);
                    take = from == null || V4(v).CompareTo(V4(from)) > 0;
                    if (take) sb.Append(sb.Length > 0 ? "\n" : "").Append(line.Trim('=', ' ')).Append(":\n");
                    continue;
                }
                if (take && line.StartsWith("- ")) sb.Append("  • ").Append(line.Substring(2)).Append("\n");
            }
            return sb.ToString().TrimEnd();
        }

        static void CreateShortcut(string lnk, string target, string workDir)
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            object sh = Activator.CreateInstance(t);
            try
            {
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                var st = sc.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "WStation – Megjelenítő" });
                st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target + ",0" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                Marshal.FinalReleaseComObject(sc);
            }
            finally { Marshal.FinalReleaseComObject(sh); }
        }

        // a parancsikon a megadott mappába mutat-e (a régi nevű csak akkor törlődik)
        static bool ShortcutTargetsDir(string lnk, string dir)
        {
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                try
                {
                    object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
                    string tp = Convert.ToString(sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null));
                    Marshal.FinalReleaseComObject(sc);
                    return tp.Length > 0 && Norm(Path.GetDirectoryName(tp)) == Norm(dir);
                }
                finally { Marshal.FinalReleaseComObject(sh); }
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------ felület

    class MainForm : Form
    {
        readonly TextBox txtTarget, txtImport;
        readonly CheckBox chkImport, chkShortcut, chkSchedule;
        readonly ComboBox cmbSchedule;
        bool schedKeep;   // a lista első eleme: „jelenlegi megtartása” (a meglévő, akár egyedi ütemezés érintetlen marad)
        readonly Label lblInfo, lblStatus;
        readonly ProgressBar bar;
        readonly Button btnInstall, btnCancel, btnTarget, btnImport;
        readonly Panel body, done;
        readonly ComboBox cmbLang;
        readonly Dictionary<Control, string> orig = new Dictionary<Control, string>();
        static string T(string hu) { return Langs.T(hu); }
        Result result;
        Survey survey;
        readonly string startDir;

        float k = 1;
        int S(int v) { return (int)Math.Round(v * k); }
        Point P(int x, int y) { return new Point(S(x), S(y)); }
        Size Z(int w, int h) { return new Size(S(w), S(h)); }

        static readonly Color Accent = Color.FromArgb(37, 99, 235);
        static readonly Color Muted = Color.FromArgb(99, 112, 131);
        static readonly Color Warn = Color.FromArgb(176, 92, 0);

        public MainForm(string startDir, string defaultTarget)
        {
            this.startDir = startDir;
            using (var g = CreateGraphics()) k = g.DpiX / 96f;
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            Text = "WStation – telepítő " + Installer.VersionText(Installer.Me);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Font = new Font("Segoe UI", 9.75f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = Z(620, 520);
            BackColor = Color.White;

            var header = new Panel { Dock = DockStyle.Top, Height = S(92) };
            header.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var br = new LinearGradientBrush(header.ClientRectangle, Color.FromArgb(47, 111, 232), Color.FromArgb(24, 63, 143), 0f))
                    g.FillRectangle(br, header.ClientRectangle);
                var ico = Icon;
                if (ico != null) g.DrawIcon(new Icon(ico, S(56), S(56)), S(22), S(18));
                using (var f1 = new Font("Segoe UI Semibold", 17f))
                using (var f2 = new Font("Segoe UI", 9.75f))
                {
                    g.DrawString(T("WStation"), f1, Brushes.White, S(92), S(16));
                    using (var b2 = new SolidBrush(Color.FromArgb(215, 228, 255)))
                        g.DrawString(T("Letöltő és megjelenítő a házi meteorológiai állomáshoz") + " · " + Installer.VersionText(Installer.Me), f2, b2, S(94), S(52));
                }
            };

            // nyelvválasztó (a Windows nyelvéből ajánlott; a web\lang mappa nyelvi fájljaiból)
            Langs.Current = Langs.FromSystem();
            cmbLang = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = P(470, 8), Width = S(138) };
            var langCodes = new List<string> { "hu" }; langCodes.AddRange(Langs.Codes());
            foreach (var c in langCodes)
            {
                var m = Langs.Meta(c); object n = null;
                if (m != null) m.TryGetValue("name", out n);
                cmbLang.Items.Add(c == "hu" ? "Magyar" : Convert.ToString(n ?? c));
            }
            cmbLang.SelectedIndex = Math.Max(0, langCodes.IndexOf(Langs.Current));
            cmbLang.SelectedIndexChanged += (s, e) => { Langs.Current = langCodes[cmbLang.SelectedIndex]; ApplyLang(); header.Invalidate(); UpdateInfo(); };
            header.Controls.Add(cmbLang);

            body = new Panel { Location = P(0, 92), Size = Z(620, 428) };
            int y = 16;
            body.Controls.Add(new Label { Text = "Telepítés helye", Font = new Font("Segoe UI Semibold", 9.75f), Location = P(24, y), AutoSize = true });
            y += 24;
            txtTarget = new TextBox { Location = P(24, y), Width = S(452), Text = defaultTarget };
            btnTarget = new Button { Text = "Módosítás…", Location = P(486, y - 2), Size = Z(110, 28) };
            btnTarget.Click += (s, e) => PickTarget();
            body.Controls.Add(txtTarget); body.Controls.Add(btnTarget);
            y += 32;
            lblInfo = new Label { Location = P(24, y), Size = Z(572, 58), ForeColor = Muted };
            body.Controls.Add(lblInfo);
            y += 64;

            chkImport = new CheckBox { Text = "Meglévő adatok átvétele (mérések, API kulcs) innen:", Location = P(24, y), AutoSize = true };
            body.Controls.Add(chkImport);
            y += 26;
            txtImport = new TextBox { Location = P(44, y), Width = S(432) };
            btnImport = new Button { Text = "Tallózás…", Location = P(486, y - 2), Size = Z(110, 28) };
            btnImport.Click += (s, e) => PickImport();
            body.Controls.Add(txtImport); body.Controls.Add(btnImport);
            chkImport.CheckedChanged += (s, e) => { txtImport.Enabled = btnImport.Enabled = chkImport.Checked; };
            y += 38;

            chkShortcut = new CheckBox { Text = "Parancsikon az asztalra (WStation)", Location = P(24, y), AutoSize = true, Checked = true };
            body.Controls.Add(chkShortcut);
            y += 30;
            chkSchedule = new CheckBox { Text = "Automatikus letöltés a háttérben (Feladatütemező):", Location = P(24, y), AutoSize = true, Checked = true };
            cmbSchedule = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = P(400, y - 3), Width = S(196) };
            foreach (var m in Utemezes.Choices) cmbSchedule.Items.Add(Utemezes.Text(m));
            cmbSchedule.SelectedIndex = Array.IndexOf(Utemezes.Choices, 60);
            chkSchedule.CheckedChanged += (s, e) => cmbSchedule.Enabled = chkSchedule.Checked;
            body.Controls.Add(chkSchedule); body.Controls.Add(cmbSchedule);
            y += 38;

            bar = new ProgressBar { Location = P(24, y), Size = Z(572, 10), Visible = false };
            lblStatus = new Label { Location = P(24, y + 16), Size = Z(572, 40), ForeColor = Muted };
            body.Controls.Add(bar); body.Controls.Add(lblStatus);

            btnInstall = new Button { Text = "Telepítés", Location = P(366, 372), Size = Z(130, 36), BackColor = Accent, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI Semibold", 9.75f) };
            btnInstall.FlatAppearance.BorderSize = 0;
            btnInstall.Click += (s, e) => DoInstall();
            btnCancel = new Button { Text = "Mégse", Location = P(506, 372), Size = Z(90, 36) };
            btnCancel.Click += (s, e) => Close();
            body.Controls.Add(btnInstall); body.Controls.Add(btnCancel);
            AcceptButton = btnInstall;

            done = new Panel { Location = P(0, 92), Size = Z(620, 428), Visible = false, AutoScroll = true };

            Controls.Add(body); Controls.Add(done); Controls.Add(header);
            txtTarget.TextChanged += (s, e) => UpdateInfo();
            ResumeLayout(true);

            ApplyLang();
            UpdateInfo();
            string old = Installer.FindOldData(startDir, txtTarget.Text);
            txtImport.Text = old ?? "";
            chkImport.Checked = old != null;
            txtImport.Enabled = btnImport.Enabled = chkImport.Checked;
        }

        // a feliratok fordítása az eredeti (magyar) szövegből
        void ApplyLang()
        {
            Text = T("WStation – telepítő") + " " + Installer.VersionText(Installer.Me);
            Action<Control> walk = null;
            walk = c =>
            {
                foreach (Control x in c.Controls)
                {
                    if (x is Label || x is Button || x is CheckBox)
                    {
                        string o;
                        if (!orig.TryGetValue(x, out o)) orig[x] = o = x.Text;
                        x.Text = T(o);
                    }
                    walk(x);
                }
            };
            walk(this);
        }

        void UpdateInfo()
        {
            string t = txtTarget.Text.Trim();
            if (t.Length == 0) return;
            survey = Installer.Look(t);
            lblInfo.Text = T(survey.Text);
            orig[lblInfo] = survey.Text;
            lblInfo.ForeColor = survey.Kind == Found.Newer ? Color.Firebrick : survey.Kind == Found.OldLayout ? Warn : Muted;
            orig[btnInstall] = survey.Kind == Found.Empty ? "Telepítés" : "Frissítés";
            btnInstall.Text = T(orig[btnInstall]);
            // meglévő ütemezésnél alapból az marad, ahogy van (a Beállításokban megadott napi / heti / egyedi is),
            // különben egy frissítés csendben „óránként”-re írná át
            cmbSchedule.Items.Clear();
            foreach (var m in Utemezes.Choices) cmbSchedule.Items.Add(T(Utemezes.Text(m)));
            schedKeep = survey.ScheduleMinutes > 0;
            if (schedKeep)
            {
                chkSchedule.Checked = true;
                cmbSchedule.Items.Insert(0, T("jelenlegi megtartása") + " (" + T(Utemezes.Text(Utemezes.QuerySpec())) + ")");
                cmbSchedule.SelectedIndex = 0;
            }
            else cmbSchedule.SelectedIndex = Array.IndexOf(Utemezes.Choices, 60);
        }

        void PickTarget()
        {
            using (var d = new FolderBrowserDialog { Description = T("Hova kerüljön az „Időjárás” mappa? (Egy meglévő telepítést is választhatsz.)"), SelectedPath = startDir })
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    string p = d.SelectedPath.TrimEnd('\\');
                    txtTarget.Text = Installer.IsInstallDir(p) || Path.GetFileName(p).Equals(Names.Root, StringComparison.OrdinalIgnoreCase) ? p : Path.Combine(p, Names.Root);
                }
        }

        void PickImport()
        {
            using (var d = new FolderBrowserDialog { Description = T("Melyik mappában vannak a korábbi adatok (idojaras_adatok.csv)?"), SelectedPath = txtImport.Text.Length > 0 ? txtImport.Text : startDir })
                if (d.ShowDialog(this) == DialogResult.OK) txtImport.Text = d.SelectedPath;
        }

        void DoInstall()
        {
            string target = txtTarget.Text.Trim();
            if (target.Length == 0) return;
            try { target = Path.GetFullPath(target); }
            catch { MessageBox.Show(this, T("Érvénytelen mappa."), Text); return; }
            // nem üres, idegen mappa (pl. a kézzel beírt Dokumentumok): a WStation almappába telepítünk, a meglévő fájlokhoz nem nyúlunk
            if (Installer.IsForeignNonEmpty(target))
            {
                target = Path.Combine(target, Names.Root);
                if (Installer.IsForeignNonEmpty(target)) { MessageBox.Show(this, T("A célmappa nem üres, és nincs benne WStation. Válassz egy üres mappát."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                txtTarget.Text = target;
            }
            survey = Installer.Look(target);
            if (survey.Kind == Found.Newer &&
                MessageBox.Show(this, T("A célmappában újabb verzió van, mint ez a telepítő") + " (" + Installer.VersionText(survey.Installed) + " > " + Installer.VersionText(Installer.Me) + ").\n\n" + T("Biztosan visszaállsz a régebbire?"),
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            string import = chkImport.Checked ? txtImport.Text.Trim() : null;
            if (!string.IsNullOrEmpty(import) && !Directory.Exists(import))
            {
                MessageBox.Show(this, T("Az átvételhez megadott mappa nem létezik:") + "\n" + import, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            int sel = Math.Max(0, cmbSchedule.SelectedIndex);
            // -1: a meglévő ütemezés változatlan marad
            int minutes = !chkSchedule.Checked ? 0 : schedKeep && sel == 0 ? -1 : Utemezes.Choices[sel - (schedKeep ? 1 : 0)];
            foreach (Control c in body.Controls) if (c != bar && c != lblStatus) c.Enabled = false;
            bar.Visible = true;
            lblStatus.ForeColor = Muted;
            result = Installer.Install(target, import, chkShortcut.Checked, minutes, (msg, pct) =>
            {
                lblStatus.Text = T(msg); bar.Value = Math.Min(100, pct);
                Application.DoEvents();
            });
            if (!result.Ok)
            {
                lblStatus.ForeColor = Color.Firebrick;
                lblStatus.Text = T("Nem sikerült") + ": " + T(result.Error).Replace("\n", " ");
                MessageBox.Show(this, T(result.Error), T("WStation – telepítő"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                foreach (Control c in body.Controls) c.Enabled = true;
                txtImport.Enabled = btnImport.Enabled = chkImport.Checked;
                cmbSchedule.Enabled = chkSchedule.Checked;
                return;
            }
            Installer.SaveLanguage(result.Target, Langs.Current);
            ShowDone();
        }

        void ShowDone()
        {
            body.Visible = false;
            done.Visible = true;
            int y = 18;
            string title = result.Updated ? "✔  " + T("A frissítés kész") + (result.From != null ? " (" + Installer.VersionText(result.From) + " → " + Installer.VersionText(Installer.Me) + ")" : "") : "✔  " + T("A telepítés kész");
            done.Controls.Add(new Label { Text = title, Font = new Font("Segoe UI Semibold", 14f), ForeColor = Color.FromArgb(22, 128, 61), Location = P(24, y), AutoSize = true });
            y += 40;
            done.Controls.Add(new Label { Text = T("Helye") + ": " + result.Target, Location = P(24, y), Size = Z(572, 22), ForeColor = Muted });
            y += 26;
            string next = result.HasApiKey
                ? "Az API kulcs be van állítva. Indítsd el a Megjelenítőt; a Frissítés gomb letölti a legújabb adatokat."
                : "Következő lépés: indítsd el egyszer a Letöltőt. Megkérdezi a Weather Underground API kulcsot és az állomás azonosítóját (pl. IBUDAP123), majd letölti az adatokat.";
            done.Controls.Add(new Label { Text = T(next), Location = P(24, y), Size = Z(572, 40) });
            y += 44;

            var lines = new List<string>();
            lines.AddRange(result.Log.Where(l => !l.StartsWith("programok")));
            if (!string.IsNullOrEmpty(result.ScheduleMessage)) lines.Add(result.ScheduleMessage);
            string news = result.Updated ? Installer.NewsSince(result.From) : "";
            var info = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(246, 248, 251),
                Location = P(24, y), Size = Z(572, 190), Font = new Font("Segoe UI", 9f),
                Text = string.Join("\r\n", lines.Select(l => "• " + T(l))) + (news.Length > 0 ? "\r\n\r\n" + T("Újdonságok") + ":\r\n" + news.Replace("\n", "\r\n") : "")
            };
            done.Controls.Add(info);

            var b1 = new Button { Text = T(result.HasApiKey ? "Megjelenítő indítása" : "Letöltő indítása"), Location = P(24, 372), Size = Z(190, 36), BackColor = Accent, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI Semibold", 9.75f) };
            b1.FlatAppearance.BorderSize = 0;
            b1.Click += (s, e) => { Launch(Path.Combine(result.Target, result.HasApiKey ? Names.Viewer : Names.Downloader)); Close(); };
            var b2 = new Button { Text = T("Mappa megnyitása"), Location = P(224, 372), Size = Z(150, 36) };
            b2.Click += (s, e) => Launch(result.Target);
            var b3 = new Button { Text = T("Bezárás"), Location = P(506, 372), Size = Z(90, 36) };
            b3.Click += (s, e) => Close();
            done.Controls.Add(b1); done.Controls.Add(b2); done.Controls.Add(b3);
            AcceptButton = b1;
            b1.Focus();
        }

        static void Launch(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = File.Exists(path) ? Path.GetDirectoryName(path) : path }); }
            catch (Exception ex) { MessageBox.Show(T("Nem sikerült megnyitni:") + "\n" + path + "\n\n" + ex.Message); }
        }
    }

    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int pid);

        // a DLL-ek csak a Windows rendszermappájából töltődjenek be, a telepítő mappájából (pl. Letöltések) ne:
        // egy oda került, rendszer-DLL nevű fájlt így nem tölt be (2.2.7.2). A telepítőnek nincs saját DLL-je.
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetDefaultDllDirectories(uint flags);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool SetDllDirectory(string path);
        const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;

        [STAThread]
        static int Main(string[] args)
        {
            try { SetDllDirectory(""); } catch { }
            try { SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32); } catch { }   // Windows 7-en frissítés nélkül nincs: ilyenkor marad a régi
            string startDir = Path.GetDirectoryName(Application.ExecutablePath);
            // egy meglévő telepítésen belül indítva helyben frissít
            // (ha mellette egy régi, „Időjárás” nevű telepítés van, azt frissíti, nem telepít újat „WStation” néven)
            string legacyDir = Path.Combine(startDir, Names.LegacyRoot);
            string defaultTarget = Installer.IsInstallDir(startDir) ? startDir : Installer.IsInstallDir(legacyDir) ? legacyDir : Path.Combine(startDir, Names.Root);
            // a Megjelenítő frissítés-ellenőrzője a telepített mappát adja át
            int ci = Array.FindIndex(args, a => a.Equals("--cel", StringComparison.OrdinalIgnoreCase));
            if (ci >= 0 && ci + 1 < args.Length && Installer.IsInstallDir(args[ci + 1])) defaultTarget = Path.GetFullPath(args[ci + 1]);

            // parancssori (felület nélküli) telepítés:
            //   --csendes [<célmappa>] [--atvetel <forrás>] [--parancsikon] [--utemezes <perc>, 0 = ki; nélküle marad] [--felmeres]
            //             [--utemezes-nelkul: a Feladatütemezőhöz nem nyúl – próbamappába telepítéshez]
            int qi = Array.FindIndex(args, a => a.Equals("--csendes", StringComparison.OrdinalIgnoreCase));
            if (qi >= 0)
            {
                Installer.NoScheduler = args.Any(a => a.Equals("--utemezes-nelkul", StringComparison.OrdinalIgnoreCase));
                AttachConsole(-1);
                try { Console.OutputEncoding = Encoding.UTF8; } catch { }
                string target = qi + 1 < args.Length && !args[qi + 1].StartsWith("--") ? Path.GetFullPath(args[qi + 1]) : defaultTarget;
                int ai = Array.FindIndex(args, a => a.Equals("--atvetel", StringComparison.OrdinalIgnoreCase));
                string import = ai >= 0 && ai + 1 < args.Length ? Path.GetFullPath(args[ai + 1]) : null;
                bool sc = args.Any(a => a.Equals("--parancsikon", StringComparison.OrdinalIgnoreCase));
                int si = Array.FindIndex(args, a => a.Equals("--utemezes", StringComparison.OrdinalIgnoreCase));
                // --utemezes nélkül a meglévő ütemezés marad (mint a felületen a „jelenlegi megtartása”);
                // eddig ilyenkor egy újratelepítés csendben törölte az automatikus letöltést. Kikapcsolás: --utemezes 0
                int minutes = -1;
                if (si >= 0 && si + 1 < args.Length && !int.TryParse(args[si + 1], out minutes)) minutes = -1;
                var sv = Installer.Look(target);
                // csendes módban egy nem üres, idegen mappába nem telepítünk (a felület ilyenkor almappát javasol, itt nincs kitől kérdezni)
                Console.WriteLine("Felmérés: " + sv.Kind + " – " + (Installer.IsForeignNonEmpty(target)
                    ? "A mappa nem üres, és nincs benne WStation: csendes módban ide nem telepítek. Adj meg egy üres mappát, vagy egy „" + Names.Root + "” nevű almappát."
                    : sv.Text));
                if (args.Any(a => a.Equals("--felmeres", StringComparison.OrdinalIgnoreCase))) return 0;
                var r = Installer.Install(target, import, sc, minutes, (m, p) => { });
                Console.WriteLine(r.Ok ? "OK " + (r.Updated ? "(frissítés) " : "") + r.Target : "HIBA: " + r.Error);
                foreach (var l in r.Log) Console.WriteLine("  " + l);
                if (r.ScheduleMessage != null) Console.WriteLine("  " + r.ScheduleMessage);
                Console.WriteLine("  API kulcs beállítva: " + (r.HasApiKey ? "igen" : "nem"));
                return r.Ok ? 0 : 1;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(startDir, defaultTarget));
            return 0;
        }
    }
}
