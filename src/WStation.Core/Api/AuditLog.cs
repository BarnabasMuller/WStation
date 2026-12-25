#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>
    /// Ellenőrzési napló (5.6, PLAN-3.0 10.8): ki, mikor, honnan, mit csinált. <c>rendszer\naplo\audit.log</c>, soronként egy JSON; 5 MB-nál
    /// forgatás, 10 fájl. A kérések tartalma nem kerül bele. Szerver módban használjuk (helyben egy felhasználó van, azt a változásnapló követi).
    /// </summary>
    sealed class AuditLog
    {
        public const string FileName = "audit.log";
        public const int Files = 10;
        readonly string path;
        readonly long maxBytes;
        readonly object gate = new object();

        public AuditLog(string home, long maxBytes = 5 * 1024 * 1024)
        {
            path = Path.Combine(home, WorkspaceRegistry.SystemDirName, "naplo", FileName); this.maxBytes = maxBytes;
        }

        /// <summary>A munkamenet jele a naplóban: a sorok összetartozása látszik belőle, a munkamenet-azonosító egyetlen karaktere sem.</summary>
        public static string SessionTag(string session)
        {
            return string.IsNullOrEmpty(session) ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session))).Substring(0, 6).ToLowerInvariant();
        }

        /// <param name="action">Művelet (pl. <c>POST ws/ini</c>, <c>belepes</c>).</param>
        /// <param name="target">Mire vonatkozik (pl. a munkaterület azonosítója).</param>
        /// <param name="result">Az eredmény (HTTP-állapot vagy szó).</param>
        public void Write(Role role, string session, string ip, string action, string target, string result)
        {
            var d = new Dictionary<string, object>
            {
                { "ido", Clock.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) }, { "szerep", Name(role) }, { "munkamenet", SessionTag(session) },
                { "ip", ip ?? "" }, { "muvelet", action }, { "cel", target ?? "" }, { "eredmeny", result }
            };
            string line = SecretMask.Apply(Json.Serialize(d)) + "\n";
            lock (gate)
                try
                {
                    using (WorkspaceGuard.SystemScope())
                    {
                        Guard.CreateDirectory(Path.GetDirectoryName(path));
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length + line.Length > maxBytes) Rotate();
                        PrivateFile.Append(path, line);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { if (Ctx.HasCurrent) AppState.Log("Az ellenőrzési napló nem írható: " + ex.Message); }   // a művelet ettől még megtörtént
        }
        static string Name(Role r) { return r == Role.Admin ? "admin" : r == Role.Nezo ? "nezo" : "-"; }

        string Old(int i) { return i == 0 ? path : path + "." + i.ToString(CultureInfo.InvariantCulture); }
        void Rotate()
        {
            if (File.Exists(Old(Files - 1))) Guard.Delete(Old(Files - 1));
            for (int i = Files - 2; i >= 0; i--) if (File.Exists(Old(i))) Guard.Move(Old(i), Old(i + 1));
        }

        /// <summary>Az utolsó sorok, a legújabb elöl.</summary>
        public string ListJson(int max = 200)
        {
            var lines = new List<string>();
            lock (gate)
                for (int i = 0; i < Files && lines.Count < max; i++)
                    if (File.Exists(Old(i))) lines.AddRange(File.ReadAllLines(Old(i), Encoding.UTF8).Reverse().Take(max - lines.Count));
            var w = new JW().Obj().Key("items").Arr();
            foreach (var l in lines)
            {
                // egy félbeszakadt sor ne tegye olvashatatlanná a többit
                try { if (!(Json.DeserializeObject(l) is Dictionary<string, object>)) continue; } catch (Exception) { continue; }
                w.Raw(l);
            }
            return w.EndArr().End().ToString();
        }
    }
}
