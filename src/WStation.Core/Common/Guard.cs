// NET48: a telepítő is fordítja (WStation.Installer) – C# 10, csak .NET Framework 4.8-ban is meglévő API (PLAN-3.0 9.4)
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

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

    // ---- Zárak (3.3, PLAN-3.0 7.4): kizárólagosan megnyitott zárfájl a névvel ellátott mutex helyett. Két különböző felhasználó nevében
    // futó folyamat is látja, Linuxon is működik, és ha a tartója elszáll, a rendszer elengedi (a fájl megléte magában nem zár).
    // A zárfájlt SZÁNDÉKOSAN nem töröljük: Linuxon a törlés és az újranyitás közt két folyamat is „megkaphatná”.

    // az ezen a szálon tartott fájlzárak – a zár nem újrabelépő, az egymásba ágyazás önmagára várna
    static readonly ThreadLocal<HashSet<string>> held = new ThreadLocal<HashSet<string>>(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    // Kizárólagos zár a megadott fájlra; null, ha az idő lejárt. A visszaadott adatfolyam lezárása engedi el.
    // onWait: egyszer, ha 2 másodperc után is várni kell (egy vírusirtó vagy szinkronizáló pillanatnyi fogása még nem az).
    public static FileStream TryLock(string lockFile, TimeSpan timeout, CancellationToken ct, Action onWait)
    {
        string full = P(lockFile);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // FileShare.None kell: Linuxon a .NET csak ennél tesz kizárólagos zárat a fájlra
            try { return new FileStream(full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) { if (!IsBusy(ex)) throw; }
            if (sw.Elapsed >= timeout) return null;
            if (onWait != null && sw.Elapsed.TotalSeconds >= 2) { onWait(); onWait = null; }
            ct.WaitHandle.WaitOne(sw.Elapsed.TotalSeconds < 2 ? 25 : 250);
        }
    }

    // más tartja-e a fájlt (és nem pl. hiányzik a mappa vagy betelt a lemez)
    static bool IsBusy(IOException ex)
    {
        int c = ex.HResult & 0xFFFF;
        if (Path.DirectorySeparatorChar == '\\') return c == 32 || c == 33;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        return c == 11 || c == 35;   // EWOULDBLOCK (Linux, macOS)
    }

    // Ugyanazt a fájlt (pl. beallitasok.ini) a Megjelenítő és az ütemezett Letöltő is írhatja: a fájlhoz kötött zár (<fájl>.zar), hogy az
    // egyik módosítása ne vesszen el (15.3). Legfeljebb 10 másodpercig vár, utána hiba – zár nélkül nem fut tovább.
    public static T Locked<T>(string path, Func<T> f) { return Locked(path, TimeSpan.FromSeconds(10), f); }
    public static T Locked<T>(string path, TimeSpan timeout, Func<T> f)
    {
        string full = Path.GetFullPath(path);
        if (held.Value.Contains(full)) throw new InvalidOperationException("Guard: egymásba ágyazott zár ugyanarra a fájlra: " + Path.GetFileName(full));
        using (var z = TryLock(full + ".zar", timeout, CancellationToken.None, null))
        {
            if (z == null) throw new IOException("A fájlt épp egy másik WStation-program írja. Próbáld újra pár másodperc múlva.");
            held.Value.Add(full);
            try { return f(); }
            finally { held.Value.Remove(full); }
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
        ReplaceRetry(tmp, path);
    }
    public static void WriteAllTextAtomic(string path, string text, Encoding enc)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(P(tmp), text, enc);
        ReplaceRetry(tmp, path);
    }

    // A kész ideiglenes fájl a cél helyére, egy lépésben. Egy vírusirtó, indexelő vagy felhőszinkron pillanatnyilag foghatja a fájlt:
    // 8 próba, 0,25–2 s szünettel (összesen kb. 9 s). Végül felülírással másol – ez már nem atomi, de a fájl tartalma így is a helyére
    // kerül; ha ez sem megy, a hiba továbbmegy, és az ideiglenes fájl (az egyetlen ép új példány) megmarad.
    // backup: a régi példány ide kerül; ilyenkor nincs másolás (a hívó maga áll vissza).
    public static void ReplaceRetry(string tmp, string path, string backup = null)
    {
        string src = P(tmp), dst = P(path), bak = backup == null ? null : P(backup);
        FlushToDisk(src);
        Exception last = null;
        for (int attempt = 1; attempt <= 8; attempt++)
        {
            try
            {
                Swap(src, dst, bak);
                return;
            }
            catch (FileNotFoundException) { if (!File.Exists(src)) throw; }   // az ideiglenes fájl tűnt el: nincs mit újrapróbálni
            catch (DirectoryNotFoundException) { throw; }
            catch (IOException ex) { last = ex; }
            catch (UnauthorizedAccessException ex) { last = ex; }
            if (attempt < 8) Thread.Sleep(Math.Min(2000, 250 * attempt));
        }
        if (bak == null)
        {
            bool copied = false;
            try { File.Copy(src, dst, true); copied = true; }
            catch (IOException ex) { last = ex; }
            catch (UnauthorizedAccessException ex) { last = ex; }
            if (copied)
            {
                try { File.Delete(src); } catch (IOException) { } catch (UnauthorizedAccessException) { }   // ottmarad; a következő mentés felülírja
                return;
            }
        }
        if (last != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(last).Throw();
        throw new IOException("A fájl nem cserélhető: " + Path.GetFileName(dst));
    }

    static void Swap(string src, string dst, string bak) { if (File.Exists(dst)) File.Replace(src, dst, bak); else File.Move(src, dst); }

    // egyetlen próba, másolás nélkül: a mérések CSV-jéhez, ahol a hívó maga próbálkozik tovább (ObservationStore, 3.1)
    public static void ReplaceOnce(string tmp, string path)
    {
        string src = P(tmp), dst = P(path);
        FlushToDisk(src);
        Swap(src, dst, null);
    }

    // A tartalom a csere ELŐTT a lemezre kerül: különben áramszünet után az új nevű fájl csupa nulla bájt lehetne.
    public static void FlushToDisk(string path)
    {
        try { using (var fs = new FileStream(P(path), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) fs.Flush(true); }
        catch (IOException) { }   // a kiírás csak többletbiztosíték (pl. a vírusirtó épp fogja) – a cserét ne akadályozza
    }
}
