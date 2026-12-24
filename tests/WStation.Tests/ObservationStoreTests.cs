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
    /// <summary>3.1 (PLAN-3.0 8.2, S3 megjegyzések): a mérések tárolója – hozzáfűzés, összefésülés, sérült fájl, áramszünet, index.</summary>
    public class ObservationStoreTests
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly UTF8Encoding Utf8Bom = new(true);
        const long T0 = 1788256800;   // 2026-09-01 10:00 UTC
        static readonly string[] Oszlopok = { "stationID", "obsTimeLocal", "obsTimeUtc", "epoch", "tz", "tempAvg", "units" };

        /// <summary>Egy munkaterület-mappa a zárral együtt.</summary>
        sealed class Tar : IDisposable
        {
            public readonly string Dl, Csv;
            readonly WorkspaceLock zar;
            public readonly List<string> Naplo = new();
            public Tar()
            {
                string d = TesztKornyezet.UjMappa("tar");
                Dl = Path.Combine(d, "appdata_letöltő");
                Csv = Path.Combine(d, "data", "idojaras_adatok.csv");
                Directory.CreateDirectory(Path.GetDirectoryName(Csv)!);
                zar = WorkspaceLock.Acquire(Dl, TimeSpan.Zero);
            }
            public ObservationStore Nyit(char delim = ';', CancellationToken ct = default)
            {
                var s = new ObservationStore(zar, Csv, Dl, delim, Naplo.Add, Naplo.Add, ct) { ReadRetry = TimeSpan.FromMilliseconds(20), WriteRetry = TimeSpan.FromMilliseconds(20) };
                s.Open();
                return s;
            }
            public string Index => Path.Combine(Dl, DataIndex.FileName);
            public void Dispose() => zar.Dispose();
        }

        static string Helyi(long e) => DateTimeOffset.FromUnixTimeSeconds(e + 7200).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", Inv);
        static string Nap(long e) => Helyi(e).Substring(0, 10).Replace("-", "");

        static List<KeyValuePair<string, string>> Meres(long e, string temp = "12,3", string st = "ITESZT1", params (string, string)[] tovabbi)
        {
            var r = new List<KeyValuePair<string, string>>
            {
                new("stationID", st), new("obsTimeLocal", Helyi(e)), new("obsTimeUtc", DateTimeOffset.FromUnixTimeSeconds(e).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv)),
                new("epoch", e.ToString(Inv)), new("tz", "Europe/Budapest"), new("tempAvg", temp), new("units", "m"),
            };
            foreach (var (k, v) in tovabbi) r.Add(new(k, v));
            return r;
        }

        static string Sor(List<KeyValuePair<string, string>> r) => string.Join(";", r.Select(x => x.Value)) + "\r\n";
        static string Fajl(IEnumerable<List<KeyValuePair<string, string>>> r) => "\uFEFF" + string.Join(";", Oszlopok) + "\r\n" + string.Concat(r.Select(Sor));
        static string Olvas(string f) => Encoding.UTF8.GetString(File.ReadAllBytes(f));

        [Fact]
        public void Uj_fajl_hozzafuzes_es_valtozatlan_adat()
        {
            using var t = new Tar();
            var s = t.Nyit();
            Assert.False(s.Existed);
            s.Save();
            Assert.False(File.Exists(t.Csv));   // mérés nélkül nem jön létre
            for (int i = 0; i < 5; i++) s.Merge(Meres(T0 + i * 300));
            s.Save();
            Assert.Equal((5, 0, 5L), (s.Added, s.Updated, s.Rows));
            Assert.Equal(Fajl(Enumerable.Range(0, 5).Select(i => Meres(T0 + i * 300))), Olvas(t.Csv));

            s = t.Nyit();
            var nemzedek = s.Generation;
            for (int i = 3; i < 8; i++) s.Merge(Meres(T0 + i * 300));   // kettő már megvan
            s.Save();
            Assert.Equal((3, 0, 8L, "hozzafuzes"), (s.Added, s.Updated, s.Rows, s.LastSave));
            Assert.Equal(nemzedek, s.Generation);
            Assert.Equal(Fajl(Enumerable.Range(0, 8).Select(i => Meres(T0 + i * 300))), Olvas(t.Csv));

            var ido = File.GetLastWriteTimeUtc(t.Csv);
            s.Merge(Meres(T0));
            s.Save();
            Assert.Null(s.LastSave);   // nincs változás: nem ír
            Assert.Equal(ido, File.GetLastWriteTimeUtc(t.Csv));
        }

        [Fact]
        public void Regebbi_es_modosult_sor_ujrairas_a_regi_tobblet_mezo_marad()
        {
            using var t = new Tar();
            var s = t.Nyit();
            s.Merge(Meres(T0)); s.Merge(Meres(T0 + 600));
            s.Save();
            var nemzedek = s.Generation;
            s = t.Nyit();
            s.Merge(Meres(T0 + 300));
            s.Merge(Meres(T0 + 600).Where(x => x.Key != "tz").Select(x => x.Key == "tempAvg" ? new("tempAvg", "99") : x).ToList());
            s.Save();
            Assert.Equal((1, 1, "ujrairas"), (s.Added, s.Updated, s.LastSave));
            Assert.NotEqual(nemzedek, s.Generation);
            Assert.Equal(Fajl(new[] { Meres(T0), Meres(T0 + 300), Meres(T0 + 600, "99") }), Olvas(t.Csv));
        }

        [Fact]
        public void Uj_oszlop_a_vegere_kerul_a_regi_sorokban_uresen()
        {
            using var t = new Tar();
            var s = t.Nyit();
            s.Merge(Meres(T0)); s.Save();
            s = t.Nyit();
            s.Merge(Meres(T0 + 300, "1", "ITESZT1", ("uj", "a;\"b\""))); s.Save();
            var l = File.ReadAllLines(t.Csv);
            Assert.EndsWith(";units;uj", l[0]);
            Assert.EndsWith(";m;", l[1]);
            Assert.EndsWith(";m;\"a;\"\"b\"\"\"", l[2]);
            s = t.Nyit();   // idézőjeles sor visszaolvasva is ugyanaz
            s.Merge(Meres(T0 + 300, "1", "ITESZT1", ("uj", "a;\"b\"")));
            Assert.Equal((0, 0), (s.Added, s.Updated));
        }

        /// <summary>Véletlen műveletsor egy egyszerű, mindent memóriában tartó mintával szemben; a fájl minden mentés után bájtra a mintáé.</summary>
        [Theory]
        [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)]
        public void Veletlen_muveletek_a_mintaval_egyeznek(int mag)
        {
            var rnd = new Random(mag);
            using var t = new Tar();
            var minta = new SortedDictionary<(long, string), string>(Comparer<(long, string)>.Create((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : string.CompareOrdinal(a.Item2, b.Item2)));
            var s = t.Nyit();
            var allomasok = mag % 2 == 0 ? new[] { "ITESZT1" } : new[] { "ITESZT1", "IALFA2", "IZETA33" };
            long veg = 5000;
            for (int kor = 0; kor < 40; kor++)
            {
                string st = allomasok[rnd.Next(allomasok.Length)];
                int uj = 0, valt = 0, a0 = s.Added, u0 = s.Updated;
                int n = rnd.Next(400);
                long tol = rnd.Next(3) == 0 ? veg : rnd.Next((int)veg);   // hozzáfűzés vagy a fájl közepe
                for (int i = 0; i < n; i++)
                {
                    long k = tol + i;
                    if (k > veg) veg = k;
                    string temp = rnd.Next(10) == 0 ? rnd.Next(30).ToString(Inv) : "12,3";
                    if (!minta.TryGetValue((k, st), out var regi)) uj++; else if (regi != temp) valt++;
                    minta[(k, st)] = temp;
                    s.Merge(Meres(T0 + k * 300, temp, st));
                }
                Assert.Equal((uj, valt), (s.Added - a0, s.Updated - u0));
                if (rnd.Next(4) == 0) continue;   // több köteg egy mentésben
                s.Save();
                if (minta.Count == 0) continue;
                Assert.Equal(Fajl(minta.Select(m => Meres(T0 + m.Key.Item1 * 300, m.Value, m.Key.Item2))), Olvas(t.Csv));
                Assert.Equal(minta.Count, s.Rows);
                if (rnd.Next(3) == 0) { if (rnd.Next(2) == 0) File.Delete(t.Index); s = t.Nyit(); Assert.Equal(minta.Count, s.Rows); }
                foreach (var a in allomasok)
                    Assert.Equal(minta.Keys.Where(m => m.Item2 == a).Select(m => Nap(T0 + m.Item1 * 300)).Distinct().OrderBy(x => x), s.DaysPresent(a.ToLowerInvariant()).OrderBy(x => x));
            }
        }

        /// <summary>
        /// Áramszünet hozzáfűzés közben, minden bájthelyen: a fájl vége vagy hiányzik, vagy (a már megnőtt fájlhossz miatt) nulla bájt.
        /// Megnyitás után a régi sorok mind megvannak, csak ép sor maradt, és az újrakérés után a fájl a hibátlan futáséval azonos.
        /// </summary>
        [Theory]
        [InlineData(false)] [InlineData(true)]
        public void Aramszunet_minden_bajtnal(bool nullak)
        {
            var regi = Enumerable.Range(0, 3).Select(i => Meres(T0 + i * 300)).ToList();
            var ujak = Enumerable.Range(3, 3).Select(i => Meres(T0 + i * 300)).ToList();
            byte[] elotte = Encoding.UTF8.GetBytes(Fajl(regi)), utana = Encoding.UTF8.GetBytes(Fajl(regi.Concat(ujak)));
            using var t = new Tar();
            for (int vag = elotte.Length; vag <= utana.Length; vag++)
            {
                File.Delete(t.Csv);
                var s = t.Nyit();
                foreach (var m in regi) s.Merge(m);
                s.Save();   // van érvényes index a régi hosszal
                var b = utana.Take(vag).Concat(nullak ? new byte[utana.Length - vag] : Array.Empty<byte>()).ToArray();
                File.WriteAllBytes(t.Csv, b);

                s = t.Nyit();
                string most = Olvas(t.Csv);
                Assert.StartsWith(Fajl(regi), most);
                Assert.StartsWith(most, Fajl(regi.Concat(ujak)));
                Assert.EndsWith("\r\n", most);
                bool egesz = !nullak && vag > 1 && b[^1] == 10;   // sorhatáron szakadt meg: nincs sérült sor
                if (vag < utana.Length && !egesz) Assert.Contains(Nap(T0 + 900), s.DamagedDays);
                foreach (var m in ujak) s.Merge(m);
                s.Save();
                Assert.Equal(utana, File.ReadAllBytes(t.Csv));
            }
        }

        [Fact]
        public void Kozepen_kiesett_lemezlap_utan_is_csak_ep_sorok_maradnak()
        {
            using var t = new Tar();
            var sorok = Enumerable.Range(0, 400).Select(i => Meres(T0 + i * 300)).ToList();
            var b = Encoding.UTF8.GetBytes(Fajl(sorok));
            Array.Clear(b, 8192, 4096);
            File.WriteAllBytes(t.Csv, b);
            var s = t.Nyit();
            Assert.InRange(s.Rows, 300, 370);
            Assert.NotEmpty(s.DamagedDays);
            Assert.DoesNotContain('\0', Olvas(t.Csv));
            foreach (var m in sorok) s.Merge(m);
            s.Save();
            Assert.Equal(Fajl(sorok), Olvas(t.Csv));
        }

        [Fact]
        public void Felbeszakadt_ujrairas_a_regi_fajlt_nem_erinti()
        {
            using var t = new Tar();
            var s = t.Nyit();
            s.Merge(Meres(T0)); s.Save();
            File.WriteAllText(t.Csv + ".tmp", "félkész");
            s = t.Nyit();
            Assert.Equal(1, s.Rows);
            s.Merge(Meres(T0 - 300)); s.Save();
            Assert.Equal(Fajl(new[] { Meres(T0 - 300), Meres(T0) }), Olvas(t.Csv));
            Assert.False(File.Exists(t.Csv + ".tmp"));
        }

        [Fact]
        public void Rendezetlen_ismetlodo_masik_elvalasztoju_fajl_a_sajat_alakra_kerul()
        {
            using var t = new Tar();
            string V(List<KeyValuePair<string, string>> m) => string.Join("\t", m.Select(x => x.Value)) + "\n";
            File.WriteAllText(t.Csv, string.Join("\t", Oszlopok) + "\n" + V(Meres(T0 + 600)) + V(Meres(T0, "1")) + "\n" + V(Meres(T0, "2")) + V(Meres(T0 + 300)).TrimEnd('\n'));
            var s = t.Nyit();
            Assert.Equal(3, s.Rows);
            Assert.Empty(s.DamagedDays);   // a sorvég nélküli, de teljes utolsó sor megmarad
            Assert.Equal(Fajl(new[] { Meres(T0, "2"), Meres(T0 + 300), Meres(T0 + 600) }), Olvas(t.Csv));
        }

        [Fact]
        public void Utf16_fajl_is_olvashato()
        {
            using var t = new Tar();
            File.WriteAllText(t.Csv, Fajl(new[] { Meres(T0) }).TrimStart('\uFEFF'), Encoding.Unicode);
            Assert.Equal(1, t.Nyit().Rows);
            Assert.Equal(Fajl(new[] { Meres(T0) }), Olvas(t.Csv));
        }

        [Fact]
        public void Felismerhetetlen_es_ures_fajl()
        {
            using var t = new Tar();
            File.WriteAllText(t.Csv, "ez;nem;az\r\n1;2;3\r\n");
            var s = t.Nyit();
            Assert.False(s.Existed);
            string bak = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(t.Csv)!, "*_hibas_*"));
            Assert.StartsWith("ez;nem;az", File.ReadAllText(bak));
            File.WriteAllText(t.Csv, "");
            s = t.Nyit();
            Assert.False(s.Existed);
            s.Merge(Meres(T0)); s.Save();
            Assert.Equal(Fajl(new[] { Meres(T0) }), Olvas(t.Csv));
        }

        [Fact]
        public void Sok_hibas_sornal_az_eredeti_masolata_megmarad()
        {
            using var t = new Tar();
            string rossz = string.Concat(Enumerable.Range(0, 20).Select(i => "ITESZT1;2026.09.01 12:00;x;1,78826E+09;Europe/Budapest;1;m\r\n"));
            string eredeti = Fajl(new[] { Meres(T0) }) + rossz + Sor(Meres(T0 + 300));
            File.WriteAllText(t.Csv, eredeti, new UTF8Encoding(false));
            var s = t.Nyit();
            Assert.Equal(2, s.Rows);
            Assert.Contains(Nap(T0), s.DamagedDays);
            Assert.Equal(eredeti, Olvas(Assert.Single(Directory.GetFiles(Path.GetDirectoryName(t.Csv)!, "*_hibas_*.eredeti"))));
        }

        [Fact]
        public void Az_index_kulso_modositas_utan_ervenytelen_seruleskor_ujraepul()
        {
            using var t = new Tar();
            var s = t.Nyit();
            for (int i = 0; i < 600; i++) s.Merge(Meres(T0 + i * 300));
            s.Save();
            var nemzedek = s.Generation;
            Assert.Equal(nemzedek, t.Nyit().Generation);   // változatlan fájl: az indexből

            // valaki azonos hosszal átír egy értéket a fájl közepén
            string szoveg = Olvas(t.Csv);
            int p = szoveg.IndexOf("12,3", szoveg.Length / 2, StringComparison.Ordinal);
            File.WriteAllText(t.Csv, szoveg.Substring(1, p - 1) + "45,6" + szoveg.Substring(p + 4), Utf8Bom);
            File.SetLastWriteTimeUtc(t.Csv, DateTime.UtcNow.AddSeconds(5));
            s = t.Nyit();
            Assert.NotEqual(nemzedek, s.Generation);
            Assert.Equal(600, s.Rows);

            File.WriteAllBytes(t.Index, File.ReadAllBytes(t.Index).Reverse().ToArray());
            Assert.Equal(600, t.Nyit().Rows);
            s = t.Nyit();
            Assert.Single(s.RowsSince("iteszt1", T0 + 599 * 300));
            Assert.Equal(48, s.RowsSince("ITESZT1", T0 + (600 - 48) * 300).Count);
            s.Merge(Meres(T0 + 600 * 300, "7"));   // a még nem mentett sor is látszik
            Assert.Equal("7", s.RowsSince("ITESZT1", T0 + 590 * 300).Last()["tempAvg"]);
        }

        [Fact]
        public void Mas_fajl_napjai_indexelve()
        {
            using var t = new Tar();
            var s = t.Nyit();
            string masik = Path.Combine(Path.GetDirectoryName(t.Csv)!, "idojaras_adatok_atvett_1.csv");
            File.WriteAllText(masik, Fajl(new[] { Meres(T0), Meres(T0 + 86400), Meres(T0 + 5 * 86400, "1", "IMASIK1") }).TrimStart('\uFEFF'), Utf8Bom);
            for (int i = 0; i < 2; i++)   // másodszor az indexből
                Assert.Equal(new[] { Nap(T0), Nap(T0 + 86400) }, s.OtherFileDays(masik, "ITESZT1").OrderBy(x => x));
            File.WriteAllText(masik, Fajl(new[] { Meres(T0) }).TrimStart('\uFEFF'), Utf8Bom);
            Assert.Equal(new[] { Nap(T0) }, s.OtherFileDays(masik, "ITESZT1"));
        }

        // Linuxon a megnyitott fájl is írható, ezért a zárolt fájl csak Windowson akadály
        [LetoltoFact]
        public void Zarolt_fajl_mentese_hibat_ad_a_sorok_megmaradnak_es_kesobb_menthetok()
        {
            using var t = new Tar();
            var s = t.Nyit();
            s.Merge(Meres(T0)); s.Save();
            s.Merge(Meres(T0 + 300));
            using (new FileStream(t.Csv, FileMode.Open, FileAccess.Read, FileShare.Read))   // ahogy az Excel fogja
                Assert.Throws<StoreException>(() => s.Save());
            Assert.Equal(Fajl(new[] { Meres(T0) }), Olvas(t.Csv));
            s.Merge(Meres(T0 - 300));
            s.Save();
            Assert.Equal(Fajl(new[] { Meres(T0 - 300), Meres(T0), Meres(T0 + 300) }), Olvas(t.Csv));
            using (new FileStream(t.Csv, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<StoreException>(() => t.Nyit());
        }
    }

    /// <summary>Az 5 éves adat mérése egyedül fut, hogy a többi teszt memóriája ne számítson bele.</summary>
    [CollectionDefinition("Meres", DisableParallelization = true)]
    public class MeresGyujtemeny { }

    [Collection("Meres")]
    public class ObservationStoreMeresTests
    {
        readonly Xunit.Abstractions.ITestOutputHelper ki;
        public ObservationStoreMeresTests(Xunit.Abstractions.ITestOutputHelper k) { ki = k; }

        /// <summary>5 év, 5 percenként (525 600 mérés, kb. 100 MB): a tároló saját memóriája 100 MB alatt, egy óránkénti hozzáfűzés 1 s alatt.</summary>
        [Fact]
        public void Ot_eves_adat_memoriaja_es_ideje()
        {
            string d = TesztKornyezet.UjMappa("otev"), dl = Path.Combine(d, "appdata_letöltő"), csv = Path.Combine(d, "data", "idojaras_adatok.csv");
            Directory.CreateDirectory(Path.GetDirectoryName(csv)!);
            const int N = 5 * 365 * 288;
            const long T0 = 1609459200;
            var inv = CultureInfo.InvariantCulture;
            string fej = "stationID;obsTimeLocal;obsTimeUtc;epoch;tz;" + string.Join(";", Enumerable.Range(0, 25).Select(i => "mezo" + i)) + ";units";
            using (var w = new StreamWriter(csv, false, new UTF8Encoding(true)) { NewLine = "\r\n" })
            {
                w.WriteLine(fej);
                for (int i = 0; i < N; i++) w.WriteLine(Sor(i));
            }
            string Sor(int i) => string.Join(";", Ertek(i).Select(x => x.Value));
            List<KeyValuePair<string, string>> Ertek(int i)
            {
                var u = DateTimeOffset.FromUnixTimeSeconds(T0 + i * 300L).UtcDateTime;
                var r = new List<KeyValuePair<string, string>> { new("stationID", "ITESZT1"), new("obsTimeLocal", u.ToString("yyyy-MM-dd HH:mm:ss", inv)),
                    new("obsTimeUtc", u.ToString("yyyy-MM-ddTHH:mm:ssZ", inv)), new("epoch", (T0 + i * 300L).ToString(inv)), new("tz", "Europe/Budapest") };
                for (int m = 0; m < 25; m++) r.Add(new("mezo" + m, ((i + m) % 400 / 10.0).ToString("0.0", inv).Replace('.', ',')));
                r.Add(new("units", "m"));
                return r;
            }
            using var zar = WorkspaceLock.Acquire(dl, TimeSpan.Zero);
            long alap = GC.GetTotalMemory(true), csucs = 0;
            bool vege = false;
            var figyelo = new Thread(() => { while (!Volatile.Read(ref vege)) { csucs = Math.Max(csucs, GC.GetTotalMemory(false)); Thread.Sleep(5); } });
            figyelo.Start();
            double Ido(string mi, Action a) { var sw = Stopwatch.StartNew(); a(); ki.WriteLine(mi + ": " + sw.Elapsed.TotalSeconds.ToString("0.00", inv) + " s"); return sw.Elapsed.TotalSeconds; }
            ObservationStore Uj() { var s = new ObservationStore(zar, csv, dl, ';'); s.Open(); return s; }

            Ido("megnyitás index nélkül", () => Assert.Equal(N, Uj().Rows));
            double orankent = Ido("megnyitás indexszel, 24 óra összefésülése, hozzáfűzés", () =>
            {
                var s = Uj();
                for (int i = N - 276; i < N + 12; i++) s.Merge(Ertek(i));
                s.Save();
                Assert.Equal((12, 0, "hozzafuzes"), (s.Added, s.Updated, s.LastSave));
            });
            Ido("egy régi nap pótlása (újraírás)", () =>
            {
                var s = Uj();
                var m = Ertek(1000); m[5] = new("mezo0", "77,7");
                s.Merge(m); s.Save();
                Assert.Equal((1, "ujrairas"), (s.Updated, s.LastSave));
            });
            Volatile.Write(ref vege, true); figyelo.Join();
            double mb = (csucs - alap) / 1048576.0;
            ki.WriteLine("fájl: " + new FileInfo(csv).Length / 1048576 + " MB; a memória csúcsa az alap fölött: " + mb.ToString("0.0", inv) + " MB");
            Directory.Delete(d + Path.DirectorySeparatorChar + "data", true);
            Assert.True(mb < 100, "memória: " + mb + " MB");
            Assert.True(orankent < 5, "hozzáfűzés: " + orankent + " s");   // a cél 1 s; a CI gépei lassúak
        }
    }
}
