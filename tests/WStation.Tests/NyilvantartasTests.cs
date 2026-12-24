using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using WStation.Core;
using WStation.Core.Common;
using Xunit;

namespace WStation.Tests
{
    /// <summary>
    /// 2.2 – nyilvántartás és elrendezés (PLAN-3.0 6.3–6.4, 16. S2): <see cref="WorkspaceRegistry"/> és <see cref="WorkspaceGuard"/>.
    /// Minden teszt a saját ideiglenes otthonmappájában dolgozik (a <see cref="TesztKornyezet.Gyoker"/> alatt); valódi adat nincs.
    /// </summary>
    public class NyilvantartasTests
    {
        static readonly DateTime Ora = new(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);

        static string UjOtthon()
        {
            string d = TesztKornyezet.UjMappa("otthon");
            Directory.CreateDirectory(d);
            return d;
        }

        /// <summary>A betöltést nem végző (azonnal „kész”) betöltő: a kiürítési és nyilvántartási tesztekhez.</summary>
        static void Kesz(WorkspaceContext ws) { ws.Status = "ready"; }

        static WorkspaceRegistry Uj(string otthon, bool csatolhat = true) => new(otthon, csatolhat, Kesz);

        static string[] Nevek(string dir) => Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray()!;

        // ------------------------------------------------------------------ hiányzó / meglévő / sérült nyilvántartás

        [Fact]
        public void Hianyzo_nyilvantartast_az_elso_inditas_letrehozza_csak_az_alappal()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            Assert.True(File.Exists(Path.Combine(otthon, "rendszer", "munkateruletek.json")));
            var lista = reg.List();
            var alap = Assert.Single(lista);
            Assert.Equal("alap", alap.Id);
            Assert.True(alap.IsBase);
            Assert.False(alap.Attached);
            Assert.Equal(Path.GetFullPath(otthon), alap.Folder);   // az alap maga az otthonmappa
            Assert.Null(reg.Notice);
            // a fájl újraindításkor ugyanazt adja
            Assert.Equal("alap", Assert.Single(Uj(otthon).List()).Id);
        }

        [Fact]
        public void Egy_2x_mappa_valtoztatas_nelkul_mukodik_csak_a_rendszer_mappa_jon_letre()
        {
            string otthon = UjOtthon();
            WStation.AdatGen.Generator.Write(otthon);
            var elotte = Nevek(otthon);
            var fajlokElotte = Directory.GetFiles(otthon, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => File.GetLastWriteTimeUtc(f));

            var reg = new WorkspaceRegistry(otthon);   // az alapértelmezett betöltővel: valóban betölti az adatot
            // maga a nyilvántartás csak a rendszer\ mappát hozza létre, a meglévő fájlokhoz nem nyúl
            Assert.Equal(elotte.Concat(new[] { "rendszer" }).OrderBy(x => x, StringComparer.Ordinal), Nevek(otthon));
            Assert.Equal(new[] { "munkateruletek.json", "munkateruletek.json.zar" }, Nevek(Path.Combine(otthon, "rendszer")));
            foreach (var kv in fajlokElotte) Assert.Equal(kv.Value, File.GetLastWriteTimeUtc(kv.Key));

            // és a mappa a megszokott módon betöltődik (a betöltés a cache-t írhatja az appdata alá, a data\ tartalma nem változik)
            var ws = reg.Open("alap");
            for (int i = 0; i < 1200 && ws.Status == "loading"; i++) Thread.Sleep(100);
            Assert.Equal("ready", ws.Status);
            foreach (var kv in fajlokElotte.Where(k => k.Key.Contains(Path.DirectorySeparatorChar + "data" + Path.DirectorySeparatorChar)))
                Assert.Equal(kv.Value, File.GetLastWriteTimeUtc(kv.Key));
            Assert.False(Directory.Exists(Path.Combine(otthon, "munkateruletek")));
        }

        [Fact]
        public void Serult_nyilvantartast_felreteszi_nem_ir_ra_csendben_es_jelez()
        {
            string otthon = UjOtthon();
            string fajl = Path.Combine(otthon, "rendszer", "munkateruletek.json");
            Directory.CreateDirectory(Path.GetDirectoryName(fajl)!);
            const string serult = "[{\"id\":\"alap\", ez nem json";
            File.WriteAllText(fajl, serult, new UTF8Encoding(false));

            var reg = Uj(otthon);

            Assert.NotNull(reg.Notice);
            Assert.NotNull(reg.CorruptCopy);
            Assert.Equal(serult, File.ReadAllText(reg.CorruptCopy!));          // a sérült tartalom megvan, érintetlenül
            Assert.Equal("alap", Assert.Single(reg.List()).Id);                // és működő, új nyilvántartás áll
            Assert.Equal("alap", Assert.Single(Uj(otthon).List()).Id);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("{}")]
        [InlineData("[]")]
        [InlineData("[1]")]
        [InlineData("[{\"id\":\"alap\",\"nev\":\"A\",\"mappa\":\".\",\"alap\":true},{\"id\":\"alap\",\"nev\":\"B\",\"mappa\":\"munkateruletek/x\",\"alap\":false}]")]   // ismétlődő id
        [InlineData("[{\"id\":\"alap\",\"nev\":\"A\",\"mappa\":\".\",\"alap\":true},{\"id\":\"xy\",\"nev\":\"B\",\"mappa\":\"munkateruletek/xy\",\"alap\":true}]")]    // két alap
        [InlineData("[{\"id\":\"xy\",\"nev\":\"B\",\"mappa\":\"munkateruletek/xy\",\"alap\":false}]")]                                                                  // nincs alap
        [InlineData("[{\"id\":\"ALAP\",\"nev\":\"A\",\"mappa\":\".\",\"alap\":true}]")]                                                                                  // érvénytelen id
        [InlineData("[{\"id\":\"alap\",\"nev\":\"A\",\"mappa\":\".\",\"alap\":true},{\"id\":\"xy\",\"nev\":\"B\",\"mappa\":\"../kint\",\"alap\":false}]")]              // kilépő mappa
        [InlineData("[{\"id\":\"alap\",\"nev\":\"A\",\"mappa\":\".\",\"alap\":true},{\"id\":\"xy\",\"nev\":\"B\",\"mappa\":\"data\",\"alap\":false}]")]                 // az alap mappáján belül, de nem munkateruletek alatt
        [InlineData("[{\"id\":\"alap\",\"nev\":\"A\",\"mappa\":\"rendszer\",\"alap\":true}]")]                                                                           // az alap nem az otthonmappa
        [InlineData("[{\"id\":\"alap\",\"nev\":\"A\",\"mappa\":\".\",\"alap\":\"igen\"}]")]                                                                              // az alap nem logikai
        public void Ervenytelen_tartalmu_nyilvantartas_sertettnek_szamit(string tartalom)
        {
            string otthon = UjOtthon();
            string fajl = Path.Combine(otthon, "rendszer", "munkateruletek.json");
            Directory.CreateDirectory(Path.GetDirectoryName(fajl)!);
            File.WriteAllText(fajl, tartalom, new UTF8Encoding(false));

            var reg = Uj(otthon);

            Assert.NotNull(reg.Notice);
            Assert.Equal(tartalom, File.ReadAllText(reg.CorruptCopy!));
            Assert.Equal("alap", Assert.Single(reg.List()).Id);
        }

        [Fact]
        public void Ismeretlen_mezok_megmaradnak_ujrairaskor()
        {
            string otthon = UjOtthon();
            string fajl = Path.Combine(otthon, "rendszer", "munkateruletek.json");
            Directory.CreateDirectory(Path.GetDirectoryName(fajl)!);
            File.WriteAllText(fajl, "[{\"id\":\"alap\",\"nev\":\"Alap\",\"mappa\":\".\",\"alap\":true,\"jovo\":42}]", new UTF8Encoding(false));
            var reg = Uj(otthon);
            Assert.Null(reg.Notice);
            reg.Create("Második");
            Assert.Contains("\"jovo\":42", File.ReadAllText(fajl));
        }

        // ------------------------------------------------------------------ létrehozás, átnevezés, „törlés”

        [Fact]
        public void Letrehozas_8_karakteres_veletlen_azonositoval_a_munkateruletek_alatt()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("Kert");
            var b = reg.Create("Tető");
            Assert.Matches("^[a-z0-9]{8}$", a.Id);
            Assert.NotEqual(a.Id, b.Id);
            Assert.Equal(Path.Combine(Path.GetFullPath(otthon), "munkateruletek", a.Id), a.Folder);
            Assert.True(Directory.Exists(Path.Combine(a.Folder, "data")));
            Assert.True(Directory.Exists(Path.Combine(a.Folder, "appdata_megjelenítő")));
            Assert.False(a.IsBase);
            Assert.Equal(3, reg.List().Count);

            // újraindítás után is megvan (a fájlból), ugyanazzal a mappával
            var ujra = Uj(otthon);
            Assert.Equal(a.Folder, ujra.Find(a.Id)!.Folder);
            Assert.Equal("Tető", ujra.Find(b.Id)!.Name);
        }

        [Fact]
        public void Letrehozas_hibas_vagy_ismetlodo_nevvel_elutasitva()
        {
            var reg = Uj(UjOtthon());
            Assert.Throws<ArgumentException>(() => reg.Create(""));
            Assert.Throws<ArgumentException>(() => reg.Create("   "));
            Assert.Throws<ArgumentException>(() => reg.Create(new string('x', 61)));
            Assert.Throws<ArgumentException>(() => reg.Create("a\nb"));
            reg.Create("Kert");
            Assert.Throws<ArgumentException>(() => reg.Create("kert"));
            Assert.Equal(2, reg.List().Count);
        }

        [Fact]
        public void Atnevezes_csak_a_nevet_valtoztatja_a_mappat_nem()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("Kert");
            reg.Rename(a.Id, "Új név");
            Assert.Equal("Új név", reg.Find(a.Id)!.Name);
            Assert.Equal(a.Folder, reg.Find(a.Id)!.Folder);
            Assert.True(Directory.Exists(a.Folder));
            Assert.Equal("Új név", Uj(otthon).Find(a.Id)!.Name);
            reg.Rename("alap", "Fő");
            Assert.Equal("Fő", reg.Find("alap")!.Name);
            Assert.Throws<ArgumentException>(() => reg.Rename(a.Id, ""));
            Assert.Throws<ArgumentException>(() => reg.Rename(a.Id, "fő"));   // az alap neve már foglalt
            Assert.Throws<KeyNotFoundException>(() => reg.Rename("nincsilyen", "x"));
            Assert.Throws<ArgumentException>(() => reg.Rename("../alap", "x"));
        }

        [Fact]
        public void Torles_atnevezi_a_mappat_es_kiveszi_a_nyilvantartasbol_semmi_nem_torlodik()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("Kert");
            var b = reg.Create("Tető");
            string jel = Path.Combine(a.Folder, "data", "jel.txt");
            File.WriteAllText(jel, "fontos");

            string uj;
            using (Clock.Freeze(Ora)) uj = reg.Remove(a.Id)!;

            Assert.Matches("^törölt_[0-9]{8}_" + a.Id + "$", Path.GetFileName(uj));
            Assert.Equal(Path.Combine(Path.GetFullPath(otthon), "munkateruletek"), Path.GetDirectoryName(uj));
            Assert.False(Directory.Exists(a.Folder));
            Assert.Equal("fontos", File.ReadAllText(Path.Combine(uj, "data", "jel.txt")));   // a tartalom megvan
            Assert.Null(reg.Find(a.Id));
            Assert.NotNull(reg.Find(b.Id));
            Assert.Null(Uj(otthon).Find(a.Id));
        }

        [Fact]
        public void Torles_neve_a_rogzitett_ora_szerinti_datumot_tartalmazza_es_utkozeskor_szamozott()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("Kert");
            string nap = Ora.ToLocalTime().ToString("yyyyMMdd");
            string uj;
            using (Clock.Freeze(Ora))
            {
                // az ütköző névnek előre létező mappa: a törlés nem írhat rá
                Directory.CreateDirectory(Path.Combine(otthon, "munkateruletek", "törölt_" + nap + "_" + a.Id));
                uj = reg.Remove(a.Id)!;
            }
            Assert.Equal("törölt_" + nap + "_" + a.Id + "_2", Path.GetFileName(uj));
            Assert.True(Directory.Exists(uj));
        }

        [Fact]
        public void Az_alap_munkaterulet_nem_torolheto()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            Assert.Throws<InvalidOperationException>(() => reg.Remove("alap"));
            Assert.NotNull(reg.Find("alap"));
            Assert.True(Directory.Exists(otthon));
        }

        [Fact]
        public void Hasznalatban_levo_vagy_ütemezett_munkaterulet_nem_torolheto()
        {
            var reg = Uj(UjOtthon());
            var a = reg.Create("Kert");
            using (reg.Enter(a.Id))
                Assert.Throws<InvalidOperationException>(() => reg.Remove(a.Id));
            reg.SetKeepLoaded(a.Id, true);
            Assert.Throws<InvalidOperationException>(() => reg.Remove(a.Id));
            reg.SetKeepLoaded(a.Id, false);
            reg.Remove(a.Id);   // már szabad
            Assert.Null(reg.Find(a.Id));
        }

        [Theory]
        [InlineData("")]
        [InlineData("ALAP")]
        [InlineData("../alap")]
        [InlineData("a/b")]
        [InlineData("a\\b")]
        [InlineData("abcdefghijklmnopq")]   // 17 karakter
        [InlineData("ékezet")]
        public void Ervenytelen_azonosito_nem_talalhato_es_nem_kepez_utvonalat(string id)
        {
            var reg = Uj(UjOtthon());
            Assert.False(WorkspaceRegistry.IsValidId(id));
            Assert.Null(reg.Find(id));
            Assert.Throws<ArgumentException>(() => reg.Open(id));
            Assert.Throws<ArgumentException>(() => reg.Remove(id));
        }

        [Fact]
        public void Az_azonosito_elfogadott_alakja_1_16_kisbetu_vagy_szamjegy()
        {
            Assert.True(WorkspaceRegistry.IsValidId("a"));
            Assert.True(WorkspaceRegistry.IsValidId("0123456789abcdef"));
            Assert.False(WorkspaceRegistry.IsValidId(null));
        }

        // ------------------------------------------------------------------ csatolt (otthonmappán kívüli) munkaterület

        /// <summary>Egy otthonmappán KÍVÜLI ideiglenes mappa (a Guard gyökerei közé a csatolás veszi fel).</summary>
        static string Kulso()
        {
            string d = Path.Combine(Path.GetTempPath(), "wstation-kulso-" + Path.GetRandomFileName());
            Directory.CreateDirectory(d);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } };
            return d;
        }

        [Fact]
        public void Csatolt_munkateruletnel_a_torles_csak_a_nyilvantartasbol_veszi_ki_az_idegen_mappat_nem_nevezi_at()
        {
            string otthon = UjOtthon();
            string kulso = Kulso();
            File.WriteAllText(Path.Combine(kulso, "sajat.txt"), "idegen adat");
            var reg = Uj(otthon);
            var c = reg.Attach("Régi telepítés", kulso);
            Assert.True(c.Attached);
            Assert.Equal(Path.GetFullPath(kulso), c.Folder);
            Assert.Equal(Path.GetFullPath(kulso), Uj(otthon).Find(c.Id)!.Folder);   // újraindítás után is

            var uj = reg.Remove(c.Id);

            Assert.Null(uj);
            Assert.Null(reg.Find(c.Id));
            Assert.True(Directory.Exists(kulso));                                       // a mappa a helyén, az eredeti nevén
            Assert.Equal("idegen adat", File.ReadAllText(Path.Combine(kulso, "sajat.txt")));
            Assert.False(Directory.Exists(Path.Combine(otthon, "munkateruletek")) && Directory.GetDirectories(Path.Combine(otthon, "munkateruletek"), "törölt_*").Length > 0);
        }

        [Fact]
        public void Csatolas_szerver_modban_otthonon_belulre_es_atfedo_mappara_elutasitva()
        {
            string otthon = UjOtthon();
            string kulso = Kulso();
            Assert.Throws<InvalidOperationException>(() => Uj(otthon, csatolhat: false).Attach("X", kulso));

            var reg = Uj(otthon);
            var a = reg.Create("Kert");
            Directory.CreateDirectory(Path.Combine(otthon, "data"));
            Assert.Throws<InvalidOperationException>(() => reg.Attach("Be", Path.Combine(otthon, "data")));          // az otthonmappán belül
            Assert.Throws<InvalidOperationException>(() => reg.Attach("Be2", a.Folder));                             // másik munkaterület mappája
            Assert.Throws<InvalidOperationException>(() => reg.Attach("Fent", Path.GetDirectoryName(otthon)!));      // tartalmazza az otthonmappát
            reg.Attach("Kint", kulso);
            Assert.Throws<DirectoryNotFoundException>(() => reg.Attach("Kint2", Path.Combine(kulso, "alsó")));          // nem létező mappa
        }

        [Fact]
        public void Szerver_modban_a_nyilvantartasban_talalt_idegen_mappa_serult_fajlnak_szamit()
        {
            string otthon = UjOtthon();
            string kulso = Kulso();
            Uj(otthon).Attach("Kint", kulso);
            var szerver = Uj(otthon, csatolhat: false);
            Assert.NotNull(szerver.Notice);
            Assert.Single(szerver.List());
        }

        // ------------------------------------------------------------------ lusta betöltés és kiürítés

        [Fact]
        public void Lusta_betoltes_az_elso_hasznalatkor_es_kiuritese_30_perc_tetlenseg_utan_a_Clock_szerint()
        {
            var reg = Uj(UjOtthon());
            var a = reg.Create("Kert");
            using (Clock.Freeze(Ora))
            {
                Assert.False(reg.IsLoaded(a.Id));                 // létrehozás nem tölt be
                var elso = reg.Open(a.Id);
                Assert.True(reg.IsLoaded(a.Id));
                Assert.Same(elso, reg.Open(a.Id));                // másodszor ugyanaz a környezet
                Assert.Equal(a.Folder, elso.L.Base);
                Assert.Equal(a.Id, elso.Id);

                Clock.Advance(TimeSpan.FromMinutes(29));
                Assert.Empty(reg.EvictIdle());
                Assert.True(reg.IsLoaded(a.Id));
                Clock.Advance(TimeSpan.FromMinutes(1));           // pontosan 30 perc tétlenség
                Assert.Equal(new[] { a.Id }, reg.EvictIdle());
                Assert.False(reg.IsLoaded(a.Id));

                var ujra = reg.Open(a.Id);                        // a következő kérés újra betölti
                Assert.NotSame(elso, ujra);
                Assert.True(reg.IsLoaded(a.Id));
            }
        }

        [Fact]
        public void A_hasznalat_ujraindítja_a_tetlenseg_szamlalojat()
        {
            var reg = Uj(UjOtthon());
            var a = reg.Create("Kert");
            using (Clock.Freeze(Ora))
            {
                reg.Open(a.Id);
                Clock.Advance(TimeSpan.FromMinutes(25));
                reg.Open(a.Id);                                   // használat
                Clock.Advance(TimeSpan.FromMinutes(25));
                Assert.Empty(reg.EvictIdle());
                Clock.Advance(TimeSpan.FromMinutes(6));
                Assert.Single(reg.EvictIdle());
            }
        }

        [Fact]
        public void Kiuritest_a_nyilvantartas_masik_munkaterulet_megnyitasakor_is_vegez()
        {
            var reg = Uj(UjOtthon());
            var a = reg.Create("Kert");
            var b = reg.Create("Tető");
            using (Clock.Freeze(Ora))
            {
                reg.Open(a.Id);
                Clock.Advance(TimeSpan.FromMinutes(31));
                reg.Open(b.Id);                                   // közben a régóta használaton kívüli A kiürül
                Assert.False(reg.IsLoaded(a.Id));
                Assert.True(reg.IsLoaded(b.Id));
            }
        }

        [Fact]
        public void Nem_urul_ki_amelyik_hasznalatban_van_betolt_letolt_vagy_maradjon_betoltve_jelolesu_vagy_alap()
        {
            var reg = Uj(UjOtthon());
            var ids = new[] { "lease", "loading", "downloading", "busy", "keep" }.Select(n => reg.Create(n).Id).ToArray();
            using (Clock.Freeze(Ora))
            {
                reg.Open("alap");
                var lease = reg.Enter(ids[0]);                                   // futó kérés
                var wLoading = reg.Open(ids[1]); wLoading.Status = "loading";    // futó betöltés
                var wDl = reg.Open(ids[2]); wDl.Status = "downloading";          // futó letöltés
                var busy = reg.Open(ids[3]); busy.busy = 1;                      // futó frissítés (a környezet jelzője)
                reg.Open(ids[4]); reg.SetKeepLoaded(ids[4], true);               // ütemezett feladat

                Clock.Advance(TimeSpan.FromHours(5));
                Assert.Empty(reg.EvictIdle());
                Assert.All(ids.Append("alap"), id => Assert.True(reg.IsLoaded(id), id));

                // ami felszabadul, a következő körben kiürül; a lease-é a tétlenség az elengedésétől számít
                lease.Dispose();
                wLoading.Status = "ready"; wDl.Status = "ready"; busy.busy = 0;
                Assert.Equal(new[] { ids[1], ids[2], ids[3] }.OrderBy(x => x), reg.EvictIdle().OrderBy(x => x));
                Clock.Advance(TimeSpan.FromMinutes(29));
                Assert.Empty(reg.EvictIdle());
                Clock.Advance(TimeSpan.FromMinutes(1));
                Assert.Equal(new[] { ids[0] }, reg.EvictIdle());
                Assert.True(reg.IsLoaded(ids[4]));                               // a jelölt továbbra is bent van
                Assert.True(reg.IsLoaded("alap"));
                reg.SetKeepLoaded(ids[4], false);
                Clock.Advance(TimeSpan.FromMinutes(31));
                Assert.Equal(new[] { ids[4] }, reg.EvictIdle());
            }
        }

        [Fact]
        public void Enter_belep_a_munkateruletbe_es_a_vegen_visszaall_az_elozo_kornyezet()
        {
            var reg = Uj(UjOtthon());
            var a = reg.Create("Kert");
            Assert.False(Ctx.HasCurrent);
            using (var l = reg.Enter(a.Id))
            {
                Assert.Same(l.Workspace, Ctx.Current);
                Assert.Equal(a.Folder, AppState.L.Base);
            }
            Assert.False(Ctx.HasCurrent);
        }

        [Fact]
        public void Az_alapertelmezett_betolto_letrehozza_a_mappakat_es_elindítja_a_betoltest()
        {
            string otthon = UjOtthon();
            var reg = new WorkspaceRegistry(otthon);
            var a = reg.Create("Kert");
            WStation.AdatGen.Generator.Write(a.Folder);
            var ws = reg.Open(a.Id);
            for (int i = 0; i < 1200 && ws.Status == "loading"; i++) Thread.Sleep(100);
            Assert.Equal("ready", ws.Status);
            using (Ctx.Enter(ws)) Assert.NotNull(AppState.Data);
        }

        // ------------------------------------------------------------------ őr: egy munkaterület nem írhat a másikba

        static void Irhat(string fajl) { Guard.WriteAllText(fajl, "x"); File.Delete(fajl); }

        [Fact]
        public void Munkaterulet_kodja_a_sajat_mappajaba_irhat_a_masikba_es_a_rendszermappaba_nem_mindket_iranyban()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("A");
            var b = reg.Create("B");
            string alapData = Path.Combine(otthon, "data");
            Directory.CreateDirectory(alapData);
            string rendszer = Path.Combine(otthon, "rendszer");

            // A -> A rendben; A -> B, A -> alap, A -> rendszer tiltva
            using (reg.Enter(a.Id))
            {
                Irhat(Path.Combine(a.Folder, "data", "x.txt"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(b.Folder, "data", "x.txt"), "x"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(alapData, "x.txt"), "x"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(rendszer, "x.txt"), "x"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.CreateDirectory(Path.Combine(otthon, "ujmappa")));
            }
            // B -> A tiltva
            using (reg.Enter(b.Id))
            {
                Irhat(Path.Combine(b.Folder, "data", "x.txt"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(a.Folder, "data", "x.txt"), "x"));
            }
            // az alap: a saját mappájába (otthon) írhat, a munkateruletek\ és a rendszer\ mappába nem – akkor sem, ha az otthonmappán belül van
            using (reg.Enter("alap"))
            {
                Irhat(Path.Combine(alapData, "x.txt"));
                Irhat(Path.Combine(otthon, "gyoker.txt"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(a.Folder, "data", "x.txt"), "x"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(otthon, "munkateruletek", "x.txt"), "x"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(rendszer, "munkateruletek.json"), "[]"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.Delete(Path.Combine(rendszer, "munkateruletek.json")));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.Move(Path.Combine(alapData, "nincs.txt"), Path.Combine(rendszer, "ide.txt")));
            }
            Assert.True(File.Exists(Path.Combine(rendszer, "munkateruletek.json")));   // a nyilvántartás ép
        }

        [Fact]
        public void Pontozott_utvonal_es_kis_nagybetu_trukk_sem_visz_at_a_masik_munkaterületbe()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("A");
            var b = reg.Create("B");
            using (reg.Enter(a.Id))
            {
                // A\data\..\..\<B>\data\x.txt = B\data\x.txt
                string trukk = Path.Combine(a.Folder, "data", "..", "..", b.Id, "data", "x.txt");
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(trukk, "x"));
                // az A azonosítójának elejére illő, de más mappa (előtag-trükk): …\<A>x
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(a.Folder + "x" + Path.DirectorySeparatorChar + "f.txt", "x"));
                // a nyilvántartás fájlja a rendszer mappában (a ..\ a gyökérig megy vissza)
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(a.Folder, "..", "..", "rendszer", "munkateruletek.json"), "[]"));
                if (OperatingSystem.IsWindows())
                    Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(b.Folder.ToUpperInvariant(), "data", "x.txt"), "x"));
            }
            Assert.Empty(Directory.GetFiles(Path.Combine(b.Folder, "data")));
        }

        /// <summary>Könyvtár-link: Windowson szimbolikus link (ha a jogosultság megvan), különben csatolási pont (junction); Linuxon szimbolikus link.</summary>
        static bool Linkel(string link, string cel)
        {
            try { Directory.CreateSymbolicLink(link, cel); return true; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { /* jogosultság nélkül Windowson: junction */ }
            if (!OperatingSystem.IsWindows()) return false;
            var psi = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + cel + "\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
            p.WaitForExit();
            return Directory.Exists(link) && new DirectoryInfo(link).LinkTarget != null;
        }

        [Fact]
        public void Csatolasi_pont_vagy_symlink_sem_visz_at_a_masik_munkaterületbe_es_a_rendszermappaba()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("A");
            var b = reg.Create("B");
            // A\data\kapu -> B\data
            string kapuB = Path.Combine(a.Folder, "data", "kapu");
            Assert.True(Linkel(kapuB, Path.Combine(b.Folder, "data")), "Nem sikerült linket készíteni a teszthez.");
            // A\data\rendszerkapu -> <otthon>\rendszer
            string kapuR = Path.Combine(a.Folder, "data", "rendszerkapu");
            Assert.True(Linkel(kapuR, Path.Combine(otthon, "rendszer")), "Nem sikerült linket készíteni a teszthez.");
            // alap: <otthon>\data\kapu -> A\data (az alap őre a munkateruletek\ alá sem engedhet)
            Directory.CreateDirectory(Path.Combine(otthon, "data"));
            string kapuA = Path.Combine(otthon, "data", "kapu");
            Assert.True(Linkel(kapuA, Path.Combine(a.Folder, "data")), "Nem sikerült linket készíteni a teszthez.");
            // B\data\vissza -> alap data (B az alapba)
            string vissza = Path.Combine(b.Folder, "data", "vissza");
            Assert.True(Linkel(vissza, Path.Combine(otthon, "data")), "Nem sikerült linket készíteni a teszthez.");

            using (reg.Enter(a.Id))
            {
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(kapuB, "x.txt"), "x"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(kapuR, "munkateruletek.json"), "[]"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.CreateDirectory(Path.Combine(kapuB, "alkonyvtar")));
                Irhat(Path.Combine(a.Folder, "data", "rendes.txt"));   // a link nélküli írás megy
            }
            using (reg.Enter("alap"))
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(kapuA, "x.txt"), "x"));
            using (reg.Enter(b.Id))
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(vissza, "x.txt"), "x"));

            Assert.Empty(Directory.GetFiles(Path.Combine(b.Folder, "data")));
            Assert.Equal(new[] { "munkateruletek.json", "munkateruletek.json.zar" }, Nevek(Path.Combine(otthon, "rendszer")));
            Assert.Empty(Directory.GetFiles(Path.Combine(a.Folder, "data"), "x.txt"));
            Assert.Empty(Directory.GetFiles(Path.Combine(otthon, "data"), "x.txt"));
        }

        [Fact]
        public void Csatolt_munkaterulet_is_csak_a_sajat_mappajaba_irhat()
        {
            string otthon = UjOtthon();
            string kulso = Kulso();
            var reg = Uj(otthon);
            var c = reg.Attach("Kint", kulso);
            var a = reg.Create("A");
            using (reg.Enter(c.Id))
            {
                Irhat(Path.Combine(kulso, "x.txt"));                                              // a csatolt mappa a Guard gyökerei közt van
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(a.Folder, "x.txt"), "x"));
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(otthon, "x.txt"), "x"));
            }
            using (reg.Enter(a.Id))
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(kulso, "x.txt"), "x"));
            using (reg.Enter("alap"))
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(kulso, "x.txt"), "x"));
        }

        [Fact]
        public void A_gyokerellenorzes_valtozatlan_a_mappan_kivulre_a_munkaterulettol_fuggetlenul_sem_ir()
        {
            string kint = Path.Combine(Path.GetTempPath(), "wstation-nem-gyoker-" + Path.GetRandomFileName() + ".txt");
            var reg = Uj(UjOtthon());
            Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(kint, "x"));          // környezet nélkül
            using (reg.Enter("alap"))
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(kint, "x"));      // környezetben
            Assert.False(File.Exists(kint));
        }

        [Fact]
        public void Kornyezet_nelkul_csak_a_gyokerellenorzes_ervenyes_mint_a_telepitonel_es_a_letoltonel()
        {
            string otthon = UjOtthon();
            Uj(otthon);
            Assert.False(Ctx.HasCurrent);
            Irhat(Path.Combine(otthon, "rendszer", "kiserlet.txt"));
        }

        [Fact]
        public void A_nyilvantartas_sajat_irasa_munkaterulet_kornyezetben_is_mukodik()
        {
            // egy kérés közben (környezetben) létrehozott/átnevezett munkaterület: a nyilvántartás a rendszermappába ír, ez nem tiltott
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("A");
            using (reg.Enter(a.Id))
            {
                var b = reg.Create("B");
                reg.Rename(b.Id, "C");
                reg.Remove(b.Id);
                Assert.Throws<UnauthorizedAccessException>(() => Guard.WriteAllText(Path.Combine(otthon, "rendszer", "x.txt"), "x"));   // a kód maga viszont nem
            }
        }

        [Fact]
        public void Ket_munkaterulet_parhuzamos_irasa_nem_keveredik_es_a_masikba_nem_jut()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            var a = reg.Create("A");
            var b = reg.Create("B");
            var hibak = new List<string>();
            void Fut(WorkspaceInfo sajat, WorkspaceInfo masik)
            {
                for (int i = 0; i < 200; i++)
                {
                    using (reg.Enter(sajat.Id))
                    {
                        try { Guard.WriteAllText(Path.Combine(sajat.Folder, "data", i + ".txt"), "x"); }
                        catch (Exception ex) { lock (hibak) hibak.Add("saját: " + ex.Message); }
                        try { Guard.WriteAllText(Path.Combine(masik.Folder, "data", "tiltott" + i + ".txt"), "x"); lock (hibak) hibak.Add("átjutott"); }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
            var t1 = new Thread(() => Fut(a, b)); var t2 = new Thread(() => Fut(b, a));
            t1.Start(); t2.Start(); t1.Join(); t2.Join();
            Assert.Empty(hibak);
            Assert.Equal(200, Directory.GetFiles(Path.Combine(a.Folder, "data")).Length);
            Assert.Empty(Directory.GetFiles(Path.Combine(a.Folder, "data"), "tiltott*"));
            Assert.Empty(Directory.GetFiles(Path.Combine(b.Folder, "data"), "tiltott*"));
        }

        // ------------------------------------------------------------------ hibás kiírás és hibás betöltő

        /// <summary>Az írás hibájának előidézése (Linuxon is): a .tmp helyén azonos nevű mappa áll, így a nyilvántartás kiírása elbukik.</summary>
        static string TmpAkadaly(WorkspaceRegistry reg)
        {
            string tmp = reg.FilePath + ".tmp";
            Directory.CreateDirectory(tmp);
            return tmp;
        }

        [Fact]
        public void Sikertelen_kiirasnal_a_letrehozott_munkaterulet_nem_marad_a_memoriaban()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            string akadaly = TmpAkadaly(reg);
            Assert.ThrowsAny<Exception>(() => reg.Create("Elhibázott"));
            Assert.Single(reg.List());                                   // a memória a lemezt mutatja
            Directory.Delete(akadaly);

            var jo = reg.Create("Jó");                                   // a következő sikeres írás nem ment csendben mást
            Assert.Equal(new[] { "alap", jo.Id }.OrderBy(x => x), reg.List().Select(x => x.Id).OrderBy(x => x));
            Assert.DoesNotContain("Elhibázott", File.ReadAllText(reg.FilePath));
            Assert.Equal(2, Uj(otthon).List().Count);
        }

        [Fact]
        public void Sikertelen_kiirasnal_a_csatolt_munkaterulet_nem_marad_a_memoriaban()
        {
            string otthon = UjOtthon();
            var reg = Uj(otthon);
            string kulso = Kulso();
            string akadaly = TmpAkadaly(reg);
            Assert.ThrowsAny<Exception>(() => reg.Attach("Kint", kulso));
            Assert.Single(reg.List());
            Directory.Delete(akadaly);

            reg.Create("Más");
            Assert.DoesNotContain("Kint", File.ReadAllText(reg.FilePath));
            Assert.Equal(2, reg.List().Count);
        }

        /// <summary>Elsőre hibázó, másodszorra sikeres betöltő.</summary>
        static WorkspaceRegistry ElsoreHibazo(string otthon, out int[] hivasok)
        {
            var n = new int[1];
            hivasok = n;
            return new WorkspaceRegistry(otthon, true, ws =>
            {
                if (++n[0] == 1) throw new IOException("a meghajtó nem érhető el");
                ws.Status = "ready";
            });
        }

        [Fact]
        public void Hibas_betolto_utan_az_Open_a_kovetkezo_hivasra_ujra_probalja()
        {
            var reg = ElsoreHibazo(UjOtthon(), out var n);
            var a = reg.Create("Kert");
            Assert.Throws<IOException>(() => reg.Open(a.Id));
            Assert.False(reg.IsLoaded(a.Id));
            var ws = reg.Open(a.Id);
            Assert.Equal(2, n[0]);
            Assert.Equal("ready", ws.Status);
            Assert.True(reg.IsLoaded(a.Id));
        }

        [Fact]
        public void Hibas_betolto_utan_az_Enter_a_kovetkezo_hivasra_ujra_probalja_es_nem_hagy_lease_t()
        {
            var reg = ElsoreHibazo(UjOtthon(), out var n);
            var a = reg.Create("Kert");
            Assert.Throws<IOException>(() => reg.Enter(a.Id));
            Assert.False(reg.IsLoaded(a.Id));
            Assert.False(Ctx.HasCurrent);
            using (var l = reg.Enter(a.Id))
                Assert.Equal("ready", l.Workspace.Status);
            Assert.Equal(2, n[0]);
            reg.Remove(a.Id);                                            // nem maradt beragadt használat: törölhető
        }

        // ------------------------------------------------------------------ szerkezet

        [Fact]
        public void A_munkaterulet_mappait_csak_olvashato_Layout_adja()
        {
            // 2.2: a WorkspaceContext.L csak olvasható (az őr a mappához kötött); az önteszt külön munkaterületbe lép
            var f = typeof(WorkspaceContext).GetField("L")!;
            Assert.True(f.IsInitOnly);
            Assert.Null(typeof(AppState).GetProperty("L", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!.SetMethod);
        }
    }
}
