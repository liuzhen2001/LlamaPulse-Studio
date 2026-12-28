using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace LlamaPulseNative
{
    internal static class MacProgram
    {
        private static int FindAvailablePort(int startPort)
        {
            for (int port = startPort; port < startPort + 100; port++)
            {
                TcpListener tcp = null;
                try
                {
                    tcp = new TcpListener(IPAddress.Loopback, port);
                    tcp.Start();
                    tcp.Stop();
                    return port;
                }
                catch
                {
                    try { if (tcp != null) tcp.Stop(); } catch { }
                }
            }
            return startPort;
        }

        private static string GenerateAuthToken()
        {
            byte[] buf = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(buf);
            }
            return BitConverter.ToString(buf).Replace("-", "").ToLowerInvariant();
        }

        private static string PickFolderMacOS(bool isProject, string initialDir)
        {
            // Keep AppleScript static to avoid injecting untrusted path text into script code
            string prompt = isProject
                ? "choose folder with prompt \"选择要添加到对话的代码工程或文件夹\""
                : "choose folder with prompt \"选择存放 GGUF 模型的根目录\"";
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "/usr/bin/osascript",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-e");
                psi.ArgumentList.Add("POSIX path of (" + prompt + ")");
                using (var p = Process.Start(psi))
                {
                    if (p == null) return "";
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(120000);
                    if (p.ExitCode != 0) return "";
                    return (output ?? "").Trim().TrimEnd('/');
                }
            }
            catch
            {
                return "";
            }
        }

        public static int Main(string[] args)
        {
            string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string publicDirOverride = null;
            int requestedPort = 0;
            bool standalone = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--public-dir" && i + 1 < args.Length)
                {
                    publicDirOverride = args[++i];
                }
                else if (a == "--port" && i + 1 < args.Length)
                {
                    int.TryParse(args[++i], out requestedPort);
                }
                else if (a == "--standalone")
                {
                    standalone = true;
                }
            }

            if (string.IsNullOrEmpty(publicDirOverride))
            {
                string siblingPub = Path.Combine(appDir, "public");
                if (Directory.Exists(siblingPub)) publicDirOverride = siblingPub;
            }

            int appPort = requestedPort > 0 ? requestedPort : FindAvailablePort(17880);
            string authToken = GenerateAuthToken();

            var jobManager = new JobObjectManager();
            var store = new AppStore(appDir);
            var exitEvent = new ManualResetEventSlim(false);
            int cleaned = 0;

            BackendServer server = null;
            Action cleanup = () =>
            {
                if (Interlocked.Exchange(ref cleaned, 1) != 0) return;
                try
                {
                    if (server != null)
                    {
                        try { server.Engine.ForceStopSync("exit"); } catch { }
                        try { server.Dispose(); } catch { }
                    }
                }
                catch { }
                try { jobManager.Dispose(); } catch { }
                exitEvent.Set();
            };

            AppDomain.CurrentDomain.ProcessExit += (s, e) => cleanup();
            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                cleanup();
            };

            try
            {
                server = new BackendServer(
                    appDir,
                    appPort,
                    authToken,
                    store,
                    jobManager,
                    () => cleanup(),
                    PickFolderMacOS,
                    publicDirOverride
                );
                server.Start();

                string readyJson = "{\"port\":" + appPort + ",\"token\":\"" + authToken + "\"}";
                Console.Out.WriteLine(readyJson);
                Console.Out.Flush();

                if (standalone)
                {
                    exitEvent.Wait();
                }
                else
                {
                    // When hosted by the Swift WKWebView app, closing stdin signals clean shutdown
                    var stdinThread = new Thread(() =>
                    {
                        try
                        {
                            while (Console.In.ReadLine() != null) { }
                        }
                        catch { }
                        cleanup();
                    });
                    stdinThread.IsBackground = true;
                    stdinThread.Start();
                    exitEvent.Wait();
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[LlamaPulse] Backend fatal error: " + ex.Message);
                cleanup();
                return 1;
            }
        }
    }
}
