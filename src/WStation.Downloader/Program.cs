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

            // Mappaszerkezet: <programmappa>\data\ (CSV adatok), <programmappa>\appdata_letöltő\ (beállítások, napló, állapot)
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i].Equals("--mappa", StringComparison.OrdinalIgnoreCase)) dir = Path.GetFullPath(args[i + 1]);
            Guard.SetRoot(dir);   // innentől a program csak a saját mappájába írhat
            var L = Layout.For(dir);
            var opt = new DownloadOptions
            {
                Handler = handler,
                MetarOnly = args.Any(a => a.Equals("--metar", StringComparison.OrdinalIgnoreCase)),
                Ask = noWait || Console.IsInputRedirected ? null : Ask,
                Notify = Notify,
            };
            DownloadEngine engine = null;
            opt.Progress = (level, msg, line) => Print(level, line, engine.Lang);
            engine = new DownloadEngine(L, SharedQuota.HomeOf(dir), opt);
            // csak biztonsági mentés (a Megjelenítő indítja: induláskor, ha esedékes, ill. „Mentés most”)
            if (args.Any(a => a.Equals("--mentes", StringComparison.OrdinalIgnoreCase)))
                return engine.BackupOnly(args.Any(a => a.Equals("--most", StringComparison.OrdinalIgnoreCase))).Code;
            int code = engine.Run().Code;
            if (!noWait && engine.WaitAtEnd && !Console.IsInputRedirected)
            {
                Console.WriteLine();
                Console.WriteLine("Nyomj Entert a kilépéshez...");
                try { Console.ReadLine(); } catch { }
            }
            return code;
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

        // Windows-értesítés (Windows 11-en a jobb alsó sarokban, az értesítési központba is bekerül)
        static void Notify(string title, string text)
        {
            try
            {
                using (var ni = new System.Windows.Forms.NotifyIcon())
                {
                    try { ni.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); }
                    catch { ni.Icon = System.Drawing.SystemIcons.Information; }
                    ni.Text = "WStation";
                    ni.Visible = true;
                    ni.ShowBalloonTip(15000, title.Length > 63 ? title.Substring(0, 63) : title, text.Length > 255 ? text.Substring(0, 255) : text, System.Windows.Forms.ToolTipIcon.Warning);
                    var until = DateTime.Now.AddSeconds(8);
                    while (DateTime.Now < until) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(100); }
                    ni.Visible = false;
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("Az értesítés nem jeleníthető meg: " + ex.Message); }
        }
    }
}
