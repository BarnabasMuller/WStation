#nullable disable
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>
    /// Munkaterület-zár (3.3, PLAN-3.0 7.4): egy munkaterület adatait egyszerre csak egy írhatja – letöltés, visszaállítás, később mentés.
    /// A <c>appdata_letöltő\.zar</c> kizárólagosan megnyitott fájl; a 2.x névvel ellátott mutexét váltja ki. Aki zár alatt hívható
    /// műveletet ír, paraméterként kérje ezt az objektumot, így zár nélkül nem hívható. Nem újrabelépő: továbbadni kell, nem újra kérni.
    /// </summary>
    sealed class WorkspaceLock : IDisposable
    {
        public const string FileName = ".zar";
        FileStream file;

        WorkspaceLock(FileStream f) { file = f; }

        /// <summary>A zár, vagy <c>null</c>, ha <paramref name="timeout"/> alatt nem szabadult fel. Írási jog híján <see cref="UnauthorizedAccessException"/>.</summary>
        /// <param name="dlApp">A munkaterület <c>appdata_letöltő</c> mappája (ha nincs, létrejön).</param>
        /// <param name="onWait">Egyszer meghívódik, ha várni kell.</param>
        public static WorkspaceLock Acquire(string dlApp, TimeSpan timeout, CancellationToken ct = default, Action onWait = null)
        {
            Guard.CreateDirectory(dlApp);
            var f = Guard.TryLock(Path.Combine(dlApp, FileName), timeout, ct, onWait);
            if (f == null) return null;
            try
            {
                // csak hibakereséshez: ki tartja (vagy tartotta utoljára)
                var b = Encoding.UTF8.GetBytes("pid=" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + " " + Clock.UtcNow.ToString("o", CultureInfo.InvariantCulture) + "\n");
                f.SetLength(0);
                f.Write(b, 0, b.Length);
                f.Flush();
            }
            catch (IOException) { }   // pl. betelt lemez: a zár a megnyitott fájl, a tartalma nem számít
            return new WorkspaceLock(f);
        }

        public void Dispose()
        {
            var f = Interlocked.Exchange(ref file, null);
            if (f != null) try { f.Dispose(); } catch (IOException) { }   // a leíró ekkor is lezárul
        }
    }
}
