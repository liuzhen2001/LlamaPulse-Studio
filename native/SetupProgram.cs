using System;
using System.Collections.Generic;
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

        private readonly Color bgCanvas = Color.FromArgb(247, 248, 250);
        private readonly Color bgCard = Color.FromArgb(255, 255, 255);
        private readonly Color bgInput = Color.FromArgb(255, 255, 255);
        private readonly Color borderCol = Color.FromArgb(216, 222, 233);
        private readonly Color fgPrimary = Color.FromArgb(17, 24, 39);
        private readonly Color fgSecondary = Color.FromArgb(75, 85, 99);
        private readonly Color accentBlue = Color.FromArgb(37, 99, 235);
        private readonly Color emerald = Color.FromArgb(5, 150, 105);

        private Panel panelStep1;
        private Panel panelStep2;
        private Panel panelStep3;

        private TextBox txtInstallDir;
        private CheckBox chkDesktopShortcut;
        private CheckBox chkStartMenuShortcut;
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
            ClientSize = new Size(S(540), S(380));

            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch { }

            BuildUI();
            ShowStep(1);
        }

        private int S(int v) { return (int)Math.Round(v * dpi); }

        private void BuildUI()
        {
            // Top Header
            var header = new Panel
            {
                Bounds = new Rectangle(0, 0, ClientSize.Width, S(82)),
                BackColor = bgCard
            };
            header.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.HighQuality;
                float x = S(24), y = S(19), sz = S(42), r = S(11);
                using (var path = new GraphicsPath())
                {
                    float d = r * 2f;
                    path.AddArc(x, y, d, d, 180f, 90f);
                    path.AddArc(x + sz - d, y, d, d, 270f, 90f);
                    path.AddArc(x + sz - d, y + sz - d, d, d, 0f, 90f);
                    path.AddArc(x, y + sz - d, d, d, 90f, 90f);
                    path.CloseFigure();
                    using (var br = new LinearGradientBrush(new RectangleF(x, y, sz, sz), Color.FromArgb(248, 251, 255), Color.FromArgb(227, 240, 255), 45f))
                    {
                        e.Graphics.FillPath(br, path);
                    }
                    using (var bpen = new Pen(Color.FromArgb(197, 219, 248), Math.Max(1f, sz / 32f)))
                    {
                        e.Graphics.DrawPath(bpen, path);
                    }
                }
                float u = sz / 64f;
                PointF[] wave = new PointF[] {
                    new PointF(x + 13f * u, y + 38f * u),
                    new PointF(x + 21.5f * u, y + 38f * u),
                    new PointF(x + 27f * u, y + 21.5f * u),
                    new PointF(x + 34.5f * u, y + 43.5f * u),
                    new PointF(x + 40.5f * u, y + 28.5f * u),
                    new PointF(x + 45f * u, y + 35f * u),
                    new PointF(x + 51f * u, y + 35f * u)
                };
                using (var wbr = new LinearGradientBrush(new PointF(x + 12f * u, y + 36f * u), new PointF(x + 52f * u, y + 24f * u), Color.FromArgb(37, 99, 235), Color.FromArgb(13, 148, 136)))
                using (var pen = new Pen(wbr, Math.Max(2f, 5.2f * u)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    e.Graphics.DrawLines(pen, wave);
                }
                float dotR = 3.4f * u;
                using (var dotBr = new SolidBrush(Color.FromArgb(13, 148, 136)))
                {
                    e.Graphics.FillEllipse(dotBr, x + 51f * u - dotR, y + 35f * u - dotR, dotR * 2f, dotR * 2f);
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
                Location = new Point(S(80), S(17)),
                AutoSize = true
            };
            var lblSub = new Label
            {
                Text = "轻量原生本地大模型工作台 · 免装 Node.js / Python · 约 3 秒完成",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = fgSecondary,
                BackColor = Color.Transparent,
                Location = new Point(S(81), S(46)),
                AutoSize = true
            };
            header.Controls.Add(lblTitle);
            header.Controls.Add(lblSub);
            Controls.Add(header);

            Rectangle bodyRect = new Rectangle(0, S(82), ClientSize.Width, ClientSize.Height - S(82));

            // ===== Step 1: Configuration =====
            panelStep1 = new Panel { Bounds = bodyRect, BackColor = bgCanvas };

            var lblPathTitle = new Label
            {
                Text = "选择安装位置",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = fgPrimary,
                Location = new Point(S(26), S(22)),
                AutoSize = true
            };
            var lblPathDesc = new Label
            {
                Text = "默认安装到当前用户目录（无需管理员权限），并自动注册到 Windows 应用列表。",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = fgSecondary,
                Location = new Point(S(26), S(46)),
                AutoSize = true
            };

            string defaultDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Programs\LlamaPulse"
            );
            txtInstallDir = new TextBox
            {
                Text = defaultDir,
                Location = new Point(S(26), S(74)),
                Size = new Size(S(396), S(28)),
                BackColor = bgInput,
                ForeColor = fgPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9.5f)
            };

            var btnBrowse = new Button
            {
                Text = "浏览...",
                Location = new Point(S(430), S(73)),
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
                        bool invalidAsDirect = !string.IsNullOrEmpty(InstallerCore.ValidateInstallDir(chosen));
                        bool hasExistingApp = File.Exists(Path.Combine(chosen, "LlamaPulse.exe")) ||
                                              File.Exists(Path.Combine(chosen, InstallerCore.InstallMarkerFile));
                        if (invalidAsDirect ||
                            (!chosen.EndsWith("LlamaPulse", StringComparison.OrdinalIgnoreCase) &&
                             !hasExistingApp &&
                             Directory.Exists(chosen) && Directory.GetFileSystemEntries(chosen).Length > 0))
                        {
                            chosen = Path.Combine(chosen, "LlamaPulse");
                        }
                        txtInstallDir.Text = chosen;
                    }
                }
            };

            var lblOpts = new Label
            {
                Text = "快捷方式",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = fgPrimary,
                Location = new Point(S(26), S(124)),
                AutoSize = true
            };

            chkDesktopShortcut = new CheckBox
            {
                Text = "创建桌面快捷方式",
                Checked = true,
                ForeColor = fgPrimary,
                Location = new Point(S(28), S(154)),
                AutoSize = true
            };
            chkStartMenuShortcut = new CheckBox
            {
                Text = "添加到「开始」菜单",
                Checked = true,
                ForeColor = fgPrimary,
                Location = new Point(S(28), S(184)),
                AutoSize = true
            };

            var btnCancel = new Button
            {
                Text = "取消",
                Location = new Point(S(318), S(240)),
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
                Location = new Point(S(416), S(240)),
                Size = new Size(S(98), S(34)),
                FlatStyle = FlatStyle.Flat,
                BackColor = accentBlue,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btnStartInstall.FlatAppearance.BorderSize = 0;
            btnStartInstall.Click += async (s, e) => await RunInstallAsync();

            panelStep1.Controls.AddRange(new Control[]
            {
                lblPathTitle, lblPathDesc, txtInstallDir, btnBrowse,
                lblOpts, chkDesktopShortcut, chkStartMenuShortcut,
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
                Location = new Point(S(26), S(72)),
                AutoSize = true
            };
            progressBar = new ProgressBar
            {
                Location = new Point(S(26), S(112)),
                Size = new Size(S(488), S(18)),
                Minimum = 0,
                Maximum = 100,
                Style = ProgressBarStyle.Continuous
            };
            lblProgressText = new Label
            {
                Text = "准备释放原生运行组件...",
                Font = new Font("Segoe UI", 9f),
                ForeColor = fgSecondary,
                Location = new Point(S(26), S(144)),
                Size = new Size(S(488), S(24))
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
                Location = new Point(S(26), S(38)),
                AutoSize = true
            };
            lblDoneSummary = new Label
            {
                Text = "LlamaPulse Studio 已成功安装到目标目录。\n首次启动如未检测到引擎或模型，可在界面内一键下载并配置模型目录。",
                Font = new Font("Segoe UI", 9.3f),
                ForeColor = fgSecondary,
                Location = new Point(S(26), S(74)),
                Size = new Size(S(488), S(96))
            };
            chkLaunchAfterFinish = new CheckBox
            {
                Text = "立即运行 LlamaPulse Studio",
                Checked = true,
                ForeColor = fgPrimary,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Location = new Point(S(28), S(182)),
                AutoSize = true
            };
            btnFinish = new Button
            {
                Text = "完成",
                Location = new Point(S(416), S(240)),
                Size = new Size(S(98), S(34)),
                FlatStyle = FlatStyle.Flat,
                BackColor = accentBlue,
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
            bool regUninst = true;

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

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint bufferLength);

        private static string ResolveCanonicalLongPath(string rawPath)
        {
            string full = Path.GetFullPath(rawPath);
            try
            {
                var sb = new StringBuilder(1024);
                uint len = GetLongPathName(full, sb, (uint)sb.Capacity);
                if (len > sb.Capacity)
                {
                    sb = new StringBuilder((int)len + 4);
                    len = GetLongPathName(full, sb, (uint)sb.Capacity);
                }
                if (len > 0 && len < sb.Capacity)
                {
                    return sb.ToString();
                }
            }
            catch { }
            return full;
        }

        public static string GetAppVersion()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null) return string.Format("{0}.{1}.{2}", v.Major, v.Minor, Math.Max(0, v.Build));
            }
            catch { }
            return "1.8.1";
        }

        private static void AddBlockedExactDir(List<string> list, string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            try
            {
                string norm = Path.GetFullPath(rawPath).TrimEnd('\\').ToLowerInvariant();
                if (!string.IsNullOrEmpty(norm) && !list.Contains(norm)) list.Add(norm);
            }
            catch { }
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
            try { resolved = ResolveCanonicalLongPath(trimmed); }
            catch { return "安装路径格式无效。"; }

            if (Regex.IsMatch(resolved, @"^[A-Za-z]:\\$"))
            {
                return "不允许直接安装到磁盘根目录，请选择一个子文件夹。";
            }

            try
            {
                if (Directory.Exists(resolved))
                {
                    FileAttributes topAttr = File.GetAttributes(resolved);
                    if ((topAttr & FileAttributes.ReparsePoint) != 0)
                    {
                        return "不允许安装或卸载符号链接/联接点目录：\n" + resolved;
                    }
                }
            }
            catch { }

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

            // H-1: Block installing directly into user root / Desktop / Documents / Downloads / media roots
            var blockedExactDirs = new List<string>();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddBlockedExactDir(blockedExactDirs, userProfile);
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.Personal));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
            AddBlockedExactDir(blockedExactDirs, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                AddBlockedExactDir(blockedExactDirs, Path.Combine(userProfile, "Downloads"));
            }
            foreach (var exact in blockedExactDirs)
            {
                if (low == exact)
                {
                    return "不允许直接安装到用户主目录、桌面、文档或下载等根目录，请在其中新建专用子文件夹（例如 ...\\LlamaPulse）。";
                }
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
                string[] names = new[] { "LlamaPulse", "llama-server", "basalt" };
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

        private static void StageAndSwapPayload(string resolvedRoot, bool preserveUserDirs, Action<int, string> report, out bool rollbackFailed)
        {
            rollbackFailed = false;
            string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string stagingDir = Path.Combine(resolvedRoot, ".lp_update_staging_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string stagingPrefix = Path.GetFullPath(stagingDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var backedUp = new List<KeyValuePair<string, string>>();
            var createdFiles = new List<string>();

            try
            {
                const int maxEntries = 2000;
                const long maxExtractedBytes = 256L * 1024 * 1024;
                int entryCount = 0;
                long totalExtractedBytes = 0;

                if (report != null) report(20, "正在读取内置压缩包资源...");
                Directory.CreateDirectory(stagingDir);
                var asm = Assembly.GetExecutingAssembly();
                using (var resStream = asm.GetManifestResourceStream("payload.zip"))
                {
                    if (resStream == null) throw new Exception("安装包内未找到 payload.zip 资源");
                    using (var zip = new ZipArchive(resStream, ZipArchiveMode.Read))
                    {
                        int total = Math.Max(1, zip.Entries.Count);
                        int idx = 0;
                        foreach (var entry in zip.Entries)
                        {
                            idx++;
                            if (string.IsNullOrEmpty(entry.Name)) continue;
                            entryCount++;
                            if (entryCount > maxEntries) throw new Exception("安装包文件数量超出安全上限");
                            totalExtractedBytes += Math.Max(0, entry.Length);
                            if (totalExtractedBytes > maxExtractedBytes) throw new Exception("安装包解压体积超出安全上限");

                            string destCheck = Path.GetFullPath(Path.Combine(resolvedRoot, entry.FullName));
                            if (!destCheck.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                            if (preserveUserDirs)
                            {
                                // Never touch user data, models or engine folders even if ever present
                                string relLow = destCheck.Substring(rootPrefix.Length).ToLowerInvariant();
                                if (relLow.StartsWith("data\\") || relLow.StartsWith("models\\") || relLow.StartsWith("llama-cpp\\") || relLow.StartsWith("basalt\\")) continue;
                            }

                            string stagedPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
                            if (!stagedPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new Exception("安装包包含非法路径: " + entry.FullName);
                            }
                            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath));
                            entry.ExtractToFile(stagedPath, true);
                            if (report != null)
                            {
                                int pct = 20 + (int)Math.Round((idx / (double)total) * 40.0);
                                report(pct, "正在解压: " + entry.Name);
                            }
                        }
                    }
                }

                // Swap staged files into resolvedRoot with .lp_bak backup per replaced file
                string[] stagedFiles = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories);
                int swapTotal = Math.Max(1, stagedFiles.Length);
                for (int i = 0; i < stagedFiles.Length; i++)
                {
                    string sf = Path.GetFullPath(stagedFiles[i]);
                    string rel = sf.Substring(stagingPrefix.Length);
                    string dest = Path.GetFullPath(Path.Combine(resolvedRoot, rel));
                    if (!dest.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new Exception("目标路径越界: " + rel);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));

                    string bak = dest + ".lp_bak";
                    bool hadExisting = File.Exists(dest);
                    if (hadExisting)
                    {
                        if (File.Exists(bak))
                        {
                            try { File.Delete(bak); } catch { }
                        }
                        Exception lastBakEx = null;
                        for (int attempt = 0; attempt < 6; attempt++)
                        {
                            try
                            {
                                File.Move(dest, bak);
                                lastBakEx = null;
                                break;
                            }
                            catch (Exception ex)
                            {
                                lastBakEx = ex;
                                Thread.Sleep(350);
                            }
                        }
                        if (lastBakEx != null) throw lastBakEx;
                        backedUp.Add(new KeyValuePair<string, string>(dest, bak));
                    }

                    File.Move(sf, dest);
                    if (!hadExisting) createdFiles.Add(dest);
                    if (report != null)
                    {
                        int pct = 60 + (int)Math.Round(((i + 1) / (double)swapTotal) * 15.0);
                        report(pct, "正在写入: " + Path.GetFileName(dest));
                    }
                }

                // Verify main executable exists after swap before deleting backups
                if (!File.Exists(Path.Combine(resolvedRoot, "LlamaPulse.exe")))
                {
                    throw new Exception("安装包缺少主程序 LlamaPulse.exe，已回滚");
                }

                // All swaps succeeded — remove .lp_bak backups and staging dir
                for (int i = 0; i < backedUp.Count; i++)
                {
                    try { if (File.Exists(backedUp[i].Value)) File.Delete(backedUp[i].Value); } catch { }
                }
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true); } catch { }
            }
            catch
            {
                // H2/M-1: Roll back any swapped files and report whether rollback itself had failures
                bool anyRbFail = false;
                for (int i = createdFiles.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        if (File.Exists(createdFiles[i])) File.Delete(createdFiles[i]);
                    }
                    catch { anyRbFail = true; }
                }
                for (int i = backedUp.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        string dest = backedUp[i].Key;
                        string bak = backedUp[i].Value;
                        if (File.Exists(bak))
                        {
                            if (File.Exists(dest)) File.Delete(dest);
                            File.Move(bak, dest);
                        }
                    }
                    catch { anyRbFail = true; }
                }
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true); } catch { }
                rollbackFailed = anyRbFail;
                throw;
            }
        }

        private static bool SafeDeleteDirContentsNoFollow(string dirPath, string skipFileFullPath)
        {
            bool anyLeft = false;
            try
            {
                string[] dirs = Directory.GetDirectories(dirPath);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string sub = dirs[i];
                    try
                    {
                        FileAttributes attr = File.GetAttributes(sub);
                        if ((attr & FileAttributes.ReparsePoint) != 0)
                        {
                            // M-2: Remove junction/symlink itself without recursing into its target
                            Directory.Delete(sub, false);
                        }
                        else
                        {
                            if (SafeDeleteDirContentsNoFollow(sub, skipFileFullPath)) anyLeft = true;
                            try { Directory.Delete(sub, false); }
                            catch { anyLeft = true; }
                        }
                    }
                    catch { anyLeft = true; }
                }
                string[] files = Directory.GetFiles(dirPath);
                for (int i = 0; i < files.Length; i++)
                {
                    string fp = Path.GetFullPath(files[i]);
                    if (!string.IsNullOrEmpty(skipFileFullPath) &&
                        string.Equals(fp, skipFileFullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    try
                    {
                        FileAttributes attr = File.GetAttributes(fp);
                        if ((attr & FileAttributes.ReparsePoint) == 0)
                        {
                            File.SetAttributes(fp, FileAttributes.Normal);
                        }
                        File.Delete(fp);
                    }
                    catch { anyLeft = true; }
                }
            }
            catch { anyLeft = true; }
            return anyLeft;
        }

        public static void PerformInstall(string targetDir, bool desktopShortcut, bool startMenuShortcut, bool registerUninstall, Action<int, string> report)
        {
            string pathErr = ValidateInstallDir(targetDir);
            if (!string.IsNullOrEmpty(pathErr)) throw new Exception(pathErr);

            report(8, "正在检查运行进程与准备目录...");
            StopRunningInstancesInDir(targetDir);
            Thread.Sleep(250);

            string resolvedRoot = Path.GetFullPath(targetDir);
            Directory.CreateDirectory(resolvedRoot);

            bool rollbackFailed = false;
            try
            {
                StageAndSwapPayload(resolvedRoot, false, report, out rollbackFailed);
            }
            catch (Exception ex)
            {
                if (rollbackFailed)
                {
                    throw new Exception("安装过程中出错，且部分文件未能完全回滚：" + ex.Message, ex);
                }
                throw new Exception("安装过程中出错（已回滚变更）：" + ex.Message, ex);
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

        private static int CountModelFilesInDir(string root, int maxDepth, out long totalBytes)
        {
            int count = 0;
            long bytes = 0;
            try
            {
                var stack = new Stack<KeyValuePair<string, int>>();
                stack.Push(new KeyValuePair<string, int>(root, 0));
                while (stack.Count > 0)
                {
                    var item = stack.Pop();
                    string dir = item.Key;
                    int depth = item.Value;
                    try
                    {
                        var attrs = File.GetAttributes(dir);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }

                    try
                    {
                        string[] files = Directory.GetFiles(dir);
                        for (int i = 0; i < files.Length; i++)
                        {
                            string fn = files[i];
                            if (fn.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ||
                                fn.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase))
                            {
                                count++;
                                try { bytes += new FileInfo(fn).Length; } catch { }
                            }
                        }
                    }
                    catch { }

                    if (depth < maxDepth)
                    {
                        try
                        {
                            string[] subs = Directory.GetDirectories(dir);
                            for (int i = 0; i < subs.Length; i++)
                            {
                                stack.Push(new KeyValuePair<string, int>(subs[i], depth + 1));
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
            totalBytes = bytes;
            return count;
        }

        private static void CleanupUpdateTempDirs()
        {
            try
            {
                string tmpRoot = Path.GetTempPath();
                string legacy = Path.Combine(tmpRoot, "LlamaPulse-Update");
                if (Directory.Exists(legacy)) Directory.Delete(legacy, true);
                string[] dirs = Directory.GetDirectories(tmpRoot, "LlamaPulse-Update-*");
                for (int i = 0; i < dirs.Length; i++)
                {
                    try { Directory.Delete(dirs[i], true); } catch { }
                }
            }
            catch { }
        }

        public static void RunUninstallInteractive(bool quiet, string overrideDir)
        {
            string installDir = "";
            if (!string.IsNullOrWhiteSpace(overrideDir))
            {
                installDir = overrideDir.Trim();
            }
            else
            {
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath))
                    {
                        if (key != null) installDir = (key.GetValue("InstallLocation") as string) ?? "";
                    }
                }
                catch { }
            }

            if (string.IsNullOrEmpty(installDir))
            {
                installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            }

            installDir = Path.GetFullPath(installDir).TrimEnd('\\');
            string err = ValidateInstallDir(installDir);
            bool hasInstallSig = false;
            try
            {
                // H5 guardrail: Require LlamaPulse.exe AND (install marker OR bundled web UI)
                hasInstallSig = File.Exists(Path.Combine(installDir, "LlamaPulse.exe")) &&
                                (File.Exists(Path.Combine(installDir, InstallMarkerFile)) ||
                                 File.Exists(Path.Combine(installDir, "public", "index.html")));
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

            if (!quiet)
            {
                long modelBytes;
                int modelCount = CountModelFilesInDir(installDir, 6, out modelBytes);
                DialogResult dlgRes;
                if (modelCount > 0)
                {
                    double gb = modelBytes / (1024.0 * 1024.0 * 1024.0);
                    dlgRes = MessageBox.Show(
                        string.Format(
                            "检测到安装目录内包含 {0} 个 GGUF / Basalt 模型文件（约 {1:F2} GB）！\n\n继续卸载将删除应用本身及其自有子目录（含 data/models/llama-cpp/basalt 等）：\n{2}\n\n建议先将模型文件移出该目录再卸载。目录内其他非程序文件将被保留。\n确定仍要继续吗？",
                            modelCount, gb, installDir),
                        "卸载警告：发现模型文件",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2
                    );
                }
                else
                {
                    dlgRes = MessageBox.Show(
                        "确定要卸载 LlamaPulse Studio 吗？\n\n将移除安装目录内的程序文件与自有子目录（data/models/llama-cpp/basalt/public），非程序文件将被保留：\n" + installDir + "\n\n（您在外部单独配置的模型文件夹不会被删除。）",
                        "卸载 LlamaPulse Studio",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question
                    );
                }
                if (dlgRes != DialogResult.Yes) return;
            }

            StopRunningInstancesInDir(installDir);
            Thread.Sleep(450);

            CleanupUpdateTempDirs();

            string selfPath = Path.GetFullPath(Application.ExecutablePath);
            var knownRootFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "LlamaPulse.exe",
                "Microsoft.Web.WebView2.Core.dll",
                "Microsoft.Web.WebView2.WinForms.dll",
                "WebView2Loader.dll",
                "app.ico",
                "THIRD_PARTY.md",
                "LICENSE",
                "LlamaPulse-Setup.exe.sha256",
                InstallMarkerFile
            };
            var knownOwnedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "public", "data", "models", "llama-cpp", "basalt"
            };

            // H-4: Delete ONLY known app files & app-owned subdirectories (never wipe unknown user files)
            bool ownedDeleteFailed = false;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                ownedDeleteFailed = false;
                try
                {
                    string[] rootFiles = Directory.GetFiles(installDir);
                    for (int i = 0; i < rootFiles.Length; i++)
                    {
                        string fp = Path.GetFullPath(rootFiles[i]);
                        if (string.Equals(fp, selfPath, StringComparison.OrdinalIgnoreCase)) continue;
                        string name = Path.GetFileName(fp);
                        if (!knownRootFiles.Contains(name) && !name.EndsWith(".lp_bak", StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            FileAttributes attr = File.GetAttributes(fp);
                            if ((attr & FileAttributes.ReparsePoint) == 0)
                            {
                                File.SetAttributes(fp, FileAttributes.Normal);
                            }
                            File.Delete(fp);
                        }
                        catch { ownedDeleteFailed = true; }
                    }
                    string[] rootDirs = Directory.GetDirectories(installDir);
                    for (int i = 0; i < rootDirs.Length; i++)
                    {
                        string sub = rootDirs[i];
                        string dName = Path.GetFileName(sub);
                        bool isOwned = knownOwnedDirs.Contains(dName) ||
                                       dName.StartsWith(".lp_update_staging_", StringComparison.OrdinalIgnoreCase) ||
                                       dName.StartsWith(".staging_", StringComparison.OrdinalIgnoreCase) ||
                                       dName.StartsWith(".bak_", StringComparison.OrdinalIgnoreCase);
                        if (!isOwned) continue;
                        try
                        {
                            FileAttributes attr = File.GetAttributes(sub);
                            if ((attr & FileAttributes.ReparsePoint) != 0)
                            {
                                Directory.Delete(sub, false);
                            }
                            else
                            {
                                if (SafeDeleteDirContentsNoFollow(sub, selfPath)) ownedDeleteFailed = true;
                                try { Directory.Delete(sub, false); }
                                catch { ownedDeleteFailed = true; }
                            }
                        }
                        catch { ownedDeleteFailed = true; }
                    }
                }
                catch { ownedDeleteFailed = true; }

                if (!ownedDeleteFailed) break;
                Thread.Sleep(300);
            }

            // Count preserved non-app user files/folders (excluding Uninstall.exe itself)
            int userLeftovers = 0;
            try
            {
                string[] entries = Directory.GetFileSystemEntries(installDir);
                for (int i = 0; i < entries.Length; i++)
                {
                    string ep = Path.GetFullPath(entries[i]);
                    if (string.Equals(ep, selfPath, StringComparison.OrdinalIgnoreCase)) continue;
                    string en = Path.GetFileName(ep);
                    if (knownRootFiles.Contains(en) || en.EndsWith(".lp_bak", StringComparison.OrdinalIgnoreCase)) continue;
                    if (knownOwnedDirs.Contains(en) ||
                        en.StartsWith(".lp_update_staging_", StringComparison.OrdinalIgnoreCase) ||
                        en.StartsWith(".staging_", StringComparison.OrdinalIgnoreCase) ||
                        en.StartsWith(".bak_", StringComparison.OrdinalIgnoreCase)) continue;
                    userLeftovers++;
                }
            }
            catch { }

            bool mainExeRemoved = !File.Exists(Path.Combine(installDir, "LlamaPulse.exe"));
            if (mainExeRemoved)
            {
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
            }

            if (!quiet)
            {
                if (ownedDeleteFailed)
                {
                    MessageBox.Show(
                        "部分程序文件或数据目录未能删除（可能仍被进程占用），已保留卸载入口以便重试：\n" + installDir,
                        "卸载未完全完成",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning
                    );
                }
                else if (userLeftovers > 0)
                {
                    MessageBox.Show(
                        string.Format("LlamaPulse Studio 已卸载。\n\n目录中保留了 {0} 个非程序文件/文件夹未删除：\n{1}", userLeftovers, installDir),
                        "卸载完成（已保留用户文件）",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information
                    );
                }
                else
                {
                    MessageBox.Show("LlamaPulse Studio 已完全卸载。", "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }

            if (mainExeRemoved)
            {
                // H6: Safe self-delete using delayed expansion & env vars; rmdir WITHOUT /s so preserved user files are never deleted
                try
                {
                    string batPath = Path.Combine(Path.GetTempPath(), "lp-uninst-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bat");
                    string batContent =
                        "@echo off\r\n" +
                        "setlocal EnableDelayedExpansion\r\n" +
                        "for /L %%i in (1,1,12) do (\r\n" +
                        "  del /f /q \"!LP_SELF_EXE!\" 2>nul\r\n" +
                        "  rmdir \"!LP_INSTALL_DIR!\" 2>nul\r\n" +
                        "  if not exist \"!LP_SELF_EXE!\" goto :done\r\n" +
                        "  ping 127.0.0.1 -n 2 >nul\r\n" +
                        ")\r\n" +
                        ":done\r\n" +
                        "rmdir \"!LP_INSTALL_DIR!\" 2>nul\r\n" +
                        "del /f /q \"%~f0\" 2>nul\r\n";
                    File.WriteAllText(batPath, batContent, Encoding.Default);
                    var psi = new ProcessStartInfo("cmd.exe", "/c \"" + batPath + "\"")
                    {
                        WorkingDirectory = Path.GetTempPath(),
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    psi.EnvironmentVariables["LP_SELF_EXE"] = selfPath;
                    psi.EnvironmentVariables["LP_INSTALL_DIR"] = installDir;
                    Process.Start(psi);
                }
                catch { }
            }
        }

        public static int RunSilentUpdate(string targetDir, int waitPid, bool relaunch)
        {
            if (string.IsNullOrWhiteSpace(targetDir)) return 1;
            string err = ValidateInstallDir(targetDir);
            if (!string.IsNullOrEmpty(err)) return 2;

            string resolvedRoot = Path.GetFullPath(targetDir.Trim());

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

            bool rollbackFailed = false;
            try
            {
                StageAndSwapPayload(resolvedRoot, true, null, out rollbackFailed);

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

                // Self-clean temporary update installer inside %TEMP%\LlamaPulse-Update* using safe delayed expansion
                try
                {
                    string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\') + "\\";
                    string selfFull = Path.GetFullPath(selfExe);
                    string selfDir = Path.GetDirectoryName(selfFull);
                    string selfDirName = Path.GetFileName(selfDir ?? "");
                    bool inUpdateTemp = selfFull.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
                                        (string.Equals(selfDirName, "LlamaPulse-Update", StringComparison.OrdinalIgnoreCase) ||
                                         selfDirName.StartsWith("LlamaPulse-Update-", StringComparison.OrdinalIgnoreCase));
                    if (inUpdateTemp)
                    {
                        string batPath = Path.Combine(Path.GetTempPath(), "lp-updclean-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bat");
                        string batContent =
                            "@echo off\r\n" +
                            "setlocal EnableDelayedExpansion\r\n" +
                            "ping 127.0.0.1 -n 3 >nul\r\n" +
                            "del /f /q \"!LP_UPD_EXE!\" 2>nul\r\n" +
                            "rmdir /s /q \"!LP_UPD_DIR!\" 2>nul\r\n" +
                            "del /f /q \"%~f0\" 2>nul\r\n";
                        File.WriteAllText(batPath, batContent, Encoding.Default);
                        var psi = new ProcessStartInfo("cmd.exe", "/c \"" + batPath + "\"")
                        {
                            WorkingDirectory = Path.GetTempPath(),
                            CreateNoWindow = true,
                            UseShellExecute = false
                        };
                        psi.EnvironmentVariables["LP_UPD_EXE"] = selfFull;
                        psi.EnvironmentVariables["LP_UPD_DIR"] = selfDir;
                        Process.Start(psi);
                    }
                }
                catch { }

                return 0;
            }
            catch (Exception ex)
            {
                if (relaunch)
                {
                    try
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
                    catch { }
                    string errText = rollbackFailed
                        ? ("自动更新失败，且部分文件未能完全回滚：\n" + ex.Message + "\n\n您的对话记录与模型配置均未受影响，请重新下载安装包手动覆盖安装。")
                        : ("自动更新失败（已自动回滚至原版本）：\n" + ex.Message + "\n\n您的对话记录与模型配置均未受影响，请稍后手动下载安装包覆盖安装。");
                    MessageBox.Show(errText, "LlamaPulse 更新失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
                InstallerCore.RunUninstallInteractive(quietMode, argDir);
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
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\LlamaPulse");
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
