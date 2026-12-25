using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using WStation.Core;
using WStation.Core.Common;
using WStation.Core.Jobs;
using Xunit;

namespace WStation.Tests
{
    /// <summary>5.4 (PLAN-3.0 8.4): ütemező – pótlás, hibakezelés, óraugrás, nyári időszámítás; léptetett órával.</summary>
    public class UtemezoTests
    {
        static readonly TimeZoneInfo Bp = Tz.Find("Central Europe Standard Time");
        static DateTime U(string s) => DateTime.ParseExact(s, "yyyy-MM-dd HH:mm", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

        /// <summary>Az ütemező léptetett monoton és rendszerórával; a feladatok szálon futnak, a <see cref="Kor"/> megvárja őket.</summary>
        sealed class Pad : IDisposable
        {
            public readonly string Fajl;
            public TimeSpan Mono;
            public readonly List<JobSpec> Feladatok = new();
            public readonly List<string> Riasztas = new(), Naplo = new();
            public JobScheduler S;
            readonly IDisposable ora;
            public Pad(string most)
            {
                string d = TesztKornyezet.UjMappa("utemezo"); Directory.CreateDirectory(d);
                Fajl = Path.Combine(d, "rendszer", JobScheduler.FileName);
                ora = Clock.Freeze(U(most));
                S = Uj();
            }
            JobScheduler Uj() => new(Fajl, () => Feladatok, (_, t) => { lock (Naplo) Naplo.Add(t); }, (s, t) => { lock (Riasztas) Riasztas.Add(s.Id + ": " + t); }, () => Mono);
            public void Kor()
            {
                S.Tick();
                var sw = Stopwatch.StartNew();
                while (!S.Idle) { Assert.True(sw.Elapsed.TotalSeconds < 180, "nem végzett"); Thread.Sleep(2); }
            }
            public void Telik(TimeSpan t) { Mono += t; Clock.Advance(t); }
            public void Lep(TimeSpan ossz, TimeSpan lepes) { for (var t = TimeSpan.Zero; t < ossz; t += lepes) { Telik(lepes); Kor(); } }
            public void Ujraindit(TimeSpan allt) { Assert.True(S.Stop(TimeSpan.FromSeconds(10))); Clock.Advance(allt); Mono = TimeSpan.Zero; S = Uj(); }
            public void Dispose() { S.Dispose(); ora.Dispose(); }
        }
        static JobSpec F(JobTiming t, Func<CancellationToken, JobOutcome> f, string tipus = "x", string ws = "alap") => new() { Workspace = ws, Type = tipus, Timing = t, Run = f };
        static JobTiming Napi(params string[] ido) => JobTiming.At(Bp, null, ido.Select(TimeSpan.Parse).ToArray());
        static readonly TimeSpan Perc = TimeSpan.FromMinutes(1), Ora = TimeSpan.FromHours(1);

        [Fact]
        public void Az_idokoz_szerint_fut_es_az_ora_ugrasa_nem_hat_ra()
        {
            using var p = new Pad("2026-06-01 10:00"); int n = 0;
            p.Feladatok.Add(F(JobTiming.Interval(Ora), _ => { Interlocked.Increment(ref n); return JobOutcome.Ok(); }));
            p.Kor(); Assert.Equal(1, n);
            p.Lep(3 * Ora, 10 * Perc); Assert.Equal(4, n);
            Clock.Advance(TimeSpan.FromDays(30)); p.S.Tick(); Thread.Sleep(50); Assert.Equal(4, n);
            Clock.Advance(TimeSpan.FromDays(-60)); p.S.Tick(); Thread.Sleep(50); Assert.Equal(4, n);
            p.Lep(Ora, 10 * Perc); Assert.Equal(5, n);
        }

        [Fact]
        public void A_kimaradt_futas_egyszer_potlodik()
        {
            using var p = new Pad("2026-06-01 10:00"); int napi = 0, ora = 0;
            p.Feladatok.Add(F(Napi("06:00"), _ => { Interlocked.Increment(ref napi); return JobOutcome.Ok(); }, "napi"));
            p.Feladatok.Add(F(JobTiming.Interval(Ora), _ => { Interlocked.Increment(ref ora); return JobOutcome.Ok("rendben"); }, "ora"));
            p.Kor(); Assert.Equal((0, 1), (napi, ora));
            p.Ujraindit(TimeSpan.FromDays(5));   // öt napi és százhúsz óránkénti futás maradt ki
            p.Kor(); Assert.Equal((1, 2), (napi, ora));
            p.Lep(50 * Perc, 10 * Perc); Assert.Equal((1, 2), (napi, ora));
            p.Ujraindit(5 * Perc);               // semmi nem maradt ki
            p.Kor(); Assert.Equal((1, 2), (napi, ora));
            p.Lep(5 * Perc, Perc); Assert.Equal((1, 3), (napi, ora));
            var l = p.S.List().Single(x => x.Type == "ora");
            Assert.Equal(("rendben", (JobResult?)JobResult.Ok), (l.Message, l.LastResult));
        }

        [Fact]
        public void Hibanal_novekvo_varakozas_a_harmadiknal_egy_ertesites()
        {
            using var p = new Pad("2026-06-01 10:00"); var mikor = new List<int>(); bool jo = false;
            p.Feladatok.Add(F(JobTiming.Interval(Ora), _ => { mikor.Add((int)p.Mono.TotalMinutes); if (jo) return JobOutcome.Ok(); throw new IOException("nincs hálózat"); }));
            p.Kor(); p.Lep(150 * Perc, Perc);
            Assert.Equal(new[] { 0, 1, 6, 21, 81, 141 }, mikor);
            Assert.Equal(new[] { "alap/x: nincs hálózat" }, p.Riasztas);
            p.Ujraindit(Perc);   // a hibák száma és a várakozás túléli az újraindítást
            p.Kor(); Assert.Equal(6, mikor.Count);
            jo = true; p.Lep(51 * Perc, Perc);
            Assert.Equal((7, 0), (mikor.Count, p.S.List()[0].Failures));
            jo = false; p.Lep(70 * Perc, Perc);   // siker után elölről: újra a harmadiknál szól
            Assert.Equal(2, p.Riasztas.Count);
        }

        [Fact]
        public void Foglalt_munkaterulet_nem_hiba()
        {
            using var p = new Pad("2026-06-01 10:00"); int n = 0;
            p.Feladatok.Add(F(JobTiming.Interval(Ora), _ => { n++; return JobOutcome.Busy("foglalt"); }));
            p.Kor(); p.Lep(20 * Perc, Perc);
            Assert.Equal(5, n); Assert.Empty(p.Riasztas); Assert.Equal(0, p.S.List()[0].Failures);
        }

        [Theory]
        // tavasz: 2026-03-29 02:00 → 03:00; a 02:30 helyett az első érvényes időpont (03:00 = 01:00 UTC)
        [InlineData("02:30", "2026-03-28 12:00", "2026-03-29 01:00", "2026-03-30 00:30")]
        // ősz: 2026-10-25 03:00 → 02:00; a 02:30 kétszer van, csak az első (00:30 UTC) számít
        [InlineData("02:30", "2026-10-24 12:00", "2026-10-25 00:30", "2026-10-26 01:30")]
        [InlineData("06:00", "2026-03-28 12:00", "2026-03-29 04:00", "2026-03-30 04:00")]
        [InlineData("06:00", "2026-10-24 12:00", "2026-10-25 05:00", "2026-10-26 05:00")]
        public void Nyari_idoszamitas_valtasa(string ido, string most, string elso, string masodik)
        {
            var t = Napi(ido);
            Assert.Equal(U(elso), t.Next(U(most)));
            Assert.Equal(U(masodik), t.Next(U(elso)));

            using var p = new Pad(most); var mikor = new List<DateTime>();
            p.Feladatok.Add(F(t, _ => { mikor.Add(Clock.UtcNow); return JobOutcome.Ok(); }));
            p.Kor(); p.Lep(TimeSpan.FromHours(42), 10 * Perc);
            Assert.Equal(new[] { U(elso), U(masodik) }, mikor);
        }

        /// <summary>Linuxon a Windows-azonosító nem ismert: minden választható időzónának ott is a sajátja legyen, ne a gépé.</summary>
        [Fact]
        public void Minden_valaszthato_idozona_mukodik_ezen_a_rendszeren()
        {
            Assert.Equal((1, 2), (Bp.GetUtcOffset(U("2026-01-15 12:00")).Hours, Bp.GetUtcOffset(U("2026-07-15 12:00")).Hours));
            using (Ctx.Enter(new WorkspaceContext(Layout.For(TesztKornyezet.UjMappa("idozona")))))
                foreach (var z in Tz.Zones)
                {
                    // Windowson ebben a beállításban (InvariantGlobalization) csak a Windows-név él, Linuxon csak az IANA
                    if (!TimeZoneInfo.TryFindSystemTimeZoneById(z[OperatingSystem.IsWindows() ? 1 : 0], out var vart)) vart = TimeZoneInfo.FindSystemTimeZoneById(z[0].Replace("Kiev", "Kyiv"));
                    Assert.True(Tz.Set(z[0]), z[0]); Assert.Equal(z[0], Tz.Iana);
                    foreach (var u in new[] { U("2026-01-15 12:00"), U("2026-07-15 12:00") })
                        Assert.True(vart.GetUtcOffset(u) == Tz.Zone.GetUtcOffset(u), z[0]);
                }
        }

        [Fact]
        public void Heti_utemezes_es_hibas_leirasok()
        {
            var t = JobTiming.From(new ScheduleSpec { kind = "weekly", time = "07:15", days = new() { "MON", "SAT" } }, Bp);
            Assert.Equal(U("2026-06-06 05:15"), t.Next(U("2026-06-01 06:00")));   // hétfő 08:00 után a szombat
            Assert.Equal(U("2026-06-08 05:15"), t.Next(U("2026-06-06 05:15")));
            Assert.Null(JobTiming.From(new ScheduleSpec(), Bp));
            foreach (var s in new[] { new ScheduleSpec { kind = "interval", minutes = 1 }, new ScheduleSpec { kind = "daily", time = "25:00" }, new ScheduleSpec { kind = "weekly" },
                new ScheduleSpec { kind = "weekly", days = new() { "XXX" } }, new ScheduleSpec { kind = "valami" }, new ScheduleSpec { kind = "daily", time = null } })
                Assert.Throws<ArgumentException>(() => JobTiming.From(s, Bp));
        }

        [Fact]
        public void A_visszaallitott_ora_nem_allitja_le_a_napi_feladatot()
        {
            using var p = new Pad("2030-01-01 12:00"); int n = 0;   // hibás dátummal indult
            p.Feladatok.Add(F(Napi("06:00"), _ => { n++; return JobOutcome.Ok(); }));
            p.Kor(); Clock.Advance(U("2026-06-01 12:00") - U("2030-01-01 12:00")); p.Kor();
            Assert.Equal(U("2026-06-02 04:00"), p.S.List()[0].NextUtc);
            p.Lep(TimeSpan.FromDays(1), 30 * Perc); Assert.Equal(1, n);
            // a már lefutott időpont egyórás visszaállítás után sem fut még egyszer
            Clock.Advance(U("2026-06-02 03:30") - Clock.UtcNow); p.Lep(2 * Ora, 10 * Perc); Assert.Equal(1, n);
        }

        [Fact]
        public void Egy_munkaterulet_sorban_a_tobbi_parhuzamosan()
        {
            using var p = new Pad("2026-06-01 10:00");
            int a = 0, aMax = 0; using var ketto = new Barrier(2);
            JobOutcome Sorban() { int x = Interlocked.Increment(ref a); aMax = Math.Max(aMax, x); Thread.Sleep(30); Interlocked.Decrement(ref a); return JobOutcome.Ok(); }
            for (int i = 0; i < 4; i++) p.Feladatok.Add(F(JobTiming.Interval(Ora), _ => Sorban(), "t" + i, "egy"));
            foreach (var ws in new[] { "b", "c" }) p.Feladatok.Add(F(JobTiming.Interval(Ora), _ => ketto.SignalAndWait(15000) ? JobOutcome.Ok() : JobOutcome.Fail("nem párhuzamos"), "t", ws));
            p.Kor();
            Assert.Equal(1, aMax); Assert.All(p.S.List(), x => Assert.Equal(JobResult.Ok, x.LastResult));
        }

        [Fact]
        public void Idokorlat_es_leallas()
        {
            using var p = new Pad("2026-06-01 10:00"); int n = 0;
            var f = F(JobTiming.Interval(Ora), ct => { n++; ct.WaitHandle.WaitOne(20000); ct.ThrowIfCancellationRequested(); return JobOutcome.Ok(); });
            f.Limit = TimeSpan.FromMilliseconds(100); p.Feladatok.Add(f);
            p.Kor();
            Assert.Contains("ezért megszakítottam", p.S.List()[0].Message); Assert.Equal(1, p.S.List()[0].Failures);
            f.Limit = Ora; p.Telik(Perc); p.S.Tick();
            var sw = Stopwatch.StartNew(); while (Volatile.Read(ref n) < 2) { Assert.True(sw.Elapsed.TotalSeconds < 20); Thread.Sleep(2); }
            sw.Restart(); Assert.True(p.S.Stop(TimeSpan.FromSeconds(10))); Assert.True(sw.Elapsed.TotalSeconds < 5);
            Assert.Equal(1, p.S.List()[0].Failures);   // a leállás nem számít hibának
        }

        [Fact]
        public void Atallitas_torles_futtatas_most_es_serult_allapot()
        {
            using var p = new Pad("2026-06-01 10:00"); int n = 0;
            JobSpec Uj(JobTiming t) => F(t, _ => { n++; return JobOutcome.Ok(); });
            p.Feladatok.Add(Uj(JobTiming.Interval(Ora))); p.Kor(); Assert.Equal(1, n);
            Assert.True(p.S.RunNow("alap/x")); Assert.False(p.S.RunNow("alap/nincs")); p.Kor(); Assert.Equal(2, n);
            p.Feladatok[0] = Uj(Napi("06:00")); p.S.Refresh(); p.Kor(); Assert.Equal(U("2026-06-02 04:00"), p.S.List()[0].NextUtc);
            p.Feladatok.Clear(); p.S.Refresh(); p.Kor(); Assert.Empty(p.S.List());
            p.Feladatok.Add(Uj(Napi("06:00")));
            File.WriteAllText(p.Fajl, "{félbe"); p.Ujraindit(Perc); p.Kor();
            Assert.Equal(2, n); Assert.Contains(p.Naplo, x => x.Contains("sérült")); Assert.Equal("{félbe", File.ReadAllText(p.Fajl + ".serult"));
        }

        [Fact]
        public void A_hatterszal_magatol_futtat()
        {
            int n = 0; string d = TesztKornyezet.UjMappa("utemezo-szal");
            using var s = new JobScheduler(Path.Combine(d, "a.json"), () => new[] { F(JobTiming.Interval(TimeSpan.FromMilliseconds(100)), _ => { Interlocked.Increment(ref n); return JobOutcome.Ok(); }) }, null, null);
            s.Start();
            var sw = Stopwatch.StartNew(); while (Volatile.Read(ref n) < 4) { Assert.True(sw.Elapsed.TotalSeconds < 20); Thread.Sleep(5); }
        }

        // ------------------------------------------------------------------ a munkaterületek feladatai

        [Fact]
        public void A_munkateruletek_letoltese_utemezve_hiba_es_kulcs_nelkul()
        {
            string home = DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("utemezo-ws"));
            var reg = new WorkspaceRegistry(home, true, _ => { });
            string b = reg.Create("Második").Id, c = reg.Create("Beállítatlan").Id;
            DownloadEngineTests.Mappa(reg.Find(b).Folder, "ITESZT2", "TESZTKULCS0000000000000000000002");
            using var wu = new DownloadEngineTests.HamisWu { Kulon = u => u.Contains("ITESZT2") ? DownloadEngineTests.HamisWu.Valasz("{}", HttpStatusCode.Unauthorized) : null };
            var j = new WorkspaceJobs(reg, wu); var mono = TimeSpan.Zero;
            using var s = j.NewScheduler(() => mono);
            void Kor()
            {
                s.Tick(); var sw = Stopwatch.StartNew();
                while (!s.Idle) { Assert.True(sw.Elapsed.TotalSeconds < 180, "nem végzett"); Thread.Sleep(10); }
            }
            Kor();
            Assert.Equal(new[] { "/takaritas", "alap/letoltes", "alap/mentes", b + "/letoltes", b + "/mentes" }.OrderBy(x => x, StringComparer.Ordinal), s.List().Select(x => x.Id).Where(x => !x.StartsWith(c + "/")));
            Assert.DoesNotContain(s.List(), x => x.Id == c + "/letoltes");
            Assert.Equal(JobResult.Ok, s.List().Single(x => x.Id == "alap/letoltes").LastResult);
            Assert.True(File.Exists(Path.Combine(Layout.For(home).Data, "idojaras_adatok.csv")));
            Assert.False(reg.IsLoaded(b));   // a letöltés nem tölti be a munkaterületet

            mono += Perc; Kor(); mono += 5 * Perc; Kor();   // a 3. hiba: értesítés a saját munkaterületén
            var l = JsonDocument.Parse(File.ReadAllText(Path.Combine(Layout.For(reg.Find(b).Folder).App, NotificationCenter.FileName))).RootElement;
            Assert.Equal(1, l.GetArrayLength());
            Assert.Equal("Az automatikus letöltés nem sikerül", l[0].GetProperty("cim").GetString());
            Assert.False(File.Exists(Path.Combine(Layout.For(home).App, NotificationCenter.FileName)));
            Assert.DoesNotContain("TESZTKULCS", File.ReadAllText(Path.Combine(home, "rendszer", JobScheduler.FileName)));

            j.SetSchedule("alap", new ScheduleSpec { kind = "daily", time = "05:00" }); j.SetSchedule(b, new ScheduleSpec());
            s.Refresh(); Kor();
            Assert.DoesNotContain(s.List(), x => x.Id == b + "/letoltes");
            Assert.Equal(("daily", "05:00", "off"), (new WorkspaceJobs(reg).GetSchedule("alap").kind, new WorkspaceJobs(reg).GetSchedule("alap").time, new WorkspaceJobs(reg).GetSchedule(b).kind));
            Assert.Throws<KeyNotFoundException>(() => j.SetSchedule("nincs", new ScheduleSpec()));
        }

        [Fact]
        public void Futo_feladat_alatt_a_munkaterulet_nem_torolheto_es_mas_mappaba_nem_ir()
        {
            var reg = new WorkspaceRegistry(DownloadEngineTests.Mappa(TesztKornyezet.UjMappa("utemezo-ws")), true, _ => { });
            string b = reg.Create("Második").Id;
            using (var l = reg.EnterJob(b))
            {
                Assert.Throws<InvalidOperationException>(() => reg.Remove(b));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(reg.Home, "x.txt"), "x"));
            }
            Assert.NotNull(reg.Remove(b));
        }
    }
}
