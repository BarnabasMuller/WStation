// S3 mérés a cél-NAS-on (PLAN-3.0, az S3 kapuja): a mérések tára (ObservationStore) és a betöltés ideje és memóriája, generált adattal.
// Minden lépés külön folyamatban fut (proba.sh), így a kiírt csúcsmemória csak az adott lépésé.
// Hálózatot nem használ, valódi adatot nem olvas; csak a mellette lévő „munka” mappába ír.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using WStation.Core;
using WStation.Core.Common;

static class Program
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    const long T0 = 1609459200;   // 2021-01-01
    static readonly string[] Mezok = ("stationID;obsTimeLocal;obsTimeUtc;epoch;tz;lat;lon;qcStatus;" + string.Join(";", Col.Names) + ";units").Split(';');

    static int Main(string[] a)
    {
        int ev;
        if (a.Length != 3 || !int.TryParse(a[1], out ev) || ev < 1 || ev > 10) { Console.WriteLine("Használat: s3proba <lépés> <év> <munkamappa>"); return 2; }
        string munka = Path.GetFullPath(a[2]);
        Directory.CreateDirectory(munka);
        Guard.SetRoot(munka);
        var l = Layout.For(munka);
        l.Ensure();
        Directory.CreateDirectory(l.DlApp);
        string csv = Path.Combine(l.Data, "idojaras_adatok.csv");
        int n = ev * 365 * 288;
        var sw = Stopwatch.StartNew();
        try
        {
            string ered = Lepes(a[0], l, csv, n);
            Console.WriteLine("[OK  ] " + ev + " év, " + a[0].PadRight(14) + " " + sw.Elapsed.TotalSeconds.ToString("0.00", Inv).PadLeft(7) + " s | csúcsmemória " + Csucs() + " | " + ered);
            return 0;
        }
        catch (Exception ex) { Console.WriteLine("[HIBA] " + ev + " év, " + a[0] + " (" + sw.Elapsed.TotalSeconds.ToString("0.00", Inv) + " s, csúcsmemória " + Csucs() + "): " + ex.GetType().Name + ": " + ex.Message); return 1; }
    }

    static string Lepes(string mi, Layout l, string csv, int n)
    {
        switch (mi)
        {
            case "general":
                File.WriteAllText(l.DlIni, "StationId=ITESZT1\r\n", new UTF8Encoding(true));
                using (var w = new StreamWriter(csv, false, new UTF8Encoding(true)) { NewLine = "\r\n" })
                {
                    w.WriteLine(string.Join(";", Mezok));
                    for (int i = 0; i < n; i++) w.WriteLine(string.Join(";", Sor(i)));
                }
                return (new FileInfo(csv).Length / 1048576) + " MB, " + n + " sor";
            case "index": return Tar(l, csv, s => "sorok: " + s.Rows);
            case "hozzafuz":   // az óránkénti futás: 24 óra lekérése, ebből 12 új sor
                return Tar(l, csv, s => { int v = (int)s.Rows; for (int i = v - 276; i < v + 12; i++) s.Merge(Rekord(i)); s.Save(); return s.LastSave + ", új: " + s.Added; });
            case "ujrairas":   // egy régi mérés javítása: az egész fájl újraíródik
                return Tar(l, csv, s => { var r = Rekord(1000); r[8] = new KeyValuePair<string, string>(r[8].Key, "77,7"); s.Merge(r); s.Save(); return s.LastSave + ", javított: " + s.Updated; });
            case "betolt":     // hívásonként más: CSV-ből, gyorsítótárból, vagy csak az új részt
                var ws = new WorkspaceContext(l);
                using (Ctx.Enter(ws))
                {
                    var ds = Loader.Load(l, Settings.Load(l), null);
                    long kesz = GC.GetTotalMemory(true) / 1048576;
                    GC.KeepAlive(ds);
                    return ds.N + " mérés, gyorsítótárból: " + (ds.FromCache ? "igen" : "nem") + ", az adathalmaz " + kesz + " MB";
                }
            default: throw new ArgumentException("ismeretlen lépés");
        }
    }

    static string Tar(Layout l, string csv, Func<ObservationStore, string> f)
    {
        using (var zar = WorkspaceLock.Acquire(l.DlApp, TimeSpan.FromSeconds(5)))
        {
            if (zar == null) throw new IOException("a munkamappa foglalt");
            var s = new ObservationStore(zar, csv, l.DlApp, ';');
            s.Open();
            return f(s);
        }
    }

    static string[] Sor(int i)
    {
        long t = T0 + i * 300L;
        var u = DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime;
        var r = new List<string> { "ITESZT1", u.AddHours(1).ToString("yyyy-MM-dd HH:mm:ss", Inv), u.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv), t.ToString(Inv), "Europe/Budapest", "47,1", "19,6", "1" };
        for (int m = 0; m < Col.Names.Length; m++) r.Add(((i + m) % 300 / 10.0).ToString("0.0", Inv).Replace('.', ','));
        r.Add("m");
        return r.ToArray();
    }
    static List<KeyValuePair<string, string>> Rekord(int i) { return Mezok.Zip(Sor(i), (k, v) => new KeyValuePair<string, string>(k, v)).ToList(); }

    // a folyamat legnagyobb tényleges memóriája (Linux: VmHWM)
    static string Csucs()
    {
        try { foreach (var s in File.ReadLines("/proc/self/status")) if (s.StartsWith("VmHWM:", StringComparison.Ordinal)) return (long.Parse(s.Substring(6).Replace("kB", "").Trim(), Inv) / 1024) + " MB"; }
        catch (IOException) { }
        using (var p = Process.GetCurrentProcess()) return (p.PeakWorkingSet64 / 1048576) + " MB";
    }
}
