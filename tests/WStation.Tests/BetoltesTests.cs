using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WStation.Core;
using WStation.Core.Common;
using Xunit;

namespace WStation.Tests
{
    /// <summary>3.4 (PLAN-3.0 8.3): a mérések betöltése – az értelmezés a 2.x szabályai szerint, gyorsítótár, sérült gyorsítótár.</summary>
    public class BetoltesTests
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const long T0 = 1788256800;
        internal static readonly string Fejlec = "stationID;obsTimeLocal;obsTimeUtc;epoch;tz;lat;lon;qcStatus;" + string.Join(";", Col.Names) + ";units";

        internal static Layout Mappa(string allomas = "ITESZT1")
        {
            _ = TesztKornyezet.Gyoker;
            var l = Layout.For(TesztKornyezet.UjMappa("betoltes"));
            l.Ensure();
            Directory.CreateDirectory(l.DlApp);
            File.WriteAllText(l.DlIni, "ApiKey=x\r\nStationId=" + allomas + "\r\n", new UTF8Encoding(true));
            return l;
        }
        internal static Dataset Tolt(Layout l)
        {
            using (Ctx.Enter(new WorkspaceContext(l))) return Loader.Load(l, Settings.Load(l), null);
        }
        internal static string Sor(long t, string temp = "12,5", string st = "ITESZT1") => st + ";2026-09-01 12:00:00;2026-09-01T10:00:00Z;" + t.ToString(Inv) + ";Europe/Budapest;47,1;19,6;1;" + string.Join(";", Col.Names.Select((_, i) => i == Col.TA ? temp : (i * 1.5).ToString(Inv).Replace('.', ','))) + ";m\r\n";
        static string Csv(Layout l, string nev = "idojaras_adatok.csv") => Path.Combine(l.Data, nev);
        static void Ir(string f, string s) => File.WriteAllText(f, s, new UTF8Encoding(true));

        internal static void Egyezik(Dataset a, Dataset b)
        {
            Assert.Equal(a.T, b.T); Assert.Equal(a.Qc, b.Qc); Assert.Equal(a.Flags, b.Flags);
            for (int c = 0; c < Col.Count; c++) Assert.Equal(a.C[c], b.C[c]);
            Assert.Equal((a.N, a.Station, a.Lat, a.Lon, a.DuplicateRows), (b.N, b.Station, b.Lat, b.Lon, b.DuplicateRows));
        }

        /// <summary>A 2.x soronkénti értelmezése (szövegként), mintának.</summary>
        static float Regi(string s, bool vesszo)
        {
            s = s.Trim();
            if (s.Length == 0) return float.NaN;
            if (vesszo) s = s.Replace(',', '.');
            return double.TryParse(s, NumberStyles.Float, Inv, out double v) ? (float)v : float.NaN;
        }

        [Theory]
        [InlineData(';')] [InlineData(',')] [InlineData('\t')]
        public void Furcsa_ertekek_a_2_x_szabalyai_szerint(char d)
        {
            var ertekek = new[] { "12.5", " 12.5 ", "-0", "+3.25", "1e2", "1E-3", ".5", "5.", "", " ", "abc", "1.2.3", "NaN", "Infinity", "1 000", "0x10", "1e400", "123456789.123456789", "0.1", "\"7.5\"", "\"1\"\"2\"", "é", "\u00A07.5", "3.4028236e38", "(5)", "5%", new string('1', 80) + ".5" };
            if (d != ',') ertekek = ertekek.Concat(new[] { "12,5", "1,2,3", ",5", "-0,25" }).ToArray();
            var l = Mappa();
            var sb = new StringBuilder("stationID" + d + "epoch" + d + "obsTimeLocal" + d + "tempAvg" + d + "qcStatus" + d + "ismeretlen\n");
            for (int i = 0; i < ertekek.Length; i++) sb.Append("iteszt1" + d + (T0 + i * 300) + d + "x" + d + ertekek[i] + d + (i % 5 - 2) + (i % 2 == 0 ? "\r\n" : "\n"));
            sb.Append("ITESZT1" + d + "nem szám" + d + "x\r\n\r\n\n" + "ITESZT1" + d + (T0 + 90000) + "\r\r\n" + "ITESZT1" + d + " " + (T0 + 90300) + " " + d + "x" + d + "1" + d + "0" + d + "a" + d + "többlet\r\n");
            Ir(Csv(l), sb.ToString());
            var ds = Tolt(l);
            Assert.Equal(ertekek.Length + 2, ds.N);
            for (int i = 0; i < ertekek.Length; i++)
            {
                string e = ertekek[i].StartsWith('"') ? ertekek[i].Substring(1, ertekek[i].Length - 2).Replace("\"\"", "\"") : ertekek[i];
                Assert.True(Regi(e, d != ',').Equals(ds.C[Col.TA][i]), "„" + ertekek[i] + "”: " + ds.C[Col.TA][i]);
                Assert.Equal(Math.Max(-1, Math.Min(1, i % 5 - 2)), ds.Qc[i]);
                Assert.True(float.IsNaN(ds.C[Col.TH][i]));
            }
            Assert.Contains(ds.Warnings, w => w.Contains("1 értelmezhetetlen sor"));
            Egyezik(ds, Tolt(l));
        }

        [Fact]
        public void Utf16_es_BOM_nelkuli_fajl()
        {
            var l = Mappa(); string s = Fejlec + "\r\n" + Sor(T0) + Sor(T0 + 300);
            File.WriteAllText(Csv(l), s, Encoding.Unicode);
            var a = Tolt(l);
            Assert.Equal(2, a.N);
            File.WriteAllText(Csv(l), s, new UTF8Encoding(false));
            Egyezik(a, Tolt(l));
        }

        [Fact]
        public void Rendezetlen_ismetlodo_tobb_fajl_es_gyorsitotar()
        {
            var l = Mappa();
            string regi = Csv(l, "idojaras_adatok_atvett_1.csv");
            Ir(regi, Fejlec + "\r\n" + Sor(T0 + 600, "1") + Sor(T0, "2") + Sor(T0 + 300, "3"));
            File.SetLastWriteTimeUtc(regi, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Ir(Csv(l), Fejlec + "\r\n" + Sor(T0 + 300, "4") + Sor(T0 + 900, "5") + Sor(T0 + 900, "6") + Sor(T0 + 1200, "7", "IMASIK1"));
            var ds = Tolt(l);
            Assert.False(ds.FromCache);
            Assert.Equal(new float[] { 2, 4, 1, 6 }, ds.C[Col.TA]);   // az újabb fájl nyer, fájlon belül a későbbi sor
            Assert.Equal((2, 7), (ds.DuplicateRows, ds.ParsedRows));
            var c = Tolt(l);
            Assert.True(c.FromCache);
            Assert.Equal(0, c.NewRows);
            Egyezik(ds, c);

            // csak a megváltozott fájlt olvassa újra; a törölt sor eltűnik
            Ir(Csv(l), Fejlec + "\r\n" + Sor(T0 + 900, "8") + Sor(T0 + 1500, "9"));
            ds = Tolt(l);
            Assert.Equal((false, 2, 1), (ds.FromCache, ds.ParsedRows, ds.NewRows));
            Assert.Equal(new float[] { 2, 3, 1, 8, 9 }, ds.C[Col.TA]);
            // eltűnt fájl: teljes újraolvasás
            File.Delete(regi);
            ds = Tolt(l);
            Assert.Equal(new float[] { 8, 9 }, ds.C[Col.TA]);
        }

        [Fact]
        public void Serult_gyorsitotar_ujraepul()
        {
            var l = Mappa();
            Ir(Csv(l), Fejlec + "\r\n" + string.Concat(Enumerable.Range(0, 50).Select(i => Sor(T0 + i * 300))));
            var jo = Tolt(l);
            string bin = Path.Combine(l.Cache, "meresek.bin");
            var b = File.ReadAllBytes(bin);
            foreach (int hossz in new[] { 0, 3, 8, 12, 40, b.Length / 2, b.Length - 1 })
            {
                File.WriteAllBytes(bin, b.Take(hossz).ToArray());
                var ds = Tolt(l);
                Assert.False(ds.FromCache);
                Egyezik(jo, ds);
                Assert.True(Tolt(l).FromCache);
            }
            File.WriteAllBytes(bin, b.Concat(new byte[5]).ToArray());
            Egyezik(jo, Tolt(l));
        }

        [Fact]
        public void A_letolto_fajljaban_a_sorveg_nelkuli_utolso_sor_meg_nem_kesz()
        {
            var l = Mappa();
            Ir(Csv(l), Fejlec + "\r\n" + Sor(T0) + Sor(T0 + 300, "12,5").TrimEnd());
            Assert.Equal(1, Tolt(l).N);
            Ir(Csv(l, "sajat.csv"), Fejlec + "\r\n" + Sor(T0 + 600).TrimEnd());   // más fájlt nem írunk: ott a vége is adat
            Assert.Equal(2, Tolt(l).N);
        }

        [Fact]
        public void Az_allomas_beallitas_nelkul_a_leggyakoribb()
        {
            var l = Mappa("");
            Ir(Csv(l), Fejlec + "\r\n" + Sor(T0, st: "IEGY1") + Sor(T0 + 300, st: "IKETTO2") + Sor(T0 + 600, st: "iketto2"));
            var ds = Tolt(l);
            Assert.Equal(("IKETTO2", 2), (ds.Station, ds.N));
            Assert.Contains(ds.Warnings, w => w.Contains("több állomás"));
            Egyezik(ds, Tolt(l));
        }
    }

    [Collection("Meres")]
    public class BetoltesMeresTests
    {
        readonly Xunit.Abstractions.ITestOutputHelper ki;
        public BetoltesMeresTests(Xunit.Abstractions.ITestOutputHelper k) { ki = k; }

        /// <summary>5 év, 5 percenként: a betöltés többlete a kész adathalmazon felül 100 MB alatt (CSV-ből és gyorsítótárból is).</summary>
        [Fact]
        public void Ot_eves_adat_betoltesenek_memoriaja()
        {
            var l = BetoltesTests.Mappa();
            const int N = 5 * 365 * 288;
            string csv = Path.Combine(l.Data, "idojaras_adatok.csv");
            string minta = BetoltesTests.Sor(1111111111);
            using (var w = new StreamWriter(csv, false, new UTF8Encoding(true)))
            {
                w.Write(BetoltesTests.Fejlec + "\r\n");
                for (int i = 0; i < N; i++) w.Write(minta.Replace("1111111111", (1609459200L + i * 300L).ToString(CultureInfo.InvariantCulture)));
            }
            foreach (var mi in new[] { "CSV-ből", "gyorsítótárból" })
            {
                GC.Collect(); GC.WaitForPendingFinalizers();
                long alap = GC.GetTotalMemory(true), csucs = 0;
                bool vege = false;
                var figyelo = new Thread(() => { while (!Volatile.Read(ref vege)) { csucs = Math.Max(csucs, GC.GetTotalMemory(false)); Thread.Sleep(5); } });
                figyelo.Start();
                var sw = Stopwatch.StartNew();
                var ds = BetoltesTests.Tolt(l);
                double ido = sw.Elapsed.TotalSeconds;
                Volatile.Write(ref vege, true); figyelo.Join();
                long kesz = GC.GetTotalMemory(true) - alap;
                Assert.Equal(N, ds.N);
                double tobblet = (csucs - alap - kesz) / 1048576.0;
                ki.WriteLine(mi + ": " + ido.ToString("0.00") + " s, kész adathalmaz " + kesz / 1048576 + " MB, a betöltés többlete " + tobblet.ToString("0") + " MB");
                Assert.True(tobblet < 100, mi + ": " + tobblet + " MB");
                GC.KeepAlive(ds);
            }
            File.Delete(csv);
        }
    }
}
