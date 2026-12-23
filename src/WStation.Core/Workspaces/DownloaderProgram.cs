#nullable disable
using System.Diagnostics;

namespace WStation.Core
{
    /// <summary>
    /// A Letöltő indítása a belépett munkaterülethez (2.3). A program az otthonmappában van, nem a munkaterületében: az alap munkaterületnél
    /// a hívás a 2.x-é (kapcsoló nélkül a saját mappájával dolgozik), a többinél a <c>--mappa &lt;a munkaterület mappája&gt;</c> mondja meg, hova írjon.
    /// Minden indítás ezen megy át, így egyik sem írhat tévedésből az alap munkaterületbe.
    /// </summary>
    static class DownloaderProgram
    {
        /// <summary>Az otthonmappa Letöltője, vagy <c>null</c>, ha nincs.</summary>
        public static string Find() { return Ctx.Current.Home.FindDownloader(); }

        public static ProcessStartInfo StartInfo(string exe, params string[] args)
        {
            var ws = Ctx.Current;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = ws.Home.Base };
            foreach (var a in args) psi.ArgumentList.Add(a);
            if (!ws.IsHome) { psi.ArgumentList.Add("--mappa"); psi.ArgumentList.Add(ws.L.Base); }
            return psi;
        }
    }
}
