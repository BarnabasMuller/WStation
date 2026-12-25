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
    /// <summary>A letöltés beállításai egy munkaterület <c>beallitasok.ini</c>-jéből (3.2; a 2.x statikus Cfg-je példányként).</summary>
    sealed class DlConfig
    {
        readonly DlLog Log;
        public DlConfig(DlLog log) { Log = log; }
        /// <summary>A program nyelve (Nyelv=).</summary>
        public string Lang = "hu";

        const string AppDirNameForMsg = "appdata_letöltő";
        public string ApiKey = "";
        public string StationId = "";
        public string Units = "m";
        public int BackfillDays = 30;
        public DateTime? StartDate;
        public int MaxCallsPerRun = 300;
        public int DailyCallLimit = 1450;
        public int CallDelayMs = 2100;
        public int MinMinutesBetweenRecent = 5;
        public bool SaveCurrent = true;
        public bool SaveDailySummary = true;
        public char Delim = ';';
        public string Dec = ",";
        public bool WaitAtEnd = true;
        public string ApiBaseUrl = "https://api.weather.com";
        public int BackupDays = 7;
        public int BackupKeep = 8;
        public bool AlFrost = true, AlPres = true, AlWind = true, AlRain = true, AlHeat = true, AlNoData = false;
        public double FrostT = 1, PresDrop = 4, GustT = 60, RainT = 30, HeatT = 33;
        public int AlRepeat = 6, NoDataH = 3, QuietFrom = 22, QuietTo = 7;

        const string Template =
@"# =====================================================================
#  Weather Underground PWS letöltő - beállítások
#  A '#' kezdetű sorok megjegyzések. Formátum: Kulcs=Érték
# =====================================================================

# Az API kulcsod. Itt találod / generálod:
#   https://www.wunderground.com/member/api-keys
ApiKey=

# Az időjárás-állomás azonosítója (pl. IBUDAP123)
StationId=

# Mértékegység: a mérések mindig metrikusan (°C, km/h, mm, hPa) töltődnek le;
# a kijelzés egységét a Megjelenítő Beállítások › Mértékegységek részében lehet állítani.
Units=m

# Első futáskor (és ha hiány van) hány napra visszamenőleg töltse le
# a legrészletesebb (kb. 5 perces) méréseket.
BackfillDays=30

# Opcionális kezdő dátum (ÉÉÉÉ-HH-NN). Ha meg van adva, felülírja a BackfillDays-t.
# Pl. az állomás üzembe helyezésének napja, ha mindent le akarsz tölteni.
StartDate=

# Egy futás alatt legfeljebb ennyi API hívás (a többit a következő futás pótolja)
MaxCallsPerRun=300

# A Weather Underground limitje 1500 hívás/nap. Ennél ne legyen nagyobb.
DailyCallLimit=1450

# Két hívás közti szünet ezredmásodpercben (a limit 30 hívás/perc)
CallDelayMs=2100

# A pillanatnyi és 24 órás lekérdezést legfeljebb ennyi percenként futtatja
# (az állomások kb. 5 percenként frissítenek, gyakrabban nincs értelme)
MinMinutesBetweenRecent=5

# Mentse-e külön fájlba a pillanatnyi állapotot és a napi összesítőket
SaveCurrent=true
SaveDailySummary=true

# CSV formátum. Magyar Excelhez: elválasztó ; és tizedesjel ,
# (tabulátorhoz írd: tab)
CsvDelimiter=;
DecimalSeparator=,

# Futás végén várjon-e Enter lenyomására (ütemezett futásnál add meg a --nowait kapcsolót)
WaitAtEnd=true

# Az API címe (normál esetben ne módosítsd)
ApiBaseUrl=https://api.weather.com

# Automatikus biztonsági mentés (zip) a data mappáról és a beállításokról
# az appdata_letöltő\mentesek mappába. Hány naponta (0 = soha), és hányat tartson meg.
MentesNaponta=7
MentesekSzama=8
# A Letöltő üzeneteinek és riasztásainak nyelve (hu, en, de, es …; a Megjelenítő Beállítások › Nyelv állítja)
Nyelv=hu

# --- Riasztások (Windows-értesítés minden futáskor, ütemezve is) ---
# Fagyveszély: a hőmérséklet legfeljebb ennyi °C
RiasztasFagy=true
FagyHatar=1
# Gyors nyomásesés: legalább ennyi hPa 3 óra alatt
RiasztasNyomas=true
NyomasEses3h=4
# Erős szél: széllökés legalább ennyi km/h az utolsó órában
RiasztasSzel=true
LokesHatar=60
# Felhőszakadás: csapadékintenzitás legalább ennyi mm/h
RiasztasEso=true
EsoIntenzitas=30
# Hőség: a hőmérséklet legalább ennyi °C
RiasztasHoseg=true
HosegHatar=33
# Ugyanarra az eseményre legfeljebb ennyi óránként szól; csendes órák (ekkor nem szól)
RiasztasIsmetlesOra=6
CsendesTol=22
CsendesIg=7

# --- Felhőzet-ellenőrzés (opcionális) ---
# A legközelebbi repülőtér METAR-jelentései (NOAA Aviation Weather Center, ingyenes, kulcs nélkül),
# csak a Megjelenítő felhőzet-becslésének ellenőrzéséhez. Kikapcsolva (vagy internet nélkül) semmi nem áll le.
MetarEllenorzes=false
MetarKod=LHBP
";

        /// <param name="ask">Hiányzó kulcsnál / állomásnál ezzel kérdez; null: nem kérdez, a hiány 1-es kódú hiba.</param>
        public void Load(string path, Func<string, string> ask)
        {
            if (!File.Exists(path))
            {
                Guard.WriteAllTextAtomic(path, Template.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(true));
                Log.Info("A beállításfájl nem létezett, létrehoztam: " + Path.GetFileName(path));
            }
            else
            {
                try
                {
                    var added = IniMerge.Merge(path, Template);
                    if (added.Count > 0) Log.Info("Új beállítások kerültek a beállításfájlba: " + string.Join(", ", added));
                }
                catch (Exception ex) { Log.Warn("A beállításfájl nem bővíthető: " + ex.Message); }
            }

            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) { Log.Warn("Értelmezhetetlen sor a beállításokban, kihagyom: " + line); continue; }
                d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }

            ApiKey = Str(d, "ApiKey", "");
            StationId = Str(d, "StationId", "").ToUpperInvariant();
            // A Megjelenítő minden számítása metrikus adatot vár (ET₀, FWI, rekordok, riasztási küszöbök): más egység a CSV-t elrontaná.
            string units = Str(d, "Units", "m").ToLowerInvariant();
            if (units != "m") Log.Warn("A beallitasok.ini Units=" + units + " értéke már nem támogatott: a letöltés metrikus (m), a kijelzés egysége a Megjelenítőben állítható.");
            Units = "m";
            BackfillDays = Int(d, "BackfillDays", 30, 0, 36500);
            MaxCallsPerRun = Int(d, "MaxCallsPerRun", 300, 1, 100000);
            DailyCallLimit = Int(d, "DailyCallLimit", 1450, 1, 100000);
            CallDelayMs = Int(d, "CallDelayMs", 2100, 0, 600000);
            MinMinutesBetweenRecent = Int(d, "MinMinutesBetweenRecent", 5, 0, 1440);
            SaveCurrent = Bool(d, "SaveCurrent", true);
            SaveDailySummary = Bool(d, "SaveDailySummary", true);
            WaitAtEnd = Bool(d, "WaitAtEnd", true);
            ApiBaseUrl = Str(d, "ApiBaseUrl", "https://api.weather.com").TrimEnd('/');
            // az API-kulcs csak a Weather Company HTTPS-címére mehet (2.2.7.1): más (pl. http:// vagy idegen gép) nem
            if (!System.Text.RegularExpressions.Regex.IsMatch(ApiBaseUrl, @"^https://([a-z0-9-]+\.)*weather\.com(/[^\s?#]*)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                Log.Warn("Az ApiBaseUrl csak https://…weather.com cím lehet (" + ApiBaseUrl + "), az alapértéket használom.");
                ApiBaseUrl = "https://api.weather.com";
            }
            BackupDays = Int(d, "MentesNaponta", 7, 0, 365);
            AlFrost = Bool(d, "RiasztasFagy", true); AlPres = Bool(d, "RiasztasNyomas", true); AlWind = Bool(d, "RiasztasSzel", true);
            AlRain = Bool(d, "RiasztasEso", true); AlHeat = Bool(d, "RiasztasHoseg", true);
            FrostT = Dbl(d, "FagyHatar", 1); PresDrop = Dbl(d, "NyomasEses3h", 4); GustT = Dbl(d, "LokesHatar", 60); RainT = Dbl(d, "EsoIntenzitas", 30); HeatT = Dbl(d, "HosegHatar", 33);
            AlNoData = Bool(d, "RiasztasNincsAdat", false); NoDataH = Int(d, "NincsAdatOra", 3, 2, 168);   // 5.5; a beállításfájl sablonjában nincs benne
            AlRepeat = Int(d, "RiasztasIsmetlesOra", 6, 1, 168); QuietFrom = Int(d, "CsendesTol", 22, 0, 24); QuietTo = Int(d, "CsendesIg", 7, 0, 24);
            // legfeljebb 52 mentés (heti mentésnél egy év); egy korábban nagyobbra állított érték 52-re csökken (2.2.7.2)
            BackupKeep = Math.Min(52, Int(d, "MentesekSzama", 8, 1, 1000));
            string nyelv = Str(d, "Nyelv", "hu").Trim();
            Lang = Log.Lang = nyelv == "hu" || Langs.Exists(nyelv) ? nyelv : "hu";

            string delim = Str(d, "CsvDelimiter", ";");
            if (delim.Equals("tab", StringComparison.OrdinalIgnoreCase) || delim == "\\t") Delim = '\t';
            else if (delim.Length == 1) Delim = delim[0];
            else { Log.Warn("Érvénytelen CsvDelimiter (" + delim + "), ';' karaktert használok."); Delim = ';'; }

            Dec = Str(d, "DecimalSeparator", ",");
            if (Dec != "," && Dec != ".") { Log.Warn("Érvénytelen DecimalSeparator, ',' karaktert használok."); Dec = ","; }
            if (Dec[0] == Delim)
            {
                Log.Warn("A tizedesjel és a CSV elválasztó ugyanaz (" + Dec + "), ezért tizedespontot használok.");
                Dec = ".";
            }

            string sd = Str(d, "StartDate", "");
            StartDate = null;
            if (sd.Length > 0)
            {
                DateTime t;
                if (DateTime.TryParseExact(sd, new[] { "yyyy-MM-dd", "yyyyMMdd", "yyyy.MM.dd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                    StartDate = t.Date;
                else
                    Log.Warn("Érvénytelen StartDate (" + sd + "), figyelmen kívül hagyom. Formátum: ÉÉÉÉ-HH-NN");
            }

            // Hiányzó kötelező adatok: interaktív futásnál megkérdezzük és elmentjük
            if (ApiKey.Length == 0 && ask != null)
            {
                ApiKey = ask("Add meg a Weather Underground API kulcsot: ");
                if (ApiKey.Length > 0) SetValue(path, "ApiKey", ApiKey);
            }
            if (StationId.Length == 0 && ask != null)
            {
                StationId = ask("Add meg az állomás azonosítóját (pl. IBUDAP123): ").ToUpperInvariant();
                if (StationId.Length > 0) SetValue(path, "StationId", StationId);
            }
            if (ApiKey.Length == 0 || StationId.Length == 0)
                throw new FatalException("Hiányzik az ApiKey vagy a StationId. Töltsd ki az " + AppDirNameForMsg + "\\" + Path.GetFileName(path) + " fájlban (vagy indítsd el a Letöltőt dupla kattintással), majd indítsd újra a programot.", 1);
            foreach (char c in StationId)
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-')
                    throw new FatalException("Érvénytelen állomásazonosító: " + StationId, 1);
            Log.Hide(ApiKey);
            if (ApiKey.Length != 32)
                Log.Warn("Az API kulcs hossza szokatlan (" + ApiKey.Length + " karakter, általában 32). Ellenőrizd, ha hibát kapsz.");
        }

        void SetValue(string path, string key, string value)
        {
            Guard.Locked(path, () => SetValueUnlocked(path, key, value));   // a Megjelenítő is írhatja (15.3)
            Log.Info(key + " elmentve a beállításfájlba.");
        }
        static void SetValueUnlocked(string path, string key, string value)
        {
            var lines = ReadLines(path).ToList();
            bool found = false;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].TrimStart().StartsWith(key + "=", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = Guard.IniLine(key, value);
                    found = true;
                    break;
                }
            }
            if (!found) lines.Add(Guard.IniLine(key, value));
            Guard.WriteAllLinesAtomic(path, lines, new UTF8Encoding(true));
        }

        static IEnumerable<string> ReadLines(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs, Encoding.UTF8, true))
            {
                var res = new List<string>();
                string l;
                while ((l = sr.ReadLine()) != null) res.Add(l);
                return res;
            }
        }

        static string Str(Dictionary<string, string> d, string k, string def)
        {
            string v;
            return d.TryGetValue(k, out v) && v != null ? v : def;
        }

        int Int(Dictionary<string, string> d, string k, int def, int min, int max)
        {
            string v;
            if (!d.TryGetValue(k, out v) || v.Length == 0) return def;
            int r;
            if (!int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out r) || r < min || r > max)
            {
                Log.Warn("Érvénytelen érték: " + k + "=" + v + " (megengedett: " + min + ".." + max + "), az alapértéket használom: " + def);
                return def;
            }
            return r;
        }

        static double Dbl(Dictionary<string, string> d, string k, double def)
        {
            string v; double r;
            if (d.TryGetValue(k, out v) && double.TryParse(v.Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out r)) return r;
            return def;
        }

        bool Bool(Dictionary<string, string> d, string k, bool def)
        {
            string v;
            if (!d.TryGetValue(k, out v) || v.Length == 0) return def;
            v = v.ToLowerInvariant();
            if (v == "true" || v == "1" || v == "igen" || v == "yes") return true;
            if (v == "false" || v == "0" || v == "nem" || v == "no") return false;
            Log.Warn("Érvénytelen érték: " + k + "=" + v + " (true/false), az alapértéket használom.");
            return def;
        }
    }
}
