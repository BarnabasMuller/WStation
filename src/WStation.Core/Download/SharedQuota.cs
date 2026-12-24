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
    /// <summary>
    /// Közös napi hívási keret (3.2, S3 megjegyzések): ugyanaz az API-kulcs több munkaterületen is lehet, a WU viszont kulcsonként számol.
    /// A futás elején összeadja az azonos kulcsú többi munkaterület mai hívásait az állapotfájljaikból. Csak olvas; ami nem olvasható, 0-nak számít.
    /// </summary>
    static class SharedQuota
    {
        public static int CallsToday(DlLog log, string home, string own, string apiKey)
        {
            if (home == null || string.IsNullOrEmpty(apiKey)) return 0;
            int sum = 0;
            string err;
            foreach (var w in WorkspaceRegistry.Peek(home, out err) ?? new List<WorkspaceInfo>())
            {
                string dir = w.Folder;
                if (WorkspaceGuard.Norm(Path.GetFullPath(dir)).Equals(WorkspaceGuard.Norm(Path.GetFullPath(own)), StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var l = Layout.For(dir);
                    string k;
                    if (!File.Exists(l.DlIni) || !Settings.ReadIni(l.DlIni).TryGetValue("ApiKey", out k) || k != apiKey) continue;
                    string f = Path.Combine(l.DlApp, "lekerdezes_allapot.json");
                    if (!File.Exists(f)) continue;
                    var d = Json.DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as Dictionary<string, object>;
                    object day, n;
                    if (d != null && d.TryGetValue("apiCallDay", out day) && d.TryGetValue("apiCallCount", out n)
                        && Convert.ToString(day, CultureInfo.InvariantCulture) == Clock.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                        sum += Math.Max(0, Convert.ToInt32(n, CultureInfo.InvariantCulture));
                }
                catch (Exception ex)
                {
                    log.Warn("A(z) " + Path.GetFileName(dir) + " munkaterület mai hívásszáma nem olvasható: " + ex.Message);
                }
            }
            if (sum > 0) log.Info("Ugyanezt az API-kulcsot más munkaterület is használja: ma ott már " + sum + " hívás volt, ez is beleszámít a napi keretbe.");
            return sum;
        }

        /// <summary>A munkaterület otthonmappája: maga a mappa, vagy (<c>&lt;otthon&gt;\munkateruletek\&lt;id&gt;</c> alakú helyen) kettővel feljebb.</summary>
        public static string HomeOf(string dir)
        {
            string d = WorkspaceGuard.Norm(Path.GetFullPath(dir)), p = Path.GetDirectoryName(d);
            if (p != null && Path.GetFileName(p).Equals(WorkspaceRegistry.WorkspacesDirName, StringComparison.OrdinalIgnoreCase))
            {
                string h = Path.GetDirectoryName(p);
                if (h != null && File.Exists(Path.Combine(h, WorkspaceRegistry.SystemDirName, WorkspaceRegistry.FileName))) return h;
            }
            return d;
        }
    }
}
