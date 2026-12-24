#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core
{
    // A felület beállításai (téma, fülek, heti kártyák stb.) – appdata_megjelenítő\felulet.json
    static class UiSettings
    {
        static readonly object Lock = new object();
        // 4.1: szerepenként külön fájl – a néző témaváltása nem írja át az adminét
        static string PathOf(Role role) { return Path.Combine(AppState.L.App, role == Role.Nezo ? "felulet_nezo.json" : "felulet.json"); }

        public static string Handle(string method, string body, Role role, out int status)
        {
            status = 200;
            string FilePath = PathOf(role);
            lock (Lock)
            {
                if (method == "POST")
                {
                    try { Json.DeserializeObject(body ?? ""); }
                    catch { status = 400; return "{\"error\":\"érvénytelen JSON\"}"; }
                    Guard.CreateDirectory(AppState.L.App);
                    string tmp = FilePath + ".tmp";
                    Guard.WriteAllText(tmp, body, new UTF8Encoding(false));
                    Guard.ReplaceRetry(tmp, FilePath);
                    return "{\"ok\":true}";
                }
                try
                {
                    if (File.Exists(FilePath))
                    {
                        string t = File.ReadAllText(FilePath, Encoding.UTF8);
                        Json.DeserializeObject(t);
                        return t;
                    }
                }
                catch (Exception ex) { AppState.Log("A felulet.json sérült, alapértékekkel indulok: " + ex.Message); }
                return "{}";
            }
        }

        // a felület nyelve (az exporthoz)
        public static string Lang(Role role)
        {
            try
            {
                int st;
                var d = Json.DeserializeObject(Handle("GET", null, role, out st)) as System.Collections.Generic.Dictionary<string, object>;
                object v;
                if (d != null && d.TryGetValue("lang", out v) && v != null && Langs.Exists(Convert.ToString(v))) return Convert.ToString(v);
            }
            catch { }
            return "hu";
        }

        // a választott mértékegységek (units.temp/rain/wind/pres) – az exporthoz
        public static string Unit(string key, string def, Role role)
        {
            try
            {
                int st;
                var d = Json.DeserializeObject(Handle("GET", null, role, out st)) as System.Collections.Generic.Dictionary<string, object>;
                object u;
                if (d != null && d.TryGetValue("units", out u) && u is System.Collections.Generic.Dictionary<string, object>)
                {
                    object v;
                    if (((System.Collections.Generic.Dictionary<string, object>)u).TryGetValue(key, out v) && v != null) return Convert.ToString(v);
                }
                if (key == "wind" && d != null && d.ContainsKey("windUnit")) return Convert.ToString(d["windUnit"]);
            }
            catch { }
            return def;
        }

        // ---- 2.3: munkaterületek

        /// <summary>A munkaterület felületi beállításai; <c>null</c>, ha a fájl sérült, üres szótár, ha még nincs.</summary>
        static Dictionary<string, object> Load(Role role)
        {
            string FilePath = PathOf(role);
            if (!File.Exists(FilePath)) return new Dictionary<string, object>();
            try { return Json.DeserializeObject(File.ReadAllText(FilePath, Encoding.UTF8)) as Dictionary<string, object>; }
            catch (Exception ex) { AppState.Log("A felulet.json nem olvasható: " + ex.Message); return null; }
        }

        static void Save(Dictionary<string, object> d, Role role)
        {
            int st;
            Handle("POST", Json.Serialize(d), role, out st);
        }

        /// <summary>A legutóbb választott munkaterület azonosítója (az ALAP munkaterület környezetében hívandó), vagy <c>null</c>.</summary>
        public static string SavedWorkspace(Role role = Role.Admin)
        {
            lock (Lock)
            {
                var d = Load(role); object v;
                return d != null && d.TryGetValue("workspace", out v) ? v as string : null;
            }
        }

        /// <summary>A választás mentése az alap munkaterület felületi beállításai közé (a többi beállítás érintetlen). Sérült fájlt nem ír felül: <c>false</c>.</summary>
        public static bool SaveWorkspace(string id, Role role = Role.Admin)
        {
            lock (Lock)
            {
                var d = Load(role); object v;
                if (d == null) return false;
                if (d.TryGetValue("workspace", out v) && v as string == id) return true;
                d["workspace"] = id;
                Save(d, role);
                return true;
            }
        }

        /// <summary>Az új munkaterület kezdő felületi beállításai: a mostani (alap) nyelve, mértékegységei és témája – más nem.</summary>
        public static Dictionary<string, object> SeedForNew()
        {
            Dictionary<string, object> d;
            lock (Lock) d = Load(Role.Admin) ?? new Dictionary<string, object>();
            var res = new Dictionary<string, object>();
            object v;
            foreach (var k in new[] { "lang", "theme" }) if (d.TryGetValue(k, out v) && v is string) res[k] = v;
            // a legkisebb betűméret olvashatósági beállítás (szám; 0 = alap)
            if (d.TryGetValue("minFont", out v) && (v is int || v is long || v is decimal || v is double)) res["minFont"] = v;
            var units = d.TryGetValue("units", out v) && v is Dictionary<string, object> ? new Dictionary<string, object>((Dictionary<string, object>)v) : new Dictionary<string, object>();
            if (!units.ContainsKey("wind"))
            {
                // a 2.x régi helyei: felulet.json windUnit, ill. megjelenito.ini SzelMertekegyseg
                if (d.TryGetValue("windUnit", out v) && v is string) units["wind"] = v;
                else if (AppState.S.WindUnit == "csomo") units["wind"] = "kn";
                else if (AppState.S.WindUnit == "beaufort") units["wind"] = "bft";
            }
            if (units.Count > 0) res["units"] = units;
            return res;
        }

        /// <summary>A kezdő beállítások kiírása az új (belépett) munkaterületbe.</summary>
        public static void WriteSeed(Dictionary<string, object> seed) { if (seed.Count > 0) lock (Lock) Save(seed, Role.Admin); }
    }

    // Egyszerű Excel-export: napi összesítő CSV a felület nyelvén és számformátumával (9.9)
    static class Export
    {
        static readonly NumFmt Hu = NumFmt.Hu;

        public static string FileName()
        {
            return "idojaras_napi_osszesito_" + Clock.Now.ToString("yyyy-MM-dd") + ".csv";
        }

        // 2.1: a kivitel nyelve (számformátum, égtájak) a kérés paramétere, nem statikus állapot (PLAN-3.0 6.2 leltár) –
        // a 2.x statikus Ci/Dirs mezői helyett a SetLang kimenete, amit a DailyCsv helyi N/Dir függvényei használnak
        static string N(NumFmt Ci, double v, int dec)
        {
            return double.IsNaN(v) ? "" : Ci.Format(Math.Round(v, dec), dec > 0 ? "0." + new string('0', dec) : "0");
        }

        static string Dir(string[] Dirs, double deg)
        {
            if (double.IsNaN(deg)) return "";
            return Dirs[(int)Math.Round(((deg % 360) + 360) % 360 / 22.5) % 16];
        }

        // a nyelv számformátuma és égtájai; tizedesvesszőnél „;”, tizedespontnál „,” az elválasztó (ahogy az adott nyelvű Excel várja)
        static string SetLang(string lang, out NumFmt Ci, out string[] Dirs)
        {
            Ci = Hu;
            Dirs = new[] { "É", "ÉÉK", "ÉK", "KÉK", "K", "KDK", "DK", "DDK", "D", "DDNy", "DNy", "NyDNy", "Ny", "NyÉNy", "ÉNy", "ÉÉNy" };
            var m = Langs.Meta(lang);
            if (m != null)
            {
                object l, dirs;
                if (m.TryGetValue("locale", out l)) { try { Ci = NumFmt.For(lang); } catch { Ci = Hu; } }
                if (m.TryGetValue("dirs", out dirs) && dirs is object[] && ((object[])dirs).Length == 16) Dirs = ((object[])dirs).Select(x => Convert.ToString(x)).ToArray();
            }
            return Ci.Dec == "," ? ";" : ",";
        }

        public static string DailyCsv(Dataset ds, bool raw = false, Role role = Role.Admin)
        {
            var sb = new StringBuilder();
            if (ds == null) return "";
            string lang = UiSettings.Lang(role), sep = SetLang(lang, out NumFmt Ci, out string[] Dirs);
            string N(double v, int dec) => Export.N(Ci, v, dec);
            string Dir(double deg) => Export.Dir(Dirs, deg);
            Func<string, string> L = h => Langs.T(h, lang);
            // a felületen választott mértékegységekben (belül minden metrikus)
            bool f = UiSettings.Unit("temp", "C", role) == "F", inch = UiSettings.Unit("rain", "mm", role) == "in", inHg = UiSettings.Unit("pres", "hPa", role) == "inHg";
            string wu = UiSettings.Unit("wind", "kmh", role);
            string tl = f ? "°F" : "°C", rl = inch ? "in" : "mm", pl = inHg ? "inHg" : "hPa";
            string wl = wu == "kn" ? L("csomó") : wu == "ms" ? "m/s" : wu == "mph" ? "mph" : wu == "bft" ? "Bft" : "km/h";
            Func<double, double> T = c => f ? c * 9 / 5 + 32 : c;
            Func<double, double> TD = c => f ? c * 9 / 5 : c;
            Func<double, double> R = mm => inch ? mm / 25.4 : mm;
            Func<double, double> P = h => inHg ? h * 0.02953 : h;
            Func<double, double> W = k => double.IsNaN(k) ? k : wu == "kn" ? k / 1.852 : wu == "ms" ? k / 3.6 : wu == "mph" ? k / 1.609344 : wu == "bft" ? Math.Min(12, Math.Pow(Math.Max(0, k / 3.6) / 0.836, 2.0 / 3)) : k;
            int rd = inch ? 1 : 0, pd = inHg ? 2 : 1, wd = wu == "bft" ? 2 : 1;
            string[] head =
            {
                "Dátum", "Hét napja", "Lefedettség (%)", "Mérések", "Min. hőmérséklet (" + tl + ")", "Min. időpont", "Max. hőmérséklet (" + tl + ")", "Max. időpont",
                "Átlaghőmérséklet (" + tl + ")", "Hőingás (" + tl + ")", "Átl. harmatpont (" + tl + ")", "Min. pára (%)", "Max. pára (%)", "Átl. pára (%)",
                "Min. légnyomás (" + pl + ")", "Max. légnyomás (" + pl + ")", "Átl. légnyomás (" + pl + ")", "Átlagszél (" + wl + ")", "Max. szél (" + wl + ")", "Max. lökés (" + wl + ")",
                "Lökés időpontja", "Uralkodó szélirány", "Szélirány (°)", "Csapadék (" + rl + ")", "Max. intenzitás (" + rl + "/h)", "Napsütéses órák (h)",
                "Napenergia (kWh/m²)", "Max. napsugárzás (W/m²)", "Max. UV"
            };
            sb.Append(string.Join(sep, head.Select(h => L(h)))).Append("\r\n");
            Func<long, string> time = t => t == 0 ? "" : Tz.Local(t).ToString("HH:mm");
            // alapból a tisztított adat (a gyanús mérések nélkül), kérésre a nyers
            foreach (var d in raw ? ds.DaysRaw : ds.Days)
            {
                var row = new[]
                {
                    d.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Ci.DayName(d.Date.DayOfWeek), N(d.Coverage * 100, 0), d.Count.ToString(),
                    N(T(d.Tmin), 1), time(d.TminT), N(T(d.Tmax), 1), time(d.TmaxT), N(T(d.Tavg), 1), N(TD(d.Tmax - d.Tmin), 1), N(T(d.DewAvg), 1),
                    N(d.HumMin, 0), N(d.HumMax, 0), N(d.HumAvg, 0), N(P(d.PresMin), pd), N(P(d.PresMax), pd), N(P(d.PresAvg), pd),
                    N(W(d.WindAvg), wd), N(W(d.WindMax), 1), N(W(d.GustMax), 1), time(d.GustMaxT), Dir(d.WindDir), N(d.WindDir, 0),
                    N(R(d.Rain), 2 + rd), N(R(d.RainRateMax), 1 + rd), N(d.SunHours, 1), N(d.Energy, 2), N(d.SolarMax, 0), N(d.UvMax, 0)
                };
                sb.Append(string.Join(sep, row)).Append("\r\n");
            }
            return sb.ToString();
        }

        // ablakos módban mentés-párbeszédablakkal; böngészős módban a felület letöltésként kéri le
        public static string SaveWithDialog(Dataset ds, bool raw = false)
        {
            var win = Host.Desktop;   // 1.5: a párbeszédablak a gazdától
            if (win == null || !win.HasWindow) return "{\"download\":true}";
            string csv = DailyCsv(ds, raw);
            string saved = null, error = null;
            string fn = win.SaveFileDialog("Napi összesítő mentése (Excelhez)", "CSV (Excel) (*.csv)|*.csv", FileName(),
                                           Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            if (fn != null)
            {
                try { File.WriteAllText(fn, csv, new UTF8Encoding(true)); saved = fn; } // kivétel: a felhasználó maga választotta a helyet
                catch (Exception ex) { error = ex.Message; }
            }
            var w = new JW().Obj();
            if (saved != null) w.P("saved", true).P("path", saved).P("rows", ds.Days.Count);
            else if (error != null) w.P("saved", false).P("error", "A fájl nem menthető: " + error);
            else w.P("saved", false).P("cancelled", true);
            return w.End().ToString();
        }
    }
}
