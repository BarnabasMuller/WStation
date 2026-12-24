#nullable disable

namespace WStation.Core
{
    /// <summary>A Letöltő.exe helye: 3.5 óta csak a Feladatütemező feladatához kell (a Megjelenítő maga tölt le: <see cref="Download.UpdateJob"/>).</summary>
    static class DownloaderProgram
    {
        /// <summary>Az otthonmappa Letöltője, vagy <c>null</c>, ha nincs.</summary>
        public static string Find() { return Ctx.Current.Home.FindDownloader(); }
    }
}
