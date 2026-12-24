#nullable disable
using System;
using System.Threading;

namespace WStation.Core
{
    /// <summary>
    /// Egy munkaterület minden futás közbeni állapota (PLAN-3.0 6.2, „Leltár – a mai írható statikus állapot sorsa”).
    /// A korábbi statikus mezők (<c>AppState</c>, <c>Tz</c>, <c>Loader.gapSec</c>, <c>Cloud</c>, <c>DroughtStore</c>) ma tulajdonságok, amelyek
    /// a <see cref="Ctx.Current"/>-ből olvasnak; a hívási helyek nem változtak. A mezők neve és kezdőértéke a régi statikus mezőé.
    /// A <c>ref</c>-fel átadott mezők (<see cref="busy"/>, <see cref="DownloadSerial"/>) mezők maradnak – tulajdonságra nem lehet <c>ref</c>-et venni –,
    /// ezeknél a hívási hely <c>Ctx.Current.&lt;mező&gt;</c>.
    /// </summary>
    sealed class WorkspaceContext
    {
        public WorkspaceContext(Layout l) : this(l, null, null) { }

        /// <summary>2.2: a nyilvántartás ezt használja – <paramref name="guard"/> a munkaterületenkénti őr (alapból: a <c>l.Base</c> mappa), <paramref name="id"/> az azonosító, <paramref name="home"/> az otthonmappa (2.3; alapból maga a munkaterület).</summary>
        public WorkspaceContext(Layout l, WorkspaceGuard guard, string id, Layout home = null)
        {
            L = l ?? throw new ArgumentNullException(nameof(l));
            Guard = guard ?? new WorkspaceGuard(l.Base);
            Id = id;
            Home = home ?? l;
            WorkspaceGuard.Install();   // a Guard horog a munkaterületi őrhöz (egyszer, ártalmatlanul ismételhető)
        }

        /// <summary>A munkaterület azonosítója a nyilvántartásban (<c>[a-z0-9]{1,16}</c>); nyilvántartáson kívüli (teszt, önteszt) környezetnél <c>null</c>.</summary>
        public readonly string Id;

        /// <summary>2.2: a munkaterület írásőre – a <see cref="Common.Guard"/> minden írásnál ezt is megkérdezi, ha a kód ebben a környezetben fut (PLAN-3.0 6.3).</summary>
        public readonly WorkspaceGuard Guard;

        /// <summary>2.3: az otthonmappa (az alap munkaterület és a programok mappája) – a Letöltőt innen indítjuk, bármelyik munkaterülethez.</summary>
        public readonly Layout Home;

        /// <summary>Az alap munkaterület-e (a mappája maga az otthonmappa).</summary>
        public bool IsHome { get { return ReferenceEquals(Home, L); } }

        // ---- AppState (Api.cs)
        /// <summary>A munkaterület mappái. Csak olvasható (2.2): az őr (<see cref="Guard"/>) a mappához kötött; az önteszt külön munkaterületbe lép.</summary>
        public readonly Layout L;
        public Settings S = new Settings();
        public volatile Dataset Data;
        public volatile string Status = "loading"; // loading | downloading | ready | nodata | error
        public volatile string Message = "";
        public volatile string Progress = "";
        public volatile string DownloadMessage = "";
        public volatile bool DownloadOk = true;
        public long DownloadSerial;
        public int busy;
        public bool backupChecked;
        /// <summary>3.5: a futó letöltés (Frissítés gomb), vagy <c>null</c>.</summary>
        public volatile Download.UpdateJob Update;
        /// <summary>Teszthez: a letöltések hálózati rétege; <c>null</c>: a valódi.</summary>
        internal System.Net.Http.HttpMessageHandler Http;

        // ---- Tz (Data.cs): a helyi időzóna (Beállítások › Helyszín, megjelenito.ini Idozona; alapból Europe/Budapest)
        public TimeZoneInfo Zone = Tz.Find("Central Europe Standard Time");
        public string Iana = "Europe/Budapest";

        // ---- Loader (Data.cs): a napi lefedettségben ennél hosszabb szünet hiány (a „HianyPerc” beállításból)
        public long GapSec = 900;

        // ---- Cloud: az állomás „tiszta égbolti” burkológörbéjének gyorsítótára (melyik adatsorhoz készült, és maga a görbe)
        public Dataset CloudEnvFor;
        public double[,] CloudEnv;

        // ---- DroughtStore: a szarazsag.json gyorsítótára és a javítási megjegyzés
        public DConfig DroughtCached;
        public string DroughtRepairNote;
    }

    /// <summary>
    /// A futó kód munkaterület-környezete (PLAN-3.0 6.2): <see cref="AsyncLocal{T}"/>, így a szálkészletbe adott munkák és az új szálak is
    /// öröklik. Minden API-kérés és háttérmunka a legelején belép: <c>using (Ctx.Enter(ws)) { … }</c>.
    /// Belépés nélkül a <see cref="Current"/> kivételt dob – nincs alapértelmezés, így egy elfelejtett belépés nem ír csendben rossz mappába.
    /// </summary>
    static class Ctx
    {
        static readonly AsyncLocal<WorkspaceContext> current = new AsyncLocal<WorkspaceContext>();

        /// <summary>A belépett munkaterület; belépés nélkül <see cref="InvalidOperationException"/>.</summary>
        public static WorkspaceContext Current
        {
            get
            {
                return current.Value ?? throw new InvalidOperationException(
                    "Nincs munkaterület-környezet: a kód Ctx.Enter(...) nélkül fut (PLAN-3.0 6.2).");
            }
        }

        /// <summary>Van-e belépett munkaterület (kivétel nélkül – naplózáshoz, ellenőrzéshez).</summary>
        public static bool HasCurrent { get { return current.Value != null; } }

        /// <summary>Belépés a munkaterületbe a visszaadott érték eldobásáig; utána az előző környezet áll vissza. Beágyazható.</summary>
        public static IDisposable Enter(WorkspaceContext ws)
        {
            if (ws == null) throw new ArgumentNullException(nameof(ws));
            var prev = current.Value;
            current.Value = ws;
            return new Restore(prev);
        }

        sealed class Restore : IDisposable
        {
            readonly WorkspaceContext prev;
            bool done;
            public Restore(WorkspaceContext prev) { this.prev = prev; }
            public void Dispose()
            {
                if (done) return;
                done = true;
                current.Value = prev;
            }
        }
    }
}
