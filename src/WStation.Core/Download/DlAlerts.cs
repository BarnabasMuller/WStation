#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    /// <summary>A riasztási szabályok (PLAN-3.0 8.5); a kézbesítés a gazdáé (<c>notify</c>: cím, szöveg).</summary>
    sealed class DlAlerts
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // a Megjelenítőben választott mértékegységek (appdata_megjelenítő\felulet.json „units”), hogy az értesítés is azokat írja (11.8)
        readonly DlLog Log; readonly DlConfig Cfg; readonly Action<string, string> notify;
        public DlAlerts(DlLog log, DlConfig cfg, Action<string, string> notify) { Log = log; Cfg = cfg; this.notify = notify; }

        string uT = "C", uR = "mm", uW = "kmh", uP = "hPa";
        NumFmt Num0 = NumFmt.Hu;   // PLAN-3.0 7.3: nyelvi adatbázis (ICU) nélkül
        // a testvérmappa (az appDir az appdata_letöltő)
        static string ViewApp(string appDir) { return Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDir))), Layout.AppName); }
        void LoadUnits(string appDir)
        {
            try
            {
                string f = Path.Combine(ViewApp(appDir), "felulet.json");
                if (File.Exists(f))
                {
                    var d = Json.DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as Dictionary<string, object>;
                    object u;
                    if (d != null && d.TryGetValue("units", out u) && u is Dictionary<string, object>)
                    {
                        var ud = (Dictionary<string, object>)u; object v;
                        if (ud.TryGetValue("temp", out v) && v != null) uT = Convert.ToString(v);
                        if (ud.TryGetValue("rain", out v) && v != null) uR = Convert.ToString(v);
                        if (ud.TryGetValue("wind", out v) && v != null) uW = Convert.ToString(v);
                        if (ud.TryGetValue("pres", out v) && v != null) uP = Convert.ToString(v);
                    }
                }
            }
            catch { }
            try { var m = Langs.Meta(Cfg.Lang); object l; if (m != null && m.TryGetValue("locale", out l)) Num0 = NumFmt.FromMeta(m); } catch { }
        }
        string Fmt(double v, string f) { return Num0.Format(v, f); }
        string TempText(double c) { return uT == "F" ? Fmt(c * 9 / 5 + 32, "0.0") + " °F" : Fmt(c, "0.0") + " °C"; }
        string PresDiff(double h) { return uP == "inHg" ? Fmt(h * 0.02953, "0.00") + " inHg" : Fmt(h, "0.0") + " hPa"; }
        string RateText(double mmh) { return uR == "in" ? Fmt(mmh / 25.4, "0.00") + " in/h" : Fmt(mmh, "0") + " mm/h"; }
        string WindText(double kmh)
        {
            switch (uW)
            {
                case "kn": return Fmt(kmh / 1.852, "0") + " csomó";
                case "ms": return Fmt(kmh / 3.6, "0.0") + " m/s";
                case "mph": return Fmt(kmh / 1.609344, "0") + " mph";
                case "bft": return Fmt(Math.Min(12, Math.Pow(Math.Max(0, kmh / 3.6) / 0.836, 2.0 / 3)), "0.0") + " Bft";
                default: return Fmt(kmh, "0") + " km/h";
            }
        }

        static double Num(Dictionary<string, string> r, string k)
        {
            string v; double x;
            if (r.TryGetValue(k, out v) && double.TryParse(v.Replace(",", "."), NumberStyles.Float, Inv, out x)) return x;
            return double.NaN;
        }

        public void Check(ObservationStore obs, string station, string appDir, bool complete = false)
        {
            long now = (long)(Clock.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            var rows = obs.RowsSince(station, now - 4 * 3600).Select(r => new { r, t = (long)Num(r, "epoch") }).ToList();
            var msgs = new List<string[]>();   // kulcs, cím, szöveg
            if (rows.Count == 0 || now - rows[rows.Count - 1].t > 2 * 3600)
            {
                // nincs friss adat: ha a letöltés rendben volt, az állomás hallgat (5.5). A két hete elhallgatottat már nem jelezzük.
                if (!Cfg.AlNoData || !complete) return;
                long last = rows.Count > 0 ? rows[rows.Count - 1].t : obs.RowsSince(station, now - 14 * 86400).Select(r => (long)Num(r, "epoch")).DefaultIfEmpty(0).Max();
                if (last <= 0 || now - last < Cfg.NoDataH * 3600L) return;
                msgs.Add(new[] { "nincsadat", "Nem jön adat az állomásról", "Az utolsó mérés kora: " + ((now - last) / 3600).ToString(Inv) + " óra. Ellenőrizd az állomás áramellátását és internetkapcsolatát." });
                Send(msgs, appDir);
                return;
            }
            var lastRow = rows[rows.Count - 1];
            LoadUnits(appDir);

            double tl = Num(lastRow.r, "tempLow"), th = Num(lastRow.r, "tempHigh");
            if (Cfg.AlFrost && !double.IsNaN(tl) && tl <= Cfg.FrostT)
                msgs.Add(new[] { "fagy", "Fagyveszély", "A hőmérséklet most " + TempText(tl) + ". Védd a fagyérzékeny növényeket!" });
            if (Cfg.AlHeat && !double.IsNaN(th) && th >= Cfg.HeatT)
                msgs.Add(new[] { "hoseg", "Hőség", "A hőmérséklet " + TempText(th) + ". Locsolj, és figyelj a cserepes növényekre!" });

            Func<Dictionary<string, string>, double> pres = r => (Num(r, "pressureMax") + Num(r, "pressureMin")) / 2;
            var ago = rows.Where(x => x.t <= lastRow.t - 3 * 3600 + 900).LastOrDefault();
            if (Cfg.AlPres && ago != null)
            {
                double dp = pres(ago.r) - pres(lastRow.r);
                if (!double.IsNaN(dp) && dp >= Cfg.PresDrop)
                    msgs.Add(new[] { "nyomas", "Gyorsan esik a légnyomás", "−" + PresDiff(dp) + " 3 óra alatt: front vagy vihar közeledhet." });
            }
            var hour = rows.Where(x => x.t >= lastRow.t - 3600).ToList();
            double gust = hour.Select(x => Num(x.r, "windgustHigh")).Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).Max();
            if (Cfg.AlWind && !double.IsNaN(gust) && gust >= Cfg.GustT)
                msgs.Add(new[] { "szel", "Erős szél", "Széllökés " + WindText(gust) + " az utolsó órában." });
            double rate = rows.Where(x => x.t >= lastRow.t - 1800).Select(x => Num(x.r, "precipRate")).Where(v => !double.IsNaN(v)).DefaultIfEmpty(double.NaN).Max();
            if (Cfg.AlRain && !double.IsNaN(rate) && rate >= Cfg.RainT)
                msgs.Add(new[] { "eso", "Felhőszakadás", "Csapadékintenzitás " + RateText(rate) + "." });

            if (msgs.Count > 0) Send(msgs, appDir);
        }

        // csendes órák és ismétlésvédelem, majd kézbesítés
        void Send(List<string[]> msgs, string appDir)
        {
            // a munkaterület helyi ideje: a szerver órája más időzónában is járhat
            int h = TimeZoneInfo.ConvertTimeFromUtc(Clock.UtcNow, Tz.Of(Layout.For(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDir)))))).Hour;
            bool quiet = Cfg.QuietFrom != Cfg.QuietTo && (Cfg.QuietFrom < Cfg.QuietTo ? h >= Cfg.QuietFrom && h < Cfg.QuietTo : h >= Cfg.QuietFrom || h < Cfg.QuietTo);
            if (quiet) { Log.Info("Riasztás csendes órában, nem jelzem: " + string.Join(", ", msgs.Select(m => m[1]))); return; }

            // ismétlésvédelem: riasztasok.json { kulcs: utolsó jelzés (UTC) }
            string path = Path.Combine(appDir, "riasztasok.json");
            var sent = new Dictionary<string, object>();
            try { if (File.Exists(path)) sent = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(path)); } catch { }
            var due = msgs.Where(m =>
            {
                object o; DateTime last;
                return !sent.TryGetValue(m[0], out o) || !DateTime.TryParse(Convert.ToString(o), Inv, DateTimeStyles.RoundtripKind, out last) || (Clock.UtcNow - last.ToUniversalTime()).TotalHours >= Cfg.AlRepeat;
            }).ToList();
            if (due.Count == 0) return;
            foreach (var m in due) sent[m[0]] = Clock.UtcNow.ToString("o", Inv);
            try { Guard.WriteAllTextAtomic(path, Json.Serialize(sent), new UTF8Encoding(false)); } catch { }
            string title = due.Count == 1 ? due[0][1] : string.Join(" · ", due.Select(m => m[1]));
            string text = string.Join("\n", due.Select(m => due.Count == 1 ? m[2] : m[1] + ": " + m[2]));
            Log.Warn("Riasztás: " + title + " – " + text.Replace("\n", " | "));
            // 4.3: a felület értesítési listájába is, a gazda értesítésétől függetlenül
            try { long t = NotificationCenter.Now; NotificationCenter.Add(ViewApp(appDir), due.Select(m => new Notification { T = t, Key = m[0], Title = m[1], Text = m[2] }).ToArray()); }
            catch (Exception ex) { Log.Warn("Az értesítési lista nem írható: " + ex.Message); }
            if (notify != null) notify(Langs.T("WStation – " + title, Cfg.Lang), Langs.T(text, Cfg.Lang));   // a Beállításokban választott nyelven
        }
    }
}
