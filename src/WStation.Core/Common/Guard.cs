// NET48: a telepítő is fordítja (WStation.Installer) – C# 10, csak .NET Framework 4.8-ban is meglévő API (PLAN-3.0 9.4)
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WStation.Core.Common;

// Fájlművelet-őr: a programok csak a saját mappájukon belül írhatnak, törölhetnek, nevezhetnek át.
// Minden író művelet ezen keresztül megy; ami a mappán kívülre mutatna, azt megtagadja (és a hívó naplózza).
// Kivétel csak az, amit a felhasználó maga választ ki (pl. az Excel-export mentés ablaka).
static class Guard
{
    static string root;
    public static string Root { get { return root; } }

    // 2.2: további engedélyezett gyökerek (a csatolt, otthonmappán kívüli munkaterületek – PLAN-3.0 6.3). Üresen a viselkedés a régi.
    static string[] extraRoots = new string[0];
    static readonly object rootsLock = new object();

    // 2.2: kiegészítő ellenőrzés (munkaterületenkénti őr): a gyökér-ellenőrzés UTÁN fut a teljes útvonalra, és kivételt dob, ha tiltja.
    // Alapból null: ekkor semmi nem változik (a telepítő és a letöltő így, módosítás nélkül használja ezt a fájlt).
    public static Action<string> Check;

    public static void SetRoot(string dir)
    {
        root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
    }

    // újabb engedélyezett gyökér (többször hívható; ugyanaz a mappa nem kerül be kétszer)
    public static void AddRoot(string dir)
    {
        string r = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
        lock (rootsLock)
        {
            foreach (var e in extraRoots) if (e.Equals(r, StringComparison.OrdinalIgnoreCase)) return;
            var n = new string[extraRoots.Length + 1];
            Array.Copy(extraRoots, n, extraRoots.Length);
            n[n.Length - 1] = r;
            extraRoots = n;
        }
    }

    static bool InRoot(string full, string r)
    {
        return full.Equals(r, StringComparison.OrdinalIgnoreCase) || full.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public static string P(string path)
    {
        if (root == null) throw new InvalidOperationException("Guard: nincs beállítva a programmappa.");
        string full = Path.GetFullPath(path);
        bool ok = InRoot(full, root);
        if (!ok) foreach (var r in extraRoots) if (InRoot(full, r)) { ok = true; break; }
        if (!ok)
            throw new UnauthorizedAccessException("Biztonsági őr: a program csak a saját mappájába írhat (" + root + "), ide nem: " + full);
        var chk = Check;
        if (chk != null) chk(full);
        return full;
    }

    public static bool Inside(string path)
    {
        try { P(path); return true; } catch { return false; }
    }

    public static void WriteAllText(string path, string text, Encoding enc) { File.WriteAllText(P(path), text, enc); }
    public static void WriteAllText(string path, string text) { File.WriteAllText(P(path), text); }
    public static void WriteAllLines(string path, IEnumerable<string> lines, Encoding enc) { File.WriteAllLines(P(path), lines, enc); }
    public static void AppendAllText(string path, string text, Encoding enc) { File.AppendAllText(P(path), text, enc); }
    public static void AppendAllText(string path, string text) { File.AppendAllText(P(path), text); }
    public static void Move(string from, string to) { File.Move(P(from), P(to)); }
    public static void Replace(string src, string dst, string backup) { File.Replace(P(src), P(dst), backup == null ? null : P(backup)); }
    public static void Copy(string from, string to) { File.Copy(from, P(to)); }
    public static void Copy(string from, string to, bool overwrite) { File.Copy(from, P(to), overwrite); }
    public static void Delete(string path) { File.Delete(P(path)); }
    public static FileStream Create(string path) { return File.Create(P(path)); }
    public static FileStream OpenWrite(string path, FileMode mode, FileAccess access, FileShare share) { return new FileStream(P(path), mode, access, share); }
    public static DirectoryInfo CreateDirectory(string path) { return Directory.CreateDirectory(P(path)); }
    public static void DeleteDirectory(string path, bool recursive) { Directory.Delete(P(path), recursive); }

    // Ugyanazt a fájlt (pl. beallitasok.ini) a Megjelenítő és az ütemezett Letöltő is írhatja: rendszerszintű,
    // a fájl útvonalához kötött zár, hogy az egyik módosítása ne vesszen el (15.3). Legfeljebb 10 másodpercig vár.
    public static T Locked<T>(string path, Func<T> f)
    {
        uint h = 2166136261;
        foreach (char c in Path.GetFullPath(path).ToLowerInvariant()) { h ^= c; h *= 16777619; }
        using (var m = new System.Threading.Mutex(false, "WStation_file_" + h.ToString("x8")))
        {
            bool own = false;
            try { own = m.WaitOne(10000); }
            catch (System.Threading.AbandonedMutexException) { own = true; }
            try { return f(); }
            finally { if (own) m.ReleaseMutex(); }
        }
    }
    public static void Locked(string path, Action a) { Locked<object>(path, () => { a(); return null; }); }

    // egy ini-sor biztonságos összeállítása (2.2.7.1): a kulcsban nem lehet „=”, sehol nem lehet sortörés vagy NUL –
    // különben egy érték új sort (egy másik beállítást) csempészhetne a fájlba
    public static string IniLine(string key, string value)
    {
        value = value ?? "";
        if (string.IsNullOrEmpty(key) || key.IndexOfAny(new[] { '=', '\r', '\n', '\0' }) >= 0 || value.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("Érvénytelen karakter a beállításban: " + (key ?? "").Replace("\r", "").Replace("\n", ""));
        return key + "=" + value;
    }

    // atomi csere: előbb .tmp, aztán a régi helyére – egy félbeszakadt írás nem hagy csonka fájlt
    public static void WriteAllLinesAtomic(string path, IEnumerable<string> lines, Encoding enc)
    {
        string tmp = path + ".tmp";
        File.WriteAllLines(P(tmp), lines, enc);
        if (File.Exists(P(path))) File.Replace(P(tmp), P(path), null); else File.Move(P(tmp), P(path));
    }
}
