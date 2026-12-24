#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>
    /// A beolvasott mérések oszloponként (3.4a, PLAN-3.0 8.3): soronkénti objektum nélkül, így a betöltés többlete a kész adathalmaz mellett kicsi.
    /// A sorok a beolvasás sorrendjében vannak (duplikátumokkal); a rendezés és a szűrés a <see cref="Loader"/> dolga.
    /// </summary>
    sealed class ObservationTable
    {
        public int N;
        public long[] T = new long[0];
        public sbyte[] Qc = new sbyte[0];
        /// <summary>A forrásfájl indexe a manifesztben.</summary>
        public short[] Src = new short[0];
        /// <summary>Az állomás indexe a <see cref="Stations"/> listában; −1: gyorsítótárból jött (ott már csak a mutatott állomás van).</summary>
        public short[] St = new short[0];
        public readonly float[][] C = new float[Col.Count][];
        public readonly List<string> Stations = new List<string>();

        public ObservationTable() { for (int c = 0; c < Col.Count; c++) C[c] = new float[0]; }

        /// <summary>Hely legalább ennyi sornak. Oszloponként nő, így egyszerre csak egy oszlop van meg kétszer.</summary>
        public void Reserve(int rows)
        {
            if (rows <= T.Length) return;
            Array.Resize(ref T, rows); Array.Resize(ref Qc, rows); Array.Resize(ref Src, rows); Array.Resize(ref St, rows);
            for (int c = 0; c < Col.Count; c++) Array.Resize(ref C[c], rows);
        }
        public int Add()
        {
            if (N == T.Length) Reserve(Math.Max(4096, N + N / 4));
            return N++;
        }
        public int StationId(string name)
        {
            int i = Stations.FindIndex(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) return i;
            if (Stations.Count >= short.MaxValue) throw new InvalidDataException("túl sok állomás");
            Stations.Add(name);
            return Stations.Count - 1;
        }
        /// <summary>Csak azok a sorok maradnak, amelyekre a feltétel igaz (a sorrend nem változik).</summary>
        public void Keep(Func<int, bool> want)
        {
            int k = 0;
            for (int i = 0; i < N; i++)
            {
                if (!want(i)) continue;
                if (k != i)
                {
                    T[k] = T[i]; Qc[k] = Qc[i]; Src[k] = Src[i]; St[k] = St[i];
                    for (int c = 0; c < Col.Count; c++) C[c][k] = C[c][i];
                }
                k++;
            }
            N = k;
        }

        /// <summary>
        /// Áttölti a sorokat az adathalmazba időrendben, időpontonként egyet: a nagyobb rangú (újabb) fájlé nyer, fájlon belül a későbbi sor.
        /// Az oszlopokat közben elengedi. Visszatérés: a kiszűrt ismétlődések száma.
        /// </summary>
        public int MoveTo(Dataset ds, Func<int, int> rankOfSource)
        {
            bool ordered = true;
            for (int i = 1; i < N && ordered; i++) ordered = T[i] > T[i - 1];
            int[] idx = null; int n = N;
            if (!ordered)
            {
                idx = new int[N];
                for (int i = 0; i < N; i++) idx[i] = i;
                var rank = new int[N == 0 ? 0 : Src.Take(N).Max() + 1];
                for (int i = 0; i < rank.Length; i++) rank[i] = rankOfSource(i);
                Array.Sort(idx, (a, b) =>
                {
                    int c = T[a].CompareTo(T[b]);
                    if (c == 0) c = rank[Src[b]].CompareTo(rank[Src[a]]);
                    return c != 0 ? c : b.CompareTo(a);
                });
                n = 0;
                for (int i = 0; i < N; i++) if (n == 0 || T[idx[n - 1]] != T[idx[i]]) idx[n++] = idx[i];
            }
            ds.N = n;
            ds.T = Take(ref T, idx, n); ds.Qc = Take(ref Qc, idx, n);
            Src = null; St = null;
            ds.C = new float[Col.Count][];
            for (int c = 0; c < Col.Count; c++) ds.C[c] = Take(ref C[c], idx, n);
            int dup = N - n; N = 0;
            return dup;
        }
        static X[] Take<X>(ref X[] a, int[] idx, int n)
        {
            var src = a; a = null;
            if (idx == null) { if (src.Length != n) Array.Resize(ref src, n); return src; }
            var r = new X[n];
            for (int i = 0; i < n; i++) r[i] = src[idx[i]];
            return r;
        }
    }

    /// <summary>A beolvasott mérések gyorsítótára (<c>cache\meresek.bin</c>), oszloponként. Bármikor törölhető.</summary>
    sealed class ObservationCache : IDisposable
    {
        public sealed class Source
        {
            public string Name; public long Length, Ticks;
            /// <summary>3.4b: a fájl nemzedéke az adatindexből (<see cref="DataIndex.Entry.Generation"/>); üres, ha az index beolvasáskor nem egyezett a fájllal.</summary>
            public Guid Generation;
            /// <summary>Eddig van feldolgozva (az utolsó beolvasott sorvég utáni hely).</summary>
            public long Done;
        }

        const int Magic = 0x4A4F4449, Version = 6;   // 5: oszlopos betöltés (3.4a), a sorok a beolvasás sorrendjében; 6: nemzedék és feldolgozott hossz (3.4b)
        FileStream fs; long body;
        public string Path;
        public List<Source> Manifest; public string Station; public double Lat, Lon;
        public int N; public long[] T; short[] src;

        /// <summary>A fejléc, az idők és a források beolvasása; <c>null</c>, ha nincs vagy más verziójú. Sérült fájlnál <see cref="InvalidDataException"/> vagy <see cref="IOException"/>.</summary>
        public static ObservationCache Open(string path)
        {
            if (!File.Exists(path)) return null;
            var c = new ObservationCache { Path = path, fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16) };
            bool ok = false;
            try
            {
                var br = new BinaryReader(c.fs, Encoding.UTF8);
                if (br.ReadInt32() != Magic || br.ReadInt32() != Version) return null;
                c.Station = br.ReadString(); c.Lat = br.ReadDouble(); c.Lon = br.ReadDouble();
                int mc = br.ReadInt32();
                if (mc < 0 || mc > short.MaxValue) throw new InvalidDataException("hibás fájllista");
                c.Manifest = new List<Source>();
                for (int i = 0; i < mc; i++) c.Manifest.Add(new Source { Name = br.ReadString(), Length = br.ReadInt64(), Ticks = br.ReadInt64(), Generation = new Guid(br.ReadBytes(16)), Done = br.ReadInt64() });
                c.N = br.ReadInt32();
                if (br.ReadInt32() != Col.Count) return null;
                if (c.N < 0 || c.fs.Length - c.fs.Position != (long)c.N * (8 + 2 + 1 + 4 * Col.Count)) throw new InvalidDataException("a fájl hossza nem stimmel");
                c.T = new long[c.N]; c.src = new short[c.N];
                Fill(c.fs, c.T.AsSpan()); Fill(c.fs, c.src.AsSpan());
                foreach (var s in c.src) if (s < 0 || s >= mc) throw new InvalidDataException("hibás forrásjelölés");
                c.body = c.fs.Position;
                ok = true;
                return c;
            }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException) { throw new InvalidDataException(ex.Message, ex); }   // sérült szöveghossz
            finally { if (!ok) c.Dispose(); }
        }

        /// <summary>A megtartandó források sorainak száma.</summary>
        public int CountOf(Func<int, bool> keep)
        {
            var k = Enumerable.Range(0, Manifest.Count).Select(keep).ToArray();
            int n = 0;
            foreach (var s in src) if (k[s]) n++;
            return n;
        }

        /// <summary>A sorok áttöltése egy üres táblába; <paramref name="newSource"/>: régi forrásindex → új, −1: ennek a fájlnak a sorai nem kellenek.</summary>
        public void ReadInto(ObservationTable t, Func<int, int> newSource)
        {
            var map = Enumerable.Range(0, Manifest.Count).Select(newSource).ToArray();
            int n = 0;
            foreach (var s in src) if (map[s] >= 0) n++;
            t.Reserve(n); t.N = n;   // (a hívó már nagyobbat is foglalhatott)
            int k = 0;
            for (int i = 0; i < N; i++) if (map[src[i]] >= 0) { t.T[k] = T[i]; t.Src[k] = (short)map[src[i]]; t.St[k] = -1; k++; }
            fs.Position = body;
            Column(t.Qc, map, n);
            for (int c = 0; c < Col.Count; c++) Column(t.C[c], map, n);
        }
        void Column<X>(X[] to, int[] map, int n) where X : struct
        {
            if (n == N) { Fill(fs, to.AsSpan(0, n)); return; }
            var buf = new X[Math.Min(N, 1 << 14)];
            for (int i = 0, k = 0; i < N; i += buf.Length)
            {
                int m = Math.Min(buf.Length, N - i);
                Fill(fs, buf.AsSpan(0, m));
                for (int j = 0; j < m; j++) if (map[src[i + j]] >= 0) to[k++] = buf[j];
            }
        }
        static void Fill<X>(Stream s, Span<X> to) where X : struct { s.ReadExactly(MemoryMarshal.AsBytes(to)); }

        public static void Write(string path, List<Source> manifest, string station, double lat, double lon, ObservationTable t)
        {
            string tmp = path + ".tmp";
            using (var f = Guard.Create(tmp))
            {
                var bw = new BinaryWriter(f, Encoding.UTF8);
                bw.Write(Magic); bw.Write(Version);
                bw.Write(station ?? ""); bw.Write(lat); bw.Write(lon);
                bw.Write(manifest.Count);
                foreach (var m in manifest) { bw.Write(m.Name); bw.Write(m.Length); bw.Write(m.Ticks); bw.Write(m.Generation.ToByteArray()); bw.Write(m.Done); }
                bw.Write(t.N); bw.Write(Col.Count);
                bw.Flush();
                Put(f, t.T, t.N); Put(f, t.Src, t.N); Put(f, t.Qc, t.N);
                foreach (var c in t.C) Put(f, c, t.N);
            }
            Guard.ReplaceRetry(tmp, path);
        }
        static void Put<X>(Stream s, X[] a, int n) where X : struct { s.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<X>(a, 0, n))); }

        public void Dispose() { if (fs != null) fs.Dispose(); fs = null; }
    }

    /// <summary>Egy részletes mérés-CSV folyamszerű beolvasása egyenesen az oszlopokba. Az értelmezés szabályai a 2.x-éi.</summary>
    sealed class ObservationCsv
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        /// <summary>A letöltő saját fájlja: ebbe olvasás közben is írhat, ezért a sorvég nélküli utolsó sora még nem kész.</summary>
        public const string MainFile = "idojaras_adatok.csv";

        readonly ObservationTable t; readonly short src;
        char d; bool decComma;
        int iEpoch, iSt, iQc, iLat, iLon; readonly int[] map = new int[Col.Count];
        int[] at = new int[64];   // a mezők kezdete; a k. mező vége: at[k + 1] - 1
        byte[] lastSt; int lastStId;
        public int Bad; public double Lat = double.NaN, Lon = double.NaN;

        public ObservationCsv(ObservationTable table, int source) { t = table; src = (short)source; }

        /// <summary>Az utolsó feldolgozott sorvég utáni hely; 0, ha a fájl nem olvasható tovább innen (pl. UTF-16).</summary>
        public long Done;

        /// <param name="from">0: elejétől; különben egy korábbi <see cref="Done"/>, innen folytatja.</param>
        /// <param name="to">Eddig olvas (a fájl hossza a listázáskor): amit közben fűznek hozzá, a következő betöltésé.</param>
        public void Read(string path, long from, long to)
        {
            using (var fs = OpenShared(path))
            using (var utf8 = Utf16ToUtf8(fs))
            {
                if (utf8 != null) { from = 0; to = long.MaxValue; }
                var lr = new ObservationStore.LineReader(utf8 ?? (Stream)fs, 0, to);
                if (!lr.Next() || !lr.Terminated) return;
                Header(Encoding.UTF8.GetString(lr.Line).TrimStart('\uFEFF').TrimEnd('\r'));
                bool skipOpenEnd = Path.GetFileName(path).Equals(MainFile, StringComparison.OrdinalIgnoreCase);
                if (utf8 == null) Done = Math.Max(from, lr.End);
                if (from > 0) lr = new ObservationStore.LineReader(fs, from, to);
                while (lr.Next())
                {
                    if (!lr.Terminated && skipOpenEnd) continue;
                    if (utf8 == null && lr.Terminated) Done = lr.End;
                    var line = lr.Line;
                    while (line.Length > 0 && line[line.Length - 1] == 13) line = line.Slice(0, line.Length - 1);
                    if (line.Length == 0) continue;
                    if (line.IndexOf((byte)'"') >= 0 || line.IndexOfAnyInRange((byte)0x80, (byte)0xFF) >= 0) Slow(Encoding.UTF8.GetString(line));
                    else Fast(line);
                }
            }
        }

        /// <summary>A sorvégek száma a megadott szakaszon: ennyi sornak foglalunk helyet előre, hogy a betöltés közben ne kelljen az oszlopokat másolni.</summary>
        public static int CountLines(string path, long from, long to)
        {
            try
            {
                using (var fs = OpenShared(path))
                {
                    var buf = new byte[1 << 16]; int count = 0, n;
                    fs.Position = from;
                    while (from < to && (n = fs.Read(buf, 0, (int)Math.Min(buf.Length, to - from))) > 0) { count += buf.AsSpan(0, n).Count((byte)10); from += n; }
                    return count;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return 0; }   // csak becslés; a hibát az olvasás jelzi
        }

        static FileStream OpenShared(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1); }   // a LineReader maga pufferel
                catch (IOException) when (attempt < 3) { System.Threading.Thread.Sleep(1000); }
            }
        }

        // UTF-16 fájl (pl. Excel „Unicode szöveg”): egyben átírva; minden más esetben null
        static MemoryStream Utf16ToUtf8(FileStream fs)
        {
            var b = new byte[2];
            int n = fs.ReadAtLeast(b, 2, false);
            fs.Position = 0;
            if (n < 2 || !(b[0] == 0xFF && b[1] == 0xFE || b[0] == 0xFE && b[1] == 0xFF)) return null;
            using (var sr = new StreamReader(fs, Encoding.UTF8, true, 4096, true)) return new MemoryStream(Encoding.UTF8.GetBytes(sr.ReadToEnd()));
        }

        void Header(string header)
        {
            d = Loader.Delim(header); decComma = d != ',';
            var hcols = Loader.SplitLine(header, d);
            var idx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < hcols.Count; i++) idx[hcols[i].Trim()] = i;
            Func<string, int> at = name => { int k; return idx.TryGetValue(name, out k) ? k : -1; };
            iEpoch = idx["epoch"]; iSt = at("stationID"); iQc = at("qcStatus"); iLat = at("lat"); iLon = at("lon");
            for (int c = 0; c < Col.Count; c++) map[c] = at(Col.Names[c]);
        }

        void Fast(ReadOnlySpan<byte> line)
        {
            int n = 1;
            at[0] = 0;
            for (int p = 0; ;)
            {
                int k = line.Slice(p).IndexOf((byte)d);
                if (n + 1 >= at.Length) Array.Resize(ref at, at.Length * 2);
                if (k < 0) break;
                p += k + 1; at[n++] = p;
            }
            at[n] = line.Length + 1;
            long e;
            if (n <= iEpoch || !long.TryParse(Field(line, iEpoch), NumberStyles.Integer, Inv, out e)) { Bad++; return; }
            int i = t.Add();
            t.T[i] = e; t.Src[i] = src; t.Qc[i] = 1;
            var st = iSt >= 0 && iSt < n ? Field(line, iSt) : default;
            if (lastSt == null || !st.SequenceEqual(lastSt)) { lastSt = st.ToArray(); lastStId = t.StationId(Encoding.UTF8.GetString(st)); }
            t.St[i] = (short)lastStId;
            for (int c = 0; c < Col.Count; c++)
            {
                int k = map[c];
                t.C[c][i] = k >= 0 && k < n ? Num(Field(line, k)) : float.NaN;
            }
            int q;
            if (iQc >= 0 && iQc < n && int.TryParse(Field(line, iQc), NumberStyles.Integer, Inv, out q)) t.Qc[i] = (sbyte)Math.Max(-1, Math.Min(1, q));
            if (double.IsNaN(Lat) && iLat >= 0 && iLat < n) { Lat = Num(Field(line, iLat)); Lon = iLon >= 0 && iLon < n ? Num(Field(line, iLon)) : double.NaN; }
        }
        ReadOnlySpan<byte> Field(ReadOnlySpan<byte> line, int k)
        {
            var f = line.Slice(at[k], at[k + 1] - 1 - at[k]);
            return f[Ascii.Trim(f)];
        }
        float Num(ReadOnlySpan<byte> s)
        {
            if (s.Length == 0) return float.NaN;
            double v;
            if (decComma && s.IndexOf((byte)',') >= 0)
            {
                if (s.Length > 64) return Loader.ParseF(Encoding.UTF8.GetString(s), true);
                Span<byte> b = stackalloc byte[64];
                b = b.Slice(0, s.Length);
                s.Replace(b, (byte)',', (byte)'.');
                return double.TryParse(b, NumberStyles.Float, Inv, out v) ? (float)v : float.NaN;
            }
            return double.TryParse(s, NumberStyles.Float, Inv, out v) ? (float)v : float.NaN;
        }

        // idézőjeles vagy nem ASCII sor: szövegként, mint a 2.x-ben
        void Slow(string line)
        {
            var f = line.IndexOf('"') >= 0 ? Loader.SplitLine(line, d) : new List<string>(line.Split(d));
            long e;
            if (f.Count <= iEpoch || !long.TryParse(f[iEpoch].Trim(), NumberStyles.Integer, Inv, out e)) { Bad++; return; }
            int i = t.Add();
            t.T[i] = e; t.Src[i] = src; t.Qc[i] = 1;
            t.St[i] = (short)t.StationId(iSt >= 0 && iSt < f.Count ? f[iSt].Trim() : "");
            for (int c = 0; c < Col.Count; c++)
            {
                int k = map[c];
                t.C[c][i] = k >= 0 && k < f.Count ? Loader.ParseF(f[k], decComma) : float.NaN;
            }
            int q;
            if (iQc >= 0 && iQc < f.Count && int.TryParse(f[iQc].Trim(), NumberStyles.Integer, Inv, out q)) t.Qc[i] = (sbyte)Math.Max(-1, Math.Min(1, q));
            if (double.IsNaN(Lat) && iLat >= 0 && iLat < f.Count) { Lat = Loader.ParseF(f[iLat], decComma); Lon = iLon >= 0 && iLon < f.Count ? Loader.ParseF(f[iLon], decComma) : double.NaN; }
        }
    }
}
