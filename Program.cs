using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace OnyxiaLauncher
{
    /// <summary>
    /// Onyxia launcher.
    ///  - Run on its own: installs/updates the game client into %LOCALAPPDATA%\Onyxia and registers onyxia-player:// links.
    ///  - Run by a "Play" link (onyxia-player:1+launchmode:play+...): makes sure the client is up to date, then starts it.
    /// Everything is per-user, so no admin rights are needed.
    /// </summary>
    internal static class Program
    {
        public const string SiteHost = "onyxia.fun";
        public const string SiteUrl = "https://" + SiteHost;
        public const string Protocol = "onyxia-player";
        public const string LauncherFileName = "OnyxiaLauncher.exe";

        public static readonly string InstallDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Onyxia");
        public static readonly string VersionsDir = Path.Combine(InstallDir, "Versions");
        public static readonly string InstalledLauncherPath = Path.Combine(InstallDir, LauncherFileName);

        /// <summary>Appends to %LOCALAPPDATA%\Onyxia\launcher.log (players can send this file when something breaks).</summary>
        public static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(InstallDir);
                var path = Path.Combine(InstallDir, "launcher.log");
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch { }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            // Older Windows 10 builds default to TLS 1.0/1.1, which Cloudflare refuses
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; // + TLS 1.3
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
            {
                Uninstall();
                return;
            }

            var link = args.FirstOrDefault(a => a.StartsWith(Protocol + ":", StringComparison.OrdinalIgnoreCase));
            Application.Run(new LauncherForm(link));
        }

        private static void Uninstall()
        {
            if (MessageBox.Show("Remove Onyxia from this PC?", "Onyxia", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + Protocol, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Onyxia", false); } catch { }
            try { File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Onyxia.lnk")); } catch { }
            try { if (Directory.Exists(VersionsDir)) Directory.Delete(VersionsDir, true); } catch { }
            // the launcher can't delete itself while running; let cmd do it a moment later
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 > nul & rmdir /s /q \"" + InstallDir + "\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
            }
            catch { }
            MessageBox.Show("Onyxia has been removed.", "Onyxia", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    internal static class ClientSettings
    {
        public const string DownloadUrl = "https://setup.onyxia.fun/OnxClient20.zip";
        public const string Version = "2020L";
    }

    internal class LaunchRequest
    {
        public string Ticket;
        public string PlaceLauncherUrl;
        public string ClientVersion;

        /// <summary>Parses onyxia-player:1+launchmode:play+clientversion:2020L+gameinfo:TICKET+placelauncherurl:URL+k:l+client</summary>
        public static LaunchRequest Parse(string link)
        {
            var body = link.Substring(link.IndexOf(':') + 1).Trim().TrimEnd('/');
            var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in body.Split('+'))
            {
                var i = part.IndexOf(':');
                if (i <= 0) continue;
                parts[part.Substring(0, i)] = Uri.UnescapeDataString(part.Substring(i + 1));
            }

            if (!parts.TryGetValue("launchmode", out var mode) || !mode.Equals("play", StringComparison.OrdinalIgnoreCase))
                throw new LauncherException("This link can only be used to join games.");
            if (!parts.TryGetValue("gameinfo", out var ticket) || string.IsNullOrWhiteSpace(ticket))
                throw new LauncherException("The game link is missing your login. Log in on " + Program.SiteHost + " and press Play again.");
            if (!parts.TryGetValue("placelauncherurl", out var url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new LauncherException("The game link is missing the game address.");
            // Only ever hand your login to Onyxia itself
            var host = uri.Host.ToLowerInvariant();
            if (uri.Scheme != Uri.UriSchemeHttps || !(host == Program.SiteHost || host.EndsWith("." + Program.SiteHost)))
                throw new LauncherException("This game link doesn't point to " + Program.SiteHost + ", so it was blocked.");
            if (!uri.AbsolutePath.Equals("/Game/PlaceLauncher.ashx", StringComparison.OrdinalIgnoreCase))
                throw new LauncherException("This game link is not valid.");

            parts.TryGetValue("clientversion", out var ver);
            return new LaunchRequest { Ticket = ticket, PlaceLauncherUrl = uri.AbsoluteUri, ClientVersion = ver };
        }

        public string ToClientArguments()
        {
            var baseUrl = Program.SiteUrl;
            return "--authenticationUrl " + baseUrl + "/Login/Negotiate.ashx" +
                   " --authenticationTicket " + Ticket +
                   " --joinScriptUrl \"" + PlaceLauncherUrl + "\"";
        }
    }

    internal class LauncherException : Exception
    {
        public LauncherException(string message) : base(message) { }
    }

    /// <summary>Thin flat progress bar in the 2021 Roblox installer style (grey track, blue fill, sliding when unknown).</summary>
    internal class FlatProgressBar : Control
    {
        private float value;
        private bool indeterminate = true;
        private float marqueePos;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 16 };
        public Color Track { get; set; } = Color.FromArgb(227, 227, 227);
        public Color Fill { get; set; } = Color.FromArgb(0, 162, 255);

        public FlatProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            timer.Tick += (s, e) => { marqueePos = (marqueePos + 0.012f) % 1.35f; Invalidate(); };
            timer.Start();
        }

        public void SetValue(float fraction)
        {
            indeterminate = false;
            value = Math.Max(0, Math.Min(1, fraction));
            timer.Stop();
            Invalidate();
        }

        public void SetIndeterminate()
        {
            indeterminate = true;
            timer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var track = new SolidBrush(Track)) g.FillRectangle(track, ClientRectangle);
            using (var fill = new SolidBrush(Fill))
            {
                if (indeterminate)
                {
                    var w = Width * 0.35f;
                    var x = (marqueePos - 0.35f) * Width;
                    g.FillRectangle(fill, x, 0, w, Height);
                }
                else
                {
                    g.FillRectangle(fill, 0, 0, Width * value, Height);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }

    internal class LauncherForm : Form
    {
        private readonly string link;
        private readonly Label status = new Label();
        private readonly Label detail = new Label();
        private readonly FlatProgressBar progress = new FlatProgressBar();
        private readonly Button actionButton = new Button();
        private readonly CancellationTokenSource cancel = new CancellationTokenSource();
        private Action buttonAction;

        // 2021 Roblox installer colours: white window, dark grey text, blue progress
        private static readonly Color Background = Color.White;
        private static readonly Color TextDark = Color.FromArgb(57, 59, 61);
        private static readonly Color TextMuted = Color.FromArgb(117, 117, 117);
        private static readonly Color ButtonBorder = Color.FromArgb(184, 184, 184);

        public LauncherForm(string link)
        {
            this.link = string.IsNullOrWhiteSpace(link) ? null : link;
            Text = "Onyxia";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(500, 300);
            BackColor = Background;
            ForeColor = TextDark;
            Font = new Font("Segoe UI", 9.5f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var logo = new PictureBox
            {
                SizeMode = PictureBoxSizeMode.Zoom,
                Size = new Size(110, 110),
                Location = new Point((ClientSize.Width - 110) / 2, 34),
                BackColor = Color.Transparent,
            };
            try
            {
                using (var s = typeof(LauncherForm).Assembly.GetManifestResourceStream("onyxia.png"))
                    if (s != null) logo.Image = Image.FromStream(s);
            }
            catch { }

            status.SetBounds(20, 162, ClientSize.Width - 40, 28);
            status.TextAlign = ContentAlignment.MiddleCenter;
            status.Font = new Font("Segoe UI", 12f);
            status.ForeColor = TextDark;
            status.Text = "Connecting to Onyxia...";

            progress.SetBounds(90, 200, ClientSize.Width - 180, 4);

            detail.SetBounds(20, 210, ClientSize.Width - 40, 20);
            detail.TextAlign = ContentAlignment.MiddleCenter;
            detail.ForeColor = TextMuted;
            detail.Font = new Font("Segoe UI", 8.5f);

            actionButton.SetBounds((ClientSize.Width - 96) / 2, 244, 96, 30);
            actionButton.FlatStyle = FlatStyle.Flat;
            actionButton.FlatAppearance.BorderColor = ButtonBorder;
            actionButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(242, 242, 242);
            actionButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(230, 230, 230);
            actionButton.BackColor = Color.White;
            actionButton.ForeColor = TextDark;
            actionButton.Font = new Font("Segoe UI", 9.5f);
            actionButton.Text = "Cancel";
            actionButton.AutoSize = false;
            buttonAction = () => { cancel.Cancel(); Close(); };
            actionButton.Click += (s, e) => buttonAction?.Invoke();

            Controls.AddRange(new Control[] { logo, status, progress, detail, actionButton });
            Shown += async (s, e) => await RunAsync();
            FormClosing += (s, e) => Program.Log("window closing: " + e.CloseReason);
        }

        private void SetStatus(string text, string sub = "")
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => SetStatus(text, sub))); return; }
            status.Text = text;
            detail.Text = sub;
        }

        private void SetProgress(long done, long total)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => SetProgress(done, total))); return; }
            if (total <= 0) { progress.SetIndeterminate(); return; }
            progress.SetValue((float)done / total);
        }

        private void Finish(string text, string sub, string buttonText, Action onClick)
        {
            progress.SetValue(1);
            SetStatus(text, sub);
            var w = Math.Max(96, TextRenderer.MeasureText(buttonText, actionButton.Font).Width + 36);
            actionButton.SetBounds((ClientSize.Width - w) / 2, actionButton.Top, w, actionButton.Height);
            actionButton.Text = buttonText;
            buttonAction = onClick;
        }
        private async Task RunAsync()
        {
            try
            {
                Program.Log("start, link=" + (link == null ? "(none)" : link.Substring(0, Math.Min(60, link.Length)) + "..."));
                LaunchRequest request = null;
                if (link != null) request = LaunchRequest.Parse(link);

                SetStatus("Connecting to Onyxia...");
                var clientDir = await EnsureClientAsync();
                InstallLauncherAndProtocol();

                if (request == null)
                {
                    Finish("Onyxia is installed!", "Go to " + Program.SiteHost + ", open a game and press Play.", "Open " + Program.SiteHost, () =>
                    {
                        try { Process.Start(new ProcessStartInfo(Program.SiteUrl + "/games") { UseShellExecute = true }); } catch { }
                        Close();
                    });
                    return;
                }

                SetStatus("Starting Onyxia...");
                var exe = FindClientExecutable(clientDir);
                if (exe == null)
                    throw new LauncherException("The downloaded ZIP does not contain a client executable (.exe).");
                Process.Start(new ProcessStartInfo(exe, request.ToClientArguments())
                {
                    WorkingDirectory = clientDir,
                    UseShellExecute = false,
                });
                await Task.Delay(1500);
                Close();
            }
            catch (OperationCanceledException)
            {
                Close();
            }
            catch (Exception e)
            {
                Program.Log("error: " + e);
                var msg = e is LauncherException ? e.Message
                    : e is HttpRequestException || e is WebException ? "Couldn't reach " + Program.SiteHost + ". Check your internet connection and try again."
                    : e.Message;
                Finish("Something went wrong", msg, "Close", Close);
                status.ForeColor = Color.FromArgb(214, 54, 54);
            }
        }

        private static HttpClient NewHttp()
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OnyxiaLauncher/1.0");
            return http;
        }

        private async Task<string> EnsureClientAsync()
        {
            var version = ClientSettings.Version;
            var clientDir = Path.Combine(Program.VersionsDir, version);
            if (File.Exists(Path.Combine(clientDir, ".onyxia-complete")) && FindClientExecutable(clientDir) != null)
                return clientDir;

            Directory.CreateDirectory(Program.VersionsDir);
            Directory.CreateDirectory(Program.InstallDir);
            var zipPath = Path.Combine(Program.InstallDir, "download-" + version + ".zip");

            SetStatus("Installing Onyxia...", "");
            using (var http = NewHttp())
            using (var res = await http.GetAsync(ClientSettings.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancel.Token))
            {
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? -1;
                using (var input = await res.Content.ReadAsStreamAsync())
                using (var output = File.Create(zipPath))
                {
                    var buffer = new byte[1 << 16];
                    long done = 0, lastDone = 0;
                    var sw = Stopwatch.StartNew();
                    int read;
                    while ((read = await input.ReadAsync(buffer, 0, buffer.Length, cancel.Token)) > 0)
                    {
                        await output.WriteAsync(buffer, 0, read, cancel.Token);
                        done += read;
                        if (sw.ElapsedMilliseconds > 400)
                        {
                            var speed = (done - lastDone) * 1000.0 / sw.ElapsedMilliseconds;
                            lastDone = done; sw.Restart();
                            SetProgress(done, total);
                            SetStatus("Installing Onyxia...", total > 0
                                ? $"{Mb(done)} of {Mb(total)}  ·  {Mb((long)speed)}/s"
                                : Mb(done));
                        }
                    }
                }
            }

            SetStatus("Configuring Onyxia...", "");
            SetProgress(0, 0);
            await Task.Run(() =>
            {
                if (Directory.Exists(clientDir)) Directory.Delete(clientDir, true);
                var tmp = clientDir + ".tmp";
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                Directory.CreateDirectory(tmp);
                using (var zip = ZipFile.OpenRead(zipPath))
                {
                    var root = Path.GetFullPath(tmp) + Path.DirectorySeparatorChar;
                    foreach (var entry in zip.Entries)
                    {
                        var dest = Path.GetFullPath(Path.Combine(tmp, entry.FullName));
                        if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // zip-slip guard
                        if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(dest); continue; }
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        entry.ExtractToFile(dest, true);
                    }
                }
                if (FindClientExecutable(tmp) == null)
                    throw new LauncherException("The downloaded ZIP does not contain a client executable (.exe).");
                File.WriteAllText(Path.Combine(tmp, ".onyxia-complete"), version);
                Directory.Move(tmp, clientDir);
                File.Delete(zipPath);

                foreach (var dir in Directory.GetDirectories(Program.VersionsDir))
                {
                    if (!string.Equals(Path.GetFileName(dir), version, StringComparison.OrdinalIgnoreCase))
                        try { Directory.Delete(dir, true); } catch { /* in use */ }
                }
            });
            return clientDir;
        }

        private static string FindClientExecutable(string directory)
        {
            if (!Directory.Exists(directory)) return null;
            var files = Directory.GetFiles(directory, "*.exe", SearchOption.AllDirectories);
            if (files.Length == 0) return null;
            string[] preferred = { "RobloxPlayerBeta.exe", "RobloxPlayer.exe", "OnxClient.exe", "Onyxia.exe" };
            foreach (var name in preferred)
            {
                var match = files.FirstOrDefault(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
            return files.OrderBy(f => f.Count(c => c == Path.DirectorySeparatorChar)).First();
        }

        private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0") + " MB";

        private static void InstallLauncherAndProtocol()
        {
            Directory.CreateDirectory(Program.InstallDir);
            var self = Application.ExecutablePath;
            if (!string.Equals(Path.GetFullPath(self), Path.GetFullPath(Program.InstalledLauncherPath), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Copy(self, Program.InstalledLauncherPath, true); } catch { /* running copy is in use; keep the old one */ }
            }

            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Program.Protocol))
            {
                key.SetValue("", "URL:Onyxia Protocol");
                key.SetValue("URL Protocol", "");
                using (var icon = key.CreateSubKey("DefaultIcon"))
                    icon.SetValue("", "\"" + Program.InstalledLauncherPath + "\",0");
                using (var cmd = key.CreateSubKey(@"shell\open\command"))
                    cmd.SetValue("", "\"" + Program.InstalledLauncherPath + "\" \"%1\"");
            }

            // Start menu shortcut (best effort)
            try
            {
                var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                var lnk = Path.Combine(programs, "Onyxia.lnk");
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType != null)
                {
                    dynamic shell = Activator.CreateInstance(shellType);
                    dynamic shortcut = shell.CreateShortcut(lnk);
                    shortcut.TargetPath = Program.InstalledLauncherPath;
                    shortcut.WorkingDirectory = Program.InstallDir;
                    shortcut.Description = "Onyxia";
                    shortcut.Save();
                }
            }
            catch { }

            // Apps & features entry so it can be removed
            try
            {
                using (var un = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Onyxia"))
                {
                    un.SetValue("DisplayName", "Onyxia");
                    un.SetValue("Publisher", "Onyxia");
                    un.SetValue("DisplayIcon", Program.InstalledLauncherPath);
                    un.SetValue("InstallLocation", Program.InstallDir);
                    un.SetValue("UninstallString", "\"" + Program.InstalledLauncherPath + "\" --uninstall");
                    un.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    un.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
            }
            catch { }
        }
    }
}
