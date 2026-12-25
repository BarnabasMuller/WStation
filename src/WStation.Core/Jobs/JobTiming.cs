#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using WStation.Core.Common;

namespace WStation.Core.Jobs
{
    /// <summary>Egy feladat ideje (PLAN-3.0 8.4): vagy rendszeres időköz, vagy a munkaterület helyi idejében megadott időpontok.</summary>
    sealed class JobTiming
    {
        static readonly string[] DayNames = { "SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT" };

        /// <summary>Időköz; nulla, ha időpontokhoz kötött.</summary>
        public TimeSpan Every { get; private set; }
        TimeSpan[] at = new TimeSpan[0];
        bool[] days;       // DayOfWeek szerint; null: minden nap
        TimeZoneInfo zone;

        public bool IsInterval { get { return Every > TimeSpan.Zero; } }

        public static JobTiming Interval(TimeSpan every)
        {
            if (every <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(every));
            return new JobTiming { Every = every };
        }

        public static JobTiming At(TimeZoneInfo zone, IEnumerable<DayOfWeek> days, params TimeSpan[] times)
        {
            if (times.Length == 0 || times.Any(t => t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))) throw new ArgumentException("Hibás időpont.", nameof(times));
            var r = new JobTiming { at = times.OrderBy(t => t).ToArray(), zone = zone };
            if (days != null)
            {
                r.days = new bool[7];
                foreach (var d in days) r.days[(int)d] = true;
                if (!r.days.Contains(true)) throw new ArgumentException("Nincs kiválasztott nap.", nameof(days));
            }
            return r;
        }

        /// <summary>A Beállítások ütemezéséből (ugyanaz a leírás, mint a Feladatütemezőnél). <c>null</c>: kikapcsolva. Hibás leírásnál <see cref="ArgumentException"/>.</summary>
        public static JobTiming From(ScheduleSpec s, TimeZoneInfo zone)
        {
            if (s.kind == "off") return null;
            if (s.kind == "interval")
            {
                if (s.minutes < 15 || s.minutes > 1440) throw new ArgumentException("Az időköz 15 és 1440 perc közötti lehet.");
                return Interval(TimeSpan.FromMinutes(s.minutes));
            }
            DateTime t;
            if ((s.kind != "daily" && s.kind != "weekly") || !DateTime.TryParseExact(s.time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) throw new ArgumentException("Hibás ütemezés.");
            if (s.kind == "daily") return At(zone, null, t.TimeOfDay);
            var idx = (s.days ?? new List<string>()).Select(d => Array.IndexOf(DayNames, d)).ToList();
            if (idx.Count == 0 || idx.Contains(-1)) throw new ArgumentException("Hibás ütemezés.");
            return At(zone, idx.Select(i => (DayOfWeek)i), t.TimeOfDay);
        }

        /// <summary>Az időzítés azonosítója: ha a mentett állapotétól eltér, a mentett következő időpont nem érvényes.</summary>
        public string Signature
        {
            get
            {
                if (IsInterval) return "P" + ((long)Every.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return zone.Id + "|" + string.Join(",", at.Select(t => t.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture))) + "|" + (days == null ? "*" : string.Concat(days.Select(d => d ? '1' : '0')));
            }
        }

        /// <summary>Az első időpont <paramref name="afterUtc"/> után (UTC). Csak időpontokhoz kötött feladatnál.</summary>
        public DateTime Next(DateTime afterUtc)
        {
            var today = TimeZoneInfo.ConvertTimeFromUtc(afterUtc, zone).Date;
            for (int i = -1; i <= 8; i++)
            {
                var day = today.AddDays(i);
                if (days != null && !days[(int)day.DayOfWeek]) continue;
                foreach (var t in at) { var u = ToUtc(day + t); if (u > afterUtc) return u; }
            }
            throw new InvalidOperationException("Nincs következő időpont.");
        }

        // tavasszal a kimaradó óra helyett a következő érvényes időpont; ősszel a kétszer előforduló órából csak az első
        DateTime ToUtc(DateTime local)
        {
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(1).AddSeconds(-local.Second);
            var off = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
            return DateTime.SpecifyKind(local - off, DateTimeKind.Utc);
        }
    }
}
