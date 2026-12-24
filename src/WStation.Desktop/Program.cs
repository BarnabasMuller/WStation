#nullable disable
// WStation – Megjelenítő – főprogram és ablakok
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using WStation.Core;
using WStation.Core.Common;

// 1.6: a szerelvény adatai (cím, termék, verzió) a projektfájlból és a Directory.Build.props-ból jönnek

namespace WStation.Desktop
{
    static class Program
    {
        [DllImport("kernel32.dll")]
        static extern bool AttachConsole(int pid);

        [STAThread]
        static int Main(string[] args)
        {
            // 1.6: a mag a Windows-függő műveleteket (párbeszédablakok, Intéző, Feladatütemező) ezen át éri el
            AsztaliGazda.Install(() => Window);
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string webDir = null;
            bool browser = false, test = false, noOpen = false;
            int port = 0;
            var role = Role.Admin;   // 4.2: --szerep nezo: a felület csak megnézésre (bemutatóhoz, próbához)
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--ikon" && i + 1 < args.Length) { AppIcon.WriteIco(args[i + 1]); return 0; } // a build használja
                if (a == "--teszt") test = true;
                else if (a == "--bongeszo") browser = true;
                else if (a == "--nincs-megnyitas") { browser = true; noOpen = true; }
                else if (a == "--mappa" && i + 1 < args.Length) dir = Path.GetFullPath(args[++i]);
                else if (a == "--web" && i + 1 < args.Length) webDir = Path.GetFullPath(args[++i]);
                else if (a == "--port" && i + 1 < args.Length) int.TryParse(args[++i], out port);
                else if (a == "--szerep" && i + 1 < args.Length) role = string.Equals(args[++i], "admin", StringComparison.OrdinalIgnoreCase) ? Role.Admin : Role.Nezo;   // elírva is a szűkebb
            }

            if (test)
            {
                AttachConsole(-1);
                // 2.1: az önteszt is munkaterület-környezetben fut; a kezdő mappa a 2.x AppState.L kezdőértéke (a programmappa) –
                // az önteszt utána a saját ideiglenes mappájára állítja
                using (Ctx.Enter(new WorkspaceContext(Layout.For(AppDomain.CurrentDomain.BaseDirectory))))
                    return SelfTest.Run(Layout.For(dir));
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // egy mappából egyszerre csak egy példány fusson (a cache miatt)
            bool created;
            string key = Hash(dir.ToLowerInvariant());
            var mutex = new Mutex(true, "BudaorsIdojaras_" + key, out created);
            if (!created)
            {
                // a futó példány hozza előre az ablakát (15.2: a „már fut” üzenet idős felhasználónak úgy tűnt, mintha nem indulna)
                try { EventWaitHandle ev; if (EventWaitHandle.TryOpenExisting("WStation_Show_" + key, out ev)) { ev.Set(); ev.Dispose(); return 4; } }
                catch { }
                MessageBox.Show("A program már fut.", "WStation", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 4;
            }
            var showEv = new EventWaitHandle(false, EventResetMode.AutoReset, "WStation_Show_" + key);
            var showThread = new Thread(() => { while (showEv.WaitOne()) BringToFront(); }) { IsBackground = true };
            showThread.Start();

            // mappák létrehozása, régi (egy mappás) elrendezés átalakítása
            // (1.6: a WebView2 DLL-ek a csomagból, a program mellől töltődnek be – a 2.x kicsomagolása megszűnt)
            Guard.SetRoot(dir);   // innentől a program csak a saját mappájába írhat
            // 2.2: az alap munkaterületet a nyilvántartás adja (rendszer\munkateruletek.json; hiányzó fájlt létrehoz, sérültet félretesz)
            WorkspaceRegistry registry;
            WorkspaceContext ws;
            try
            {
                Guard.CreateDirectory(dir);
                registry = new WorkspaceRegistry(dir);
                ws = registry.Open(WorkspaceRegistry.BaseId, load: false);   // a betöltést lent a 2.x sorrendje szerint indítjuk
            }
            catch (Exception ex)
            {
                MessageBox.Show("A program nem tud írni ebbe a mappába:\n" + dir + "\n\n" + ex.Message + "\n\nTedd a programot egy saját mappába (pl. Dokumentumok\\Időjárás).",
                    "WStation", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 5;
            }
            var L = ws.L;
            // 3.5: kilépéskor (bármelyik úton) a futó letöltés megszakad; legfeljebb 5 másodpercig várunk, hogy a letöltött napok mentődjenek
            AppDomain.CurrentDomain.ProcessExit += (s, e) => registry.StopDownloads(TimeSpan.FromSeconds(5));
            // 2.1: az (egyetlen, alap) munkaterület; a főszál a Main végéig benne marad (a felületi szál eseményei is ezt látják),
            // a szerver minden kérésnél (a kérés címében lévő munkaterületbe, 2.3), a háttérmunkák az induláskor belépnek (PLAN-3.0 6.2)
            using var wsScope = Ctx.Enter(ws);
            if (registry.Notice != null) Log(registry.Notice);
            try
            {
                L.Ensure();
                var moved = L.MigrateOld();
                if (moved.Count > 0) Log("Régi elrendezés átalakítva, áthelyezve: " + string.Join(", ", moved));
            }
            catch (Exception ex)
            {
                MessageBox.Show("A program nem tud írni ebbe a mappába:\n" + dir + "\n\n" + ex.Message + "\n\nTedd a programot egy saját mappába (pl. Dokumentumok\\Időjárás).",
                    "WStation", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 5;
            }
            AppState.RefreshAsync(false);

            if (webDir != null) Langs.Dir = System.IO.Path.Combine(webDir, "lang");
            var server = new Server { WebDir = webDir, Registry = registry, Auth = new DesktopTokenAuth(role) };
            try { server.Start(port); }
            catch (Exception ex)
            {
                MessageBox.Show("A program nem tudott elindulni:\n" + ex.Message, "WStation", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 2;
            }

            if (!browser)
            {
                string reason = null;
                try
                {
                    if (RunWebView(server.AuthUrl, out reason)) { server.Stop(); GC.KeepAlive(mutex); return 0; }
                }
                catch (Exception ex) { reason = ex.Message; }
                Log("A WebView2 ablak nem indult (" + reason + "), böngészős módra váltok.");
            }

            ServerUrl = server.AuthUrl;   // böngészős mód: a cím a munkamenet-azonosítót is viszi (2.2.7.2)
            Application.Run(new FallbackForm(server.AuthUrl, !noOpen));
            server.Stop();
            GC.KeepAlive(mutex);
            return 0;
        }

        // külön metódus, hogy a hiányzó WebView2 DLL-ek miatti hibát is el tudjuk kapni
        [MethodImpl(MethodImplOptions.NoInlining)]
        static bool RunWebView(string url, out string reason)
        {
            reason = null;
            // 1.6: a WebView2Loader.dll a program mellől (runtimes\win-*\native) jön; a 2.x appdata\lib mappájában
            // maradt régi példányt szándékosan nem használjuk (SetLoaderDllFolderPath elhagyva)
            CoreWebView2Environment.GetAvailableBrowserVersionString(); // kivételt dob, ha nincs WebView2 futtatókörnyezet
            var f = new MainForm(url);
            Window = f;
            Application.Run(f);
            if (f.FailedToStart) { reason = f.FailReason; return false; }
            return true;
        }

        // a főablak (mentés-párbeszédablakokhoz); böngészős módban null
        public static volatile Form Window;
        static volatile string ServerUrl;

        // második indításkor: az ablak előre (kis méretből vissza); böngészős módban a felület újra megnyílik
        static void BringToFront()
        {
            var w = Window;
            if (w != null && !w.IsDisposed)
            {
                try
                {
                    w.BeginInvoke((Action)(() =>
                    {
                        if (w.WindowState == FormWindowState.Minimized) w.WindowState = FormWindowState.Normal;
                        w.Show(); w.TopMost = true; w.Activate(); w.TopMost = false;
                    }));
                }
                catch { }
            }
            else if (ServerUrl != null) OpenExternal(ServerUrl);
        }

        // 1.5: a hibanapló a magba került (AppState.Log), változatlanul
        public static void Log(string msg) { AppState.Log(msg); }

        // külső cím megnyitása az alapértelmezett böngészőben – csak http/https (2.2.7.1). Minden más séma (file:, ms-…:,
        // search-ms:, hálózati megosztás stb.) programot vagy fájlt indíthatna, ezért azt elutasítjuk és naplózzuk
        public static void OpenExternal(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) || u.IsUnc)
            {
                Log("Külső cím megnyitása elutasítva (csak http/https): " + (url ?? "").Substring(0, Math.Min(200, (url ?? "").Length)));
                return;
            }
            try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
        }

        static string Hash(string s)
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return h.ToString("x8");
        }
    }

    class MainForm : Form
    {
        readonly WebView2 web;
        readonly string url;
        public bool FailedToStart;
        public string FailReason;

        public MainForm(string url)
        {
            this.url = url;
            Text = "WStation";
            Icon = AppIcon.Create();
            BackColor = Color.FromArgb(243, 245, 249);
            MinimumSize = new Size(900, 600);
            Size = new Size(1440, 920);
            StartPosition = FormStartPosition.CenterScreen;
            WindowState = FormWindowState.Maximized;

            web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor };
            string udf = Path.Combine(AppState.L.App, "WebView2");
            web.CreationProperties = new CoreWebView2CreationProperties { UserDataFolder = udf };
            Controls.Add(web);
            Load += OnLoad;
        }

        async void OnLoad(object sender, EventArgs e)
        {
            try
            {
                await web.EnsureCoreWebView2Async(null);
                var cw = web.CoreWebView2;
                cw.Settings.AreDevToolsEnabled = AppState.S.DevTools;
                cw.Settings.AreDefaultContextMenusEnabled = AppState.S.DevTools;
                cw.Settings.IsStatusBarEnabled = false;
                cw.Settings.IsZoomControlEnabled = true;
                cw.NewWindowRequested += (o, a) => { a.Handled = true; Program.OpenExternal(a.Uri); };
                // a nézet csak a saját helyi címén navigálhat; minden más (külső oldal, file:, egyéb séma) tiltva,
                // http/https a böngészőben nyílik meg (2.2.7.1)
                string own = new Uri(url).GetLeftPart(UriPartial.Authority) + "/";
                cw.NavigationStarting += (o, a) =>
                {
                    if (a.Uri != null && a.Uri.StartsWith(own, StringComparison.OrdinalIgnoreCase)) return;
                    a.Cancel = true;
                    Program.OpenExternal(a.Uri);
                };
                cw.FrameNavigationStarting += (o, a) => { if (a.Uri == null || !(a.Uri.StartsWith(own, StringComparison.OrdinalIgnoreCase) || a.Uri == "about:blank")) a.Cancel = true; };
                // külső protokoll (pl. ms-…:) indítása a nézetből: mindig tiltva (régebbi WebView2-futtatókörnyezetben ez az esemény nincs)
                try { cw.LaunchingExternalUriScheme += (o, a) => { a.Cancel = true; Program.Log("Külső protokoll elutasítva: " + a.Uri); }; } catch { }
                cw.DocumentTitleChanged += (o, a) => { if (!string.IsNullOrEmpty(cw.DocumentTitle)) Text = cw.DocumentTitle; };
                web.Source = new Uri(url);
            }
            catch (Exception ex)
            {
                FailedToStart = true;
                FailReason = ex.Message;
                Close();
            }
        }
    }

    // Ha nincs WebView2: a felület az alapértelmezett böngészőben nyílik meg, ez az ablak tartja életben a programot
    class FallbackForm : Form
    {
        float k = 1;
        int S(int v) { return (int)Math.Round(v * k); }
        Point P(int x, int y) { return new Point(S(x), S(y)); }
        Size Z(int w, int h) { return new Size(S(w), S(h)); }

        public FallbackForm(string url, bool open)
        {
            using (var g = CreateGraphics()) k = g.DpiX / 96f;
            AutoScaleMode = AutoScaleMode.None;
            Text = "WStation";
            Icon = AppIcon.Create();
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = Z(460, 190);
            Font = new Font("Segoe UI", 10f);
            BackColor = Color.White;

            var lbl = new Label
            {
                Text = "A felület a böngésződben nyílt meg.\r\n\r\nAmíg ez az ablak nyitva van, a program fut.\r\nHa bezárod, a program leáll.",
                Location = P(20, 18), Size = Z(420, 90)
            };
            var btnOpen = new Button { Text = "Megnyitás újra a böngészőben", Location = P(20, 125), Size = Z(250, 40) };
            btnOpen.Click += (s, e) => Program.OpenExternal(url);
            var btnExit = new Button { Text = "Kilépés", Location = P(290, 125), Size = Z(150, 40) };
            btnExit.Click += (s, e) => Close();
            Controls.Add(lbl); Controls.Add(btnOpen); Controls.Add(btnExit);
            if (open) Shown += (s, e) => Program.OpenExternal(url);
        }
    }

    // Az ablak ikonja: kék négyzet, nap és felhő
    static class AppIcon
    {
        static Icon cached;

        public static Icon Create()
        {
            if (cached != null) return cached;
            var bmp = Draw(64);
            cached = Icon.FromHandle(bmp.GetHicon());
            return cached;
        }

        public static Bitmap Draw(int size)
        {
            var bmp = new Bitmap(size, size);
            float k = size / 64f;
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var path = Rounded(new RectangleF(2 * k, 2 * k, 60 * k, 60 * k), 14 * k))
                using (var br = new LinearGradientBrush(new PointF(0, 0), new PointF(0, size), Color.FromArgb(56, 132, 244), Color.FromArgb(28, 84, 196)))
                    g.FillPath(br, path);
                using (var sun = new SolidBrush(Color.FromArgb(255, 200, 61)))
                    g.FillEllipse(sun, 30 * k, 11 * k, 22 * k, 22 * k);
                using (var cloud = new SolidBrush(Color.White))
                {
                    g.FillEllipse(cloud, 11 * k, 30 * k, 20 * k, 18 * k);
                    g.FillEllipse(cloud, 21 * k, 23 * k, 24 * k, 24 * k);
                    g.FillEllipse(cloud, 35 * k, 31 * k, 18 * k, 16 * k);
                    g.FillRectangle(cloud, 20 * k, 38 * k, 26 * k, 10 * k);
                }
            }
            return bmp;
        }

        // több méretű, PNG-alapú .ico fájl (az exe ikonjához)
        public static void WriteIco(string path)
        {
            int[] sizes = { 16, 24, 32, 48, 64, 256 };
            var pngs = sizes.Select(sz =>
            {
                using (var bmp = Draw(sz))
                using (var ms = new MemoryStream()) { bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png); return ms.ToArray(); }
            }).ToList();
            using (var bw = new BinaryWriter(File.Create(path))) // csak a buildhez (ikonkészítés)
            {
                bw.Write((short)0); bw.Write((short)1); bw.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    bw.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); bw.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    bw.Write((byte)0); bw.Write((byte)0); bw.Write((short)1); bw.Write((short)32);
                    bw.Write(pngs[i].Length); bw.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (var p in pngs) bw.Write(p);
            }
        }

        static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
