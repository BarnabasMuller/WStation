using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Kozos
{
    // A felhasználó kézzel írt adatainak (kerti napló, futónapló, szárazság, kalibráció, felület) olvasása (2.2.9). A „most nem olvasható”
    // (vírusirtó, felhőszinkron fogja) nem azonos a „nincs” vagy „sérült” állapottal: ha annak vennénk, a következő mentés az üres listával
    // írná felül a meglévő adatot.
    static class StoreFile
    {
        // a fájl szövege; null, ha nincs. Foglalt fájlnál kb. 2 másodpercig próbálkozik, utána kivétel.
        public static string Read(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8, true)) return sr.ReadToEnd();
                }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                catch (IOException) { if (attempt >= 8) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= 8) throw; }
                Thread.Sleep(250);
            }
        }

        // a sérült fájl másolata <név>_serult….json néven; ugyanaz a tartalom csak egyszer. Ha nem készíthető el, kivétel: a hívó ne írja felül az eredetit.
        public static void KeepCopy(string path)
        {
            string dir = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path) + "_serult", ext = Path.GetExtension(path);
            var bytes = File.ReadAllBytes(path);
            foreach (var f in Directory.GetFiles(dir, stem + "*" + ext)) if (new FileInfo(f).Length == bytes.Length && File.ReadAllBytes(f).SequenceEqual(bytes)) return;
            string to = Path.Combine(dir, stem + ext);
            for (int i = 2; File.Exists(to); i++) to = Path.Combine(dir, stem + "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ext);
            Guard.Copy(path, to);
        }
    }

    // Az ütemezett letöltés szüneteltetése a telepítés idejére (2.2.9). A jelzőfájl a szüneteltetés előtt kerül lemezre: ha a telepítő közben
    // meghal (áramszünet), a feladat kikapcsolva marad, és a következő telepítés a jelzőből tudja, hogy nem a felhasználó kapcsolta ki.
    class SchedulePause
    {
        readonly string marker; readonly Func<bool, bool> pause; readonly Action<int> sleep;
        public bool Paused { get; private set; }

        // pause(true): szüneteltet (hamis, ha nincs feladat vagy már ki van kapcsolva); pause(false): visszakapcsol; igaz, ha sikerült
        public SchedulePause(string marker, Func<bool, bool> pause, Action<int> sleep) { this.marker = marker; this.pause = pause; this.sleep = sleep; }

        public void Begin()
        {
            bool interrupted = File.Exists(marker);
            if (!interrupted) Guard.WriteAllText(marker, "WStation\r\n", new UTF8Encoding(false));
            Paused = pause(true) || interrupted;
            if (!Paused) Guard.Delete(marker);
        }

        // hamis, ha a feladat kikapcsolva maradt; ilyenkor a jelzőfájl is marad, és a következő telepítés újra megpróbálja
        public bool End()
        {
            if (!Paused) return true;
            for (int i = 1; !pause(false); i++) { if (i == 3) return false; sleep(1000); }
            Paused = false;
            try { Guard.Delete(marker); } catch { }
            return true;
        }
    }
}
