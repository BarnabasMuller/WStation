#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>Egy értesítés (PLAN-3.0 8.5). A szövege magyar; a felület a saját nyelvén mutatja.</summary>
    sealed class Notification
    {
        /// <summary>Epoch, ezredmásodperc.</summary>
        public long T;
        /// <summary>Mi váltotta ki (<c>fagy</c>, <c>szel</c>…); <c>Severity</c>: <c>info</c>, <c>figyelem</c>, <c>hiba</c>.</summary>
        public string Key, Severity = "figyelem", Title, Text;
    }

    /// <summary>
    /// Az értesítések listája a felületnek (8.5 „InApp”): munkaterületenként <c>appdata_megjelenítő\ertesitesek.json</c>, a legutóbbi 200. A Letöltő.exe és a
    /// Megjelenítő is írja (fájlzár alatt). Csak az értesítés helye: a szabályok, a csendes órák és az ismétlésvédelem a riasztásoké (<c>DlAlerts</c>).
    /// </summary>
    static class NotificationCenter
    {
        public const string FileName = "ertesitesek.json";
        const string SeenName = "ertesitesek_olvasva.json";
        public const int Keep = 200;

        public static long Now { get { return (long)(Clock.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; } }

        /// <param name="viewApp">A munkaterület <c>appdata_megjelenítő</c> mappája.</param>
        public static void Add(string viewApp, params Notification[] items)
        {
            if (items.Length == 0) return;
            Guard.CreateDirectory(viewApp);
            string path = Path.Combine(viewApp, FileName);
            Guard.Locked(path, () =>
            {
                List<Notification> list;
                try { list = Read(path); }
                catch (FormatException) { Guard.Copy(path, path + ".serult", true); list = new List<Notification>(); }   // sérült: félretéve, új lista
                list.AddRange(items);
                Guard.WriteAllTextAtomic(path, Json.Serialize(list.Skip(Math.Max(0, list.Count - Keep)).Select(n => new Dictionary<string, object>
                    { { "t", n.T }, { "kulcs", n.Key }, { "sulyossag", n.Severity }, { "cim", n.Title }, { "szoveg", n.Text } }).ToArray()), new UTF8Encoding(false));
            });
        }

        // hiányzó fájl: üres lista; értelmezhetetlen: FormatException; az olvasási hiba (pl. foglalt fájl) továbbmegy, hogy az Add ne írja felül
        static List<Notification> Read(string path)
        {
            string text;
            try { using (var sr = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8)) text = sr.ReadToEnd(); }
            catch (FileNotFoundException) { return new List<Notification>(); }
            catch (DirectoryNotFoundException) { return new List<Notification>(); }
            object[] arr;
            try { arr = Json.DeserializeObject(text) as object[]; } catch (Exception ex) { throw new FormatException(ex.Message, ex); }
            if (arr == null) throw new FormatException(FileName);
            return arr.OfType<Dictionary<string, object>>().Select(d => new Notification { T = Num(d, "t"), Key = Str(d, "kulcs"), Severity = Str(d, "sulyossag"), Title = Str(d, "cim"), Text = Str(d, "szoveg") }).ToList();
        }
        static string Str(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : ""; }
        static long Num(Dictionary<string, object> d, string k)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v is string || v is bool) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch (Exception) { return 0; }
        }

        static string SeenKey(Role role) { return role == Role.Nezo ? "nezo" : "admin"; }
        static Dictionary<string, object> Seen(string path)
        {
            try { if (File.Exists(path)) return Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
            catch (Exception ex) { AppState.Log("Az " + SeenName + " nem olvasható: " + ex.Message); }   // legfeljebb újra olvasatlannak látszik minden
            return new Dictionary<string, object>();
        }

        /// <summary>Az összes munkaterület értesítései, a legújabb elöl. A munkaterületeket nem tölti be, csak a fájljukat olvassa.</summary>
        public static string ListJson(ApiCall c)
        {
            var all = new List<KeyValuePair<string, Notification>>();
            foreach (var ws in c.Registry.List())
                try { all.AddRange(Read(Path.Combine(Layout.For(ws.Folder).App, FileName)).Select(n => new KeyValuePair<string, Notification>(ws.Id, n))); }
                catch (Exception ex) { AppState.Log("Az értesítések nem olvashatók (" + ws.Id + "): " + ex.Message); }   // a többi munkaterületé ettől még látszik
            var w = new JW().Obj().P("seen", Num(Seen(Path.Combine(AppState.L.App, SeenName)), SeenKey(c.Role))).Key("items").Arr();
            foreach (var x in all.OrderByDescending(x => x.Value.T).Take(Keep))
                w.Obj().P("ws", x.Key).P("t", x.Value.T).P("key", x.Value.Key).P("severity", x.Value.Severity).P("title", x.Value.Title).P("text", x.Value.Text).End();
            return w.EndArr().End().ToString();
        }

        /// <summary>„Olvasva” a megadott időpontig (<c>{ t }</c>, a legutóbb látott értesítésé); szerepenként külön, visszafelé nem léptethető.</summary>
        public static string MarkSeen(ApiCall c)
        {
            Dictionary<string, object> d = null;
            try { d = Json.DeserializeObject(c.Body ?? "") as Dictionary<string, object>; } catch (Exception) { }
            long t = d == null ? 0 : Math.Min(Num(d, "t"), Now + 60000);   // jövőbeli időpont nem némíthatja el a későbbieket
            if (t <= 0) throw new ApiError(400, "Érvénytelen kérés.");
            string path = Path.Combine(AppState.L.App, SeenName);
            Guard.CreateDirectory(AppState.L.App);
            Guard.Locked(path, () =>
            {
                var s = Seen(path);
                if (Num(s, SeenKey(c.Role)) >= t) return;
                s[SeenKey(c.Role)] = t;
                Guard.WriteAllTextAtomic(path, Json.Serialize(s), new UTF8Encoding(false));
            });
            return "{\"ok\":true}";
        }
    }

    /// <summary>
    /// A felület hibái a hibanaplóba (7.6): munkamenetenként óránként legfeljebb <see cref="PerHour"/> sor, hogy egy hibázó (vagy rosszindulatú) oldal
    /// ne tölthesse meg a lemezt. Példánya a nyilvántartásé (a folyamat élettartama).
    /// </summary>
    sealed class ClientErrorLog
    {
        public const int PerHour = 20;
        const int MaxLine = 1500;
        sealed class Slot { public DateTime Start; public int Count; }
        readonly Dictionary<string, Slot> slots = new Dictionary<string, Slot>(StringComparer.Ordinal);

        public string Handle(ApiCall c)
        {
            Dictionary<string, object> d = null;
            try { d = Json.DeserializeObject(c.Body ?? "") as Dictionary<string, object>; } catch (Exception) { }
            string msg = Line(d, "message"), where = Line(d, "where"), stack = Line(d, "stack");
            if (msg.Length == 0) throw new ApiError(400, "Érvénytelen kérés.");
            int n = Take(c.Session ?? "");
            if (n > PerHour) return "{\"ok\":true,\"logged\":false}";
            string line = "Felület (" + (c.Role == Role.Admin ? "admin" : "néző") + "): " + msg + (where.Length > 0 ? " @ " + where : "") + (stack.Length > 0 ? " | " + stack : "");
            AppState.Log(line + (n == PerHour ? " (a további felületi hibák egy óráig nem kerülnek a naplóba)" : ""));
            return "{\"ok\":true,\"logged\":true}";
        }

        int Take(string session)
        {
            var now = Clock.UtcNow;
            lock (slots)
            {
                foreach (var k in slots.Where(x => (now - x.Value.Start).TotalHours >= 1 || x.Value.Start > now).Select(x => x.Key).ToList()) slots.Remove(k);
                Slot s;
                if (!slots.TryGetValue(session, out s)) slots[session] = s = new Slot { Start = now };
                return s.Count <= PerHour ? ++s.Count : s.Count;
            }
        }

        // egy sor, vezérlőkarakterek nélkül: a felületről jövő szöveg nem hamisíthat új naplósort
        static string Line(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || !(v is string)) return "";
            var sb = new StringBuilder();
            foreach (char ch in (string)v)
            {
                if (sb.Length >= MaxLine) { sb.Append('…'); break; }
                bool sep = char.IsControl(ch) || ch == '\u2028' || ch == '\u2029';
                if (!sep) sb.Append(ch); else if (sb.Length > 0 && sb[sb.Length - 1] != ' ') sb.Append(' ');
            }
            return sb.ToString().Trim();
        }
    }
}
