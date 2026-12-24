#nullable disable
// Weather Underground PWS adatletöltő – a Windows Feladatütemezőnek és az első indítás kérdéseihez (PLAN-3.0 9.2).
// 3.2 óta vékony héj: a letöltés logikája a magban van (WStation.Core/Download/DownloadEngine.cs), itt csak a parancssor,
// a konzol és a Windows-értesítés.
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Download;

namespace WStation.Downloader
{
    static class Program
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AllocConsole();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);

        static int Main(string[] args) { return Futtat(args, null); }

        /// <param name="handler">A tesztek hamis kiszolgálója (LetoltoProba); a programban mindig null.</param>
        static int Futtat(string[] args, HttpMessageHandler handler)
        {
            bool noWait = args.Any(a => a.Equals("--nowait", StringComparison.OrdinalIgnoreCase)
                                     || a.Equals("/nowait", StringComparison.OrdinalIgnoreCase)
                                     || a.Equals("--csendes", StringComparison.OrdinalIgnoreCase));
            // A program ablak nélküli (winexe), így ütemezve nem villan fel konzolablak.
            // Dupla kattintásra (kérdezhet, kiírja a haladást) saját konzolablakot nyit;
            // parancssorból indítva a meglévő konzolra ír; a Megjelenítő átirányított kimenetét megtartja.
            if (GetStdHandle(-11) == IntPtr.Zero)
            {
                if (!AttachConsole(-1) && !noWait) AllocConsole();
            }
            // Átirányított kimenetnél (a Megjelenítő Frissítés gombja) a Console.OutputEncoding beállítása kivételt dobhat,
            // és a kimenet a Windows ANSI kódlapján menne ki (ő, ű → �). Ilyenkor saját UTF-8 író kell (BOM nélkül).
            if (Console.IsOutputRedirected)
                try { Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true }); } catch { }
            else
                try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            if (Console.IsErrorRedirected)
                try { Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true }); } catch { }
            if (args.Any(a => a.Equals("--teszt-ertesites", StringComparison.OrdinalIgnoreCase)))
            {
                Notify("WStation – próba", "Így fognak kinézni a riasztások (fagy, nyomásesés, szél, felhőszakadás, hőség).");
                return 0;
            }
            try { Console.Title = "Weather Underground adatletöltő"; } catch { }

            Func<string, bool> van = k => args.Any(a => a.Equals(k, StringComparison.OrdinalIgnoreCase));
            Func<string, string> ertek = k => { int i = Array.FindIndex(args, a => a.Equals(k, StringComparison.OrdinalIgnoreCase)); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; };

            // Mappaszerkezet: <mappa>\data\ (CSV adatok), <mappa>\appdata_letöltő\ (beállítások, napló, állapot)
            string mappa = ertek("--mappa"), munkaterulet = ertek("--munkaterulet");
            string dir = mappa != null ? Path.GetFullPath(mappa) : AppDomain.CurrentDomain.BaseDirectory;
            Guard.SetRoot(dir);   // innentől a program csak a saját mappájába (és a nyilvántartott munkaterületekbe) írhat
            bool mentes = van("--mentes"), metar = van("--metar"), varj = !noWait;
            Func<Layout, bool, int> egy = (l, alap) =>
            {
                DownloadEngine engine = null;
                engine = new DownloadEngine(l, SharedQuota.HomeOf(dir), new DownloadOptions
                {
                    Handler = handler, MetarOnly = metar, Notify = Notify,
                    Ask = alap && !noWait && !Console.IsInputRedirected ? Ask : null,   // az első indítás kérdései: csak az alapnál
                    Progress = (level, msg, line) => Print(level, line, engine.Lang),
                });
                // csak biztonsági mentés (esedékes, ill. --most: mindenképp)
                if (mentes) return engine.BackupOnly(van("--most")).Code;
                int k = engine.Run().Code;
                if (alap && !engine.WaitAtEnd) varj = false;
                return k;
            };
            // munkaterület megadása nélkül mindegyik, az alappal kezdve (így fut a Feladatütemezőből is); a --mappa csak azt az egyet,
            // a --mentes és a --metar magában csak az alapot jelenti
            bool mind = munkaterulet != null || van("--mind") || (mappa == null && !mentes && !metar);
            int code = mind ? DownloadBatch.Run(dir, munkaterulet, egy, (level, m) => Print(level, m, Nyelv(Layout.For(dir)))) : egy(Layout.For(dir), true);
            if (mentes) return code;
            if (varj && !Console.IsInputRedirected)
            {
                Console.WriteLine();
                Console.WriteLine("Nyomj Entert a kilépéshez...");
                try { Console.ReadLine(); } catch { }
            }
            return code;
        }

        static string Nyelv(Layout l)
        {
            string v;
            try { return File.Exists(l.DlIni) && Settings.ReadIni(l.DlIni).TryGetValue("Nyelv", out v) ? v : "hu"; }
            catch (IOException) { return "hu"; }
        }

        static string Ask(string prompt)
        {
            Console.Write(prompt);
            string s = Console.ReadLine();
            return s == null ? "" : s.Trim();
        }

        static void Print(DlLevel level, string line, string lang)
        {
            try
            {
                ConsoleColor prev = Console.ForegroundColor;
                Console.ForegroundColor = level == DlLevel.Ok ? ConsoleColor.Green : level == DlLevel.Warn ? ConsoleColor.Yellow : level == DlLevel.Error ? ConsoleColor.Red : ConsoleColor.Gray;
                // a képernyőn a választott nyelven; ha a kimenetet a Megjelenítő olvassa (átirányítva), magyarul marad
                Console.WriteLine(Console.IsOutputRedirected ? line : Langs.T(line, lang));
                Console.ForegroundColor = prev;
            }
            catch { }
        }

        static void Notify(string title, string text)
        {
            try { WindowsErtesites.Mutat(title, text); }
            catch (Exception ex) { Console.Error.WriteLine("Az értesítés nem jeleníthető meg: " + ex.Message); }
        }
    }
}
