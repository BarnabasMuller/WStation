#nullable disable
using System;
using System.Threading;

namespace WStation.Core.Common
{
    /// <summary>Windows-értesítés (Windows 11-en a jobb alsó sarokban, az értesítési központba is bekerül). A Letöltő.exe is ezt a fájlt fordítja be.</summary>
    static class WindowsErtesites
    {
        /// <summary>Megmutatja, és kb. 8 másodpercig vár (addig kell élnie az ikonnak).</summary>
        public static void Mutat(string title, string text)
        {
            using (var ni = new System.Windows.Forms.NotifyIcon())
            {
                try { ni.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath); }
                catch { ni.Icon = System.Drawing.SystemIcons.Information; }
                ni.Text = "WStation";
                ni.Visible = true;
                ni.ShowBalloonTip(15000, title.Length > 63 ? title.Substring(0, 63) : title, text.Length > 255 ? text.Substring(0, 255) : text, System.Windows.Forms.ToolTipIcon.Warning);
                var until = DateTime.Now.AddSeconds(8);
                while (DateTime.Now < until) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(100); }
                ni.Visible = false;
            }
        }
    }
}
