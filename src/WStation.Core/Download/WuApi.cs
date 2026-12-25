#nullable disable
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    /// <summary>A Weather Underground lekérdezései: hívási keret, szünetek, újrapróbálás (3.2: HttpClient, megszakítható; a szabályok a 2.x-éi).</summary>
    sealed class WuApi : IDisposable
    {
        readonly State st;
        public int Calls;
        public int NetErrors;   // végleges hálózati hibák száma ebben a futásban (a kilépési kódhoz)
        DateTime lastCall = DateTime.MinValue;

        readonly DlLog Log; readonly DlConfig Cfg; readonly CancellationToken ct; readonly HttpClient http;
        readonly int others;   // ugyanezt a kulcsot használó többi munkaterület mai hívásai

        public WuApi(State st, DlConfig cfg, DlLog log, HttpMessageHandler handler, int othersToday, CancellationToken ct)
        {
            this.st = st; Cfg = cfg; Log = log; others = othersToday; this.ct = ct;
            http = NewClient(handler);
        }
        public void Dispose() { http.Dispose(); }

        public static HttpClient NewClient(HttpMessageHandler handler)
        {
            return handler != null ? new HttpClient(handler, false) { Timeout = Timeout.InfiniteTimeSpan }
                : new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { Timeout = Timeout.InfiniteTimeSpan };
        }

        // Várakozás, amit a megszakítás azonnal félbehagy
        void Pause(int ms) { if (ct.WaitHandle.WaitOne(ms)) ct.ThrowIfCancellationRequested(); }

        /// <summary>
        /// Egy GET. A fejlécekre <paramref name="headerMs"/>, a teljes válaszra további 60 másodperc van. Hálózati hibánál <see cref="HttpRequestException"/>
        /// vagy <see cref="IOException"/>; megszakításkor <see cref="OperationCanceledException"/>. A cím (benne a kulcs) a hibaszövegekbe nem kerül.
        /// </summary>
        public static int Fetch(HttpClient http, string url, string agent, int headerMs, CancellationToken ct, out string body)
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.UserAgent.ParseAdd(agent);
                req.Headers.Accept.ParseAdd("application/json");
                limit.CancelAfter(headerMs);
                try
                {
                    using (var resp = http.Send(req, HttpCompletionOption.ResponseHeadersRead, limit.Token))
                    {
                        limit.CancelAfter(60000);
                        using (limit.Token.Register(() => resp.Dispose()))   // a szinkron olvasást a kapcsolat lezárása szakítja félbe
                        using (var s = resp.Content.ReadAsStream(limit.Token))
                        using (var sr = new StreamReader(s, Encoding.UTF8)) body = ReadLimited(sr);
                        limit.Token.ThrowIfCancellationRequested();
                        return (int)resp.StatusCode;
                    }
                }
                catch (Exception ex) when (limit.IsCancellationRequested && (ex is OperationCanceledException || ex is IOException || ex is ObjectDisposedException || ex is HttpRequestException))
                {
                    ct.ThrowIfCancellationRequested();
                    throw new IOException("időtúllépés: a szerver nem válaszolt időben", ex);
                }
            }
        }

        // Visszaadja a HTTP státuszt, -1 = hálózati hiba
        public int Get(string path, string query, string what, out string body)
        {
            if (Calls >= Cfg.MaxCallsPerRun)
                throw new BudgetException("Elértem a futásonkénti hívási limitet (" + Cfg.MaxCallsPerRun + ").");
            if (st.CallsToday() + others >= Cfg.DailyCallLimit)
                throw new BudgetException("Elértem a napi hívási limitet (" + Cfg.DailyCallLimit + " / nap, UTC szerint" + (others > 0 ? "; ebből " + others + " az azonos kulcsú többi munkaterületé" : "") + ").");

            string url = Cfg.ApiBaseUrl + path + "?" + query + "&format=json&units=" + Cfg.Units
                         + "&numericPrecision=decimal&apiKey=" + Uri.EscapeDataString(Cfg.ApiKey);
            body = null;
            int status = -1;
            int rateLimitRetries = 0;

            for (int attempt = 1; attempt <= 4; attempt++)
            {
                if (lastCall != DateTime.MinValue)
                {
                    // legfeljebb egy szünetnyi: ha közben visszaállították az órát, ne várjon órákig
                    double wait = Math.Min(Cfg.CallDelayMs, Cfg.CallDelayMs - (Clock.UtcNow - lastCall).TotalMilliseconds);
                    if (wait >= 1) Pause((int)wait);
                }
                lastCall = Clock.UtcNow;

                bool reached = false;
                try
                {
                    status = Fetch(http, url, "Letolto/1.1", 30000, ct, out body);
                    reached = true;
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is IOException)
                {
                    status = -1; body = null;
                    var hre = ex as HttpRequestException;
                    Log.Warn(what + ": hálózati hiba (" + (hre != null ? hre.HttpRequestError + ": " : "") + ex.Message + ")" + (attempt < 4 ? ", újrapróbálom..." : ""));
                    if (attempt < 4) { Pause(5000 * attempt); continue; }
                    NetErrors++;
                    return -1;
                }

                if (reached) { Calls++; st.CountCall(); }

                if (status == 429)
                {
                    if (++rateLimitRetries > 2)
                        throw new BudgetException("A szerver többször is túl sok kérést jelzett (429).");
                    Log.Warn(what + ": túl sok kérés (429), várok 65 másodpercet...");
                    Pause(65000);
                    attempt--;
                    continue;
                }
                if (status >= 500 && attempt < 4)
                {
                    Log.Warn(what + ": szerverhiba (" + status + "), újrapróbálom...");
                    Pause(5000 * attempt);
                    continue;
                }
                break;
            }

            if (status == 401)
                throw new FatalException("Az API kulcs érvénytelen vagy lejárt (401). Ellenőrizd az ApiKey sort a beallitasok.ini fájlban. Kulcs: https://www.wunderground.com/member/api-keys", 2);
            if (status == 403)
                throw new FatalException("Hozzáférés megtagadva (403). Az API kulcs nem jogosult erre a lekérdezésre (a PWS API kulcs csak saját, aktívan adatot küldő állomással működik).", 2);
            return status;
        }

        // legfeljebb 20 MB választ olvasunk be (egy hibás vagy rosszindulatú szerver ne fogyassza el a memóriát, 2.2.7.2)
        public static string ReadLimited(StreamReader sr)
        {
            var sb = new StringBuilder(); var buf = new char[16384]; int n;
            while ((n = sr.Read(buf, 0, buf.Length)) > 0)
            {
                sb.Append(buf, 0, n);
                if (sb.Length > 20 * 1024 * 1024) throw new IOException("a szerver válasza túl nagy (20 MB fölött)");
            }
            return sb.ToString();
        }
    }
}
