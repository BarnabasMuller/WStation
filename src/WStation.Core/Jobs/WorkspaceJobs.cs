#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using WStation.Core.Common;
using WStation.Core.Download;

namespace WStation.Core.Jobs
{
    /// <summary>
    /// A munkaterületek ütemezett feladatai (5.4): letöltés (ez futtatja a METAR-t, az esedékes mentést és a riasztásokat is), napi mentés-ellenőrzés
    /// és takarítás. A letöltés ideje munkaterületenként állítható (<c>rendszer\utemezes.json</c>), alapból 60 perc. Csak a szerver használja:
    /// Windowson a háttérletöltés a Feladatütemezőé.
    /// </summary>
    sealed class WorkspaceJobs
    {
        public const string FileName = "utemezes.json";
        public const string Download = "letoltes", Backup = "mentes", Cleanup = "takaritas";

        readonly WorkspaceRegistry reg;
        readonly string file;
        readonly HttpMessageHandler http;
        readonly object gate = new object();
        readonly Dictionary<string, ScheduleSpec> schedules;

        /// <param name="http">Teszthez: a hálózati réteg cseréje.</param>
        public WorkspaceJobs(WorkspaceRegistry reg, HttpMessageHandler http = null)
        {
            this.reg = reg; this.http = http;
            file = Path.Combine(reg.Home, WorkspaceRegistry.SystemDirName, FileName);
            schedules = Load();
        }

        public JobScheduler NewScheduler(Func<TimeSpan> mono = null)
        {
            return new JobScheduler(Path.Combine(reg.Home, WorkspaceRegistry.SystemDirName, JobScheduler.FileName), Specs, Log, Alert, mono);
        }

        public IEnumerable<JobSpec> Specs()
        {
            var res = new List<JobSpec> { new JobSpec { Type = Cleanup, Persist = false, Timing = JobTiming.Interval(TimeSpan.FromMinutes(10)), Run = _ => { reg.EvictIdle(); return JobOutcome.Ok(); } } };
            foreach (var w in reg.List())
            {
                if (!Directory.Exists(w.Folder)) continue;   // pl. levált meghajtó: a feladat visszajön, ha a mappa is
                string id = w.Id; var l = Layout.For(w.Folder); var zone = Zone(l);
                if (DownloadBatch.Configured(l))
                {
                    var t = JobTiming.From(GetSchedule(id), zone);
                    if (t != null) res.Add(new JobSpec { Workspace = id, Type = Download, Timing = t, Run = ct => RunDownload(id, ct) });
                }
                if (Directory.Exists(l.DlApp)) res.Add(new JobSpec { Workspace = id, Type = Backup, Timing = JobTiming.At(zone, null, TimeSpan.FromHours(4)), Run = ct => RunBackup(id, ct) });
            }
            return res;
        }

        static TimeZoneInfo Zone(Layout l)
        {
            string v = null;
            try { if (File.Exists(l.Settings)) Settings.ReadIni(l.Settings).TryGetValue("Idozona", out v); }
            catch (IOException) { }   // épp írják: a következő körben jó lesz
            return Tz.Find((v == null ? null : Tz.WindowsId(v.Trim())) ?? Tz.WindowsId("Europe/Budapest"));
        }

        JobOutcome RunDownload(string id, CancellationToken ct)
        {
            using (var l = reg.EnterJob(id))
                return Outcome(new DownloadEngine(l.Workspace.L, l.Workspace.Home.Base, new DownloadOptions { Handler = http, Notify = Notify, LockTimeout = TimeSpan.FromMinutes(1) }, ct).Run(), ct);
        }
        JobOutcome RunBackup(string id, CancellationToken ct)
        {
            using (var l = reg.EnterJob(id))
                return Outcome(new DownloadEngine(l.Workspace.L, l.Workspace.Home.Base, new DownloadOptions { LockTimeout = TimeSpan.FromMinutes(1) }, ct).BackupOnly(false), ct);
        }
        static JobOutcome Outcome(DownloadResult r, CancellationToken ct)
        {
            if (r.Cancelled) ct.ThrowIfCancellationRequested();   // időkorlát vagy leállás: az ütemező dolga
            if (r.Code == 4) return JobOutcome.Busy(UpdateJob.Text(4));
            if (r.Code == 0 && r.NetworkError) return JobOutcome.Fail(UpdateJob.Text(6));
            return r.Code == 0 ? JobOutcome.Ok() : JobOutcome.Fail(UpdateJob.Text(r.Code));
        }

        static void Notify(string title, string text) { if (Host.Notifier != null) Host.Notifier.Notify(title, text); }

        void Log(JobSpec s, string text)
        {
            using (reg.EnterJob(s == null || s.Workspace.Length == 0 ? WorkspaceRegistry.BaseId : s.Workspace)) AppState.Log(text);
        }

        void Alert(JobSpec s, string message)
        {
            string title = s.Type == Backup ? "Az automatikus mentés nem sikerül" : s.Type == Download ? "Az automatikus letöltés nem sikerül" : "Egy ütemezett feladat nem sikerül";
            using (var l = reg.EnterJob(s.Workspace.Length == 0 ? WorkspaceRegistry.BaseId : s.Workspace))
            {
                NotificationCenter.Add(l.Workspace.L.App, new Notification { T = NotificationCenter.Now, Key = "utemezo", Severity = "hiba", Title = title, Text = message });
                string lang = UiSettings.Lang(Role.Admin);
                Notify(Langs.T("WStation – " + title, lang), Langs.T(message, lang));
            }
        }

        // ------------------------------------------------------------------ a letöltés ideje

        public ScheduleSpec GetSchedule(string ws)
        {
            lock (gate) { ScheduleSpec s; return schedules.TryGetValue(ws, out s) ? Copy(s) : new ScheduleSpec { kind = "interval", minutes = 60 }; }
        }

        /// <summary>Hibás ütemezésnél <see cref="ArgumentException"/>, ismeretlen munkaterületnél <see cref="KeyNotFoundException"/>. Utána <see cref="JobScheduler.Refresh"/> kell.</summary>
        public void SetSchedule(string ws, ScheduleSpec s)
        {
            if (reg.List().All(w => w.Id != ws)) throw new KeyNotFoundException("Nincs ilyen munkaterület: " + ws);
            JobTiming.From(s, TimeZoneInfo.Utc);
            lock (gate)
            {
                var next = new Dictionary<string, ScheduleSpec>(schedules) { [ws] = Copy(s) };
                using (WorkspaceGuard.SystemScope())
                    Guard.WriteAllTextAtomic(file, Json.Serialize(next.ToDictionary(k => k.Key, k => (object)new Dictionary<string, object>
                        { { "mod", k.Value.kind }, { "perc", k.Value.minutes }, { "ido", k.Value.time }, { "napok", k.Value.days.ToArray() } })), new UTF8Encoding(false));
                schedules[ws] = next[ws];
            }
        }
        static ScheduleSpec Copy(ScheduleSpec s) { return new ScheduleSpec { kind = s.kind, minutes = s.minutes, time = s.time, days = new List<string>(s.days ?? new List<string>()) }; }

        Dictionary<string, ScheduleSpec> Load()
        {
            var res = new Dictionary<string, ScheduleSpec>(StringComparer.Ordinal);
            if (!File.Exists(file)) return res;
            try
            {
                foreach (var kv in (Dictionary<string, object>)Json.DeserializeObject(File.ReadAllText(file, Encoding.UTF8)))
                {
                    var d = (Dictionary<string, object>)kv.Value;
                    var s = new ScheduleSpec { kind = (string)d["mod"], minutes = Convert.ToInt32(d["perc"]), time = (string)d["ido"], days = ((object[])d["napok"]).Cast<string>().ToList() };
                    JobTiming.From(s, TimeZoneInfo.Utc);
                    res[kv.Key] = s;
                }
            }
            catch (Exception ex)
            {
                using (WorkspaceGuard.SystemScope()) Guard.Copy(file, file + ".serult", true);
                Log(null, "Az " + FileName + " hibás (" + ex.Message + "), félretettem (.serult); a hibás soroknál az óránkénti letöltés érvényes.");
            }
            return res;
        }
    }
}
