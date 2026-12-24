#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core
{
    // Kis HTTP-szerver csak a saját gépen (localhost). Ezt látja a WebView2 ablak és a tartalék böngésző is.
    class Server
    {
        HttpListener listener;
        public int Port;
        public string Url { get { return "http://localhost:" + Port + "/"; } }
        // 4.1: a hitelesítés és a kérés ellenőrzése a kapué (ApiGate); itt a gépnév, a süti beállítása és a statikus fájlok vannak
        public DesktopTokenAuth Auth = new DesktopTokenAuth();
        ApiGate gate;
        public string Token { get { return Auth.Token; } }
        // portfüggő név (2.2.8): a localhost cookie-jai minden portnak közösek, így két egyszerre futó példány
        // (két külön mappából, böngészős módban) nem írja felül egymás azonosítóját
        string CookieName { get { return "wst_" + Port; } }
        public string AuthUrl { get { return Url + "?t=" + Token; } }
        public string WebDir; // fejlesztéshez: ha meg van adva, a felület fájljait innen olvassa
        // 2.3: a munkaterületek nyilvántartása; minden API-kérés a címében lévő munkaterületbe lép be (ApiRouter, PLAN-3.0 6.5)
        public WorkspaceRegistry Registry;
        // a régóta nem használt munkaterületek kiürítése a memóriából (PLAN-3.0 6.4): ennyi időnként nézzük meg
        static readonly TimeSpan EvictEvery = TimeSpan.FromMinutes(5);
        Timer evictTimer;

        public void Start(int port)
        {
            if (Registry == null) throw new InvalidOperationException("A szervernek nincs munkaterület-nyilvántartása (Server.Registry).");
            var rnd = new Random();
            for (int attempt = 0; attempt < 30; attempt++)
            {
                int p = port > 0 ? port : rnd.Next(49200, 60000);
                var l = new HttpListener();
                l.Prefixes.Add("http://localhost:" + p + "/");
                try
                {
                    l.Start();
                    listener = l;
                    Port = p;
                    break;
                }
                catch (HttpListenerException)
                {
                    l.Close();
                    if (port > 0) throw;
                }
            }
            if (listener == null) throw new Exception("Nem sikerült helyi portot nyitni a felülethez.");
            gate = new ApiGate(Registry, Auth, false);
            var th = new Thread(Loop) { IsBackground = true, Name = "http" };
            th.Start();
            evictTimer = new Timer(_ => Registry.EvictIdle(), null, EvictEvery, EvictEvery);
        }

        public void Stop()
        {
            if (evictTimer != null) evictTimer.Dispose();
            try { listener.Stop(); listener.Close(); } catch { }
        }

        void Loop()
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = listener.GetContext(); }
                catch { break; }
                ThreadPool.QueueUserWorkItem(_ => Handle(ctx));
            }
        }

        void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            try
            {
                // csak a saját gépről, a saját címünkre érkező kéréseket szolgáljuk ki
                string host = (req.Headers["Host"] ?? "").ToLowerInvariant();
                if (!req.IsLocal || !(host == "localhost:" + Port || host == "127.0.0.1:" + Port))
                {
                    resp.StatusCode = 403;
                    resp.Close();
                    return;
                }
                string path = req.Url.AbsolutePath;
                // belépés a munkamenet-azonosítóval: cookie, majd átirányítás a címre (az azonosító így nem marad a címsorban)
                if ((path == "/" || path == "/index.html") && req.QueryString["t"] != null)
                {
                    if (Auth.Matches(req.QueryString["t"]))
                    {
                        resp.Headers.Add("Set-Cookie", CookieName + "=" + Token + "; Path=/; HttpOnly; SameSite=Strict");
                        resp.StatusCode = 302;
                        resp.RedirectLocation = "/";
                    }
                    else resp.StatusCode = 403;
                    resp.Close();
                    return;
                }
                byte[] body;
                string type;
                int status = 200;
                if (path.StartsWith("/api/"))
                {
                    var c = req.Cookies[CookieName];
                    var api = gate.Handle(new ApiRequest
                    {
                        Path = path, RawPath = RawPath(req), Method = req.HttpMethod, Query = req.QueryString,
                        Origin = req.Headers["Origin"], OwnOrigins = new[] { "http://localhost:" + Port, "http://127.0.0.1:" + Port },
                        OwnHeader = req.Headers["X-Idojaras"], Cookie = c == null ? null : c.Value, Loopback = true,
                        Body = req.HasEntityBody ? req.InputStream : null, ContentLength = req.ContentLength64
                    });
                    body = api.Body; type = api.Type; status = api.Status;
                    if (api.FileName != null) resp.Headers["Content-Disposition"] = "attachment; filename=\"" + api.FileName + "\"";
                    resp.Headers["Cache-Control"] = "no-store";
                }
                else
                {
                    if (path == "/") path = "/index.html";
                    body = Static(path.TrimStart('/'));
                    if (body == null) { status = 404; body = Encoding.UTF8.GetBytes("Nem található"); type = "text/plain; charset=utf-8"; }
                    else type = Mime(path);
                    resp.Headers["Cache-Control"] = "no-cache";
                    // tartalombiztonsági szabály (2.2.7.1): csak a program saját szkriptjei futhatnak; ha egy adatfájlból mégis
                    // HTML kerülne az oldalra, a benne lévő kód (pl. onerror=…) nem fut le, és az oldal semmit nem küldhet ki
                    resp.Headers["Content-Security-Policy"] = Csp;
                    resp.Headers["X-Content-Type-Options"] = "nosniff";
                }
                resp.StatusCode = status;
                resp.ContentType = type;
                resp.ContentLength64 = body.Length;
                resp.OutputStream.Write(body, 0, body.Length);
                resp.Close();
            }
            catch (Exception ex)
            {
                // a megszakadt kapcsolat nem hiba; minden más a hibanaplóba kerül (pl. a munkaterület nem tölthető be)
                if (!(ex is HttpListenerException || ex is ObjectDisposedException))
                    try { using (Registry.Enter(WorkspaceRegistry.BaseId)) AppState.Log("API: " + ex); } catch (Exception) { }
                try
                {
                    resp.StatusCode = 500;
                    var b = ApiRouter.Error(500, "Váratlan hiba történt. A részletek a hibanaplóban vannak.").Body;
                    resp.ContentType = "application/json; charset=utf-8";
                    resp.OutputStream.Write(b, 0, b.Length);
                    resp.Close();
                }
                catch { }
            }
        }

        // a kért útvonal úgy, ahogy a kérésben állt (lekérdezés nélkül)
        static string RawPath(HttpListenerRequest req)
        {
            string raw = req.RawUrl ?? "";
            int i = raw.IndexOf('?');
            return i < 0 ? raw : raw.Substring(0, i);
        }

        const string Csp = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; " +
                           "object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        byte[] Static(string name)
        {
            if (name.Contains("..") || name.Contains("\\") || name.Contains(":")) return null;
            if (WebDir != null)
            {
                // fejlesztői mód: csak a WebDir alatti fájl (abszolút vagy meghajtós útvonal nem)
                string root = Path.GetFullPath(WebDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string f = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
                if (!f.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
                return File.Exists(f) ? File.ReadAllBytes(f) : null;
            }
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + name))
            {
                if (s == null) return null;
                var ms = new MemoryStream();
                s.CopyTo(ms);
                return ms.ToArray();
            }
        }

        static string Mime(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "application/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                case ".ico": return "image/x-icon";
                case ".json": return "application/json; charset=utf-8";
                default: return "application/octet-stream";
            }
        }
    }
}
