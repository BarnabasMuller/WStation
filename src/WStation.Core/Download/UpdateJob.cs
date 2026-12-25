#nullable disable
using System;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    /// <summary>
    /// A Megjelenítő letöltései a belépett munkaterületen, a program saját folyamatában (3.5, PLAN-3.0 8.1): a Frissítés gomb, a METAR
    /// „Letöltés most”, a mentés és a próbaértesítés. A Letöltő.exe ezekhez nem kell (csak a Feladatütemezőnek).
    /// </summary>
    sealed class UpdateJob
    {
        /// <summary>Ennél tovább nem fut egy letöltés (12.3).</summary>
        static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

        readonly CancellationTokenSource cts = new CancellationTokenSource();
        readonly ManualResetEventSlim done = new ManualResetEventSlim();
        volatile bool byUser;

        /// <summary>Megszakítás: a már letöltött napok mentődnek, a többit a következő frissítés pótolja.</summary>
        public void Cancel() { byUser = true; cts.Cancel(); }
        public bool Wait(TimeSpan t) { return done.Wait(t); }

        /// <summary>A Frissítés gomb letöltése. Az eredmény a munkaterület <c>DownloadOk</c> / <c>DownloadMessage</c> mezőibe kerül.</summary>
        public void Run()
        {
            var ws = Ctx.Current;
            try
            {
                ws.Status = "downloading";
                ws.Progress = "A letöltő indul...";
                using (var timer = new Timer(_ => cts.Cancel(), null, Limit, Timeout.InfiniteTimeSpan))
                {
                    var r = Engine(ws, new DownloadOptions
                    {
                        Progress = (level, msg, line) => { if (!msg.StartsWith("=====") && !msg.StartsWith("-----")) ws.Progress = msg; }
                    }, cts.Token).Run();
                    ws.DownloadOk = r.Code == 0 && !r.Cancelled && !r.NetworkError;
                    ws.DownloadMessage = r.Cancelled && r.Code == 0 ? (byUser
                        ? "A letöltés megszakítva. A már letöltött napok megmaradtak; a többit a következő frissítés pótolja."
                        : "A letöltés fél óra alatt sem fejeződött be, ezért leállítottam. A már letöltött napok megmaradtak; a többit a következő frissítés pótolja.") : Text(r.Code);
                }
            }
            catch (Exception ex)
            {
                ws.DownloadOk = false; ws.DownloadMessage = "A letöltő nem indítható: " + ex.Message;
            }
            finally
            {
                ws.Update = null;
                done.Set();
                Interlocked.Increment(ref ws.DownloadSerial);
            }
        }

        /// <summary>A kilépési kód a felhasználónak.</summary>
        internal static string Text(int code)
        {
            switch (code)
            {
                case 0: return "Letöltés kész.";
                case 6: return "A letöltés részben sikerült: hálózati hiba történt (van internet?).";
                case 1: return "A letöltőnek hiányzik az API kulcs vagy az állomás azonosítója. Indítsd el egyszer a Letöltő.exe-t dupla kattintással, és add meg őket.";
                case 2: return "Az API kulcs érvénytelen vagy lejárt. Ellenőrizd: appdata_letöltő\\beallitasok.ini";
                case 3: return "Az adatfájl zárolva volt (nyitva van Excelben?), nem minden új adat mentődött.";
                case 4: return "A letöltő épp fut (pl. ütemezett feladatként). Próbáld újra kicsit később.";
                case 5: return "A letöltőnek nincs írási joga a mappához.";
                default: return "A letöltés hibával ért véget (kód " + code + "). Részletek: appdata_letöltő\\lekerdezes_naplo.log";
            }
        }

        static DownloadEngine Engine(WorkspaceContext ws, DownloadOptions o, CancellationToken ct)
        {
            o.Handler = ws.Http;
            if (Host.Notifier != null) o.Notify = Host.Notifier.Notify;
            return new DownloadEngine(ws.L, ws.Home.Base, o, ct);
        }

        /// <summary>Csak a felhőzet-ellenőrzés (METAR) letöltése, időkorláttal.</summary>
        public static DownloadResult Metar(TimeSpan limit)
        {
            using (var c = new CancellationTokenSource(limit)) return Engine(Ctx.Current, new DownloadOptions { MetarOnly = true }, c.Token).Run();
        }

        /// <summary>Biztonsági mentés; <paramref name="force"/>: akkor is, ha még nem esedékes.</summary>
        public static DownloadResult Backup(bool force) { return Engine(Ctx.Current, new DownloadOptions { LockTimeout = TimeSpan.FromSeconds(5) }, default).BackupOnly(force); }
    }
}
