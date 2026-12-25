#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    /// <summary>
    /// A háttérletöltés sorrendje (3.5, S3 megjegyzések): munkaterület megadása nélkül mindegyik, egymás után, az alappal kezdve. Egy munkaterületnél
    /// ez pontosan a 2.x működése. Egy munkaterület hibája nem állítja meg a többit.
    /// </summary>
    static class DownloadBatch
    {
        /// <param name="only">Csak ez az azonosító; null: mindegyik.</param>
        /// <param name="run">Egy munkaterület letöltése: mappa, alap-e → kilépési kód.</param>
        /// <param name="say">Tájékoztatás (nem a naplóba).</param>
        /// <returns>Az alap kódja, ha nem 0; különben az első nem 0. Ismeretlen azonosítónál 1.</returns>
        public static int Run(string home, string only, Func<Layout, bool, int> run, Action<DlLevel, string> say)
        {
            string err;
            var list = WorkspaceRegistry.Peek(home, out err);
            if (list == null)
            {
                if (err != null) say(DlLevel.Warn, "A munkaterület-nyilvántartás nem olvasható (" + err + "), most csak az alap munkaterületet töltöm le.");
                list = new List<WorkspaceInfo> { new WorkspaceInfo { Id = WorkspaceRegistry.BaseId, Name = "Alap", Folder = home, IsBase = true } };
            }
            if (only != null)
            {
                list = list.Where(x => x.Id == only).ToList();
                if (list.Count == 0) { say(DlLevel.Error, "Nincs ilyen munkaterület: " + only); return 1; }
            }
            int code = 0;
            foreach (var w in list.OrderBy(x => x.IsBase ? 0 : 1))
            {
                int c;
                if (!Directory.Exists(w.Folder)) { say(DlLevel.Warn, "Munkaterület: " + w.Name + " – a mappája most nem érhető el, kihagyom: " + w.Folder); c = 5; }
                else
                {
                    var l = Layout.For(w.Folder);
                    // ahol nincs beállítva letöltés (pl. csak megnyitott CSV-k), ott nincs mit tenni – ez nem hiba
                    if (!w.IsBase && only == null && !Configured(l)) continue;
                    if (list.Count > 1) say(DlLevel.Info, "Munkaterület: " + w.Name);
                    if (w.Attached) Guard.AddRoot(w.Folder);
                    c = run(l, w.IsBase);
                }
                if (code == 0) code = c;   // az alap az első, ezért az övé az erősebb
            }
            return code;
        }

        /// <summary>Be van-e állítva a letöltés (kulcs és állomás).</summary>
        internal static bool Configured(Layout l)
        {
            if (!File.Exists(l.DlIni)) return false;
            try
            {
                var ini = Settings.ReadIni(l.DlIni); string v;
                return ini.TryGetValue("ApiKey", out v) && v.Length > 0 && ini.TryGetValue("StationId", out v) && v.Length > 0;
            }
            catch (IOException) { return true; }   // a letöltés majd megmondja, mi a baj
            catch (UnauthorizedAccessException) { return true; }
        }
    }
}
