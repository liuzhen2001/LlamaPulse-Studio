using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
#if !MACOS
using System.Management;
#endif
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
#if !MACOS
using Microsoft.Win32;
#endif

namespace LlamaPulseNative
{
    internal sealed class JobObjectManager : IDisposable
    {
#if MACOS
        private readonly object listLock = new object();
        private readonly List<Process> tracked = new List<Process>();

        public void Assign(Process proc)
        {
            if (proc == null) return;
            lock (listLock)
            {
                tracked.RemoveAll(p =>
                {
                    try { return p.HasExited; }
                    catch { return true; }
                });
                tracked.Add(proc);
            }
        }

        public void Dispose()
        {
            List<Process> snapshot;
            lock (listLock)
            {
                snapshot = new List<Process>(tracked);
                tracked.Clear();
            }
            foreach (var p in snapshot)
            {
                try
                {
                    if (!p.HasExited) p.Kill(true);
                }
                catch { }
                try { p.Dispose(); } catch { }
            }
        }
#else
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        private IntPtr jobHandle = IntPtr.Zero;

        public void Assign(Process proc)
        {
            if (proc == null) return;
            try
            {
                if (jobHandle == IntPtr.Zero)
                {
                    jobHandle = CreateJobObject(IntPtr.Zero, null);
                    if (jobHandle != IntPtr.Zero)
                    {
                        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                        int len = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                        IntPtr ptr = Marshal.AllocHGlobal(len);
                        try
                        {
                            Marshal.StructureToPtr(info, ptr, false);
                            SetInformationJobObject(jobHandle, 9, ptr, (uint)len);
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(ptr);
                        }
                    }
                }
                if (jobHandle != IntPtr.Zero)
                {
                    AssignProcessToJobObject(jobHandle, proc.Handle);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            if (jobHandle != IntPtr.Zero)
            {
                try { CloseHandle(jobHandle); } catch { }
                jobHandle = IntPtr.Zero;
            }
        }
#endif
    }

    internal static class SystemAndFiles
    {
#if MACOS
        private static string cachedMacGpuName = null;
        private static double cachedMacVramTotalMiB = 0;

        private static string RunMacCmd(string fileName, string args, int timeoutMs = 2000)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return "";
                    var readTask = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return ""; }
                    if (!readTask.Wait(500)) return "";
                    return p.ExitCode == 0 ? (readTask.Result ?? "").Trim() : "";
                }
            }
            catch { return ""; }
        }
#else
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
            public MEMORYSTATUSEX() { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);
#endif

        private static readonly HashSet<string> ProjectIgnoreDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".git", ".svn", ".hg", ".vs", ".vscode", ".idea",
            ".aws", ".azure", ".kube", ".docker", ".ssh", ".gnupg",
            "dist", "build", "out", "target", "bin", "obj", "__pycache__",
            ".venv", "venv", "env", ".next", '.'.ToString() + "nuxt", ".cache", "coverage",
            "webview2-profile", "window-profile", "logs", "tmp", ".gradle"
        };

        private static readonly HashSet<string> BinaryExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".so", ".dylib", ".pdb", ".obj", ".o", ".a", ".lib",
            ".gguf", ".bin", ".safetensors", ".pt", ".pth", ".onnx",
            ".zip", ".7z", ".rar", ".tar", ".gz", ".nupkg", ".jar", ".war",
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".tif",
            ".mp3", ".wav", ".mp4", ".avi", ".mov", ".mkv", ".woff", ".woff2", ".ttf", ".eot",
            ".sqlite", ".db", ".dat", ".pyc", ".class", ".pdf"
        };

        private static readonly HashSet<string> SkipLockFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "cargo.lock", "poetry.lock", "composer.lock"
        };

        public static bool IsBinaryExt(string ext)
        {
            return BinaryExts.Contains(ext ?? "");
        }

        public static int EstimateTokens(string str)
        {
            if (string.IsNullOrEmpty(str)) return 0;
            return (int)Math.Ceiling(str.Length / 2.2);
        }

        public static void GetMemoryGB(out double usedGB, out double totalGB)
        {
            usedGB = 0;
            totalGB = 0;
#if MACOS
            try
            {
                string totStr = RunMacCmd("/usr/sbin/sysctl", "-n hw.memsize");
                long totBytes;
                if (long.TryParse(totStr, out totBytes) && totBytes > 0)
                {
                    double tot = totBytes / 1073741824.0;
                    totalGB = Math.Round(tot * 10.0) / 10.0;
                    string vm = RunMacCmd("/usr/bin/vm_stat", "");
                    long pageSize = 16384;
                    var psMatch = Regex.Match(vm, @"page size of (\d+) bytes");
                    if (psMatch.Success) long.TryParse(psMatch.Groups[1].Value, out pageSize);
                    long active = 0, wired = 0, compressed = 0;
                    var mAct = Regex.Match(vm, @"Pages active:\s+(\d+)");
                    var mWire = Regex.Match(vm, @"Pages wired down:\s+(\d+)");
                    var mComp = Regex.Match(vm, @"Pages occupied by compressor:\s+(\d+)");
                    if (mAct.Success) long.TryParse(mAct.Groups[1].Value, out active);
                    if (mWire.Success) long.TryParse(mWire.Groups[1].Value, out wired);
                    if (mComp.Success) long.TryParse(mComp.Groups[1].Value, out compressed);
                    double used = ((active + wired + compressed) * (double)pageSize) / 1073741824.0;
                    usedGB = Math.Round(Math.Min(tot, Math.Max(0, used)) * 10.0) / 10.0;
                }
            }
            catch { }
#else
            try
            {
                var mem = new MEMORYSTATUSEX();
                if (GlobalMemoryStatusEx(mem))
                {
                    double tot = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    double avail = mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                    totalGB = Math.Round(tot * 10.0) / 10.0;
                    usedGB = Math.Round((tot - avail) * 10.0) / 10.0;
                }
            }
            catch { }
#endif
        }

        public static string GetLocalLanIpv4()
        {
            string fallbackIp = "";
            try
            {
                string[] skipTokens = new[]
                {
                    "virtual", "vmware", "hyper-v", "vbox", "docker", "wsl",
                    "tailscale", "tap-", "wintun", "meta", "clash", "mihomo", "zerotier",
                    "utun", "awdl", "llw", "bridge", "lo0"
                };
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    var ni = nics[i];
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string desc = ((ni.Description ?? "") + " " + (ni.Name ?? "")).ToLowerInvariant();
                    bool isVirtual = false;
                    for (int t = 0; t < skipTokens.Length; t++)
                    {
                        if (desc.Contains(skipTokens[t])) { isVirtual = true; break; }
                    }

                    IPInterfaceProperties props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                    {
                        if (uni.Address == null || uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(uni.Address)) continue;
                        string ip = uni.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        if (!isVirtual) return ip;
                        if (string.IsNullOrEmpty(fallbackIp)) fallbackIp = ip;
                    }
                }
            }
            catch { }
            return !string.IsNullOrEmpty(fallbackIp) ? fallbackIp : "127.0.0.1";
        }

        public static void DetectCpuInfo(out string cpuName, out string cpuShortName, out int logicalCores, out int physicalCores)
        {
            cpuName = "CPU";
            logicalCores = Environment.ProcessorCount;
            physicalCores = Math.Max(1, logicalCores / 2);

#if MACOS
            try
            {
                string brand = RunMacCmd("/usr/sbin/sysctl", "-n machdep.cpu.brand_string");
                if (!string.IsNullOrWhiteSpace(brand)) cpuName = brand.Trim();
                int pCores, lCores;
                if (int.TryParse(RunMacCmd("/usr/sbin/sysctl", "-n hw.physicalcpu"), out pCores) && pCores > 0) physicalCores = pCores;
                if (int.TryParse(RunMacCmd("/usr/sbin/sysctl", "-n hw.logicalcpu"), out lCores) && lCores > 0) logicalCores = lCores;
            }
            catch { }
#else
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        var v = key.GetValue("ProcessorNameString") as string;
                        if (!string.IsNullOrWhiteSpace(v)) cpuName = v.Trim();
                    }
                }
            }
            catch { }

            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT NumberOfCores FROM Win32_Processor"))
                {
                    int sum = 0;
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        sum += Convert.ToInt32(obj["NumberOfCores"]);
                    }
                    if (sum > 0) physicalCores = sum;
                }
            }
            catch { }
#endif

            cpuShortName = Regex.Replace(cpuName, @"\b\d+-Core Processor\b|\(R\)|\(TM\)|CPU\s*@.*", "", RegexOptions.IgnoreCase);
            cpuShortName = Regex.Replace(cpuShortName, @"\s+", " ").Trim();
            if (string.IsNullOrEmpty(cpuShortName)) cpuShortName = "CPU";
        }

        public static string FormatGpuShortName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return "GPU";
            string s = Regex.Replace(fullName, @"\b(NVIDIA|GeForce|AMD|Radeon|Intel|Arc|Laptop GPU)\b", "", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return string.IsNullOrEmpty(s) ? fullName : s;
        }

        private static string ResolveNvidiaSmiPath()
        {
            try
            {
                string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(sysRoot))
                {
                    string p1 = Path.Combine(sysRoot, "System32", "nvidia-smi.exe");
                    if (File.Exists(p1)) return p1;
                }
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrEmpty(pf))
                {
                    string p2 = Path.Combine(pf, "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
                    if (File.Exists(p2)) return p2;
                }
            }
            catch { }
            return "nvidia-smi";
        }

        public static Dictionary<string, object> QueryNvidiaSmi()
        {
#if MACOS
            return QueryMacGpuStats();
#else
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ResolveNvidiaSmiPath(),
                    Arguments = "--query-gpu=name,memory.used,memory.total,utilization.gpu,temperature.gpu,power.draw,power.limit,compute_cap --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return null;
                    var readTask = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(2000)) { try { p.Kill(); } catch { } return null; }
                    if (!readTask.Wait(500)) return null;
                    string stdout = readTask.Result;
                    if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return null;
                    string firstLine = stdout.Trim().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0];
                    string[] parts = firstLine.Split(',');
                    if (parts.Length < 7) return null;
                    string gpuName = parts[0].Trim();
                    double vUsed = 0, vTot = 0, gUtil = 0, gTemp = 0, pDraw = 0, pLim = 0, computeCap = 0;
                    double.TryParse(parts[1].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out vUsed);
                    double.TryParse(parts[2].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out vTot);
                    double.TryParse(parts[3].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out gUtil);
                    double.TryParse(parts[4].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out gTemp);
                    double.TryParse(parts[5].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out pDraw);
                    double.TryParse(parts[6].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out pLim);
                    if (parts.Length >= 8)
                    {
                        double.TryParse(parts[7].Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out computeCap);
                    }
                    bool supportsBasalt = computeCap >= 12.0;
                    string recEngine = supportsBasalt ? "basalt" : "llama";
                    string recReason;
                    if (supportsBasalt)
                    {
                        recReason = string.Format("检测到 {0} (Blackwell SM {1:0.0})：支持硬件原生 NVFP4，推荐安装 Basalt 引擎运行 .basalt 模型包，速度可达 llama.cpp 的 2~3 倍！", FormatGpuShortName(gpuName), computeCap);
                    }
                    else if (computeCap > 0)
                    {
                        recReason = string.Format("检测到 {0} (SM {1:0.0})：当前显卡非 Blackwell 架构，推荐使用 llama.cpp (CUDA 13/12) 运行 GGUF 模型。", FormatGpuShortName(gpuName), computeCap);
                    }
                    else
                    {
                        recReason = "推荐使用 llama.cpp (CUDA / Vulkan) 运行 GGUF 模型。";
                    }
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "gpuName", gpuName },
                        { "gpuShortName", FormatGpuShortName(gpuName) },
                        { "vramUsedMiB", vUsed },
                        { "vramTotalMiB", vTot },
                        { "gpuUtil", gUtil },
                        { "gpuTemp", Math.Round(gTemp) },
                        { "powerDrawW", Math.Round(pDraw) },
                        { "powerLimitW", Math.Round(pLim) },
                        { "computeCap", Math.Round(computeCap, 1) },
                        { "supportsBasalt", supportsBasalt },
                        { "supportsNvfp4", supportsBasalt },
                        { "recommendedEngine", recEngine },
                        { "engineRecommendReason", recReason }
                    };
                }
            }
            catch
            {
                return null;
            }
#endif
        }

#if MACOS
        private static Dictionary<string, object> QueryMacGpuStats()
        {
            try
            {
                if (cachedMacGpuName == null)
                {
                    string brand = RunMacCmd("/usr/sbin/sysctl", "-n machdep.cpu.brand_string");
                    cachedMacGpuName = !string.IsNullOrWhiteSpace(brand)
                        ? (brand.Trim() + " (Metal)")
                        : "Apple Silicon GPU (Metal)";
                }
                if (cachedMacVramTotalMiB <= 0)
                {
                    long wiredMb;
                    if (long.TryParse(RunMacCmd("/usr/sbin/sysctl", "-n iogpu.wired_limit_mb"), out wiredMb) && wiredMb > 0)
                    {
                        cachedMacVramTotalMiB = wiredMb;
                    }
                    else
                    {
                        long memBytes;
                        if (long.TryParse(RunMacCmd("/usr/sbin/sysctl", "-n hw.memsize"), out memBytes) && memBytes > 0)
                        {
                            cachedMacVramTotalMiB = Math.Round((memBytes / 1048576.0) * 0.75);
                        }
                    }
                }

                double gUtil = 0;
                double vUsed = 0;
                string io = RunMacCmd("/usr/sbin/ioreg", "-r -d 1 -w 0 -c IOAccelerator");
                if (!string.IsNullOrEmpty(io))
                {
                    var uMatch = Regex.Match(io, "\"Device Utilization %\"\\s*=\\s*(\\d+)");
                    if (uMatch.Success) double.TryParse(uMatch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out gUtil);
                    var mInUse = Regex.Match(io, "\"In use system memory\"\\s*=\\s*(\\d+)");
                    var mAlloc = Regex.Match(io, "\"Alloc system memory\"\\s*=\\s*(\\d+)");
                    double usedBytes = 0;
                    if (mInUse.Success) double.TryParse(mInUse.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out usedBytes);
                    else if (mAlloc.Success) double.TryParse(mAlloc.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out usedBytes);
                    if (usedBytes > 0) vUsed = Math.Round(usedBytes / 1048576.0);
                }

                string shortName = cachedMacGpuName.Replace("Apple ", "").Replace(" (Metal)", "").Trim();
                if (string.IsNullOrEmpty(shortName)) shortName = "Metal GPU";

                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "platform", "macos" },
                    { "unifiedMemory", true },
                    { "gpuName", cachedMacGpuName },
                    { "gpuShortName", shortName },
                    { "vramUsedMiB", vUsed },
                    { "vramTotalMiB", cachedMacVramTotalMiB },
                    { "gpuUtil", gUtil },
                    { "gpuTemp", 0 },
                    { "powerDrawW", 0 },
                    { "powerLimitW", 0 },
                    { "computeCap", 0.0 },
                    { "supportsBasalt", false },
                    { "supportsNvfp4", false },
                    { "recommendedEngine", "metal" },
                    { "engineRecommendReason", "检测到 Apple Silicon (Metal 统一内存加速)：推荐一键下载官方 macOS ARM64 Metal 版 llama.cpp。" }
                };
            }
            catch
            {
                return null;
            }
        }
#endif

        private static bool IsReparsePoint(FileSystemInfo fsi)
        {
            try { return (fsi.Attributes & FileAttributes.ReparsePoint) != 0; }
            catch { return true; }
        }

        public static List<Dictionary<string, object>> ScanModels(string rootDir)
        {
            var results = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return results;

            Action<string, int> walk = null;
            walk = (dir, depth) =>
            {
                if (depth > 5) return;
                DirectoryInfo di;
                FileSystemInfo[] entries;
                try
                {
                    di = new DirectoryInfo(dir);
                    entries = di.GetFileSystemInfos();
                }
                catch { return; }

                string mmprojInDir = "";
                foreach (var e in entries)
                {
                    if ((e is FileInfo) && !IsReparsePoint(e) && Regex.IsMatch(e.Name, @"^mmproj.*\.gguf$", RegexOptions.IgnoreCase))
                    {
                        mmprojInDir = e.Name;
                        break;
                    }
                }

                foreach (var entry in entries)
                {
                    if (IsReparsePoint(entry)) continue;
                    if (entry is DirectoryInfo)
                    {
                        walk(entry.FullName, depth + 1);
                    }
                    else
                    {
                        var fi = entry as FileInfo;
                        if (fi == null) continue;
                        bool isGguf = fi.Name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
#if MACOS
                        bool isBasalt = false;
#else
                        bool isBasalt = fi.Name.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase);
#endif
                        if (!isGguf && !isBasalt) continue;
                        if (isGguf && Regex.IsMatch(fi.Name, @"^(mmproj|dflash-|dspark-|eagle-|draft-|mtp-|.*imatrix|.*engram)", RegexOptions.IgnoreCase)) continue;

                        string extPattern = isBasalt ? @"\.basalt$" : @"\.gguf$";
                        string extLit = isBasalt ? ".basalt" : ".gguf";
                        long totalBytes = 0;
                        int shardCount = 1;
                        var shardMatch = Regex.Match(fi.Name, @"-(\d{5})-of-(\d{5})" + extPattern, RegexOptions.IgnoreCase);
                        if (shardMatch.Success)
                        {
                            int idx = int.Parse(shardMatch.Groups[1].Value);
                            if (idx != 1) continue;
                            int totalShards = int.Parse(shardMatch.Groups[2].Value);
                            shardCount = totalShards;
                            string prefix = Regex.Replace(fi.Name, @"-\d{5}-of-\d{5}" + extPattern, "", RegexOptions.IgnoreCase);
                            for (int s = 1; s <= totalShards; s++)
                            {
                                string sPath = Path.Combine(dir, string.Format("{0}-{1:D5}-of-{2:D5}{3}", prefix, s, totalShards, extLit));
                                try { if (File.Exists(sPath)) totalBytes += new FileInfo(sPath).Length; } catch { }
                            }
                        }
                        else
                        {
                            try { totalBytes = fi.Length; } catch { }
                        }

                        string detectedMmproj = "";
                        double mmprojSizeGB = 0;
                        string mmprojName = "";
                        if (!isBasalt)
                        {
                            detectedMmproj = !string.IsNullOrEmpty(mmprojInDir) ? Path.Combine(dir, mmprojInDir) : "";
                            if (string.IsNullOrEmpty(detectedMmproj) && depth > 0)
                            {
                                try
                                {
                                    string parent = Path.GetDirectoryName(dir);
                                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                                    {
                                        foreach (var pf in Directory.GetFiles(parent, "mmproj*.gguf"))
                                        {
                                            detectedMmproj = pf;
                                            break;
                                        }
                                    }
                                }
                                catch { }
                            }
                            if (!string.IsNullOrEmpty(detectedMmproj) && File.Exists(detectedMmproj))
                            {
                                mmprojName = Path.GetFileName(detectedMmproj);
                                try { mmprojSizeGB = Math.Round((new FileInfo(detectedMmproj).Length / 1073741824.0) * 100.0) / 100.0; } catch { }
                            }
                        }

                        string folderRel = "";
                        try
                        {
                            string rootPrefix = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                            string dirFull = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
                            if (dirFull.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                folderRel = dirFull.Substring(rootPrefix.Length).Replace('\\', '/');
                            }
                        }
                        catch { }

                        string cleanName = Regex.Replace(fi.Name, @"-00001-of-\d{5}" + extPattern, "", RegexOptions.IgnoreCase);
                        cleanName = Regex.Replace(cleanName, extPattern, "", RegexOptions.IgnoreCase);

                        results.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "name", cleanName },
                            { "path", fi.FullName },
                            { "format", isBasalt ? "basalt" : "gguf" },
                            { "engine", isBasalt ? "basalt" : "llama" },
                            { "isNvfp4", fi.Name.IndexOf("nvfp4", StringComparison.OrdinalIgnoreCase) >= 0 },
                            { "sizeBytes", totalBytes },
                            { "sizeGB", Math.Round((totalBytes / (1024.0 * 1024.0 * 1024.0)) * 100.0) / 100.0 },
                            { "shardCount", shardCount },
                            { "folderRel", folderRel },
                            { "mmprojPath", detectedMmproj },
                            { "mmprojName", mmprojName },
                            { "mmprojSizeGB", mmprojSizeGB }
                        });
                    }
                }
            };

            walk(rootDir, 0);
            return results;
        }

        public static List<Dictionary<string, object>> ScanPartialDownloads(string rootDir)
        {
            var results = new List<Dictionary<string, object>>();
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return results;
            string rootPrefix = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            Action<string, int> walk = null;
            walk = (dir, depth) =>
            {
                if (depth > 5) return;
                FileSystemInfo[] entries;
                try { entries = new DirectoryInfo(dir).GetFileSystemInfos(); }
                catch { return; }

                foreach (var entry in entries)
                {
                    if (IsReparsePoint(entry)) continue;
                    if (entry is DirectoryInfo)
                    {
                        walk(entry.FullName, depth + 1);
                    }
                    else
                    {
                        var fi = entry as FileInfo;
                        if (fi == null || (!fi.Name.EndsWith(".gguf.part", StringComparison.OrdinalIgnoreCase) && !fi.Name.EndsWith(".basalt.part", StringComparison.OrdinalIgnoreCase))) continue;
                        long len = 0;
                        DateTime lw = DateTime.MinValue;
                        try { len = fi.Length; lw = fi.LastWriteTime; } catch { }
                        string rel = fi.FullName;
                        if (rel.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            rel = rel.Substring(rootPrefix.Length).Replace('\\', '/');
                        }
                        results.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "name", fi.Name },
                            { "path", fi.FullName },
                            { "relPath", rel },
                            { "sizeBytes", len },
                            { "sizeGB", Math.Round((len / 1073741824.0) * 100.0) / 100.0 },
                            { "lastWrite", lw != DateTime.MinValue ? lw.ToString("yyyy-MM-dd HH:mm") : "" }
                        });
                    }
                }
            };

            walk(rootDir, 0);
            results.Sort((a, b) => string.Compare(JsonHelper.GetStr(b, "lastWrite"), JsonHelper.GetStr(a, "lastWrite"), StringComparison.Ordinal));
            return results;
        }

        private static bool HasReparseInChain(string targetDir, string stopAtRoot)
        {
            try
            {
                string rootFull = Path.GetFullPath(stopAtRoot).TrimEnd(Path.DirectorySeparatorChar);
                string cur = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar);
                while (!string.IsNullOrEmpty(cur))
                {
                    if (Directory.Exists(cur) || File.Exists(cur))
                    {
                        if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) return true;
                    }
                    if (string.Equals(cur, rootFull, StringComparison.OrdinalIgnoreCase)) break;
                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                    cur = parent.TrimEnd(Path.DirectorySeparatorChar);
                }
            }
            catch { return true; }
            return false;
        }

        public static void DeleteLocalModel(string modelsRoot, string modelPath, bool deleteOrphanMmproj, out int deletedFiles, out long freedBytes)
        {
            deletedFiles = 0;
            freedBytes = 0;
            if (string.IsNullOrWhiteSpace(modelsRoot) || !Directory.Exists(modelsRoot))
            {
                throw new Exception("模型目录未配置或不存在");
            }
            if (string.IsNullOrWhiteSpace(modelPath))
            {
                throw new Exception("模型路径为空");
            }

            string resolvedRoot = Path.GetFullPath(modelsRoot.Trim());
            string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string resolvedModel = Path.GetFullPath(modelPath.Trim());
            bool isGguf = resolvedModel.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
            bool isBasalt = resolvedModel.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase);
            if (!resolvedModel.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || (!isGguf && !isBasalt))
            {
                throw new Exception("仅允许删除模型根目录内的 .gguf / .basalt 模型文件");
            }

            string dir = Path.GetDirectoryName(resolvedModel);
            if (string.IsNullOrEmpty(dir) || HasReparseInChain(dir, resolvedRoot))
            {
                throw new Exception("模型目录包含不安全的符号链接或联接点");
            }
            if (File.Exists(resolvedModel) && (File.GetAttributes(resolvedModel) & FileAttributes.ReparsePoint) != 0)
            {
                throw new Exception("拒绝删除符号链接文件");
            }

            var toDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string baseName = Path.GetFileName(resolvedModel);
            string extLit = isBasalt ? ".basalt" : ".gguf";
            string extPat = isBasalt ? @"\.basalt$" : @"\.gguf$";
            var shardMatch = Regex.Match(baseName, @"-(\d{5})-of-(\d{5})" + extPat, RegexOptions.IgnoreCase);
            if (shardMatch.Success)
            {
                int totalShards = int.Parse(shardMatch.Groups[2].Value);
                if (totalShards > 256) throw new Exception("分片数量超出安全上限，拒绝批量删除");
                string prefix = Regex.Replace(baseName, @"-\d{5}-of-\d{5}" + extPat, "", RegexOptions.IgnoreCase);
                for (int s = 1; s <= totalShards; s++)
                {
                    string sp = Path.Combine(dir, string.Format("{0}-{1:D5}-of-{2:D5}{3}", prefix, s, totalShards, extLit));
                    if (File.Exists(sp)) toDelete.Add(sp);
                    if (File.Exists(sp + ".part")) toDelete.Add(sp + ".part");
                    if (File.Exists(sp + ".part.chunks")) toDelete.Add(sp + ".part.chunks");
                    if (File.Exists(sp + ".part.chunks.tmp")) toDelete.Add(sp + ".part.chunks.tmp");
                }
            }
            else
            {
                if (File.Exists(resolvedModel)) toDelete.Add(resolvedModel);
                if (File.Exists(resolvedModel + ".part")) toDelete.Add(resolvedModel + ".part");
                if (File.Exists(resolvedModel + ".part.chunks")) toDelete.Add(resolvedModel + ".part.chunks");
                if (File.Exists(resolvedModel + ".part.chunks.tmp")) toDelete.Add(resolvedModel + ".part.chunks.tmp");
            }

            foreach (string fp in toDelete)
            {
                if (!File.Exists(fp)) continue;
                if ((File.GetAttributes(fp) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new Exception("拒绝删除符号链接文件: " + Path.GetFileName(fp));
                }
                long sz = 0;
                try { sz = new FileInfo(fp).Length; } catch { }
                File.SetAttributes(fp, FileAttributes.Normal);
                File.Delete(fp);
                deletedFiles++;
                freedBytes += sz;
            }

            if (deleteOrphanMmproj && Directory.Exists(dir))
            {
                bool anyMainLeft = false;
                try
                {
                    foreach (string gf in Directory.GetFiles(dir, "*.gguf"))
                    {
                        string gn = Path.GetFileName(gf);
                        if (Regex.IsMatch(gn, @"^(mmproj|dflash-|dspark-|eagle-|draft-|mtp-|.*imatrix|.*engram)", RegexOptions.IgnoreCase)) continue;
                        anyMainLeft = true;
                        break;
                    }
                    if (!anyMainLeft && Directory.GetFiles(dir, "*.basalt").Length > 0)
                    {
                        anyMainLeft = true;
                    }
                }
                catch { anyMainLeft = true; }

                if (!anyMainLeft)
                {
                    try
                    {
                        var mmToDel = new List<string>();
                        mmToDel.AddRange(Directory.GetFiles(dir, "mmproj*.gguf"));
                        mmToDel.AddRange(Directory.GetFiles(dir, "mmproj*.gguf.part"));
                        mmToDel.AddRange(Directory.GetFiles(dir, "mmproj*.gguf.part.chunks"));
                        mmToDel.AddRange(Directory.GetFiles(dir, "mmproj*.gguf.part.chunks.tmp"));
                        foreach (string mf in mmToDel)
                        {
                            if (!File.Exists(mf)) continue;
                            if ((File.GetAttributes(mf) & FileAttributes.ReparsePoint) != 0) continue;
                            long sz = 0;
                            try { sz = new FileInfo(mf).Length; } catch { }
                            File.SetAttributes(mf, FileAttributes.Normal);
                            File.Delete(mf);
                            deletedFiles++;
                            freedBytes += sz;
                        }
                    }
                    catch { }
                }
            }

            // Clean up empty parent directories strictly beneath modelsRoot
            try
            {
                string rootFull = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar);
                string cur = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
                while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    if (!cur.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) break;
                    if (!Directory.Exists(cur)) break;
                    if (Directory.GetFileSystemEntries(cur).Length > 0) break;
                    Directory.Delete(cur, false);
                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                    cur = parent.TrimEnd(Path.DirectorySeparatorChar);
                }
            }
            catch { }
        }

        public static string DecodeSmartBuffer(byte[] buf)
        {
            if (buf == null) return null;
            int sampleLen = Math.Min(buf.Length, 4096);
            for (int i = 0; i < sampleLen; i++)
            {
                if (buf[i] == 0) return null;
            }
            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                return strictUtf8.GetString(buf);
            }
            catch
            {
                try
                {
                    return Encoding.GetEncoding("GB18030").GetString(buf);
                }
                catch
                {
                    return Encoding.UTF8.GetString(buf);
                }
            }
        }

        private const int MaxOfficeZipEntries = 200;
        private const int MaxOfficeEntryBytes = 16 * 1024 * 1024;
        private const long MaxOfficeTotalBytes = 32L * 1024 * 1024;

        private static byte[] ReadStreamWithLimit(Stream s, int maxBytes, ref long cumulativeBytes, long maxTotalBytes)
        {
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                int read;
                while ((read = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + read > maxBytes)
                        throw new InvalidDataException("Office XML entry exceeds safety limit");
                    if (cumulativeBytes + read > maxTotalBytes)
                        throw new InvalidDataException("Office XML total extracted size exceeds safety limit");
                    ms.Write(buf, 0, read);
                    cumulativeBytes += read;
                }
                return ms.ToArray();
            }
        }

        private static XmlDocument LoadXmlSafe(byte[] xmlBytes)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 16000000
            };
            using (var ms = new MemoryStream(xmlBytes))
            using (var reader = XmlReader.Create(ms, settings))
            {
                var doc = new XmlDocument();
                doc.XmlResolver = null;
                doc.Load(reader);
                return doc;
            }
        }

        private static void ExtractDocxNodeText(XmlNode node, StringBuilder sb)
        {
            if (node == null) return;
            string local = node.LocalName ?? node.Name ?? "";
            if (local == "t")
            {
                sb.Append(node.InnerText);
                return;
            }
            if (local == "tab")
            {
                sb.Append('\t');
                return;
            }
            if (local == "br" || local == "cr")
            {
                sb.Append('\n');
                return;
            }
            foreach (XmlNode child in node.ChildNodes)
            {
                ExtractDocxNodeText(child, sb);
            }
            if (local == "tc")
            {
                sb.Append('\t');
            }
            else if (local == "p" || local == "tr")
            {
                sb.Append('\n');
            }
        }

        private sealed class XlsxSheetItem
        {
            public int Number;
            public ZipArchiveEntry Entry;
        }

        public static string ExtractOfficeXmlNative(byte[] bytes, string ext)
        {
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    if (zip.Entries.Count > MaxOfficeZipEntries) return "";
                    long totalExtracted = 0;

                    if (ext == ".docx")
                    {
                        var entry = zip.GetEntry("word/document.xml");
                        if (entry == null) return "";
                        byte[] xmlBytes;
                        using (var s = entry.Open())
                        {
                            xmlBytes = ReadStreamWithLimit(s, MaxOfficeEntryBytes, ref totalExtracted, MaxOfficeTotalBytes);
                        }
                        var doc = LoadXmlSafe(xmlBytes);
                        var sb = new StringBuilder();
                        ExtractDocxNodeText(doc.DocumentElement, sb);
                        return sb.ToString().Trim();
                    }
                    else if (ext == ".xlsx")
                    {
                        var sharedStrings = new List<string>();
                        var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
                        if (ssEntry != null)
                        {
                            byte[] ssBytes;
                            using (var s = ssEntry.Open())
                            {
                                ssBytes = ReadStreamWithLimit(s, MaxOfficeEntryBytes, ref totalExtracted, MaxOfficeTotalBytes);
                            }
                            var doc = LoadXmlSafe(ssBytes);
                            var sis = doc.GetElementsByTagName("si");
                            foreach (XmlNode si in sis) sharedStrings.Add(si.InnerText ?? "");
                        }

                        // Resolve real worksheet display names from xl/workbook.xml + xl/_rels/workbook.xml.rels
                        var sheetNamesByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        try
                        {
                            var relTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            var relsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
                            if (relsEntry != null)
                            {
                                byte[] relsBytes;
                                using (var rs = relsEntry.Open())
                                {
                                    relsBytes = ReadStreamWithLimit(rs, MaxOfficeEntryBytes, ref totalExtracted, MaxOfficeTotalBytes);
                                }
                                var rdoc = LoadXmlSafe(relsBytes);
                                foreach (XmlNode rn in rdoc.GetElementsByTagName("Relationship"))
                                {
                                    if (rn.Attributes == null) continue;
                                    var idAttr = rn.Attributes["Id"];
                                    var tgtAttr = rn.Attributes["Target"];
                                    if (idAttr == null || tgtAttr == null) continue;
                                    string t = tgtAttr.Value.Replace('\\', '/').TrimStart('/');
                                    if (!t.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)) t = "xl/" + t;
                                    relTargets[idAttr.Value] = t;
                                }
                            }
                            var wbEntry = zip.GetEntry("xl/workbook.xml");
                            if (wbEntry != null)
                            {
                                byte[] wbBytes;
                                using (var ws = wbEntry.Open())
                                {
                                    wbBytes = ReadStreamWithLimit(ws, MaxOfficeEntryBytes, ref totalExtracted, MaxOfficeTotalBytes);
                                }
                                var wbDoc = LoadXmlSafe(wbBytes);
                                foreach (XmlNode sn in wbDoc.GetElementsByTagName("sheet"))
                                {
                                    if (sn.Attributes == null) continue;
                                    var nameAttr = sn.Attributes["name"];
                                    XmlAttribute ridAttr = null;
                                    foreach (XmlAttribute a in sn.Attributes)
                                    {
                                        if (a.LocalName == "id") { ridAttr = a; break; }
                                    }
                                    if (nameAttr == null || ridAttr == null) continue;
                                    string targetPath;
                                    if (relTargets.TryGetValue(ridAttr.Value, out targetPath))
                                    {
                                        sheetNamesByPath[targetPath] = nameAttr.Value;
                                    }
                                }
                            }
                        }
                        catch { }

                        var sheetItems = new List<XlsxSheetItem>();
                        foreach (var ent in zip.Entries)
                        {
                            var sm = Regex.Match(ent.FullName, @"^xl/worksheets/sheet(\d+)\.xml$", RegexOptions.IgnoreCase);
                            if (!sm.Success) continue;
                            int sNum;
                            if (!int.TryParse(sm.Groups[1].Value, out sNum)) continue;
                            sheetItems.Add(new XlsxSheetItem { Number = sNum, Entry = ent });
                        }
                        sheetItems.Sort((a, b) => a.Number.CompareTo(b.Number));

                        var sb = new StringBuilder();
                        foreach (var item in sheetItems)
                        {
                            var ent = item.Entry;
                            string displayName;
                            if (!sheetNamesByPath.TryGetValue(ent.FullName.Replace('\\', '/'), out displayName) || string.IsNullOrEmpty(displayName))
                            {
                                displayName = ent.Name;
                            }
                            sb.AppendLine("--- " + displayName + " ---");
                            byte[] wsBytes;
                            using (var s = ent.Open())
                            {
                                wsBytes = ReadStreamWithLimit(s, MaxOfficeEntryBytes, ref totalExtracted, MaxOfficeTotalBytes);
                            }
                            var wdoc = LoadXmlSafe(wsBytes);
                            var rows = wdoc.GetElementsByTagName("row");
                            foreach (XmlNode row in rows)
                            {
                                var vals = new List<string>();
                                foreach (XmlNode c in row.ChildNodes)
                                {
                                    if (c.Name != "c") continue;
                                    string tAttr = c.Attributes != null && c.Attributes["t"] != null ? c.Attributes["t"].Value : "";
                                    string vText = null;
                                    foreach (XmlNode child in c.ChildNodes)
                                    {
                                        if (child.Name == "v") { vText = child.InnerText; break; }
                                        if (child.Name == "is") { vText = child.InnerText; break; }
                                    }
                                    if (vText == null) continue;
                                    if (tAttr == "s")
                                    {
                                        int idx;
                                        if (int.TryParse(vText, out idx) && idx >= 0 && idx < sharedStrings.Count)
                                            vals.Add(sharedStrings[idx]);
                                    }
                                    else
                                    {
                                        vals.Add(vText);
                                    }
                                }
                                if (vals.Count > 0) sb.AppendLine(string.Join("\t", vals));
                            }
                        }
                        return sb.ToString().Trim();
                    }
                }
            }
            catch { }
            return "";
        }

        private static bool IsSensitiveFileName(string nameLow)
        {
            if (nameLow == ".env" || nameLow.StartsWith(".env.")) return true;
            if (Regex.IsMatch(nameLow, @"\.(pem|key|p12|pfx|kdbx|crt|jks|keystore|secret|secrets|ovpn)$", RegexOptions.IgnoreCase)) return true;
            if (Regex.IsMatch(nameLow, @"^(id_rsa|id_dsa|id_ed25519|id_ecdsa|\.npmrc|\.pypirc|\.netrc|\.htpasswd|\.git-credentials|\.dockerconfigjson|kubeconfig|credentials?|credentials\.json|auth\.json|auth\.ya?ml|aws_credentials|secrets?|secrets\.ya?ml|passwords?|passwd|chats\.json|config\.json|settings\.json|\.tokens|appsettings\.json|appsettings\..*\.json)$", RegexOptions.IgnoreCase)) return true;
            if (Regex.IsMatch(nameLow, @"token.*\.(json|txt|cfg|ini|ya?ml)$", RegexOptions.IgnoreCase)) return true;
            return false;
        }

        private static int FilePriorityScore(string relPath)
        {
            string low = relPath.ToLowerInvariant();
            string baseName = Path.GetFileName(low);
            if (baseName.StartsWith("readme")) return 100;
            if (baseName == "package.json" || baseName == "cargo.toml" || baseName == "pyproject.toml" || baseName == "go.mod" || baseName == "pom.xml" || baseName == "cmakelists.txt") return 95;
            if (baseName.EndsWith(".sln") || baseName.EndsWith(".csproj")) return 90;
            if (Regex.IsMatch(baseName, @"^(index|main|app|server|program)\.")) return 85;
            if (Regex.IsMatch(baseName, @"\.(ts|tsx|js|jsx|py|cs|go|rs|java|cpp|c|h|hpp|vue|svelte)$")) return 75;
            if (Regex.IsMatch(baseName, @"\.(html|css|sql|json|yaml|yml|toml|ini|md)$")) return 60;
            return 40;
        }

        private sealed class CandidateFile
        {
            public string RelPath;
            public string FullPath;
            public string Ext;
            public long Size;
            public int Score;
        }

        public static Dictionary<string, object> ScanCodeProject(string rootDir, int ctxSize)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            {
                throw new Exception("所选工程目录不存在");
            }
            string resolvedRoot = Path.GetFullPath(rootDir);
            if ((File.GetAttributes(resolvedRoot) & FileAttributes.ReparsePoint) != 0)
            {
                throw new Exception("为保障系统安全，禁止将符号链接或联接点目录作为代码工程扫描");
            }
            string lowRoot = resolvedRoot.ToLowerInvariant();
            if (Regex.IsMatch(resolvedRoot, @"^[a-z]:\\$", RegexOptions.IgnoreCase) ||
                Regex.IsMatch(lowRoot, @"^c:\\(windows|program files|program files \(x86\)|programdata)(\\|$)", RegexOptions.IgnoreCase))
            {
                throw new Exception("为保障系统安全，禁止将磁盘根目录或系统目录作为代码工程扫描");
            }
            string appDataDir = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data")).TrimEnd('\\') + "\\";
            string resolvedRootWithSep = resolvedRoot.TrimEnd('\\') + "\\";
            if (resolvedRootWithSep.StartsWith(appDataDir, StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception("为保障隐私安全，禁止将本应用的数据目录作为代码工程扫描");
            }
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(userProfile))
            {
                string[] sensitiveRelDirs = new[] { ".ssh", ".aws", ".gnupg", ".kube", ".azure", @".config\gcloud" };
                for (int si = 0; si < sensitiveRelDirs.Length; si++)
                {
                    string blocked = Path.GetFullPath(Path.Combine(userProfile, sensitiveRelDirs[si])).TrimEnd('\\') + "\\";
                    if (resolvedRootWithSep.StartsWith(blocked, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new Exception("为保障凭据安全，禁止扫描系统敏感配置目录");
                    }
                }
            }

            string projectName = Path.GetFileName(resolvedRoot.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(projectName)) projectName = resolvedRoot;

            int maxTotalChars = Math.Min(110000, Math.Max(20000, (int)Math.Floor(ctxSize * 1.35)));
            const int maxPerFileChars = 24000;

            var treeLines = new List<string>();
            var candidateFiles = new List<CandidateFile>();
            int totalDiscovered = 0;

            Action<string, int, string> walk = null;
            walk = (dir, depth, relPrefix) =>
            {
                if (depth > 6 || totalDiscovered > 450) return;
                FileSystemInfo[] entries;
                try { entries = new DirectoryInfo(dir).GetFileSystemInfos(); }
                catch { return; }

                Array.Sort(entries, (a, b) =>
                {
                    bool aDir = a is DirectoryInfo;
                    bool bDir = b is DirectoryInfo;
                    if (aDir != bDir) return aDir ? -1 : 1;
                    return string.Compare(a.Name, b.Name, StringComparison.Ordinal);
                });

                foreach (var ent in entries)
                {
                    if (totalDiscovered > 450) break;
                    if (IsReparsePoint(ent)) continue;
                    string nameLow = ent.Name.ToLowerInvariant();
                    if (ent is DirectoryInfo)
                    {
                        if (ProjectIgnoreDirs.Contains(nameLow)) continue;
                        if (treeLines.Count < 180) treeLines.Add(new string(' ', depth * 2) + "📁 " + ent.Name + "/");
                        walk(ent.FullName, depth + 1, string.IsNullOrEmpty(relPrefix) ? ent.Name : relPrefix + "/" + ent.Name);
                    }
                    else
                    {
                        var fi = ent as FileInfo;
                        if (fi == null) continue;
                        string ext = fi.Extension.ToLowerInvariant();
                        if (BinaryExts.Contains(ext) || SkipLockFiles.Contains(nameLow) || IsSensitiveFileName(nameLow) || Regex.IsMatch(nameLow, @"\.min\.(js|css)$", RegexOptions.IgnoreCase))
                            continue;
                        long size;
                        try { size = fi.Length; } catch { continue; }
                        if (size > 512 * 1024) continue;
                        string relPath = string.IsNullOrEmpty(relPrefix) ? ent.Name : relPrefix + "/" + ent.Name;
                        totalDiscovered++;
                        if (treeLines.Count < 180) treeLines.Add(new string(' ', depth * 2) + ent.Name);
                        candidateFiles.Add(new CandidateFile
                        {
                            RelPath = relPath,
                            FullPath = fi.FullName,
                            Ext = string.IsNullOrEmpty(ext) ? "txt" : ext.TrimStart('.'),
                            Size = size,
                            Score = FilePriorityScore(relPath)
                        });
                    }
                }
            };

            walk(resolvedRoot, 0, "");
            candidateFiles.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Size.CompareTo(b.Size);
            });

            string treeText = string.Join("\n", treeLines) + (totalDiscovered > 180 ? string.Format("\n... (共发现 {0} 个可读文件)", totalDiscovered) : "");
            int usedChars = treeText.Length + 400;
            var includedRelPaths = new List<string>();
            var fileBlocks = new List<string>();

            foreach (var cf in candidateFiles)
            {
                if (usedChars >= maxTotalChars) break;
                byte[] buf;
                try { buf = File.ReadAllBytes(cf.FullPath); } catch { continue; }
                string text = DecodeSmartBuffer(buf);
                if (text == null) continue;
                int budgetLeft = maxTotalChars - usedChars;
                int cap = Math.Min(maxPerFileChars, budgetLeft);
                if (cap < 200) break;
                if (text.Length > cap)
                {
                    text = text.Substring(0, cap) + string.Format("\n... [文件过长，已截断，原长 {0} 字节]", buf.Length);
                }
                usedChars += text.Length + cf.RelPath.Length + 40;
                includedRelPaths.Add(cf.RelPath);
                fileBlocks.Add(string.Format("### 文件: {0}\n```{1}\n{2}\n```", cf.RelPath, cf.Ext, text));
            }

            string formattedContext = string.Join("\n", new[]
            {
                string.Format("【代码工程目录: {0} ({1})】", projectName, resolvedRoot),
                string.Format("已读取 {0}/{1} 个源码与配置文件。", includedRelPaths.Count, candidateFiles.Count),
                "\n目录结构:\n```text\n" + treeText + "\n```",
                "\n文件内容:\n" + string.Join("\n\n", fileBlocks)
            });

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "kind", "project" },
                { "name", projectName },
                { "path", resolvedRoot },
                { "totalDiscovered", candidateFiles.Count },
                { "includedCount", includedRelPaths.Count },
                { "includedFiles", includedRelPaths },
                { "treeText", treeText },
                { "text", formattedContext },
                { "estTokens", EstimateTokens(formattedContext) }
            };
        }

        public class GgufModelMeta
        {
            public string Arch = "";
            public string Name = "";
            public int ContextLength = 0;
            public int BlockCount = 0;
            public int ExpertCount = 0;
            public int HeadCount = 0;
            public int HeadCountKv = 0;
            public int KeyLength = 0;
            public int ValueLength = 0;
            public int EmbeddingLength = 0;
            public int FullAttentionInterval = 0;
            public int SlidingWindow = 0;
            public bool IsHybridKv = false;
            public bool HasMtp = false;
            public bool HasThinkingTemplate = false;
            public bool HasReasoningEffort = false;
            public long TotalModelBytes = 0;

            public Dictionary<string, object> ToDictionary()
            {
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "arch", Arch ?? "" },
                    { "name", Name ?? "" },
                    { "contextLength", ContextLength },
                    { "blockCount", BlockCount },
                    { "expertCount", ExpertCount },
                    { "headCount", HeadCount },
                    { "headCountKv", HeadCountKv },
                    { "keyLength", KeyLength },
                    { "valueLength", ValueLength },
                    { "embeddingLength", EmbeddingLength },
                    { "fullAttentionInterval", FullAttentionInterval },
                    { "slidingWindow", SlidingWindow },
                    { "isHybridKv", IsHybridKv },
                    { "hasMtp", HasMtp },
                    { "totalModelBytes", TotalModelBytes },
                    { "totalModelGB", TotalModelBytes > 0 ? Math.Round((TotalModelBytes / 1073741824.0) * 100.0) / 100.0 : 0.0 }
                };
            }
        }

        private static string ReadGgufString(BinaryReader br)
        {
            ulong len = br.ReadUInt64();
            if (len > 4 * 1024 * 1024) throw new InvalidDataException("GGUF string too large");
            byte[] bytes = br.ReadBytes((int)len);
            return Encoding.UTF8.GetString(bytes);
        }

        private static void SkipGgufValue(BinaryReader br, uint valType, int depth = 0)
        {
            if (depth > 8) throw new InvalidDataException("GGUF array nesting too deep");
            switch (valType)
            {
                case 0: case 1: case 7: br.ReadByte(); break;
                case 2: case 3: br.ReadUInt16(); break;
                case 4: case 5: case 6: br.ReadUInt32(); break;
                case 8: ReadGgufString(br); break;
                case 9:
                    uint elemType = br.ReadUInt32();
                    ulong count = br.ReadUInt64();
                    if (count > 2000000) throw new InvalidDataException("GGUF array too large");
                    for (ulong i = 0; i < count; i++) SkipGgufValue(br, elemType, depth + 1);
                    break;
                case 10: case 11: case 12: br.ReadUInt64(); break;
                default: throw new InvalidDataException("Unknown GGUF type " + valType);
            }
        }

        private static long ComputeModelTotalBytes(string modelPath)
        {
            try
            {
                if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath)) return 0;
                string fn = Path.GetFileName(modelPath);
                string dir = Path.GetDirectoryName(modelPath);
                var m = Regex.Match(fn, @"^(.+)-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase);
                if (m.Success && !string.IsNullOrEmpty(dir))
                {
                    string prefix = m.Groups[1].Value;
                    string totalPart = m.Groups[3].Value;
                    long sum = 0;
                    foreach (string f in Directory.GetFiles(dir, prefix + "-*-of-" + totalPart + ".gguf"))
                    {
                        try { sum += new FileInfo(f).Length; } catch { }
                    }
                    if (sum > 0) return sum;
                }
                return new FileInfo(modelPath).Length;
            }
            catch { return 0; }
        }

        public static GgufModelMeta ReadGgufMetadata(string modelPath)
        {
            var meta = new GgufModelMeta();
            meta.TotalModelBytes = ComputeModelTotalBytes(modelPath);
            if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath)) return meta;
            meta.Name = Path.GetFileNameWithoutExtension(modelPath);

            try
            {
                using (var fs = File.OpenRead(modelPath))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length < 24) return meta;
                    string magic = Encoding.ASCII.GetString(br.ReadBytes(4));
                    if (magic != "GGUF") return meta;
                    uint ver = br.ReadUInt32();
                    if (ver < 2 || ver > 4) return meta;
                    br.ReadUInt64(); // nTensors
                    ulong nKv = br.ReadUInt64();
                    if (nKv > 10000) nKv = 10000;

                    for (ulong i = 0; i < nKv; i++)
                    {
                        string k = ReadGgufString(br);
                        uint t = br.ReadUInt32();
                        string kLow = k.ToLowerInvariant();

                        if (kLow.Contains("mtp") || kLow.Contains("nextn"))
                        {
                            meta.HasMtp = true;
                        }
                        if (kLow.Contains(".ssm.") || kLow.Contains("deltanet"))
                        {
                            meta.IsHybridKv = true;
                        }

                        if (kLow == "general.architecture" && t == 8)
                        {
                            meta.Arch = ReadGgufString(br).Trim();
                        }
                        else if (kLow == "general.name" && t == 8)
                        {
                            string nm = ReadGgufString(br).Trim();
                            if (!string.IsNullOrEmpty(nm)) meta.Name = nm;
                        }
                        else if (kLow.EndsWith(".context_length") && (t == 4 || t == 5 || t == 10))
                        {
                            meta.ContextLength = t == 10 ? (int)Math.Min(int.MaxValue, br.ReadUInt64()) : (t == 4 ? (int)br.ReadUInt32() : br.ReadInt32());
                        }
                        else if (kLow.EndsWith(".block_count") && (t == 4 || t == 5))
                        {
                            meta.BlockCount = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                        }
                        else if (kLow.EndsWith(".expert_count") && (t == 4 || t == 5))
                        {
                            meta.ExpertCount = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                        }
                        else if (kLow.EndsWith(".attention.head_count") && (t == 4 || t == 5))
                        {
                            meta.HeadCount = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                        }
                        else if (kLow.EndsWith(".attention.head_count_kv") && (t == 4 || t == 5))
                        {
                            meta.HeadCountKv = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                        }
                        else if (kLow.EndsWith(".attention.key_length") && (t == 4 || t == 5))
                        {
                            meta.KeyLength = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                        }
                        else if (kLow.EndsWith(".attention.value_length") && (t == 4 || t == 5))
                        {
                            meta.ValueLength = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                        }
                        else if (kLow.EndsWith(".embedding_length") && (t == 4 || t == 5))
                        {
                            meta.EmbeddingLength = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                        }
                        else if (kLow.EndsWith(".full_attention_interval") && (t == 4 || t == 5))
                        {
                            int interval = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                            meta.FullAttentionInterval = interval;
                            if (interval > 1) meta.IsHybridKv = true;
                        }
                        else if (kLow.EndsWith(".sliding_window") && (t == 4 || t == 5))
                        {
                            int swa = t == 4 ? (int)br.ReadUInt32() : br.ReadInt32();
                            meta.SlidingWindow = swa;
                            if (swa > 0) meta.IsHybridKv = true;
                        }
                        else if (kLow == "tokenizer.chat_template" && t == 8)
                        {
                            string tpl = ReadGgufString(br);
                            string tplLow = tpl.ToLowerInvariant();
                            meta.HasThinkingTemplate = tplLow.Contains("enable_thinking") || tplLow.Contains("<think>") || tplLow.Contains("thought");
                            meta.HasReasoningEffort = tplLow.Contains("reasoning_effort");
                        }
                        else
                        {
                            SkipGgufValue(br, t);
                        }
                    }
                }
            }
            catch { }

            string archLow = (meta.Arch ?? "").ToLowerInvariant();
            string nameLow = (meta.Name ?? "").ToLowerInvariant();
            if (archLow.Contains("qwen4") || nameLow.Contains("qwen4"))
            {
                meta.HasMtp = true;
            }
            return meta;
        }
    }
}
