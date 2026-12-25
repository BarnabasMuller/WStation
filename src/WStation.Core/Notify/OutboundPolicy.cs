#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace WStation.Core
{
    /// <summary>
    /// A kimenő értesítési címek szabálya (5.5, PLAN-3.0 10.7): csak <c>https://</c>; <c>http://</c> csak külön engedéllyel és csak belső hálózati
    /// címre. A saját gép, a link-local (köztük a felhők metaadat-címe) és a csoportcímek mindig tiltottak. Az ellenőrzés a kapcsolódáskor, a feloldott
    /// IP-n történik, és ugyanarra az IP-re kapcsolódunk – így egy menet közben átírt névfeloldás sem kerüli meg. Átirányítást nem követünk.
    /// </summary>
    sealed class OutboundPolicy
    {
        /// <summary>Belső hálózati <c>http://</c> cím is lehet (az admin kifejezett engedélye).</summary>
        public bool AllowInternalHttp;
        /// <summary>Csak teszthez: további engedélyezett IP-cím.</summary>
        internal Func<IPAddress, bool> TestAllow;

        /// <summary>A cím alakjának ellenőrzése. Hibánál <see cref="ArgumentException"/>, a felhasználónak szóló szöveggel.</summary>
        public Uri CheckUrl(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) || u.Host.Length == 0) throw new ArgumentException("A cím hibás: https:// kezdetű webcím kell.");
            if (u.UserInfo.Length > 0) throw new ArgumentException("A címben nem lehet felhasználónév vagy jelszó.");
            if (u.Scheme == Uri.UriSchemeHttp && !AllowInternalHttp) throw new ArgumentException("Csak https:// cím adható meg (belső hálózati http:// címhez külön engedély kell).");
            IPAddress ip;
            if (IPAddress.TryParse(u.Host.Trim('[', ']'), out ip) && !Allowed(ip, u.Scheme == Uri.UriSchemeHttp)) throw new ArgumentException("Erre a címre a program nem küldhet értesítést.");
            return u;
        }

        internal static bool IsPrivate(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            var b = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork) return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
            return (b[0] & 0xFE) == 0xFC;   // fc00::/7
        }

        public bool Allowed(IPAddress ip, bool http)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (TestAllow != null && TestAllow(ip)) return true;
            var b = ip.GetAddressBytes();
            if (IPAddress.IsLoopback(ip)) return false;
            if (ip.AddressFamily == AddressFamily.InterNetwork) { if (b[0] == 0 || b[0] >= 224 || (b[0] == 169 && b[1] == 254)) return false; }
            else
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal || ip.Equals(IPAddress.IPv6Any)) return false;
                // IPv4-et beágyazó alakok (NAT64, 6to4, ::a.b.c.d): a belső IPv4-cím ellenőrzése így megkerülhető lenne
                if ((b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) || (b[0] == 0x20 && b[1] == 0x02) || b.Take(12).All(x => x == 0)) return false;
            }
            return !http || IsPrivate(ip);
        }

        /// <summary>Kapcsolódás a szabály szerint. Tiltott címnél <see cref="IOException"/>.</summary>
        public async Task<Stream> ConnectAsync(string host, int port, bool http, CancellationToken ct)
        {
            var all = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            var ok = all.Where(a => Allowed(a, http)).ToArray();
            if (ok.Length == 0) throw new IOException("Erre a címre a program nem küldhet értesítést.");
            Exception last = null;
            foreach (var ip in ok)
            {
                var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await s.ConnectAsync(new IPEndPoint(ip, port), ct).ConfigureAwait(false); return new NetworkStream(s, true); }
                catch (Exception ex) { s.Dispose(); last = ex; ct.ThrowIfCancellationRequested(); }
            }
            throw new IOException("A kiszolgáló nem érhető el.", last);
        }

        public HttpClient NewClient(TimeSpan timeout)
        {
            var h = new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false, ConnectTimeout = timeout,
                ConnectCallback = (c, ct) => new ValueTask<Stream>(ConnectAsync(c.DnsEndPoint.Host, c.DnsEndPoint.Port, c.InitialRequestMessage.RequestUri.Scheme == Uri.UriSchemeHttp, ct))
            };
            return new HttpClient(h) { Timeout = timeout, MaxResponseContentBufferSize = 64 * 1024 };
        }
    }
}
