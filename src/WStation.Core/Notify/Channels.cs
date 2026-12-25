#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using WStation.Core.Common;

namespace WStation.Core
{
    /// <summary>Egy kézbesítő (5.5, PLAN-3.0 8.5). A sikertelen küldés kivétel, a felhasználónak szóló szöveggel; titok nem lehet benne.</summary>
    interface INotifyChannel
    {
        string Id { get; }
        void Send(string title, string text, CancellationToken ct);
    }

    static class ChannelText
    {
        public static string OneLine(string s) { return new string((s ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim(); }
        public static string HttpError(int status)
        {
            return status == 401 || status == 403 ? "A kiszolgáló elutasította a belépést (" + status + ")." : status >= 300 && status < 400 ? "A cím máshova irányít át (" + status + "); add meg a végleges címet." : "A kiszolgáló hibát jelzett (" + status + ").";
        }
        public static void Post(OutboundPolicy policy, string url, HttpContent content, Action<HttpRequestMessage> prepare, CancellationToken ct)
        {
            var u = policy.CheckUrl(url);
            using (var http = policy.NewClient(TimeSpan.FromSeconds(20)))
            using (var req = new HttpRequestMessage(HttpMethod.Post, u) { Content = content })
            {
                req.Headers.UserAgent.ParseAdd("WStation");
                if (prepare != null) prepare(req);
                try
                {
                    using (var resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).GetAwaiter().GetResult())
                        if ((int)resp.StatusCode < 200 || (int)resp.StatusCode > 299) throw new IOException(HttpError((int)resp.StatusCode));
                }
                catch (HttpRequestException ex)
                {
                    // a cím (amelyben kulcs is lehet) ne kerüljön a hibaszövegbe
                    for (Exception e = ex; e != null; e = e.InnerException) if (e is AuthenticationException) throw new IOException("A kiszolgáló tanúsítványa nem megbízható.");
                    if (ex.InnerException is IOException && ex.InnerException.InnerException == null) throw new IOException(ex.InnerException.Message);
                    throw new IOException("A kiszolgáló nem érhető el.");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("A kiszolgáló nem válaszolt időben."); }
            }
        }
    }

    /// <summary>ntfy (telefonos push): a téma címére küldött üzenet.</summary>
    sealed class NtfyChannel : INotifyChannel
    {
        readonly string url, token; readonly OutboundPolicy policy;
        public NtfyChannel(string url, string token, OutboundPolicy policy) { this.url = url; this.token = token; this.policy = policy; }
        public string Id { get { return "ntfy"; } }
        public void Send(string title, string text, CancellationToken ct)
        {
            ChannelText.Post(policy, url, new StringContent(text, Encoding.UTF8, "text/plain"), r =>
            {
                // a fejléc csak ASCII lehet: az ékezetes cím RFC 2047 szerint kódolva (az ntfy érti)
                r.Headers.Add("Title", "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(ChannelText.OneLine(title))) + "?=");
                if (!string.IsNullOrEmpty(token)) r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }, ct);
        }
    }

    /// <summary>Webhook: <c>{ title, text, time }</c> JSON a megadott címre.</summary>
    sealed class WebhookChannel : INotifyChannel
    {
        readonly string url; readonly OutboundPolicy policy;
        public WebhookChannel(string url, OutboundPolicy policy) { this.url = url; this.policy = policy; }
        public string Id { get { return "webhook"; } }
        public void Send(string title, string text, CancellationToken ct)
        {
            string body = Json.Serialize(new Dictionary<string, object> { { "title", title }, { "text", text }, { "time", Common.Clock.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) } });
            ChannelText.Post(policy, url, new StringContent(body, Encoding.UTF8, "application/json"), null, ct);
        }
    }

    /// <summary>A Synology NAS saját értesítése (<c>synodsmnotify</c>), a rendszergazdáknak. Csak a NAS-on érhető el.</summary>
    sealed class SynologyChannel : INotifyChannel
    {
        public const string DefaultPath = "/usr/syno/bin/synodsmnotify";
        readonly string exe;
        public SynologyChannel(string exe = DefaultPath) { this.exe = exe; }
        public static bool Available { get { return !OperatingSystem.IsWindows() && File.Exists(DefaultPath); } }
        public string Id { get { return "synology"; } }
        public void Send(string title, string text, CancellationToken ct)
        {
            if (!File.Exists(exe)) throw new IOException("A Synology értesítője ezen a gépen nem érhető el.");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "@administrators", ChannelText.OneLine(title), ChannelText.OneLine(text) }) psi.ArgumentList.Add(a);   // külön paraméterek: héj nincs közte
            using (var p = Process.Start(psi))
            {
                p.OutputDataReceived += (s, e) => { }; p.ErrorDataReceived += (s, e) => { };
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
                if (!p.WaitForExit(10000)) { try { p.Kill(true); } catch (InvalidOperationException) { } throw new IOException("A Synology értesítője nem válaszolt időben."); }
                if (p.ExitCode != 0) throw new IOException("A Synology értesítője hibát jelzett (" + p.ExitCode + ").");
            }
        }
    }

    /// <summary>
    /// E-mail SMTP-n, mindig titkosítva: 465-ös kapun azonnali TLS, máshol STARTTLS (ha a kiszolgáló nem kínálja, nem küldünk). Saját, kicsi
    /// megvalósítás: a .NET beépített küldője a 465-ös kaput nem tudja, és a kapcsolódás címét nem lehet benne ellenőrizni.
    /// </summary>
    sealed class SmtpChannel : INotifyChannel
    {
        public sealed class Config { public string Host, User, Password, From, To; public int Port = 587; }
        readonly Config cfg; readonly OutboundPolicy policy;
        /// <summary>Csak teszthez: a kiszolgáló tanúsítványának elfogadása.</summary>
        internal RemoteCertificateValidationCallback TestCertificate;
        public SmtpChannel(Config cfg, OutboundPolicy policy) { this.cfg = cfg; this.policy = policy; }
        /// <summary>Egy levél elküldésének teljes időkorlátja.</summary>
        internal TimeSpan Limit = TimeSpan.FromSeconds(30);
        public string Id { get { return "smtp"; } }

        /// <summary>Egyszerű e-mail-cím; ami az SMTP-parancsot vagy a fejlécet elronthatná, az nem az.</summary>
        public static bool ValidAddress(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 254) return false;
            int at = s.IndexOf('@');
            return at > 0 && at == s.LastIndexOf('@') && at < s.Length - 1 && s.All(c => c > 32 && c < 127 && "<>()[]\\,;:\"".IndexOf(c) < 0);
        }

        public void Send(string title, string text, CancellationToken ct)
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(Limit);
                try { SendCore(title, text, limit.Token); }
                catch (AuthenticationException) { throw new IOException("A kiszolgáló tanúsítványa nem megbízható."); }
                catch (System.Net.Sockets.SocketException) { throw new IOException("A kiszolgáló nem érhető el."); }
                catch (Exception ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested && !(ex is OutOfMemoryException)) { throw new IOException("A kiszolgáló nem válaszolt időben."); }
            }
        }

        void SendCore(string title, string text, CancellationToken ct)
        {
            Stream s = policy.ConnectAsync(cfg.Host, cfg.Port, false, ct).GetAwaiter().GetResult();
            try
            {
                bool tls = cfg.Port == 465;
                if (tls) s = Tls(s, ct);
                Expect(s, ct, 220);
                string caps = Command(s, ct, "EHLO wstation", 250);
                if (!tls)
                {
                    if (caps.IndexOf("STARTTLS", StringComparison.OrdinalIgnoreCase) < 0) throw new IOException("A levelezőkiszolgáló nem kínál titkosítást, ezért nem küldök rajta levelet.");
                    Command(s, ct, "STARTTLS", 220);
                    s = Tls(s, ct);
                    Command(s, ct, "EHLO wstation", 250);
                }
                if (!string.IsNullOrEmpty(cfg.User))
                    try { Command(s, ct, "AUTH PLAIN " + Convert.ToBase64String(Encoding.UTF8.GetBytes("\0" + cfg.User + "\0" + cfg.Password)), 235); }
                    catch (SmtpReply) { throw new IOException("A levelezőkiszolgáló elutasította a belépést: ellenőrizd a felhasználónevet és a jelszót."); }
                Command(s, ct, "MAIL FROM:<" + cfg.From + ">", 250);
                Command(s, ct, "RCPT TO:<" + cfg.To + ">", 250);
                Command(s, ct, "DATA", 354);
                Command(s, ct, Message(title, text) + "\r\n.", 250);
                try { Command(s, ct, "QUIT", 221); } catch (IOException) { }   // a levél ekkor már elment
            }
            catch (SmtpReply r) { throw new IOException("A levelezőkiszolgáló hibát jelzett (" + r.Code + ")."); }
            finally { s.Dispose(); }
        }

        // a törzs base64: nincs benne sor eleji pont, túl hosszú sor vagy ékezet
        internal string Message(string title, string text)
        {
            var now = Common.Clock.UtcNow;
            string subject = ChannelText.OneLine(title);
            // a kódolt szó legfeljebb 75 karakter lehet: a tárgy darabokban
            var words = new List<string>(); var cur = new StringBuilder();
            foreach (var r in subject.EnumerateRunes()) { if (Encoding.UTF8.GetByteCount(cur.ToString()) + r.Utf8SequenceLength > 42) { words.Add(cur.ToString()); cur.Clear(); } cur.Append(r.ToString()); }
            words.Add(cur.ToString());
            return "From: WStation <" + cfg.From + ">\r\nTo: <" + cfg.To + ">\r\nSubject: " + string.Join("\r\n ", words.Select(w => "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(w)) + "?=")) +
                "\r\nDate: " + now.ToString("ddd, dd MMM yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " +0000\r\nMessage-ID: <" + Guid.NewGuid().ToString("N") + "@wstation>\r\n" +
                "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(text.Replace("\r", "").Replace("\n", "\r\n")), Base64FormattingOptions.InsertLineBreaks);
        }

        Stream Tls(Stream s, CancellationToken ct)
        {
            var t = new SslStream(s, false, TestCertificate);
            try { t.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = cfg.Host }, ct).GetAwaiter().GetResult(); return t; }
            catch { t.Dispose(); throw; }
        }

        sealed class SmtpReply : Exception { public readonly int Code; public SmtpReply(int code) { Code = code; } }

        static string Command(Stream s, CancellationToken ct, string line, int expected)
        {
            var b = Encoding.ASCII.GetBytes(line + "\r\n");
            s.WriteAsync(b, 0, b.Length, ct).GetAwaiter().GetResult(); s.Flush();
            return Expect(s, ct, expected);
        }

        // „250-…” folytatódik, „250 …” az utolsó sor; bájtonként olvas, hogy a STARTTLS utáni titkosított adatból ne vegyen el
        static string Expect(Stream s, CancellationToken ct, int expected)
        {
            var all = new StringBuilder(); var line = new StringBuilder(); var one = new byte[1];
            while (true)
            {
                if (s.ReadAsync(one, 0, 1, ct).GetAwaiter().GetResult() == 0) throw new IOException("A levelezőkiszolgáló bontotta a kapcsolatot.");
                if (all.Length + line.Length > 16384) throw new IOException("A levelezőkiszolgáló válasza érthetetlen.");
                if (one[0] != '\n') { line.Append((char)one[0]); continue; }
                string l = line.ToString().TrimEnd('\r'); line.Clear(); int code;
                all.Append(l).Append('\n');
                if (l.Length < 3 || !int.TryParse(l.Substring(0, 3), out code)) throw new IOException("A levelezőkiszolgáló válasza érthetetlen.");
                if (l.Length > 3 && l[3] == '-') continue;
                if (code != expected) throw new SmtpReply(code);
                return all.ToString();
            }
        }
    }
}
