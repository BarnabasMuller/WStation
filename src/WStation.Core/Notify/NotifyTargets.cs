#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>
    /// A szerver kézbesítői (5.5, PLAN-3.0 8.5, 10.7): beállítás, küldés a háttérben, ismétlés, utolsó eredmény. A beállítás az alap munkaterület
    /// <c>ertesitesi_celok.json</c> fájljában van, és minden munkaterületre érvényes; a jelszavak és a kulcsként is szolgáló címek (ntfy-téma,
    /// webhook) a <see cref="SecretStore"/>-ban. A szabályok, a csendes órák és az ismétlésvédelem nem itt vannak, hanem a riasztásoknál.
    /// </summary>
    sealed class NotifyTargets : INotifier, IDisposable
    {
        public const string FileName = "ertesitesi_celok.json";
        static readonly string[] Ids = { "smtp", "ntfy", "webhook", "synology" };
        const int MaxQueue = 100;

        sealed class Sent { public DateTime Utc; public string Error; }
        readonly Layout home;
        readonly OutboundPolicy testPolicy;
        readonly TimeSpan[] retry;
        readonly object gate = new object();
        readonly Dictionary<string, Sent> last = new Dictionary<string, Sent>();
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        int queued;

        /// <param name="home">Az alap munkaterület.</param>
        /// <param name="testPolicy">Csak teszthez.</param>
        /// <param name="retry">Várakozás a sikertelen küldés ismétlései előtt.</param>
        public NotifyTargets(Layout home, OutboundPolicy testPolicy = null, TimeSpan[] retry = null)
        {
            this.home = home; this.testPolicy = testPolicy;
            this.retry = retry ?? new[] { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5) };
        }

        // ------------------------------------------------------------------ küldés

        /// <summary>Küldés minden bekapcsolt csatornán, a háttérben (azonnal visszatér).</summary>
        public void Notify(string title, string text)
        {
            foreach (var c in Channels(Load()))
            {
                if (Interlocked.Increment(ref queued) > MaxQueue) { Interlocked.Decrement(ref queued); Log("Értesítés (" + c.Id + "): túl sok várakozó üzenet, ez kimarad."); continue; }
                Enqueue(c.Id, () => Deliver(c, title, text, 0));
            }
        }

        // csatornánként egy saját szál, sorban: egy elérhetetlen kiszolgáló (30 mp várakozás üzenetenként) ne foglalja le a kiszolgáló közös szálait
        readonly Dictionary<string, Queue<Action>> queues = new Dictionary<string, Queue<Action>>();
        void Enqueue(string id, Action a)
        {
            lock (queues)
            {
                Queue<Action> q;
                if (queues.TryGetValue(id, out q)) { q.Enqueue(a); return; }
                q = queues[id] = new Queue<Action>(); q.Enqueue(a);
                new Thread(() => Drain(id, q)) { IsBackground = true, Name = "ertesites-" + id }.Start();
            }
        }
        void Drain(string id, Queue<Action> q)
        {
            while (true)
            {
                Action a;
                lock (queues) { if (q.Count == 0) { queues.Remove(id); return; } a = q.Dequeue(); }
                try { if (!stop.IsCancellationRequested) a(); }
                catch (Exception ex) { Log("Értesítés (" + id + "): " + ex); }
                finally { Interlocked.Decrement(ref queued); }
            }
        }

        void Deliver(INotifyChannel c, string title, string text, int attempt)
        {
            string err = Try(c, title, text);
            if (err == null || stop.IsCancellationRequested) return;
            if (attempt >= retry.Length) { Log("Értesítés (" + c.Id + ") nem ment el: " + err); return; }
            // a várakozás nem foglal szálat
            Interlocked.Increment(ref queued);
            System.Threading.Tasks.Task.Delay(retry[attempt], stop.Token).ContinueWith(t => { if (t.IsCanceled) Interlocked.Decrement(ref queued); else Enqueue(c.Id, () => Deliver(c, title, text, attempt + 1)); }, System.Threading.Tasks.TaskScheduler.Default);
        }

        string Try(INotifyChannel c, string title, string text)
        {
            string err = null;
            try { c.Send(title, text, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return "leállás"; }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException) { err = SecretMask.Apply(ex.Message); }
            catch (Exception ex) { err = "Az értesítés küldése nem sikerült."; Log("Értesítés (" + c.Id + "): " + ex); }
            lock (gate) last[c.Id] = new Sent { Utc = Clock.UtcNow, Error = err };
            return err;
        }

        void Log(string msg) { using (Ctx.Enter(new WorkspaceContext(home))) AppState.Log(msg); }
        /// <summary>Nincs küldésre vagy ismétlésre váró üzenet.</summary>
        internal bool Idle { get { return Volatile.Read(ref queued) == 0; } }
        public void Dispose() { stop.Cancel(); }

        List<INotifyChannel> Channels(Dictionary<string, object> d)
        {
            var p = Policy(d); var res = new List<INotifyChannel>();
            foreach (var id in Ids) if (Bool(Sub(d, id), "be")) res.Add(Channel(id, Sub(d, id), p));
            return res;
        }
        INotifyChannel Channel(string id, Dictionary<string, object> s, OutboundPolicy p)
        {
            switch (id)
            {
                case "smtp": return new SmtpChannel(new SmtpChannel.Config { Host = Str(s, "kiszolgalo"), Port = Port(s), User = Str(s, "felhasznalo"), From = Str(s, "felado"), To = Str(s, "cimzett"), Password = SecretStore.Get(home, "smtp.jelszo") }, p);
                case "ntfy": return new NtfyChannel(SecretStore.Get(home, "ntfy.cim"), SecretStore.Get(home, "ntfy.token"), p);
                case "webhook": return new WebhookChannel(SecretStore.Get(home, "webhook.cim"), p);
                default: return new SynologyChannel();
            }
        }
        OutboundPolicy Policy(Dictionary<string, object> d) { return new OutboundPolicy { AllowInternalHttp = Bool(d, "belsoHttp"), TestAllow = testPolicy == null ? null : testPolicy.TestAllow }; }

        // ------------------------------------------------------------------ API

        /// <summary>A beállítás, titkok nélkül: a jelszavakról csak az, hogy be vannak-e állítva, a címekből csak a kiszolgáló neve.</summary>
        public string ToJson()
        {
            var d = Load(); var w = new JW().Obj().P("belsoHttp", Bool(d, "belsoHttp"));
            foreach (var id in Ids)
            {
                var s = Sub(d, id); w.Key(id).Obj().P("be", Bool(s, "be"));
                if (id == "smtp") { foreach (var k in new[] { "kiszolgalo", "felhasznalo", "felado", "cimzett" }) w.P(k, Str(s, k)); w.P("kapu", Port(s)).Key("jelszo").Obj().P("beallitva", SecretStore.Has(home, "smtp.jelszo")).End(); }
                if (id == "ntfy" || id == "webhook") { string u = SecretStore.Get(home, id + ".cim"); Uri x; w.Key("cim").Obj().P("beallitva", u != null).P("gep", u != null && Uri.TryCreate(u, UriKind.Absolute, out x) ? x.Host : "").End(); }
                if (id == "ntfy") w.Key("token").Obj().P("beallitva", SecretStore.Has(home, "ntfy.token")).End();
                if (id == "synology") w.P("elerheto", SynologyChannel.Available);
                Sent l; lock (gate) last.TryGetValue(id, out l);
                w.P("utolso", l == null ? "" : l.Utc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).P("hiba", l == null ? "" : l.Error ?? "").End();
            }
            return w.End().ToString();
        }

        /// <summary>Beállítás: csak a küldött mezők változnak; az üres jelszó vagy cím azt jelenti, hogy marad. Előbb minden érték ellenőrződik.</summary>
        public string Set(string body)
        {
            var n = Parse(body);
            string path = Path.Combine(home.App, FileName);
            Guard.CreateDirectory(home.App);
            var secrets = new List<KeyValuePair<string, string>>();
            Guard.Locked(path, () =>
            {
                var d = Load();
                if (n.ContainsKey("belsoHttp")) d["belsoHttp"] = Bool(n, "belsoHttp");
                foreach (var id in Ids)
                {
                    object raw; if (!n.TryGetValue(id, out raw)) continue;
                    var from = raw as Dictionary<string, object>; if (from == null) throw new ApiError(400, "Érvénytelen kérés.");
                    var s = Sub(d, id); d[id] = s;
                    if (from.ContainsKey("be")) s["be"] = Bool(from, "be");
                    if (id == "smtp")
                    {
                        foreach (var k in new[] { "kiszolgalo", "felhasznalo", "felado", "cimzett" }) if (from.ContainsKey(k)) s[k] = Str(from, k).Trim();
                        if (from.ContainsKey("kapu")) s["kapu"] = Port(from);
                    }
                    foreach (var k in id == "smtp" ? new[] { "jelszo" } : id == "ntfy" ? new[] { "cim", "token" } : id == "webhook" ? new[] { "cim" } : new string[0])
                        if (Str(from, k).Length > 0) secrets.Add(new KeyValuePair<string, string>(id + "." + k, Str(from, k).Trim()));
                }
                Validate(d, secrets);
                foreach (var kv in secrets) SecretStore.Set(home, kv.Key, kv.Value);
                Guard.WriteAllTextAtomic(path, Json.Serialize(d), new UTF8Encoding(false));
            });
            return ToJson();
        }

        void Validate(Dictionary<string, object> d, List<KeyValuePair<string, string>> secrets)
        {
            var p = Policy(d);
            Func<string, string> secret = k => secrets.Where(x => x.Key == k).Select(x => x.Value).LastOrDefault() ?? SecretStore.Get(home, k);
            try
            {
                foreach (var kv in secrets) if (kv.Value.Length > SecretStore.MaxLength || kv.Value.Any(char.IsControl)) throw new ArgumentException("Érvénytelen kérés.");
                foreach (var id in new[] { "ntfy", "webhook" })
                {
                    string u = secret(id + ".cim");
                    if (u != null && (Bool(Sub(d, id), "be") || secrets.Any(x => x.Key == id + ".cim"))) p.CheckUrl(u);
                    if (u == null && Bool(Sub(d, id), "be")) throw new ArgumentException("Az értesítés bekapcsolásához add meg a címet.");
                }
                var s = Sub(d, "smtp");
                if (Port(s) < 1 || Port(s) > 65535) throw new ArgumentException("A kapu 1 és 65535 közötti szám lehet.");
                foreach (var k in new[] { "felado", "cimzett" }) if (Str(s, k).Length > 0 && !SmtpChannel.ValidAddress(Str(s, k))) throw new ArgumentException("Hibás e-mail-cím.");
                if (Str(s, "kiszolgalo").Length > 0 && Uri.CheckHostName(Str(s, "kiszolgalo")) == UriHostNameType.Unknown) throw new ArgumentException("A levelezőkiszolgáló neve hibás.");
                if (Str(s, "felhasznalo").Any(char.IsControl) || Str(s, "felhasznalo").Length > 254) throw new ArgumentException("Érvénytelen kérés.");
                if (Bool(s, "be") && (Str(s, "kiszolgalo").Length == 0 || Str(s, "felado").Length == 0 || Str(s, "cimzett").Length == 0)) throw new ArgumentException("Az e-mailhez add meg a kiszolgálót, a feladót és a címzettet.");
                if (Bool(s, "be") && Str(s, "felhasznalo").Length > 0 && secret("smtp.jelszo") == null) throw new ArgumentException("Add meg az e-mail-fiók jelszavát.");
            }
            catch (ArgumentException ex) { throw new ApiError(400, ex.Message); }
        }

        /// <summary>Próbaüzenet egy bekapcsolt csatornán, megvárva az eredményt: <c>{ id }</c>.</summary>
        public string Test(string body, string lang)
        {
            string id = Str(Parse(body), "id");
            var c = Channels(Load()).FirstOrDefault(x => x.Id == id);
            if (c == null) throw new ApiError(400, "Ez az értesítés nincs bekapcsolva.");
            string err = Try(c, Langs.T("WStation – próba", lang), Langs.T("Így fognak kinézni a riasztások (fagy, nyomásesés, szél, felhőszakadás, hőség).", lang));
            if (err != null) throw new ApiError(502, err);
            return "{\"ok\":true}";
        }

        // ------------------------------------------------------------------ fájl

        Dictionary<string, object> Load()
        {
            string path = Path.Combine(home.App, FileName);
            if (!File.Exists(path)) return new Dictionary<string, object>();
            try { return Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
            catch (Exception ex) when (!(ex is IOException)) { Log("Az " + FileName + " sérült, az értesítések kikapcsolva: " + ex.Message); return new Dictionary<string, object>(); }
        }
        static Dictionary<string, object> Parse(string body)
        {
            Dictionary<string, object> d = null;
            try { d = Json.DeserializeObject(body ?? "") as Dictionary<string, object>; } catch (Exception) { }
            if (d == null) throw new ApiError(400, "Érvénytelen kérés.");
            return d;
        }
        static Dictionary<string, object> Sub(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v is Dictionary<string, object> ? (Dictionary<string, object>)v : new Dictionary<string, object>(); }
        static string Str(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v is string ? (string)v : ""; }
        static bool Bool(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) && v is bool && (bool)v; }
        static int Port(Dictionary<string, object> d) { object v; int n; return !d.TryGetValue("kapu", out v) ? 587 : int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out n) ? n : 0; }
    }
}
