#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Net.Http;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    // METAR (opcionális felhőzet-ellenőrzés a Megjelenítőhöz) – NOAA Aviation Weather Center, ingyenes, kulcs nélkül, kb. 15 nap visszamenőleg
    static class MetarFetch
    {
        // a METAR szövegmezői a CSV-be kerülnek: elválasztó és sortörés nem maradhat bennük (2.2.7.2)
        static string Clean(string v) { return (v ?? "").Replace(";", ",").Replace("\r", " ").Replace("\n", " "); }

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static bool Run(DlLog Log, HttpMessageHandler handler, string appDir, string dataDir, bool force, CancellationToken ct)
        {
            var ini = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string iniPath = Path.Combine(appDir, "beallitasok.ini");
            if (File.Exists(iniPath))
                foreach (var raw in File.ReadAllLines(iniPath, Encoding.UTF8))
                {
                    string l = raw.Trim(); int eq = l.IndexOf('=');
                    if (l.Length > 0 && l[0] != '#' && eq > 0) ini[l.Substring(0, eq).Trim()] = l.Substring(eq + 1).Trim();
                }
            string v;
            bool on = ini.TryGetValue("MetarEllenorzes", out v) && (v.ToLowerInvariant() == "true" || v == "1");
            if (!on && !force) return true;
            string icao = ini.TryGetValue("MetarKod", out v) ? v.Trim().ToUpperInvariant() : "LHBP";
            if (!System.Text.RegularExpressions.Regex.IsMatch(icao, "^[A-Z]{4}$")) { Log.Warn("METAR: érvénytelen repülőtér-kód (" + icao + "), 4 betű kell, pl. LHBP."); return false; }
            string path = Path.Combine(dataDir, "metar_" + icao + ".csv");
            // a meglévő sorok (epoch szerint)
            var rows = new SortedDictionary<long, string>();
            if (File.Exists(path))
                foreach (var l in File.ReadAllLines(path, Encoding.UTF8).Skip(1))
                {
                    long t; int sc = l.IndexOf(';');
                    if (sc > 0 && long.TryParse(l.Substring(0, sc), NumberStyles.Integer, Inv, out t)) rows[t] = l;
                }
            int hours = rows.Count == 0 ? 360 : 72;   // először 15 nap, utána az utolsó 3 nap
            string body;
            try
            {
                using (var http = WuApi.NewClient(handler))
                {
                    int status = WuApi.Fetch(http, "https://aviationweather.gov/api/data/metar?ids=" + icao + "&format=json&hours=" + hours.ToString(Inv), "WStation", 15000, ct, out body);
                    if (status < 200 || status > 299) throw new HttpRequestException("HTTP " + status.ToString(Inv));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log.Warn("METAR (" + icao + "): nem elérhető (" + ex.Message + "). A felhőzet-ellenőrzés most kimarad, minden más rendben."); return false; }
            int added = 0;
            try
            {
                var arr = Json.DeserializeObject(body) as object[];
                if (arr == null) { Log.Warn("METAR (" + icao + "): nincs adat (ismeretlen repülőtér?)."); return false; }
                foreach (var o in arr.OfType<Dictionary<string, object>>())
                {
                    object ot, raw, cover, clouds;
                    if (!o.TryGetValue("obsTime", out ot)) continue;
                    long t = Convert.ToInt64(ot, Inv);
                    string rawOb = o.TryGetValue("rawOb", out raw) ? Convert.ToString(raw) : "";
                    string cov = Clean(o.TryGetValue("cover", out cover) ? Convert.ToString(cover) : "");
                    double okta = OktaOf(cov);
                    if (o.TryGetValue("clouds", out clouds) && clouds is object[])
                        foreach (var c in ((object[])clouds).OfType<Dictionary<string, object>>())
                        { object cc; if (c.TryGetValue("cover", out cc)) okta = Math.Max(okta, OktaOf(Convert.ToString(cc))); }
                    if (double.IsNaN(okta)) continue;
                    bool cb = System.Text.RegularExpressions.Regex.IsMatch(rawOb, @"\b(FEW|SCT|BKN|OVC)\d{3}(CB|TCU)\b");
                    string line = t.ToString(Inv) + ";" + DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv) + ";" + icao + ";" + cov + ";" +
                                  okta.ToString("0.0", Inv) + ";" + (cb ? "1" : "0") + ";" + Clean(rawOb);
                    if (!rows.ContainsKey(t)) added++;
                    rows[t] = line;
                }
            }
            catch (Exception ex) { Log.Warn("METAR (" + icao + "): értelmezhetetlen válasz (" + ex.Message + ")."); return false; }
            // legfeljebb kb. 400 nap marad meg
            long keepFrom = Clock.OffsetUtcNow.ToUnixTimeSeconds() - 400L * 86400;
            var sb = new StringBuilder("epoch;obsTimeUtc;icao;cover;okta;cb;raw\r\n");
            foreach (var kv in rows.Where(x => x.Key >= keepFrom)) sb.Append(kv.Value).Append("\r\n");
            Guard.WriteAllText(path + ".tmp", sb.ToString(), new UTF8Encoding(true));
            Guard.ReplaceRetry(path + ".tmp", path);
            Log.Ok("METAR (" + icao + "): " + added + " új jelentés, összesen " + rows.Count + ".");
            return true;
        }

        // a borultság oktában a METAR fedettségi kódjából (a rétegek közül a legnagyobb számít)
        static double OktaOf(string c)
        {
            switch ((c ?? "").Trim().ToUpperInvariant())
            {
                case "CAVOK": case "SKC": case "CLR": case "NSC": case "NCD": return 0;
                case "FEW": return 1.5;
                case "SCT": return 3.5;
                case "BKN": return 6;
                case "OVC": case "OVX": case "VV": return 8;
                default: return double.NaN;
            }
        }
    }
}
