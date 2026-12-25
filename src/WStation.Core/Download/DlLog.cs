#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using WStation.Core.Common;

namespace WStation.Core.Download
{
    enum DlLevel { Info, Ok, Warn, Error }

    /// <summary>
    /// Egy letöltés naplója (3.2; a 2.x <c>Letolto.cs</c> statikus Log-ja): <c>appdata_letöltő\lekerdezes_naplo.log</c> és a gazda haladáskijelzése.
    /// Az ismert titkot (API-kulcs) mindkettőből kitakarja (PLAN-3.0 7.6).
    /// </summary>
    sealed class DlLog
    {
        readonly string path;
        readonly Action<DlLevel, string, string> sink;   // szint, üzenet, teljes naplósor
        readonly List<string> secrets = new List<string>();
        /// <summary>A Letöltő beállított nyelve (a képernyőre; a naplófájl magyar).</summary>
        public string Lang = "hu";

        public DlLog(string p, Action<DlLevel, string, string> sink)
        {
            path = p; this.sink = sink;
            try
            {
                // 5 MB felett a régi naplót félreteszi, hogy ne nőjön a végtelenségig
                if (File.Exists(p) && new FileInfo(p).Length > 5 * 1024 * 1024)
                {
                    string old = p + ".regi";
                    if (File.Exists(old)) Guard.Delete(old);
                    Guard.Move(p, old);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }   // a napló hibája nem állíthatja meg a letöltést
        }

        /// <summary>Innentől ez az érték (és URL-kódolt alakja) sehol nem íródik ki.</summary>
        public void Hide(string secret)
        {
            if (string.IsNullOrEmpty(secret) || secret.Length < 6) return;
            secrets.Add(secret);
            string e = Uri.EscapeDataString(secret);
            if (e != secret) secrets.Add(e);
        }
        public string Mask(string s)
        {
            foreach (var x in secrets) s = s.Replace(x, SecretMask.Placeholder, StringComparison.OrdinalIgnoreCase);
            return SecretMask.Apply(s);
        }

        public void Info(string m) { Write(DlLevel.Info, "INFO ", m); }
        public void Ok(string m) { Write(DlLevel.Ok, "OK   ", m); }
        public void Warn(string m) { Write(DlLevel.Warn, "FIGY ", m); }
        public void Error(string m) { Write(DlLevel.Error, "HIBA ", m); }

        void Write(DlLevel l, string level, string msg)
        {
            msg = Mask(msg);
            string line = Clock.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " [" + level + "] " + msg;
            if (sink != null) sink(l, msg, line);
            try { Guard.AppendAllText(path, line + Environment.NewLine, new UTF8Encoding(true)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }
}
