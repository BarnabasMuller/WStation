#nullable disable
using System;
using System.Collections.Specialized;
using System.IO;
using System.Text;

namespace WStation.Core
{
    /// <summary>Egy API-kérés, ahogy a HTTP-előtét átadja (PLAN-3.0 10.4): a mag nem tudja, melyik kiszolgáló hívja.</summary>
    sealed class ApiRequest
    {
        /// <summary>A cím dekódolva, és ahogy a kérésben szó szerint állt (lekérdezés nélkül). Ha a kettő eltér („..”, „//”, %-kódolás), a válasz 404.</summary>
        public string Path, RawPath, Method;
        public NameValueCollection Query;
        /// <summary>Az <c>Origin</c> fejléc (null, ha nincs), és a saját eredetek, amelyek elfogadhatók.</summary>
        public string Origin;
        public string[] OwnOrigins;
        /// <summary>Az <c>X-Idojaras</c> fejléc.</summary>
        public string OwnHeader;
        /// <summary>A munkamenet sütijének értéke (null, ha nincs).</summary>
        public string Cookie;
        public bool Encrypted, Loopback;
        /// <summary>A hívó IP-címe (az ellenőrzési naplóhoz).</summary>
        public string Remote;
        public Stream Body;
        /// <summary>A törzs bejelentett hossza; negatív, ha ismeretlen.</summary>
        public long ContentLength = -1;
    }

    /// <summary>A kérés hitelesítése (PLAN-3.0 10.3). A kezelők csak a kapott szerepet látják.</summary>
    interface IAuth
    {
        /// <summary>A hívó szerepe; <c>Nyilvanos</c>, ha nincs érvényes munkamenete.</summary>
        Role Authenticate(ApiRequest r);
        /// <summary>Hívhatók-e belépés nélkül a nyilvános címek (a szerver belépőoldalának kell).</summary>
        bool AllowsPublic { get; }
        /// <summary>Friss-e a jelszómegadás a kényes művelethez (<see cref="RouteFlags.Sudo"/>).</summary>
        bool Confirmed(ApiRequest r);
        /// <summary>A belépés nélküli kérés hibaüzenete.</summary>
        string DeniedMessage { get; }
    }

    /// <summary>
    /// A helyi program hitelesítése (2.2.7.2): minden indításkor új, véletlen azonosító. Csak a program saját ablaka (ill. a böngészős módban
    /// megnyitott cím) kapja meg; ebből HttpOnly süti lesz – így egy másik helyi program nem töltheti le pl. a biztonsági mentést.
    /// </summary>
    sealed class DesktopTokenAuth : IAuth
    {
        public readonly string Token = NewToken();
        readonly Role role;
        public DesktopTokenAuth(Role role = Role.Admin) { this.role = role; }

        static string NewToken()
        {
            var b = new byte[24];
            using (var r = System.Security.Cryptography.RandomNumberGenerator.Create()) r.GetBytes(b);
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }
        public bool Matches(string s)
        {
            return s != null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(s), Encoding.UTF8.GetBytes(Token));
        }
        public Role Authenticate(ApiRequest r) { return Matches(r.Cookie) ? role : Role.Nyilvanos; }
        public bool AllowsPublic { get { return false; } }
        public bool Confirmed(ApiRequest r) { return true; }
        public string DeniedMessage { get { return "Nincs jogosultság: a felületet a programból nyisd meg."; } }
    }

    /// <summary>
    /// Minden API-kérés kapuja, kiszolgálótól függetlenül: belépés, saját fejléc és eredet, cím, szerep, jelzők, méretkorlát – ebben a sorrendben,
    /// így belépés nélkül az sem derül ki, létezik-e egy cím. Ami átjut, azt az <see cref="ApiRouter"/> futtatja.
    /// </summary>
    sealed class ApiGate
    {
        readonly WorkspaceRegistry registry;
        readonly IAuth auth;
        readonly bool server;
        readonly AuditLog audit;

        /// <param name="server">Szerver mód: a csak asztali címek nincsenek meg; helyi módban a csak szerveresek.</param>
        /// <param name="audit">Ellenőrzési napló a <see cref="RouteFlags.Audit"/> címekhez (szerver mód); null: nincs.</param>
        public ApiGate(WorkspaceRegistry registry, IAuth auth, bool server, AuditLog audit = null) { this.registry = registry; this.auth = auth; this.server = server; this.audit = audit; }

        public ApiResponse Handle(ApiRequest r)
        {
            Role role = auth.Authenticate(r);
            string id = null; int status = 404;
            Route route = r.RawPath == r.Path ? ApiRouter.Match(r.Path, r.Method, out id, out status) : null;
            if (role == Role.Nyilvanos && !(auth.AllowsPublic && route != null && route.Role == Role.Nyilvanos)) return ApiRouter.Error(401, auth.DeniedMessage);
            // módosító kérések csak a saját felületről: saját fejléc és (ha van) saját Origin kell, így egy idegen weboldal nem tud a háttérből beállítást írni
            if (r.Method != "GET" && (r.OwnHeader != "1" || (r.Origin != null && Array.IndexOf(r.OwnOrigins, r.Origin) < 0)))
                return ApiRouter.Error(403, "A kérés nem a program felületéről jött.");
            if (route == null) return ApiRouter.NoRoute(status);
            if (route.Has(server ? RouteFlags.DesktopOnly : RouteFlags.ServerOnly)) return ApiRouter.NoRoute(404);
            if (role < route.Role) return Audited(route, r, role, id, ApiRouter.Forbidden());
            if (route.Has(RouteFlags.Encrypted) && !r.Encrypted && !r.Loopback) return Audited(route, r, role, id, ApiRouter.Error(403, "Ez a művelet csak titkosított kapcsolaton érhető el."));
            if (route.Has(RouteFlags.Sudo) && !auth.Confirmed(r)) return Audited(route, r, role, id, ApiRouter.Error(403, "Ehhez a művelethez add meg újra a jelszavadat."));
            string body = null;
            if (r.Method != "GET" && !ReadBody(r, route.MaxBody, out body)) return ApiRouter.Error(413, "A kérés túl nagy.");
            return Audited(route, r, role, id, ApiRouter.Run(registry, route, id, r.Query, body, role, r.Cookie, audit));
        }

        // az elutasított próbálkozás is nyomot hagy
        ApiResponse Audited(Route route, ApiRequest r, Role role, string id, ApiResponse resp)
        {
            if (audit != null && route.Has(RouteFlags.Audit)) audit.Write(role, r.Cookie, r.Remote, route.Method + " " + route.Name, id, resp.Status.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return resp;
        }

        // legfeljebb max bájt: egy óriási kérés ne fogyassza el a memóriát (a bejelentett hosszban nem bízunk)
        static bool ReadBody(ApiRequest r, int max, out string body)
        {
            body = null;
            if (r.ContentLength > max) return false;
            var ms = new MemoryStream();
            if (r.Body != null)
            {
                var buf = new byte[16384]; int n;
                while ((n = r.Body.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > max) return false;
                    ms.Write(buf, 0, n);
                }
            }
            ms.Position = 0;
            using (var sr = new StreamReader(ms, Encoding.UTF8)) body = sr.ReadToEnd();
            return true;
        }
    }
}
