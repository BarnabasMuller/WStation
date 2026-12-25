// NET48: a telepítő is fordítja (WStation.Installer) – C# 10, csak .NET Framework 4.8-ban is meglévő API (PLAN-3.0 9.4)
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WStation.Core.Common
{
    // A 2.x Kozos.Utemezes.Spec osztálya (1.5: a magba került, mert az API is használja – PLAN-3.0 7.1: ITaskScheduling)
    // ütemezés leírása: kind = off | interval | daily | weekly
    public class ScheduleSpec
    {
        public string kind = "off";
        public int minutes;               // interval: percben (15 … 1440)
        public string time = "06:00";     // daily / weekly: HH:MM
        public List<string> days = new List<string>();   // weekly: MON … SUN
        public string exe;                // a feladat által futtatott program
    }

    /// <summary>
    /// Az ütemezett letöltés szüneteltetése a telepítés idejére. A jelzőfájl a szüneteltetés előtt kerül lemezre: ha a telepítő közben meghal
    /// (áramszünet, leállítás), a feladat kikapcsolva marad, és a következő telepítés a jelzőből tudja, hogy nem a felhasználó kapcsolta ki.
    /// </summary>
    public class SchedulePause
    {
        readonly string marker; readonly Func<bool, bool> pause; readonly Action<int> sleep;
        public bool Paused { get; private set; }

        /// <param name="pause">true = szüneteltet (hamis, ha nincs feladat vagy már ki van kapcsolva), false = visszakapcsol; igaz, ha sikerült</param>
        public SchedulePause(string marker, Func<bool, bool> pause, Action<int> sleep) { this.marker = marker; this.pause = pause; this.sleep = sleep; }

        public void Begin()
        {
            bool interrupted = File.Exists(marker);
            if (!interrupted) Guard.WriteAllText(marker, "A telepítő szünetelteti az automatikus letöltést.\r\n", new UTF8Encoding(false));
            Paused = pause(true) || interrupted;
            if (!Paused) Guard.Delete(marker);
        }

        /// <summary>Hamis, ha a feladat kikapcsolva maradt; ilyenkor a jelzőfájl is marad, és a következő telepítés újra megpróbálja.</summary>
        public bool End()
        {
            if (!Paused) return true;
            for (int i = 1; !pause(false); i++) { if (i == 3) return false; sleep(1000); }
            Paused = false;
            try { Guard.Delete(marker); } catch { }
            return true;
        }
    }
}
