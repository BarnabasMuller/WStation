#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>
    /// Munkaterületenkénti írásőr (PLAN-3.0 6.3, <c>ws.Guard</c>): az a kód, amelyik egy munkaterület környezetében fut, csak a saját mappájába
    /// írhat – egy másik munkaterületébe, a <c>rendszer\</c> mappába és (az alap munkaterületnél) a <c>munkateruletek\</c> mappába nem.
    /// A <see cref="Guard"/> minden írása ide fut be (a <see cref="Guard.Check"/> horgon át); a gyökér-ellenőrzés (otthonmappa + csatolt
    /// munkaterületek) a <see cref="Guard"/>-ban marad. Az útvonalakat a valódi helyükre oldja fel (szimbolikus link, csatolási pont /
    /// junction), így egy linken át sem lehet kilépni a munkaterületből.
    /// </summary>
    sealed class WorkspaceGuard
    {
        static readonly StringComparison Cmp = (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        readonly string root;
        readonly string[] excluded;

        /// <summary>A rendszer saját műveletéhez (nyilvántartás írása) kapcsolja ki a munkaterületi ellenőrzést; a gyökér-ellenőrzés marad.</summary>
        static readonly AsyncLocal<bool> system = new AsyncLocal<bool>();

        /// <param name="root">A munkaterület mappája.</param>
        /// <param name="excluded">A gyökéren belüli, de tiltott mappák (az alap munkaterületnél a <c>munkateruletek\</c> és a <c>rendszer\</c>).</param>
        public WorkspaceGuard(string root, IEnumerable<string> excluded = null)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A munkaterület mappája üres.", nameof(root));
            this.root = Norm(Path.GetFullPath(root));
            var ex = new List<string>();
            if (excluded != null) foreach (var e in excluded) ex.Add(Norm(Path.GetFullPath(e)));
            this.excluded = ex.ToArray();
        }

        public string Root { get { return root; } }

        internal static string Norm(string p)
        {
            string t = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return t.Length == 0 ? p : t;   // a fájlrendszer gyökere („/”) maga marad
        }

        internal static bool Inside(string path, string r)
        {
            if (path.Equals(r, Cmp)) return true;
            string pre = r.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? r : r + Path.DirectorySeparatorChar;
            return path.StartsWith(pre, Cmp);
        }

        /// <summary>Megengedett-e az írás erre az útvonalra (a nevével és a valódi helyével is a munkaterületen belül van, és nem tiltott mappában).</summary>
        public bool Allows(string path)
        {
            try { Check(path); return true; }
            catch (UnauthorizedAccessException) { return false; }
        }

        /// <summary>Kivételt dob (<see cref="UnauthorizedAccessException"/>), ha az útvonalra ez a munkaterület nem írhat.</summary>
        public void Check(string path)
        {
            string full = Norm(Path.GetFullPath(path));
            string real, realRoot;
            try { real = Real(full); realRoot = Real(root); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException)
            {
                // a link nem oldható fel: biztonságosabb megtagadni, mint kitalálni
                throw new UnauthorizedAccessException("Munkaterület-őr: az útvonal nem oldható fel, az írás megtagadva: " + full, ex);
            }
            if (!Inside(full, root) || !Inside(real, realRoot))
                throw new UnauthorizedAccessException("Munkaterület-őr: ez a munkaterület csak a saját mappájába írhat (" + root + "), ide nem: " + full);
            foreach (var e in excluded)
            {
                string re = Real(e);
                if (Inside(full, e) || Inside(real, re))
                    throw new UnauthorizedAccessException("Munkaterület-őr: ide ez a munkaterület nem írhat (" + e + "): " + full);
            }
        }

        // ------------------------------------------------------------------ a Guard horog

        /// <summary>A <see cref="Guard.Check"/> horog bekötése (ismételhető, ártalmatlan).</summary>
        public static void Install()
        {
            Guard.Check = Enforce;
        }

        static void Enforce(string full)
        {
            if (system.Value) return;                    // a rendszer saját műveletei (nyilvántartás)
            if (!Ctx.HasCurrent) return;                 // környezet nélkül (telepítő, letöltő, indulás) csak a gyökér-ellenőrzés érvényes
            Ctx.Current.Guard.Check(full);
        }

        /// <summary>A visszaadott érték eldobásáig a munkaterületi ellenőrzés szünetel (a nyilvántartás és a rendszermappa írásához).</summary>
        public static IDisposable SystemScope()
        {
            bool prev = system.Value;
            system.Value = true;
            return new Restore(prev);
        }

        sealed class Restore : IDisposable
        {
            readonly bool prev; bool done;
            public Restore(bool prev) { this.prev = prev; }
            public void Dispose() { if (done) return; done = true; system.Value = prev; }
        }

        // ------------------------------------------------------------------ valódi útvonal (linkek feloldása)

        /// <summary>
        /// Az útvonal valódi helye: a meglévő részben minden szimbolikus link / csatolási pont fel van oldva, a még nem létező farok marad.
        /// </summary>
        internal static string Real(string full)
        {
            return Real(full, 0);
        }

        static string Real(string full, int depth)
        {
            if (depth > 16) throw new IOException("Túl sok egymásba ágyazott link: " + full);
            string rootPart = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(rootPart)) return full;
            string cur = Norm(rootPart);
            string rest = full.Substring(rootPart.Length);
            string[] parts = rest.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string next = Path.Combine(cur, parts[i]);
                FileSystemInfo fi = Directory.Exists(next) ? new DirectoryInfo(next) : (FileSystemInfo)new FileInfo(next);
                if (!fi.Exists && fi.LinkTarget == null)
                {
                    // ettől a ponttól nem létezik: a maradék szó szerint következik
                    for (int j = i; j < parts.Length; j++) next = Path.Combine(j == i ? cur : next, parts[j]);
                    return next;
                }
                if (fi.LinkTarget != null)
                {
                    var target = fi.ResolveLinkTarget(true);
                    if (target == null) throw new IOException("A link nem oldható fel: " + next);
                    next = Real(Norm(Path.GetFullPath(target.FullName)), depth + 1);
                }
                cur = next;
            }
            return cur;
        }
    }
}
