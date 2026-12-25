#nullable disable
// NET48: a telepítő (WStation.Installer) forrásként is lefordítja – csak a .NET Framework 4.8-ban is meglévő API.
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace WStation.Core.Common
{
    /// <summary>
    /// A felhasználó kézzel írt adatainak (kerti napló, futónapló, szárazság, kalibráció, felület) olvasása. A „most nem olvasható” (vírusirtó, felhőszinkron
    /// fogja) nem azonos a „nincs” vagy „sérült” állapottal: ha annak vennénk, a következő mentés az üres listával írná felül a meglévő adatot.
    /// </summary>
    static class StoreFile
    {
        /// <summary>A fájl szövege; <c>null</c>, ha nincs. Foglalt fájlnál kb. 2 másodpercig próbálkozik, utána <see cref="IOException"/>.</summary>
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
                catch (Exception ex) when (attempt < 8 && (ex is IOException || ex is UnauthorizedAccessException)) { Thread.Sleep(250); }
            }
        }

        /// <summary>A sérült fájl másolata <c>&lt;név&gt;_serult….json</c> néven; ugyanaz a tartalom csak egyszer. Ha nem készíthető el, kivétel – a hívó ne írja felül az eredetit.</summary>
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
}
