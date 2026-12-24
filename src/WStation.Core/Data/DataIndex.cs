#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>
    /// Segédfájl a mérések CSV-ihez (3.1, PLAN-3.0 S3 megjegyzések): <c>appdata_letöltő\adatindex.cache</c>. A letöltőnek így nem kell minden
    /// futáskor végigolvasnia az egész adatfájlt. Gyorsítótár: bármikor törölhető, és ha a fájl hossza vagy módosítási ideje nem egyezik
    /// (Excel, visszaállítás, régi program írt bele), a bejegyzés érvénytelen.
    /// A <see cref="Entry.Generation"/> hozzáfűzéskor marad, minden más írásnál új – ebből tudja a betöltő (3.4b), hogy elég-e a fájl végét olvasnia.
    /// </summary>
    sealed class DataIndex
    {
        public const string FileName = "adatindex.cache";
        const int Magic = 0x58494457, Version = 1;

        /// <summary>Egy összefüggő, idő szerint rendezett szakasz a fájlban (a sorok helyének kereséséhez).</summary>
        public struct Chunk { public long Epoch, Offset; public int Count; }

        public sealed class Entry
        {
            public string Name;
            public long Length, Ticks;
            public Guid Generation;
            public long Rows;
            /// <summary>A sorok a tároló saját alakjában vannak (rendezett, egyedi, szabályos); csak ekkor van <see cref="Chunks"/>.</summary>
            public bool Canonical;
            public long LastEpoch;
            public string LastStation = "";
            public List<Chunk> Chunks = new List<Chunk>();
            /// <summary>Állomás (nagybetűs) → a fájlban lévő napok (ÉÉÉÉHHNN).</summary>
            public Dictionary<string, HashSet<int>> Days = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);

            public bool Matches(string path)
            {
                var fi = new FileInfo(path);
                return fi.Exists && fi.Length == Length && fi.LastWriteTimeUtc.Ticks == Ticks;
            }
            /// <summary>A fájl mostani hossza és ideje. Azonnal az írás után hívandó, a munkaterület-zár alatt.</summary>
            public void Stamp(string path)
            {
                var fi = new FileInfo(path);
                Length = fi.Length; Ticks = fi.LastWriteTimeUtc.Ticks;
            }
        }

        readonly string path;
        readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        DataIndex(string p) { path = p; }

        /// <summary>A lemezről; hiányzó, sérült vagy más verziójú fájlnál üres.</summary>
        public static DataIndex Load(string dlApp)
        {
            var ix = new DataIndex(Path.Combine(dlApp, FileName));
            try
            {
                if (!File.Exists(ix.path)) return ix;
                byte[] b;
                using (var fs = new FileStream(ix.path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                { b = new byte[fs.Length]; fs.ReadExactly(b); }
                if (b.Length < 40 || !SHA256.HashData(b.AsSpan(0, b.Length - 32)).AsSpan().SequenceEqual(b.AsSpan(b.Length - 32))) return ix;
                using (var r = new BinaryReader(new MemoryStream(b, 0, b.Length - 32), Encoding.UTF8))
                {
                    if (r.ReadInt32() != Magic || r.ReadInt32() != Version) return ix;
                    for (int n = r.ReadInt32(); n > 0; n--)
                    {
                        var e = new Entry { Name = r.ReadString(), Length = r.ReadInt64(), Ticks = r.ReadInt64(), Generation = new Guid(r.ReadBytes(16)),
                            Rows = r.ReadInt64(), Canonical = r.ReadBoolean(), LastEpoch = r.ReadInt64(), LastStation = r.ReadString() };
                        for (int c = r.ReadInt32(); c > 0; c--) e.Chunks.Add(new Chunk { Epoch = r.ReadInt64(), Offset = r.ReadInt64(), Count = r.ReadInt32() });
                        for (int s = r.ReadInt32(); s > 0; s--)
                        {
                            var set = new HashSet<int>();
                            e.Days[r.ReadString()] = set;
                            for (int d = r.ReadInt32(); d > 0; d--) set.Add(r.ReadInt32());
                        }
                        ix.entries[e.Name] = e;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is FormatException)
            {
                ix.entries.Clear();   // gyorsítótár: olvashatatlanul ugyanaz, mintha nem lenne
            }
            return ix;
        }

        /// <summary>A fájl bejegyzése, ha a fájl azóta nem változott; különben <c>null</c>.</summary>
        public Entry Valid(string csvPath)
        {
            Entry e;
            return entries.TryGetValue(Path.GetFileName(csvPath), out e) && e.Matches(csvPath) ? e : null;
        }

        /// <summary>A fájl nemzedéke, ha a bejegyzés pontosan erre a hosszra és időre vonatkozik; különben üres.</summary>
        public Guid GenerationOf(string name, long length, long ticks)
        {
            Entry e;
            return entries.TryGetValue(name, out e) && e.Length == length && e.Ticks == ticks ? e.Generation : Guid.Empty;
        }

        /// <summary>A fájl hossza a mi utolsó írásunk után (akkor is, ha a fájl azóta változott); -1, ha nem ismert.</summary>
        public long LastLength(string csvPath)
        {
            Entry e;
            return entries.TryGetValue(Path.GetFileName(csvPath), out e) ? e.Length : -1;
        }

        public void Set(Entry e) { entries[e.Name] = e; }
        public void Remove(string name) { entries.Remove(name); }

        /// <summary>Kiírás; a mappából eltűnt fájlok bejegyzése kimarad. Hibája nem baj: legközelebb teljes végigolvasás lesz.</summary>
        public void Save(string dataDir)
        {
            foreach (var n in entries.Keys.Where(k => !File.Exists(Path.Combine(dataDir, k))).ToList()) entries.Remove(n);
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(Magic); w.Write(Version); w.Write(entries.Count);
            foreach (var e in entries.Values)
            {
                w.Write(e.Name); w.Write(e.Length); w.Write(e.Ticks); w.Write(e.Generation.ToByteArray());
                w.Write(e.Rows); w.Write(e.Canonical); w.Write(e.LastEpoch); w.Write(e.LastStation ?? "");
                w.Write(e.Chunks.Count);
                foreach (var c in e.Chunks) { w.Write(c.Epoch); w.Write(c.Offset); w.Write(c.Count); }
                w.Write(e.Days.Count);
                foreach (var s in e.Days) { w.Write(s.Key); w.Write(s.Value.Count); foreach (var d in s.Value) w.Write(d); }
            }
            w.Flush();
            w.Write(SHA256.HashData(new ReadOnlySpan<byte>(ms.GetBuffer(), 0, (int)ms.Length)));
            w.Flush();
            try
            {
                string tmp = path + ".tmp";
                using (var fs = Guard.Create(tmp)) ms.WriteTo(fs);
                Guard.ReplaceRetry(tmp, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
