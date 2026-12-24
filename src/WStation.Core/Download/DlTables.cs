#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    class FatalException : Exception
    {
        public int Code;
        public FatalException(string msg, int code) : base(msg) { Code = code; }
    }

    class BudgetException : Exception
    {
        public BudgetException(string msg) : base(msg) { }
    }

    class SaveException : Exception
    {
        public SaveException(string msg, Exception inner) : base(msg, inner) { }
    }

    static class Csv
    {
        public static List<List<string>> Parse(string text, char d)
        {
            var rows = new List<List<string>>();
            var row = new List<string>();
            var f = new StringBuilder();
            bool q = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (q)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { f.Append('"'); i++; }
                        else q = false;
                    }
                    else f.Append(c);
                }
                else if (c == '"') q = true;
                else if (c == d) { row.Add(f.ToString()); f.Clear(); }
                else if (c == '\r') { }
                else if (c == '\n') { row.Add(f.ToString()); f.Clear(); rows.Add(row); row = new List<string>(); }
                else f.Append(c);
            }
            if (f.Length > 0 || row.Count > 0) { row.Add(f.ToString()); rows.Add(row); }
            rows.RemoveAll(r => r.All(x => x.Trim().Length == 0));
            return rows;
        }

        public static string Esc(string s, char d)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOf(d) >= 0 || s.IndexOf('"') >= 0 || s.IndexOf('\n') >= 0 || s.IndexOf('\r') >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        public static char DetectDelimiter(string headerLine, char preferred)
        {
            char[] cands = { preferred, ';', ',', '\t' };
            char best = preferred;
            int bestCount = 0;
            foreach (char c in cands)
            {
                int n = headerLine.Count(x => x == c);
                if (n > bestCount) { best = c; bestCount = n; }
            }
            return best;
        }
    }

    // ------------------------------------------------------------------ CSV tábla (memóriában, kulcs szerint egyedi sorok)

    /// <summary>Kis tábla a memóriában, atomi cserével mentve (pillanatnyi állapot, napi összesítő). A részletes mérések: <see cref="ObservationStore"/>.</summary>
    class Table
    {
        public readonly string FilePath;
        public readonly string Name;
        readonly Func<Dictionary<string, string>, string> keyOf;
        readonly Comparison<Dictionary<string, string>> cmp;
        readonly string[] required;
        readonly string[] preferred;

        public List<string> Cols = new List<string>();
        readonly HashSet<string> colSet = new HashSet<string>();
        public Dictionary<string, Dictionary<string, string>> Rows = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        public bool Existed;
        public bool Dirty;
        public int Added, Updated;

        readonly DlLog Log; readonly DlConfig Cfg; readonly CancellationToken ct;

        public Table(DlLog log, DlConfig cfg, CancellationToken ct, string path, string name, string[] preferred, string[] required,
                     Func<Dictionary<string, string>, string> keyOf, Comparison<Dictionary<string, string>> cmp)
        {
            FilePath = path; Name = name; this.preferred = preferred; this.required = required; this.keyOf = keyOf; this.cmp = cmp; Log = log; Cfg = cfg; this.ct = ct;
        }

        void AddCol(string c)
        {
            if (colSet.Add(c)) Cols.Add(c);
        }

        public void Load()
        {
            string fn = Path.GetFileName(FilePath);
            if (!File.Exists(FilePath))
            {
                Existed = false;
                foreach (string c in preferred) AddCol(c);
                Log.Info(Name + ": " + fn + " még nem létezik, létrehozom.");
                return;
            }

            string text = null;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                        text = sr.ReadToEnd();
                    break;
                }
                catch (IOException ex)
                {
                    if (attempt >= 4)
                        throw new FatalException(Name + ": nem tudom beolvasni a(z) " + fn + " fájlt (" + ex.Message + "). Ha meg van nyitva más programban, zárd be.", 3);
                    Log.Warn(Name + ": " + fn + " nem olvasható (zárolva?), újrapróbálom...");
                    ct.WaitHandle.WaitOne(3000);
                }
            }

            text = text.TrimStart('﻿');
            if (text.Trim().Length == 0)
            {
                Existed = false;
                foreach (string c in preferred) AddCol(c);
                Dirty = true;
                Log.Warn(Name + ": " + fn + " üres, új fájlként kezelem.");
                return;
            }

            int nl = text.IndexOf('\n');
            string headerLine = nl >= 0 ? text.Substring(0, nl) : text;
            char d = Csv.DetectDelimiter(headerLine, Cfg.Delim);
            if (d != Cfg.Delim)
            {
                Log.Warn(Name + ": a fájl '" + (d == '\t' ? "tab" : d.ToString()) + "' elválasztót használ, mentéskor a beállított '" + Cfg.Delim + "' lesz.");
                Dirty = true;
            }
            var rows = Csv.Parse(text, d);
            var header = rows[0].Select(h => h.Trim()).ToList();

            var missing = required.Where(r => !header.Contains(r)).ToList();
            if (missing.Count > 0)
            {
                BackupBad("hiányzó oszlop(ok): " + string.Join(", ", missing));
                return;
            }

            foreach (string h in header) if (h.Length > 0) AddCol(h);
            int bad = 0;
            for (int i = 1; i < rows.Count; i++)
            {
                var r = rows[i];
                if (r.Count != header.Count) bad++;
                var row = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int j = 0; j < header.Count && j < r.Count; j++)
                    if (header[j].Length > 0) row[header[j]] = r[j];
                string key = keyOf(row);
                if (key == null) { bad++; continue; }
                if (Rows.ContainsKey(key)) Dirty = true; // duplikátum: mentéskor kiszűrődik
                Rows[key] = row;
            }
            if (bad > 0)
            {
                Log.Warn(Name + ": " + bad + " sor hibás vagy hiányos volt a fájlban (javítva / kihagyva).");
                Dirty = true;
            }
            Existed = true;
            Log.Info(Name + ": " + fn + " beolvasva, " + Rows.Count + " sor.");
        }

        void BackupBad(string why)
        {
            string bak = Path.Combine(Path.GetDirectoryName(FilePath),
                Path.GetFileNameWithoutExtension(FilePath) + "_hibas_" + Clock.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + Path.GetExtension(FilePath));
            try { Guard.Move(FilePath, bak); }
            catch (Exception ex)
            {
                throw new FatalException(Name + ": a fájl nem felismerhető formátumú (" + why + "), és át sem tudom nevezni (" + ex.Message + "). Zárd be, ha nyitva van.", 3);
            }
            Log.Warn(Name + ": a fájl nem felismerhető formátumú (" + why + "). Félretettem ezen a néven: " + Path.GetFileName(bak) + " és újat kezdek.");
            Existed = false;
            Rows.Clear(); Cols.Clear(); colSet.Clear();
            foreach (string c in preferred) AddCol(c);
        }

        public void Merge(List<KeyValuePair<string, string>> rec)
        {
            var row = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in rec)
            {
                row[kv.Key] = kv.Value;
                AddCol(kv.Key);
            }
            string key = keyOf(row);
            if (key == null) return;
            Dictionary<string, string> old;
            if (Rows.TryGetValue(key, out old))
            {
                bool same = row.Count == old.Count && row.All(kv => { string v; return old.TryGetValue(kv.Key, out v) && v == kv.Value; });
                if (same) return;
                // a régi sor olyan mezőit, amik az új válaszban nincsenek, megtartjuk
                foreach (var kv in old) if (!row.ContainsKey(kv.Key)) row[kv.Key] = kv.Value;
                Updated++;
            }
            else Added++;
            Rows[key] = row;
            Dirty = true;
        }

        // csak a legutóbbi max sor marad (a pillanatnyi állapotból a Megjelenítő csak a legfrissebbet használja)
        public void KeepLatest(int max)
        {
            if (Rows.Count <= max) return;
            var list = Rows.ToList();
            list.Sort((a, b) => cmp(a.Value, b.Value));
            foreach (var kv in list.Take(list.Count - max)) Rows.Remove(kv.Key);
            Dirty = true;
        }

        public void Save()
        {
            if (!Dirty) return;
            var list = Rows.Values.ToList();
            list.Sort(cmp);
            var sb = new StringBuilder();
            sb.Append(string.Join(Cfg.Delim.ToString(), Cols.Select(c => Csv.Esc(c, Cfg.Delim)))).Append("\r\n");
            foreach (var r in list)
            {
                for (int i = 0; i < Cols.Count; i++)
                {
                    if (i > 0) sb.Append(Cfg.Delim);
                    string v;
                    if (r.TryGetValue(Cols[i], out v)) sb.Append(Csv.Esc(v, Cfg.Delim));
                }
                sb.Append("\r\n");
            }

            // Előbb ideiglenes fájlba írunk, majd egy lépésben cseréljük: így áramszünet
            // vagy hiba esetén sem sérül a meglévő adatbázis.
            string tmp = FilePath + ".tmp";
            Guard.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(true));
            Exception last = null;
            for (int attempt = 1; attempt <= 6; attempt++)
            {
                try
                {
                    Guard.ReplaceOnce(tmp, FilePath);
                    Dirty = false;
                    Existed = true;
                    return;
                }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                    last = ex;
                    if (attempt == 1)
                        Log.Warn(Name + ": " + Path.GetFileName(FilePath) + " nem írható (meg van nyitva Excelben?). Zárd be, 30 másodpercig újrapróbálom...");
                    if (ct.IsCancellationRequested) break;
                    ct.WaitHandle.WaitOne(5000);
                }
            }
            try { Guard.Delete(tmp); } catch { }
            throw new SaveException(Name + ": nem sikerült menteni: " + Path.GetFileName(FilePath) + " (" + last.Message + ")", last);
        }
    }

    // ------------------------------------------------------------------ Állapot / lekérdezési napló (JSON)

    class StationState
    {
        public SortedDictionary<string, string> Days = new SortedDictionary<string, string>(StringComparer.Ordinal);
        public DateTime? LastRecentUtc, LastDailyUtc, LastSuccessUtc;
        public int? TzOffsetMin;
        public string LastObsLocal;
    }

    class State
    {
        public string FilePath;
        public Dictionary<string, StationState> Stations = new Dictionary<string, StationState>(StringComparer.OrdinalIgnoreCase);
        public string CallDay = "";
        public int CallCount;
        public List<object> Runs = new List<object>();

        public static State Load(DlLog Log, string path)
        {
            var st = new State { FilePath = path };
            if (!File.Exists(path))
            {
                Log.Info("Nincs korábbi lekérdezési állapotfájl (" + Path.GetFileName(path) + ") - első futás, vagy törölték.");
                return st;
            }
            try
            {
                var root = (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8));
                st.CallDay = Convert.ToString(Get(root, "apiCallDay")) ?? "";
                st.CallCount = Convert.ToInt32(Get(root, "apiCallCount") ?? 0);
                var runs = Get(root, "runs") as object[];
                if (runs != null) st.Runs = runs.ToList();
                var stations = Get(root, "stations") as Dictionary<string, object>;
                if (stations != null)
                {
                    foreach (var kv in stations)
                    {
                        var s = (Dictionary<string, object>)kv.Value;
                        var ss = new StationState();
                        var days = Get(s, "days") as Dictionary<string, object>;
                        if (days != null) foreach (var dk in days) ss.Days[dk.Key] = Convert.ToString(dk.Value);
                        ss.LastRecentUtc = Dt(Get(s, "lastRecentUtc"));
                        ss.LastDailyUtc = Dt(Get(s, "lastDailyUtc"));
                        ss.LastSuccessUtc = Dt(Get(s, "lastSuccessUtc"));
                        ss.LastObsLocal = Get(s, "lastObsLocal") as string;
                        object tz = Get(s, "tzOffsetMin");
                        if (tz != null) ss.TzOffsetMin = Convert.ToInt32(tz);
                        st.Stations[kv.Key] = ss;
                    }
                }
                Log.Info("Lekérdezési állapot beolvasva (" + st.Runs.Count + " korábbi futás nyilvántartva).");
            }
            catch (Exception ex)
            {
                string bak = path + ".hibas_" + Clock.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                try { Guard.Move(path, bak); } catch { }
                Log.Warn("Az állapotfájl sérült (" + ex.Message + "), félretettem: " + Path.GetFileName(bak) + ". A CSV alapján újraépítem.");
                st = new State { FilePath = path };
            }
            return st;
        }

        static object Get(Dictionary<string, object> d, string k)
        {
            object v;
            return d.TryGetValue(k, out v) ? v : null;
        }

        static DateTime? Dt(object o)
        {
            DateTime t;
            var s = o as string;
            if (s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out t)) return t.ToUniversalTime();
            return null;
        }

        static string Iso(DateTime? t)
        {
            return t.HasValue ? t.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : null;
        }

        public StationState Station(string id, out bool isNew)
        {
            StationState s;
            isNew = !Stations.TryGetValue(id, out s);
            if (isNew) { s = new StationState(); Stations[id] = s; }
            return s;
        }

        public void CountCall()
        {
            string today = Clock.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (CallDay != today) { CallDay = today; CallCount = 0; }
            CallCount++;
        }

        public int CallsToday()
        {
            return CallDay == Clock.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ? CallCount : 0;
        }

        public void Save()
        {
            var stations = new Dictionary<string, object>();
            foreach (var kv in Stations)
            {
                var s = kv.Value;
                stations[kv.Key] = new Dictionary<string, object>
                {
                    { "lastSuccessUtc", Iso(s.LastSuccessUtc) },
                    { "lastRecentUtc", Iso(s.LastRecentUtc) },
                    { "lastDailyUtc", Iso(s.LastDailyUtc) },
                    { "lastObsLocal", s.LastObsLocal },
                    { "tzOffsetMin", s.TzOffsetMin },
                    { "days", s.Days.ToDictionary(x => x.Key, x => (object)x.Value) }
                };
            }
            while (Runs.Count > 200) Runs.RemoveAt(0);
            var root = new Dictionary<string, object>
            {
                { "info", "A Letolto program allapotfajlja. Ha torlod, a CSV alapjan ujraepul." },
                { "apiCallDay", CallDay },
                { "apiCallCount", CallCount },
                { "stations", stations },
                { "runs", Runs }
            };
            string tmp = FilePath + ".tmp";
            Guard.WriteAllText(tmp, PrettyJson(Json.Serialize(root)), new UTF8Encoding(false));
            // újrapróbálással, végül másolással (2.2.8 – eddig az első sikertelen csere az egész futást leállította; 3.3: Guard.ReplaceRetry)
            try { Guard.ReplaceRetry(tmp, FilePath); }
            catch (Exception ex)
            {
                if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                throw new SaveException("Az állapotfájl (" + Path.GetFileName(FilePath) + ") most nem írható (" + ex.Message + "); a következő mentés pótolja.", ex);
            }
        }

        static string PrettyJson(string json)
        {
            var sb = new StringBuilder();
            int ind = 0;
            bool q = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (q)
                {
                    sb.Append(c);
                    if (c == '\\') { sb.Append(json[++i]); }
                    else if (c == '"') q = false;
                    continue;
                }
                switch (c)
                {
                    case '"': q = true; sb.Append(c); break;
                    case '{':
                    case '[': sb.Append(c).Append('\n').Append(' ', ++ind * 2); break;
                    case '}':
                    case ']': sb.Append('\n').Append(' ', --ind * 2).Append(c); break;
                    case ',': sb.Append(c).Append('\n').Append(' ', ind * 2); break;
                    case ':': sb.Append(": "); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
