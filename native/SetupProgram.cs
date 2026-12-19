using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LlamaPulseSetup
{
    internal sealed class SetupForm : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly Color bgCanvas = Color.FromArgb(13, 14, 18);
        private readonly Color bgCard = Color.FromArgb(23, 26, 34);
        private readonly Color bgInput = Color.FromArgb(18, 20, 27);
        private readonly Color borderCol = Color.FromArgb(46, 52, 68);
        private readonly Color fgPrimary = Color.FromArgb(236, 239, 244);
        private readonly Color fgSecondary = Color.FromArgb(154, 163, 181);
        private readonly Color indigo = Color.FromArgb(129, 140, 248);
        private readonly Color emerald = Color.FromArgb(52, 211, 153);

        private Panel panelStep1;
        private Panel panelStep2;
        private Panel panelStep3;

        private TextBox txtInstallDir;
        private CheckBox chkDesktopShortcut;
        private CheckBox chkStartMenuShortcut;
        private CheckBox chkRegisterUninstall;
        private Button btnStartInstall;

        private ProgressBar progressBar;
        private Label lblProgressText;

        private CheckBox chkLaunchAfterFinish;
        private Label lblDoneSummary;
        private Button btnFinish;

        private float dpi = 1.0f;

        public SetupForm()
        {
            Text = "LlamaPulse Studio 安装向导";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = bgCanvas;
            ForeColor = fgPrimary;
            AutoScaleMode = AutoScaleMode.Dpi;

            using (Graphics g = CreateGraphics()) { dpi = g.DpiX / 96.0f; }
            ClientSize = new Size(S(560), S(410));

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            ApplyDarkTitlebar();
            BuildUI();
            ShowStep(1);
        }

        private int S(int v) { return (int)Math.Round(v * dpi); }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyDarkTitlebar();
        }

        private void ApplyDarkTitlebar()
        {
            try
            {
                int val = 1;
                if (DwmSetWindowAttribute(Handle, 20, ref val, Marshal.SizeOf(typeof(int))) != 0)
                {
                    DwmSetWindowAttribute(Handle, 19, ref val, Marshal.SizeOf(typeof(int)));
                }
            }
            catch { }
        }

        private void BuildUI()
        {
            // Top Header
            var header = new Panel
            {
                Bounds = new Rectangle(0, 0, ClientSize.Width, S(84)),
                BackColor = bgCard
            };
            header.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.HighQuality;
                float x = S(24), y = S(20), sz = S(42), r = S(10);
                using (var path = new GraphicsPath())
                {
                    float d = r * 2f;
                    path.AddArc(x, y, d, d, 180f, 90f);
                    path.AddArc(x + sz - d, y, d, d, 270f, 90f);
                    path.AddArc(x + sz - d, y + sz - d, d, d, 0f, 90f);
                    path.AddArc(x, y + sz - d, d, d, 90f, 90f);
                    path.CloseFigure();
                    using (var br = new LinearGradientBrush(new RectangleF(x, y, sz, sz), Color.FromArgb(49, 46, 129), Color.FromArgb(6, 182, 212), 45f))
                    {
                        e.Graphics.FillPath(br, path);
                    }
                }
                float u = sz / 64f;
                PointF[] wave = new PointF[] {
                    new PointF(x + 10f * u, y + 36.5f * u),
                    new PointF(x + 19f * u, y + 36.5f * u),
                    new PointF(x + 25f * u, y + 20.5f * u),
                    new PointF(x + 33f * u, y + 47f * u),
                    new PointF(x + 39.5f * u, y + 30f * u),
                    new PointF(x + 44.5f * u, y + 36.5f * u),
                    new PointF(x + 54.5f * u, y + 36.5f * u)
                };
                using (var pen = new Pen(Color.White, Math.Max(2f, 4.8f * u)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    e.Graphics.DrawLines(pen, wave);
                }
                float cx = x + 46.5f * u, cy = y + 17f * u, sr = 7.5f * u, sk = 2.1f * u;
                using (var star = new GraphicsPath())
                {
                    star.AddBezier(cx, cy - sr, cx + sk * 0.35f, cy - sk, cx + sk, cy - sk * 0.35f, cx + sr, cy);
                    star.AddBezier(cx + sr, cy, cx + sk, cy + sk * 0.35f, cx + sk * 0.35f, cy + sk, cx, cy + sr);
                    star.AddBezier(cx, cy + sr, cx - sk * 0.35f, cy + sk, cx - sk, cy + sk * 0.35f, cx - sr, cy);
                    star.AddBezier(cx - sr, cy, cx - sk, cy - sk * 0.35f, cx - sk * 0.35f, cy - sk, cx, cy - sr);
                    star.CloseFigure();
                    using (var sb = new SolidBrush(Color.FromArgb(240, 249, 255)))
                    {
                        e.Graphics.FillPath(sb, star);
                    }
                }
                using (var pen = new Pen(borderCol, 1))
                {
                    e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
                }
            };

            var lblTitle = new Label
            {
                Text = "LlamaPulse Studio",
                Font = new Font("Segoe UI", 14.5f, FontStyle.Bold),
                ForeColor = fgPrimary,
                BackColor = Color.Transparent,
                Location = new Point(S(80), S(18)),
                AutoSize = true
            };
            var lblSub = new Label
            {
                Text = "本地大模型工作台 · 零依赖原生桌面版 (免装 Node.js · 内置引擎下载器)",
                Font = new Font("Segoe UI", 9f),
                ForeColor = fgSecondary,
                BackColor = Color.Transparent,
                Location = new Point(S(81), S(47)),
                AutoSize = true
            };
            header.Controls.Add(lblTitle);
            header.Controls.Add(lblSub);
            Controls.Add(header);

            Rectangle bodyRect = new Rectangle(0, S(84), ClientSize.Width, ClientSize.Height - S(84));

            // ===== Step 1: Configuration =====
            panelStep1 = new Panel { Bounds = bodyRect, BackColor = bgCanvas };

            var lblPathTitle = new Label
            {
                Text = "选择安装位置",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = fgPrimary,
                Location = new Point(S(28), S(22)),
                AutoSize = true
            };
            var lblPathDesc = new Label
            {
                Text = "建议安装到当前用户应用目录（无需管理员权限），后续可随时移动或卸载。",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = fgSecondary,
                Location = new Point(S(28), S(46)),
                AutoSize = true
            };

            string defaultDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Programs\LlamaPulse"
            );
            txtInstallDir = new TextBox
            {
                Text = defaultDir,
                Location = new Point(S(28), S(74)),
                Size = new Size(S(410), S(28)),
                BackColor = bgInput,
                ForeColor = fgPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9.5f)
            };

            var btnBrowse = new Button
            {
                Text = "浏览...",
                Location = new Point(S(448), S(73)),
                Size = new Size(S(84), S(28)),
                FlatStyle = FlatStyle.Flat,
                BackColor = bgCard,
                ForeColor = fgPrimary,
                Cursor = Cursors.Hand
            };
            btnBrowse.FlatAppearance.BorderColor = borderCol;
            btnBrowse.Click += (s, e) =>
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "选择 LlamaPulse Studio 安装目录";
                    dlg.ShowNewFolderButton = true;
                    if (Directory.Exists(txtInstallDir.Text)) dlg.SelectedPath = txtInstallDir.Text;
                    if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                    {
                        string chosen = dlg.SelectedPath.TrimEnd('\\');
                        if (!chosen.EndsWith("LlamaPulse", StringComparison.OrdinalIgnoreCase) &&
                            Directory.Exists(chosen) && Directory.GetFileSystemEntries(chosen).Length > 0)
                        {
                            chosen = Path.Combine(chosen, "LlamaPulse");
                        }
                        txtInstallDir.Text = chosen;
                    }
                }
            };

            var lblOpts = new Label
            {
                Text = "快捷方式与系统集成",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = fgPrimary,
                Location = new Point(S(28), S(124)),
                AutoSize = true
            };

            chkDesktopShortcut = new CheckBox
            {
                Text = "创建桌面快捷方式",
                Checked = true,
                ForeColor = fgPrimary,
                Location = new Point(S(30), S(154)),
                AutoSize = true
            };
            chkStartMenuShortcut = new CheckBox
            {
                Text = "添加到「开始」菜单（含卸载入口）",
                Checked = true,
                ForeColor = fgPrimary,
                Location = new Point(S(30), S(182)),
                AutoSize = true
            };
            chkRegisterUninstall = new CheckBox
            {
                Text = "在 Windows「设置 → 应用」中注册卸载项",
                Checked = true,
                ForeColor = fgPrimary,
                Location = new Point(S(30), S(210)),
                AutoSize = true
            };

            var btnCancel = new Button
            {
                Text = "取消",
                Location = new Point(S(338), S(268)),
                Size = new Size(S(88), S(34)),
                FlatStyle = FlatStyle.Flat,
                BackColor = bgCard,
                ForeColor = fgSecondary,
                Cursor = Cursors.Hand
            };
            btnCancel.FlatAppearance.BorderColor = borderCol;
            btnCancel.Click += (s, e) => Close();

            btnStartInstall = new Button
            {
                Text = "开始安装 →",
                Location = new Point(S(436), S(268)),
                Size = new Size(S(96), S(34)),
                FlatStyle = FlatStyle.Flat,
                BackColor = indigo,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnStartInstall.FlatAppearance.BorderSize = 0;
            btnStartInstall.Click += async (s, e) => await RunInstallAsync();

            panelStep1.Controls.AddRange(new Control[]
            {
                lblPathTitle, lblPathDesc, txtInstallDir, btnBrowse,
                lblOpts, chkDesktopShortcut, chkStartMenuShortcut, chkRegisterUninstall,
                btnCancel, btnStartInstall
            });
            Controls.Add(panelStep1);

            // ===== Step 2: Progress =====
            panelStep2 = new Panel { Bounds = bodyRect, BackColor = bgCanvas, Visible = false };
            var lblInstalling = new Label
            {
                Text = "正在安装 LlamaPulse Studio...",
                Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
                ForeColor = fgPrimary,
                Location = new Point(S(28), S(74)),
                AutoSize = true
            };
            progressBar = new ProgressBar
            {
                Location = new Point(S(28), S(114)),
                Size = new Size(S(504), S(18)),
                Minimum = 0,
                Maximum = 100,
                Style = ProgressBarStyle.Continuous
            };
            lblProgressText = new Label
            {
                Text = "准备释放原生运行组件...",
                Font = new Font("Segoe UI", 9f),
                ForeColor = fgSecondary,
                Location = new Point(S(28), S(146)),
                Size = new Size(S(504), S(24))
            };
            panelStep2.Controls.AddRange(new Control[] { lblInstalling, progressBar, lblProgressText });
            Controls.Add(panelStep2);

            // ===== Step 3: Done =====
            panelStep3 = new Panel { Bounds = bodyRect, BackColor = bgCanvas, Visible = false };
            var lblDoneBadge = new Label
            {
                Text = "✓ 安装完成",
                Font = new Font("Segoe UI", 13.5f, FontStyle.Bold),
                ForeColor = emerald,
                Location = new Point(S(28), S(42)),
                AutoSize = true
            };
            lblDoneSummary = new Label
            {
                Text = "LlamaPulse Studio 已成功安装到目标目录。\n首次启动如未检测到引擎或模型，可在界面内一键下载并配置模型目录。",
                Font = new Font("Segoe UI", 9.3f),
                ForeColor = fgSecondary,
                Location = new Point(S(28), S(82)),
                Size = new Size(S(504), S(60))
            };
            chkLaunchAfterFinish = new CheckBox
            {
                Text = "立即运行 LlamaPulse Studio",
                Checked = true,
                ForeColor = fgPrimary,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Location = new Point(S(30), S(162)),
                AutoSize = true
            };
            btnFinish = new Button
            {
                Text = "完成",
                Location = new Point(S(436), S(268)),
                Size = new Size(S(96), S(34)),
                FlatStyle = FlatStyle.Flat,
                BackColor = indigo,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnFinish.FlatAppearance.BorderSize = 0;
            btnFinish.Click += (s, e) =>
            {
                string exe = Path.Combine(txtInstallDir.Text.Trim(), "LlamaPulse.exe");
                if (chkLaunchAfterFinish.Checked && File.Exists(exe))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(exe)
                        {
                            WorkingDirectory = Path.GetDirectoryName(exe),
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
                Close();
            };
            panelStep3.Controls.AddRange(new Control[] { lblDoneBadge, lblDoneSummary, chkLaunchAfterFinish, btnFinish });
            Controls.Add(panelStep3);
        }

        private void ShowStep(int step)
        {
            panelStep1.Visible = step == 1;
            panelStep2.Visible = step == 2;
            panelStep3.Visible = step == 3;
        }

        private async Task RunInstallAsync()
        {
            string targetDir = txtInstallDir.Text.Trim();
            string pathErr = InstallerCore.ValidateInstallDir(targetDir);
            if (!string.IsNullOrEmpty(pathErr))
            {
                MessageBox.Show(this, pathErr, "安装路径无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                string resolved = Path.GetFullPath(targetDir);
                if (Directory.Exists(resolved))
                {
                    bool hasMarker = File.Exists(Path.Combine(resolved, "LlamaPulse.exe")) ||
                                     File.Exists(Path.Combine(resolved, InstallerCore.InstallMarkerFile));
                    if (!hasMarker && Directory.GetFileSystemEntries(resolved).Length > 0)
                    {
                        var confirm = MessageBox.Show(
                            this,
                            "目标目录已存在且非空：\n" + resolved + "\n\n确定要将 LlamaPulse Studio 安装到此目录吗？",
                            "确认安装目录",
                            MessageBoxButtons.YesNo,
                            MessageBoxIcon.Question
                        );
                        if (confirm != DialogResult.Yes) return;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法访问安装目录：\n" + ex.Message, "安装路径无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool mkDesktop = chkDesktopShortcut.Checked;
            bool mkStartMenu = chkStartMenuShortcut.Checked;
            bool regUninst = chkRegisterUninstall.Checked;

            ShowStep(2);
            ControlBox = false;

            try
            {
                await Task.Run(() =>
                {
                    InstallerCore.PerformInstall(targetDir, mkDesktop, mkStartMenu, regUninst, (pct, msg) =>
                    {
                        BeginInvoke(new Action(() =>
                        {
                            progressBar.Value = Math.Max(0, Math.Min(100, pct));
                            lblProgressText.Text = msg;
                        }));
                    });
                });

                ControlBox = true;
                lblDoneSummary.Text = "已安装至：\n" + targetDir + "\n\n首次打开若缺少 llama-server.exe，可在主界面直接一键下载。";
                ShowStep(3);
            }
            catch (Exception ex)
            {
                ControlBox = true;
                ShowStep(1);
                MessageBox.Show(this, "安装过程中发生错误：\n" + ex.Message, "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    internal static class InstallerCore
    {
        private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\LlamaPulseStudio";
        public const string InstallMarkerFile = ".llamapulse_install";

        public static string GetAppVersion()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null) return string.Format("{0}.{1}.{2}", v.Major, v.Minor, Math.Max(0, v.Build));
            }
            catch { }
            return "1.1.0";
        }

        public static string ValidateInstallDir(string rawDir)
        {
            if (string.IsNullOrWhiteSpace(rawDir)) return "请指定有效的安装路径。";
            string trimmed = rawDir.Trim();
            if (!Regex.IsMatch(trimmed, @"^[A-Za-z]:\\"))
            {
                return "安装路径必须是本地盘符绝对路径（例如 C:\\Users\\...\\LlamaPulse）。";
            }

            string resolved;
            try { resolved = Path.GetFullPath(trimmed); }
            catch { return "安装路径格式无效。"; }

            if (Regex.IsMatch(resolved, @"^[A-Za-z]:\\$"))
            {
                return "不允许直接安装到磁盘根目录，请选择一个子文件夹。";
            }

            string low = resolved.TrimEnd('\\').ToLowerInvariant();
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\').ToLowerInvariant();
            string pfDir = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\').ToLowerInvariant();
            string pf86Dir = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\').ToLowerInvariant();
            string pdDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\').ToLowerInvariant();

            string[] blockedRoots = new[] { winDir, pfDir, pf86Dir, pdDir };
            foreach (var br in blockedRoots)
            {
                if (string.IsNullOrEmpty(br)) continue;
                if (low == br || low.StartsWith(br + "\\"))
                {
                    return "为避免权限冲突与系统风险，不允许安装到系统目录：\n" + resolved;
                }
            }
            if (Regex.IsMatch(low, @"^[a-z]:\\(users|system volume information|\$recycle\.bin)$"))
            {
                return "不允许直接安装到该受保护目录，请选择用户子文件夹。";
            }

            // Probe write permission
            try
            {
                string checkDir = resolved;
                while (!Directory.Exists(checkDir))
                {
                    string parent = Path.GetDirectoryName(checkDir);
                    if (string.IsNullOrEmpty(parent) || parent == checkDir) break;
                    checkDir = parent;
                }
                if (Directory.Exists(checkDir))
                {
                    string probe = Path.Combine(checkDir, ".lp_write_test_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                }
            }
            catch
            {
                return "目标目录没有写入权限，请选择其他可写目录。";
            }

            return null;
        }

        private static void StopRunningInstancesInDir(string targetDir)
        {
            try
            {
                string normPrefix = Path.GetFullPath(targetDir).TrimEnd('\\') + "\\";
                string[] names = new[] { "LlamaPulse", "llama-server" };
                foreach (var procName in names)
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            string pPath = "";
                            try { pPath = p.MainModule != null ? p.MainModule.FileName : ""; }
                            catch { continue; }
                            if (string.IsNullOrEmpty(pPath)) continue;
                            if (!pPath.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                            try
                            {
                                if (p.CloseMainWindow())
                                {
                                    if (p.WaitForExit(2500)) continue;
                                }
                            }
                            catch { }

                            if (!p.HasExited)
                            {
                                p.Kill();
                                p.WaitForExit(2000);
                            }
                        }
                        catch { }
                        finally
                        {
                            try { p.Dispose(); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public static void PerformInstall(string targetDir, bool desktopShortcut, bool startMenuShortcut, bool registerUninstall, Action<int, string> report)
        {
            string pathErr = ValidateInstallDir(targetDir);
            if (!string.IsNullOrEmpty(pathErr)) throw new Exception(pathErr);

            report(8, "正在检查运行进程与准备目录...");
            StopRunningInstancesInDir(targetDir);
            Thread.Sleep(250);

            string resolvedRoot = Path.GetFullPath(targetDir);
            string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(resolvedRoot);

            report(20, "正在读取内置压缩包资源...");
            var asm = Assembly.GetExecutingAssembly();
            using (var resStream = asm.GetManifestResourceStream("payload.zip"))
            {
                if (resStream == null) throw new Exception("安装包内部缺少 payload.zip 资源");
                using (var zip = new ZipArchive(resStream, ZipArchiveMode.Read))
                {
                    int total = Math.Max(1, zip.Entries.Count);
                    int idx = 0;
                    foreach (var entry in zip.Entries)
                    {
                        idx++;
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string dest = Path.GetFullPath(Path.Combine(resolvedRoot, entry.FullName));
                        if (!dest.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        entry.ExtractToFile(dest, true);
                        int pct = 20 + (int)Math.Round((idx / (double)total) * 55.0);
                        report(pct, "正在解压: " + entry.Name);
                    }
                }
            }

            report(80, "正在生成本地卸载程序...");
            try
            {
                File.WriteAllText(Path.Combine(resolvedRoot, InstallMarkerFile), "LlamaPulse Studio " + GetAppVersion() + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
            string uninstExe = Path.Combine(resolvedRoot, "Uninstall.exe");
            string selfExe = Application.ExecutablePath;
            if (!string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstExe), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfExe, uninstExe, true);
            }

            string mainExe = Path.Combine(resolvedRoot, "LlamaPulse.exe");
            string icoPath = Path.Combine(resolvedRoot, "app.ico");
            if (!File.Exists(icoPath)) icoPath = mainExe;

            if (desktopShortcut)
            {
                report(86, "正在创建桌面快捷方式...");
                string deskLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LlamaPulse Studio.lnk");
                CreateShortcut(deskLnk, mainExe, "", resolvedRoot, icoPath, "LlamaPulse Studio 本地大模型工作台");
            }

            if (startMenuShortcut)
            {
                report(91, "正在添加到开始菜单...");
                string smFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LlamaPulse Studio");
                Directory.CreateDirectory(smFolder);
                CreateShortcut(Path.Combine(smFolder, "LlamaPulse Studio.lnk"), mainExe, "", resolvedRoot, icoPath, "启动 LlamaPulse Studio");
                CreateShortcut(Path.Combine(smFolder, "卸载 LlamaPulse Studio.lnk"), uninstExe, "--uninstall", resolvedRoot, icoPath, "卸载 LlamaPulse Studio");
            }

            if (registerUninstall)
            {
                report(96, "正在注册 Windows 应用卸载入口...");
                using (var key = Registry.CurrentUser.CreateSubKey(UninstallRegPath))
                {
                    if (key != null)
                    {
                        key.SetValue("DisplayName", "LlamaPulse Studio");
                        key.SetValue("DisplayVersion", GetAppVersion());
                        key.SetValue("Publisher", "LlamaPulse");
                        key.SetValue("InstallLocation", resolvedRoot);
                        key.SetValue("DisplayIcon", mainExe + ",0");
                        key.SetValue("UninstallString", "\"" + uninstExe + "\" --uninstall");
                        key.SetValue("QuietUninstallString", "\"" + uninstExe + "\" --uninstall --quiet");
                        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                        key.SetValue("EstimatedSize", 1200, RegistryValueKind.DWord);
                    }
                }
            }

            report(100, "安装完成！");
        }

        public static void CreateShortcut(string lnkPath, string targetPath, string args, string workDir, string iconPath, string desc)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            object shell = Activator.CreateInstance(shellType);
            try
            {
                object sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type scType = sc.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { targetPath });
                if (!string.IsNullOrEmpty(args))
                    scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, sc, new object[] { args });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
                if (!string.IsNullOrEmpty(iconPath))
                    scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { iconPath + ",0" });
                if (!string.IsNullOrEmpty(desc))
                    scType.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { desc });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
                Marshal.FinalReleaseComObject(sc);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }

        public static void RunUninstallInteractive(bool quiet)
        {
            string installDir = "";
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath))
                {
                    if (key != null) installDir = (key.GetValue("InstallLocation") as string) ?? "";
                }
            }
            catch { }

            if (string.IsNullOrEmpty(installDir))
            {
                installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            }

            string err = ValidateInstallDir(installDir);
            bool hasInstallSig = false;
            try
            {
                hasInstallSig = File.Exists(Path.Combine(installDir, "LlamaPulse.exe")) ||
                                File.Exists(Path.Combine(installDir, InstallMarkerFile));
            }
            catch { }
            if (!string.IsNullOrEmpty(err) || !hasInstallSig)
            {
                if (!quiet)
                {
                    MessageBox.Show(
                        "卸载目标目录未通过安全校验（未找到 LlamaPulse Studio 安装标记）：\n" + installDir,
                        "无法卸载",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error
                    );
                }
                return;
            }

            bool removeUserData = false;
            if (!quiet)
            {
                var dlgRes = MessageBox.Show(
                    "确定要卸载 LlamaPulse Studio 吗？\n\n安装目录：\n" + installDir + "\n\n（默认保留 data 文件夹中的历史对话与配置）",
                    "卸载 LlamaPulse Studio",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question
                );
                if (dlgRes != DialogResult.Yes) return;

                if (Directory.Exists(Path.Combine(installDir, "data")) || Directory.Exists(Path.Combine(installDir, "llama-cpp")))
                {
                    var wipe = MessageBox.Show(
                        "是否同时删除本地对话历史、配置文件及内置引擎目录（data / llama-cpp）？\n（您单独设置的外部模型目录不会被删除；选择「否」将保留个人数据仅卸载程序本体。）",
                        "清理用户数据",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Information
                    );
                    removeUserData = wipe == DialogResult.Yes;
                }
            }

            StopRunningInstancesInDir(installDir);
            Thread.Sleep(250);

            try
            {
                string deskLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LlamaPulse Studio.lnk");
                if (File.Exists(deskLnk)) File.Delete(deskLnk);
            }
            catch { }

            try
            {
                string smFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LlamaPulse Studio");
                if (Directory.Exists(smFolder)) Directory.Delete(smFolder, true);
            }
            catch { }

            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, false); } catch { }

            string[] binFiles = new[] {
                "LlamaPulse.exe",
                "Microsoft.Web.WebView2.Core.dll",
                "Microsoft.Web.WebView2.WinForms.dll",
                "WebView2Loader.dll",
                "app.ico",
                InstallMarkerFile
            };
            foreach (var f in binFiles)
            {
                string p = Path.Combine(installDir, f);
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }

            if (removeUserData)
            {
                try
                {
                    string dataDir = Path.Combine(installDir, "data");
                    if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
                }
                catch { }
                try
                {
                    string engineDir = Path.Combine(installDir, "llama-cpp");
                    if (Directory.Exists(engineDir)) Directory.Delete(engineDir, true);
                }
                catch { }
            }

            // Self-delete Uninstall.exe (and installDir if empty) cleanly after exit
            string selfPath = Application.ExecutablePath;
            string cmdArgs = string.Format("/c ping 127.0.0.1 -n 2 >nul & del /f /q \"{0}\" & rmdir \"{1}\" 2>nul", selfPath, installDir);
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", cmdArgs)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch { }

            if (!quiet)
            {
                MessageBox.Show("LlamaPulse Studio 已卸载完成。", "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        public static int RunSilentUpdate(string targetDir, int waitPid, bool relaunch)
        {
            if (string.IsNullOrWhiteSpace(targetDir)) return 1;
            string err = ValidateInstallDir(targetDir);
            if (!string.IsNullOrEmpty(err)) return 2;

            string resolvedRoot = Path.GetFullPath(targetDir.Trim());
            string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            bool hasExistingInstall = File.Exists(Path.Combine(resolvedRoot, "LlamaPulse.exe")) ||
                                      File.Exists(Path.Combine(resolvedRoot, InstallMarkerFile));
            if (!hasExistingInstall) return 3;

            // Wait for old process to exit cleanly first
            if (waitPid > 0)
            {
                try
                {
                    using (var oldProc = Process.GetProcessById(waitPid))
                    {
                        oldProc.WaitForExit(8000);
                    }
                }
                catch { }
            }
            StopRunningInstancesInDir(resolvedRoot);
            Thread.Sleep(250);

            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using (var resStream = asm.GetManifestResourceStream("payload.zip"))
                {
                    if (resStream == null) return 4;
                    using (var zip = new ZipArchive(resStream, ZipArchiveMode.Read))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name)) continue;
                            string dest = Path.GetFullPath(Path.Combine(resolvedRoot, entry.FullName));
                            if (!dest.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                            // Never touch user data, models or engine folders even if ever present
                            string relLow = dest.Substring(rootPrefix.Length).ToLowerInvariant();
                            if (relLow.StartsWith("data\\") || relLow.StartsWith("models\\") || relLow.StartsWith("llama-cpp\\")) continue;

                            Directory.CreateDirectory(Path.GetDirectoryName(dest));
                            Exception lastEx = null;
                            for (int attempt = 0; attempt < 6; attempt++)
                            {
                                try
                                {
                                    entry.ExtractToFile(dest, true);
                                    lastEx = null;
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    lastEx = ex;
                                    Thread.Sleep(350);
                                }
                            }
                            if (lastEx != null) throw lastEx;
                        }
                    }
                }

                // Refresh Uninstall.exe only if this folder was installed via Setup
                string uninstExe = Path.Combine(resolvedRoot, "Uninstall.exe");
                string selfExe = Application.ExecutablePath;
                if (File.Exists(uninstExe) && !string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstExe), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Copy(selfExe, uninstExe, true); } catch { }
                }

                if (File.Exists(Path.Combine(resolvedRoot, InstallMarkerFile)))
                {
                    try
                    {
                        File.WriteAllText(Path.Combine(resolvedRoot, InstallMarkerFile), "LlamaPulse Studio " + GetAppVersion() + Environment.NewLine, new UTF8Encoding(false));
                    }
                    catch { }
                }

                // Update HKCU DisplayVersion only if registry already points to this directory
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath, true))
                    {
                        if (key != null)
                        {
                            string regLoc = (key.GetValue("InstallLocation") as string) ?? "";
                            if (!string.IsNullOrEmpty(regLoc) &&
                                string.Equals(Path.GetFullPath(regLoc).TrimEnd('\\'), resolvedRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            {
                                key.SetValue("DisplayVersion", GetAppVersion());
                            }
                        }
                    }
                }
                catch { }

                if (relaunch)
                {
                    string mainExe = Path.Combine(resolvedRoot, "LlamaPulse.exe");
                    if (File.Exists(mainExe))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = mainExe,
                            WorkingDirectory = resolvedRoot,
                            UseShellExecute = false
                        });
                    }
                }

                // Self-clean temporary update installer inside %TEMP%\LlamaPulse-Update\
                try
                {
                    string updateTempRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "LlamaPulse-Update")).TrimEnd('\\') + "\\";
                    string selfFull = Path.GetFullPath(selfExe);
                    if (selfFull.StartsWith(updateTempRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        string cmdArgs = string.Format("/c ping 127.0.0.1 -n 3 >nul & del /f /q \"{0}\"", selfFull);
                        Process.Start(new ProcessStartInfo("cmd.exe", cmdArgs)
                        {
                            CreateNoWindow = true,
                            UseShellExecute = false
                        });
                    }
                }
                catch { }

                return 0;
            }
            catch (Exception ex)
            {
                if (relaunch)
                {
                    MessageBox.Show("自动更新失败：\n" + ex.Message + "\n\n您的对话记录与模型配置均未受影响，请稍后手动下载安装包覆盖安装。", "LlamaPulse 更新失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return 5;
            }
        }
    }

    static class SetupProgram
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

        [STAThread]
        static void Main(string[] args)
        {
            EnablePerMonitorDpi();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool uninstallMode = false;
            bool updateMode = false;
            bool quietMode = false;
            bool relaunchMode = false;
            string argDir = "";
            int argPid = 0;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i] ?? "";
                    if (string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase))
                        uninstallMode = true;
                    else if (string.Equals(a, "--update", StringComparison.OrdinalIgnoreCase))
                        updateMode = true;
                    else if (string.Equals(a, "--quiet", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase))
                        quietMode = true;
                    else if (string.Equals(a, "--relaunch", StringComparison.OrdinalIgnoreCase))
                        relaunchMode = true;
                    else if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
                        argDir = a.Substring(6).Trim('"');
                    else if (string.Equals(a, "--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                        argDir = (args[++i] ?? "").Trim('"');
                    else if (a.StartsWith("--pid=", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(a.Substring(6), out argPid);
                    else if (string.Equals(a, "--pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                        int.TryParse(args[++i], out argPid);
                }
            }

            if (uninstallMode)
            {
                InstallerCore.RunUninstallInteractive(quietMode);
                return;
            }

            if (updateMode)
            {
                int rc = InstallerCore.RunSilentUpdate(argDir, argPid, relaunchMode);
                Environment.Exit(rc);
                return;
            }

            if (quietMode)
            {
                string defaultDir = !string.IsNullOrEmpty(argDir)
                    ? argDir
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LlamaPulse Studio");
                try
                {
                    InstallerCore.PerformInstall(defaultDir, true, true, true, (pct, msg) => { });
                    Environment.Exit(0);
                }
                catch
                {
                    Environment.Exit(1);
                }
                return;
            }

            Application.Run(new SetupForm());
        }
    }
}
