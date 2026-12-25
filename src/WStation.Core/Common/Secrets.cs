#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace WStation.Core.Common
{
    /// <summary>
    /// Az ismert titkok kitakarása a naplókból (5.6, PLAN-3.0 7.6): amelyik kódrész titkot olvas be, itt bejelenti, és onnantól az értéke egyik
    /// naplóba sem kerül. A folyamat egészéé: egy munkaterület titka a másik naplójában sem jelenhet meg.
    /// </summary>
    static class SecretMask
    {
        public const string Placeholder = "<kulcs>";
        const int MinLength = 6;   // ennél rövidebbet kitakarni értelmetlen: a napló olvashatatlan lenne
        static readonly HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void Register(string secret)
        {
            if (string.IsNullOrEmpty(secret) || secret.Length < MinLength) return;
            lock (known) { known.Add(secret); known.Add(Uri.EscapeDataString(secret)); }
        }
        /// <summary>Megszűnt titok (pl. lejárt munkamenet).</summary>
        public static void Forget(string secret)
        {
            if (string.IsNullOrEmpty(secret)) return;
            lock (known) { known.Remove(secret); known.Remove(Uri.EscapeDataString(secret)); }
        }
        public static string Apply(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string[] all;
            lock (known) all = known.ToArray();
            // a hosszabb elöl: ha az egyik titok a másik része, a hosszabbik maradéka se látszódjon
            foreach (var s in all.OrderByDescending(x => x.Length)) text = text.Replace(s, Placeholder, StringComparison.OrdinalIgnoreCase);
            return text;
        }
    }

    /// <summary>Csak a tulajdonos által olvasható fájl (Linuxon 600). Windowson a mappa jogai érvényesek.</summary>
    static class PrivateFile
    {
        const UnixFileMode Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        /// <summary>Atomi írás; a tartalom egy pillanatra sem olvasható másnak.</summary>
        public static void Write(string path, string text)
        {
            string tmp = path + ".tmp";
            if (File.Exists(tmp)) Guard.Delete(tmp);   // egy régi maradék tágabb jogai ne öröklődjenek
            using (var fs = Open(tmp, FileMode.CreateNew)) { var b = new UTF8Encoding(false).GetBytes(text); fs.Write(b, 0, b.Length); }
            Guard.ReplaceRetry(tmp, path);
            Restrict(path);
        }

        /// <summary>Hozzáfűzés egy naplóhoz.</summary>
        public static void Append(string path, string text)
        {
            using (var fs = Open(path, FileMode.Append)) { var b = new UTF8Encoding(false).GetBytes(text); fs.Write(b, 0, b.Length); }
        }

        static FileStream Open(string path, FileMode mode)
        {
            var o = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.Read };
            if (!OperatingSystem.IsWindows()) o.UnixCreateMode = Mode;
            return new FileStream(Guard.P(path), o);
        }

        public static void Restrict(string path) { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Guard.P(path), Mode); }
    }

    /// <summary>
    /// Egy munkaterület titkai (5.6, PLAN-3.0 10.5): <c>appdata_megjelenítő\titkok.json</c>, név → érték (értesítési jelszavak, a szelepvezérlő
    /// kulcsa). A WU API-kulcs nem itt van, hanem a Letöltő beállításai közt. Az értéket az API soha nem adja vissza, csak azt, hogy be van-e állítva.
    /// </summary>
    static class SecretStore
    {
        public const string FileName = "titkok.json";
        public const int MaxLength = 1024;

        static string PathOf(Layout l) { return Path.Combine(l.App, FileName); }
        static void CheckName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64 || !name.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-')) throw new ArgumentException("Hibás titoknév.", nameof(name));
        }

        /// <summary>A titok értéke, vagy <c>null</c>, ha nincs beállítva.</summary>
        public static string Get(Layout l, string name)
        {
            CheckName(name);
            string v; return Read(PathOf(l)).TryGetValue(name, out v) ? v : null;
        }
        public static bool Has(Layout l, string name) { return Get(l, name) != null; }

        /// <summary>Beállítás; az üres érték azt jelenti: marad a régi. Igaz, ha változott.</summary>
        public static bool Set(Layout l, string name, string value)
        {
            CheckName(name);
            if (string.IsNullOrEmpty(value)) return false;
            if (value.Length > MaxLength || value.Any(char.IsControl)) throw new ArgumentException("Hibás titok: túl hosszú, vagy vezérlőkarakter van benne.");
            return Change(l, d => { string old; if (d.TryGetValue(name, out old) && old == value) return false; d[name] = value; return true; });
        }
        public static bool Remove(Layout l, string name) { CheckName(name); return Change(l, d => d.Remove(name)); }

        static bool Change(Layout l, Func<Dictionary<string, string>, bool> f)
        {
            string path = PathOf(l);
            Guard.CreateDirectory(l.App);
            return Guard.Locked(path, () =>
            {
                var d = Read(path);   // sérült fájlnál kivétel: a benne lévő titkokat nem írjuk felül csendben
                if (!f(d)) return false;
                PrivateFile.Write(path, Json.Serialize(d.ToDictionary(k => k.Key, k => (object)k.Value)));
                foreach (var v in d.Values) SecretMask.Register(v);
                return true;
            });
        }

        static Dictionary<string, string> Read(string path)
        {
            var res = new Dictionary<string, string>(StringComparer.Ordinal);
            string text;
            try { using (var sr = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8)) text = sr.ReadToEnd(); }
            catch (FileNotFoundException) { return res; }
            catch (DirectoryNotFoundException) { return res; }
            Dictionary<string, object> d = null;
            try { d = Json.DeserializeObject(text) as Dictionary<string, object>; } catch (Exception) { }   // az elemző üzenete a tartalmat idézhetné
            if (d == null) throw new IOException("A " + FileName + " sérült.");
            foreach (var kv in d) if (kv.Value is string && ((string)kv.Value).Length > 0) { res[kv.Key] = (string)kv.Value; SecretMask.Register((string)kv.Value); }
            return res;
        }
    }
}
