#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    // Heti biztonsági mentés (a BackupService váltja ki: 3.6)
    static class Backup
    {
        public static void Weekly(DlLog Log, DlConfig Cfg, string appDir, string dataDir, bool force = false)
        {
            if (Cfg.BackupDays <= 0 && !force) return;
            string dir = Path.Combine(appDir, "mentesek");
            Guard.CreateDirectory(dir);
            var zips = new DirectoryInfo(dir).GetFiles("mentes_*.zip").OrderBy(f => f.LastWriteTimeUtc).ToList();
            if (!force && zips.Count > 0 && (Clock.UtcNow - zips[zips.Count - 1].LastWriteTimeUtc).TotalDays < Cfg.BackupDays) return;

            string name = Path.Combine(dir, "mentes_" + Clock.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture) + ".zip");
            string tmp = name + ".tmp";
            string baseDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir)));
            using (var fs = Guard.OpenWrite(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var f in Directory.GetFiles(dataDir, "*.csv")) Add(zip, f, "data/" + Path.GetFileName(f));
                foreach (var f in Directory.GetFiles(appDir).Where(f => f.EndsWith(".ini") || f.EndsWith(".json")))
                    Add(zip, f, Path.GetFileName(appDir) + "/" + Path.GetFileName(f));
                string viewApp = Path.Combine(baseDir, "appdata_megjelenítő");
                if (Directory.Exists(viewApp))
                    foreach (var f in Directory.GetFiles(viewApp).Where(f => f.EndsWith(".ini") || f.EndsWith(".json")))
                        Add(zip, f, Path.GetFileName(viewApp) + "/" + Path.GetFileName(f));
                foreach (var sub in new[] { "presetek" })
                {
                    string p = Path.Combine(viewApp, sub);
                    if (Directory.Exists(p))
                        foreach (var f in Directory.GetFiles(p)) Add(zip, f, Path.GetFileName(viewApp) + "/" + sub + "/" + Path.GetFileName(f));
                }
            }
            Guard.Move(tmp, name);
            zips = new DirectoryInfo(dir).GetFiles("mentes_*.zip").OrderBy(f => f.LastWriteTimeUtc).ToList();
            while (zips.Count > Cfg.BackupKeep) { Guard.Delete(zips[0].FullName); zips.RemoveAt(0); }
            Log.Ok("Biztonsági mentés kész: mentesek\\" + Path.GetFileName(name) + " (" + (new FileInfo(name).Length / 1024) + " KB).");
        }

        static void Add(System.IO.Compression.ZipArchive zip, string file, string entry)
        {
            var e = zip.CreateEntry(entry, System.IO.Compression.CompressionLevel.Optimal);
            e.LastWriteTime = File.GetLastWriteTime(file);
            using (var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = e.Open()) src.CopyTo(dst);
        }
    }
}
