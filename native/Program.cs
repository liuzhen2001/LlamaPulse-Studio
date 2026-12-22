using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LlamaPulseNative
{
    internal class MainWindow : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly WebView2 webView;
        private readonly string appDir;
        private readonly int appPort;
        private readonly string launchToken;
        private readonly AppStore store;
        private readonly Action onRequestExit;
        private readonly Action<string> logFn;
        private readonly NotifyIcon trayIcon;
        private bool forceClosing = false;

        public MainWindow(string appDir, int appPort, string launchToken, AppStore store, Icon appIcon, NotifyIcon trayIcon, Action onRequestExit, Action<string> logFn)
        {
            this.appDir = appDir;
            this.appPort = appPort;
            this.launchToken = launchToken;
            this.store = store;
            this.trayIcon = trayIcon;
            this.onRequestExit = onRequestExit;
            this.logFn = logFn;

            Text = "LlamaPulse Studio";
            Icon = appIcon;
            AutoScaleMode = AutoScaleMode.Dpi;
            float dpiScale = 1.0f;
            using (Graphics g = CreateGraphics()) { dpiScale = g.DpiX / 96.0f; }
            Size = new Size((int)(1280 * dpiScale), (int)(820 * dpiScale));
            MinimumSize = new Size((int)(880 * dpiScale), (int)(560 * dpiScale));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(13, 14, 18);

            ApplyTitlebarDarkMode(true);

            webView = new WebView2();
            webView.Dock = DockStyle.Fill;
            webView.DefaultBackgroundColor = Color.FromArgb(13, 14, 18);
            Controls.Add(webView);

            Load += MainWindow_Load;
            FormClosing += MainWindow_FormClosing;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyTitlebarDarkMode(true);
        }

        public void ApplyTitlebarTheme(bool dark, string hexBg = null)
        {
            try
            {
                int val = dark ? 1 : 0;
                if (DwmSetWindowAttribute(Handle, 20, ref val, Marshal.SizeOf(typeof(int))) != 0)
                {
                    DwmSetWindowAttribute(Handle, 19, ref val, Marshal.SizeOf(typeof(int)));
                }
                Color parsed = dark ? Color.FromArgb(18, 20, 26) : Color.FromArgb(240, 242, 246);
                if (!string.IsNullOrEmpty(hexBg) && hexBg.StartsWith("#") && hexBg.Length == 7)
                {
                    try { parsed = ColorTranslator.FromHtml(hexBg); } catch { }
                }
                // DWMWA_CAPTION_COLOR = 35 (Win11 22000+), COLORREF format is 0x00BBGGRR
                int colorRef = (parsed.B << 16) | (parsed.G << 8) | parsed.R;
                DwmSetWindowAttribute(Handle, 35, ref colorRef, Marshal.SizeOf(typeof(int)));
                BackColor = parsed;
            }
            catch { }
        }

        public void ApplyTitlebarDarkMode(bool dark)
        {
            ApplyTitlebarTheme(dark, dark ? "#12141a" : "#f0f2f6");
        }

        public void RestoreWindow()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RestoreWindow));
                return;
            }
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        public void ForceClose()
        {
            forceClosing = true;
            if (InvokeRequired) BeginInvoke(new Action(Close));
            else Close();
        }

        private async void MainWindow_Load(object sender, EventArgs e)
        {
            try
            {
                string userDataDir = Path.Combine(appDir, @"data\webview2-profile");
                Directory.CreateDirectory(userDataDir);

                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                await webView.EnsureCoreWebView2Async(env);

                CoreWebView2 core = webView.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.AreDevToolsEnabled = false;

                var recentDownloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                object downloadLock = new object();
                var safeOpenExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".svg", ".png", ".jpg", ".jpeg", ".webp", ".gif",
                    ".json", ".csv", ".txt", ".md", ".html", ".htm", ".pdf"
                };
                var passiveDownloadFallbackExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ".png", ".jpg", ".jpeg", ".webp", ".gif", ".json", ".csv", ".txt", ".md"
                };

                Action<Uri> tryOpenDownloadedFile = (parsed) =>
                {
                    try
                    {
                        if (parsed == null || !parsed.IsFile || parsed.IsUnc) return;
                        string rawLocal = parsed.LocalPath;
                        if (string.IsNullOrWhiteSpace(rawLocal) || rawLocal.StartsWith(@"\\", StringComparison.Ordinal)) return;

                        string localPath = Path.GetFullPath(rawLocal);
                        string ext = Path.GetExtension(localPath);
                        if (string.IsNullOrEmpty(ext) || !safeOpenExts.Contains(ext)) return;

                        bool allowed = false;
                        lock (downloadLock) { allowed = recentDownloads.Contains(localPath); }
                        if (!allowed && passiveDownloadFallbackExts.Contains(ext))
                        {
                            string dlDir = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"))
                                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                            if (localPath.StartsWith(dlDir, StringComparison.OrdinalIgnoreCase))
                            {
                                allowed = true;
                            }
                        }
                        if (!allowed) return;
                        if (!File.Exists(localPath)) return;
                        if ((File.GetAttributes(localPath) & FileAttributes.ReparsePoint) != 0) return;

                        Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
                    }
                    catch (Exception oex)
                    {
                        logFn("Open downloaded file error: " + oex.Message);
                    }
                };

                core.DownloadStarting += (s, args) =>
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(args.ResultFilePath))
                        {
                            string fp = Path.GetFullPath(args.ResultFilePath);
                            lock (downloadLock) { recentDownloads.Add(fp); }
                        }
                    }
                    catch { }
                };

                core.NewWindowRequested += (s, args) =>
                {
                    args.Handled = true;
                    try
                    {
                        Uri parsed;
                        if (!string.IsNullOrEmpty(args.Uri) &&
                            Uri.TryCreate(args.Uri, UriKind.Absolute, out parsed))
                        {
                            if (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
                            {
                                Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
                            }
                            else if (parsed.IsFile)
                            {
                                tryOpenDownloadedFile(parsed);
                            }
                        }
                    }
                    catch { }
                };

                core.NavigationStarting += (s, args) =>
                {
                    try
                    {
                        if (string.IsNullOrEmpty(args.Uri) || string.Equals(args.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
                            return;
                        Uri target;
                        if (Uri.TryCreate(args.Uri, UriKind.Absolute, out target))
                        {
                            if (target.Scheme == Uri.UriSchemeHttp &&
                                target.Port == appPort &&
                                (string.Equals(target.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(target.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
                            {
                                return;
                            }
                            if (target.IsFile)
                            {
                                tryOpenDownloadedFile(target);
                            }
                        }
                    }
                    catch { }
                    args.Cancel = true;
                };

                core.WebMessageReceived += (s, args) =>
                {
                    try
                    {
                        Uri srcUri;
                        if (string.IsNullOrEmpty(args.Source) ||
                            !Uri.TryCreate(args.Source, UriKind.Absolute, out srcUri) ||
                            srcUri.Scheme != Uri.UriSchemeHttp ||
                            srcUri.Port != appPort ||
                            (!string.Equals(srcUri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(srcUri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
                        {
                            return;
                        }
                        string raw = args.WebMessageAsJson;
                        if (string.IsNullOrEmpty(raw)) return;
                        var msg = JsonHelper.DeserializeDict(raw);
                        if (msg == null) return;

                        string msgType = JsonHelper.GetStr(msg, "type");
                        if (msgType == "theme")
                        {
                            string themeId = JsonHelper.GetStr(msg, "theme", "dark");
                            bool isDark = msg.ContainsKey("isDark")
                                ? JsonHelper.GetBool(msg, "isDark", true)
                                : (themeId != "light" && themeId != "warm-paper" && themeId != "ice-sky");
                            string titlebarBg = JsonHelper.GetStr(msg, "titlebarBg", "");
                            BeginInvoke(new Action(() => ApplyTitlebarTheme(isDark, titlebarBg)));
                        }
                        else if (msgType == "browseFolder")
                        {
                            string reqId = JsonHelper.GetStr(msg, "requestId");
                            string purpose = JsonHelper.GetStr(msg, "purpose", "models");
                            string initDir = JsonHelper.GetStr(msg, "initialDir");
                            BeginInvoke(new Action(() => HandleNativeBrowseFolder(core, reqId, purpose, initDir)));
                        }
                    }
                    catch (Exception ex)
                    {
                        logFn("WebMessageReceived error: " + ex.Message);
                    }
                };

                webView.Source = new Uri("http://127.0.0.1:" + appPort + "/auth?token=" + Uri.EscapeDataString(launchToken));
                logFn("WebView2 initialized cleanly");
            }
            catch (Exception ex)
            {
                logFn("WebView2 init failed: " + ex.Message);
                MessageBox.Show("无法初始化 WebView2 窗口: " + ex.Message, "LlamaPulse 错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void HandleNativeBrowseFolder(CoreWebView2 core, string requestId, string purpose, string initialDir)
        {
            bool cancelled = true;
            string selectedPath = "";
            try
            {
                Activate();
                using (var dlg = new FolderBrowserDialog())
                {
                    if (purpose == "project")
                        dlg.Description = "选择要添加到对话的代码工程或文件夹";
                    else if (purpose == "llama")
                        dlg.Description = "选择包含 llama-server.exe 的目录 (或下载安装目录)";
                    else
                        dlg.Description = "选择存放 GGUF 模型的根目录 (支持自动扫描子文件夹)";
                    dlg.ShowNewFolderButton = true;
                    if (!string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir))
                        dlg.SelectedPath = initialDir;
                    else if (purpose == "project")
                        dlg.SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
                    {
                        cancelled = false;
                        selectedPath = dlg.SelectedPath;
                    }
                }
            }
            catch (Exception ex)
            {
                logFn("HandleNativeBrowseFolder error: " + ex.Message);
            }

            try
            {
                var payload = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "type", "browseFolderResult" },
                    { "requestId", requestId },
                    { "cancelled", cancelled },
                    { "path", selectedPath }
                };
                core.PostWebMessageAsJson(JsonHelper.Serialize(payload));
                logFn("browseFolder req=" + requestId + " cancelled=" + cancelled + (cancelled ? "" : " path=" + selectedPath));
            }
            catch (Exception ex)
            {
                logFn("PostWebMessageAsJson error: " + ex.Message);
            }
        }

        private void MainWindow_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (forceClosing || e.CloseReason == CloseReason.ApplicationExitCall || e.CloseReason == CloseReason.WindowsShutDown)
            {
                return;
            }
            var cfg = store.GetConfigSnapshot();
            if (string.Equals(JsonHelper.GetStr(cfg, "closeAction", "exit"), "tray", StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                Hide();
                if (trayIcon != null)
                {
                    trayIcon.ShowBalloonTip(1800, "LlamaPulse 仍在托盘运行", "双击右下角图标可随时打开，或右键释放显存。", ToolTipIcon.Info);
                }
            }
            else
            {
                onRequestExit();
            }
        }
    }

    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static void EnablePerMonitorDpi()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { }
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-2))) return; } catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        private static string appDir = "";
        private static int appPort = 17880;
        private static string launchToken = "";
        private static bool isQuitting = false;
        private static Mutex singleMutex = null;
        private static EventWaitHandle showEvent = null;

        private static JobObjectManager jobManager = null;
        private static AppStore store = null;
        private static BackendServer server = null;
        private static NotifyIcon trayIcon = null;
        private static MainWindow mainWin = null;

        private static void Log(string msg)
        {
            try
            {
                string dir = Path.Combine(appDir, "data");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "launcher.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
            catch { }
        }

        private static int FindAvailablePort(int preferredPort)
        {
            for (int p = preferredPort; p < preferredPort + 20; p++)
            {
                try
                {
                    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, p);
                    probe.Start();
                    probe.Stop();
                    return p;
                }
                catch { }
            }
            var anyProbe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            anyProbe.Start();
            int assigned = ((System.Net.IPEndPoint)anyProbe.LocalEndpoint).Port;
            anyProbe.Stop();
            return assigned;
        }

        private static string GenerateTokenHex(int numBytes)
        {
            byte[] buf = new byte[numBytes];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(buf);
            return BitConverter.ToString(buf).Replace("-", "").ToLowerInvariant();
        }

        [STAThread]
        static void Main()
        {
            EnablePerMonitorDpi();
            ServicePointManager.DefaultConnectionLimit = 64;
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
            }
            catch
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            }

            appDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            launchToken = GenerateTokenHex(24);
            appPort = FindAvailablePort(17880);
            Log("Main started (Pure Native C# + WebView2, port=" + appPort + ")");

            bool createdNew;
            singleMutex = new Mutex(true, @"Local\LlamaPulseStudioSingleton", out createdNew);
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LlamaPulseShowWindow");
            if (!createdNew)
            {
                try { showEvent.Set(); } catch { }
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            jobManager = new JobObjectManager();
            store = new AppStore(appDir);
            server = new BackendServer(appDir, appPort, launchToken, store, jobManager, ShutdownAll, () => mainWin);

            try
            {
                server.Start();
                Log("Native HTTP/SSE backend ready on port " + appPort);
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法启动本地服务 (127.0.0.1:" + appPort + "): " + ex.Message, "LlamaPulse 错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                CleanupAll();
                return;
            }

            Icon customIcon = LoadOrCreateIcon();

            var menu = new ContextMenuStrip();
            var itemOpen = new ToolStripMenuItem("⚡ 打开 LlamaPulse 主界面");
            itemOpen.Font = new Font(menu.Font, FontStyle.Bold);
            itemOpen.Click += (s, e) => { if (mainWin != null) mainWin.RestoreWindow(); };

            var itemWake = new ToolStripMenuItem("▶ 启动 / 唤醒本地模型引擎");
            itemWake.Click += (s, e) => server.Engine.StartEngineAsync().ContinueWith(t => { var _ = t.Exception; });

            var itemSleep = new ToolStripMenuItem("🌙 立即休眠并释放显存");
            itemSleep.Click += (s, e) =>
            {
                server.Engine.StopEngineAsync("idle").ContinueWith(t => { var _ = t.Exception; });
                trayIcon.ShowBalloonTip(2000, "LlamaPulse", "正在卸载模型并释放全部 GPU 显存...", ToolTipIcon.Info);
            };

            var itemExit = new ToolStripMenuItem("✕ 彻底退出 (关闭引擎并释放显存)");
            itemExit.Click += (s, e) => ShutdownAll();

            menu.Items.Add(itemOpen);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(itemWake);
            menu.Items.Add(itemSleep);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(itemExit);

            trayIcon = new NotifyIcon
            {
                Icon = customIcon,
                Text = "LlamaPulse Studio (原生桌面版)",
                ContextMenuStrip = menu,
                Visible = true
            };
            trayIcon.DoubleClick += (s, e) => { if (mainWin != null) mainWin.RestoreWindow(); };

            mainWin = new MainWindow(appDir, appPort, launchToken, store, customIcon, trayIcon, ShutdownAll, Log);

            ThreadPool.RegisterWaitForSingleObject(showEvent, (state, timedOut) =>
            {
                if (!isQuitting && mainWin != null) mainWin.RestoreWindow();
            }, null, -1, false);

            Application.ApplicationExit += (s, e) => CleanupAll();
            Application.Run(mainWin);
        }

        private static Icon LoadOrCreateIcon()
        {
            string icoPath = Path.Combine(appDir, "app.ico");
            if (File.Exists(icoPath))
            {
                try { return new Icon(icoPath); } catch { }
            }
            try
            {
                Icon extracted = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (extracted != null) return extracted;
            }
            catch { }
            var bmp = new Bitmap(32, 32);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.HighQuality;
                using (var path = new GraphicsPath())
                {
                    int r = 8;
                    path.AddArc(1, 1, r * 2, r * 2, 180, 90);
                    path.AddArc(31 - r * 2, 1, r * 2, r * 2, 270, 90);
                    path.AddArc(31 - r * 2, 31 - r * 2, r * 2, r * 2, 0, 90);
                    path.AddArc(1, 31 - r * 2, r * 2, r * 2, 90, 90);
                    path.CloseFigure();
                    using (var br = new LinearGradientBrush(new Rectangle(1, 1, 30, 30), Color.FromArgb(248, 251, 255), Color.FromArgb(227, 240, 255), 45f))
                    {
                        g.FillPath(br, path);
                    }
                    using (var bpen = new Pen(Color.FromArgb(197, 219, 248), 1.2f))
                    {
                        g.DrawPath(bpen, path);
                    }
                }
                PointF[] wave = new PointF[] {
                    new PointF(6.5f, 19f), new PointF(10.8f, 19f), new PointF(13.5f, 10.8f),
                    new PointF(17.2f, 21.8f), new PointF(20.2f, 14.2f), new PointF(22.5f, 17.5f), new PointF(25.5f, 17.5f)
                };
                using (var wbr = new LinearGradientBrush(new PointF(6f, 18f), new PointF(26f, 12f), Color.FromArgb(37, 99, 235), Color.FromArgb(13, 148, 136)))
                using (var pen = new Pen(wbr, 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    g.DrawLines(pen, wave);
                }
                using (var dot = new SolidBrush(Color.FromArgb(13, 148, 136)))
                {
                    g.FillEllipse(dot, 23.8f, 15.8f, 3.4f, 3.4f);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        private static void ShutdownAll()
        {
            if (isQuitting) return;
            isQuitting = true;
            CleanupAll();
            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
            }
            if (mainWin != null && !mainWin.IsDisposed)
            {
                mainWin.ForceClose();
            }
            Application.Exit();
            Environment.Exit(0);
        }

        private static void CleanupAll()
        {
            try
            {
                if (server != null)
                {
                    server.Engine.StopEngineAsync("exit").Wait(2500);
                    server.Dispose();
                    server = null;
                }
            }
            catch { }
            try
            {
                if (jobManager != null)
                {
                    jobManager.Dispose();
                    jobManager = null;
                }
            }
            catch { }
        }
    }
}
