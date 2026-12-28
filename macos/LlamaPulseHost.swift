import Cocoa
import WebKit

final class AppDelegate: NSObject, NSApplicationDelegate, WKNavigationDelegate, WKUIDelegate, WKScriptMessageHandler, WKDownloadDelegate {
    private var window: NSWindow!
    private var webView: WKWebView!
    private var backendProcess: Process?
    private var backendStdin: FileHandle?
    private var appPort: Int = 0
    private var authToken: String = ""
    private var isQuitting = false

    func applicationDidFinishLaunching(_ notification: Notification) {
        setupMainMenu()
        startBackendAndLaunchUI()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        isQuitting = true
        stopBackend()
    }

    private func setupMainMenu() {
        let mainMenu = NSMenu()

        // App Menu
        let appMenuItem = NSMenuItem()
        mainMenu.addItem(appMenuItem)
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "关于 LlamaPulse Studio", action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(withTitle: "隐藏 LlamaPulse Studio", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        let hideOthers = appMenu.addItem(withTitle: "隐藏其他", action: #selector(NSApplication.hideOtherApplications(_:)), keyEquivalent: "h")
        hideOthers.keyEquivalentModifierMask = [.command, .option]
        appMenu.addItem(withTitle: "显示全部", action: #selector(NSApplication.unhideAllApplications(_:)), keyEquivalent: "")
        appMenu.addItem(NSMenuItem.separator())
        appMenu.addItem(withTitle: "退出 LlamaPulse Studio", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appMenuItem.submenu = appMenu

        // Edit Menu (required for Cmd+C/V/X/A/Z in WKWebView)
        let editMenuItem = NSMenuItem()
        mainMenu.addItem(editMenuItem)
        let editMenu = NSMenu(title: "编辑")
        editMenu.addItem(withTitle: "撤销", action: Selector(("undo:")), keyEquivalent: "z")
        let redoItem = editMenu.addItem(withTitle: "重做", action: Selector(("redo:")), keyEquivalent: "Z")
        redoItem.keyEquivalentModifierMask = [.command, .shift]
        editMenu.addItem(NSMenuItem.separator())
        editMenu.addItem(withTitle: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "拷贝", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editMenuItem.submenu = editMenu

        // View Menu
        let viewMenuItem = NSMenuItem()
        mainMenu.addItem(viewMenuItem)
        let viewMenu = NSMenu(title: "显示")
        viewMenu.addItem(withTitle: "重新加载界面", action: #selector(reloadPage), keyEquivalent: "r")
        let fsItem = viewMenu.addItem(withTitle: "进入全屏幕", action: #selector(NSWindow.toggleFullScreen(_:)), keyEquivalent: "f")
        fsItem.keyEquivalentModifierMask = [.command, .control]
        viewMenuItem.submenu = viewMenu

        // Window Menu
        let winMenuItem = NSMenuItem()
        mainMenu.addItem(winMenuItem)
        let winMenu = NSMenu(title: "窗口")
        winMenu.addItem(withTitle: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        winMenu.addItem(withTitle: "缩放", action: #selector(NSWindow.performZoom(_:)), keyEquivalent: "")
        winMenuItem.submenu = winMenu

        NSApp.mainMenu = mainMenu
        NSApp.windowsMenu = winMenu
    }

    @objc private func reloadPage() {
        webView?.reload()
    }

    private func showFatalError(_ message: String) {
        let alert = NSAlert()
        alert.messageText = "LlamaPulse Studio 启动失败"
        alert.informativeText = message
        alert.alertStyle = .critical
        alert.addButton(withTitle: "退出")
        alert.runModal()
        NSApp.terminate(nil)
    }

    private func startBackendAndLaunchUI() {
        guard let macOSDir = Bundle.main.executableURL?.deletingLastPathComponent(),
              let resourcesDir = Bundle.main.resourceURL else {
            showFatalError("无法定位应用包目录。")
            return
        }

        let backendExe = macOSDir.appendingPathComponent("llamapulse-backend")
        let publicDir = resourcesDir.appendingPathComponent("public")
        if !FileManager.default.isExecutableFile(atPath: backendExe.path) {
            showFatalError("缺少后端可执行文件：\(backendExe.path)")
            return
        }

        let proc = Process()
        proc.executableURL = backendExe
        proc.arguments = ["--public-dir", publicDir.path]
        let stdinPipe = Pipe()
        let stdoutPipe = Pipe()
        let stderrPipe = Pipe()
        proc.standardInput = stdinPipe
        proc.standardOutput = stdoutPipe
        proc.standardError = stderrPipe

        do {
            try proc.run()
        } catch {
            showFatalError("启动本地后端失败：\(error.localizedDescription)")
            return
        }

        backendProcess = proc
        backendStdin = stdinPipe.fileHandleForWriting

        // Read ready JSON line {"port":..., "token":"..."} on a background queue
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self else { return }
            let handle = stdoutPipe.fileHandleForReading
            var buffer = Data()
            var readyLine: String? = nil
            let deadline = Date().addingTimeInterval(20.0)

            while Date() < deadline {
                let chunk = handle.availableData
                if chunk.isEmpty {
                    if !proc.isRunning { break }
                    Thread.sleep(forTimeInterval: 0.05)
                    continue
                }
                buffer.append(chunk)
                if let nlRange = buffer.firstRange(of: Data([0x0A])) {
                    let lineData = buffer.subdata(in: buffer.startIndex..<nlRange.lowerBound)
                    if let line = String(data: lineData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines),
                       !line.isEmpty {
                        readyLine = line
                        break
                    }
                }
            }

            DispatchQueue.main.async {
                guard let line = readyLine,
                      let data = line.data(using: .utf8),
                      let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                      let port = obj["port"] as? Int,
                      let token = obj["token"] as? String else {
                    let errData = stderrPipe.fileHandleForReading.availableData
                    let errText = String(data: errData, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                    self.showFatalError(errText.isEmpty ? "本地推理后端未能及时就绪。" : errText)
                    return
                }
                self.appPort = port
                self.authToken = token
                self.createMainWindow(port: port, token: token)
            }
        }
    }

    private func createMainWindow(port: Int, token: String) {
        let config = WKWebViewConfiguration()
        config.userContentController.add(self, name: "lpTheme")
        config.preferences.setValue(true, forKey: "developerExtrasEnabled")

        let rect = NSRect(x: 0, y: 0, width: 1360, height: 860)
        window = NSWindow(
            contentRect: rect,
            styleMask: [.titled, .closable, .miniaturizable, .resizable],
            backing: .buffered,
            defer: false
        )
        window.title = "LlamaPulse Studio"
        window.minSize = NSSize(width: 960, height: 640)
        window.center()

        webView = WKWebView(frame: rect, configuration: config)
        webView.navigationDelegate = self
        webView.uiDelegate = self
        webView.autoresizingMask = [.width, .height]
        window.contentView = webView

        if let url = URL(string: "http://127.0.0.1:\(port)/auth?token=\(token)") {
            webView.load(URLRequest(url: url))
        }

        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    private func stopBackend() {
        if let stdin = backendStdin {
            try? stdin.close()
            backendStdin = nil
        }
        guard let proc = backendProcess else { return }
        backendProcess = nil
        if proc.isRunning {
            let deadline = Date().addingTimeInterval(3.0)
            while proc.isRunning && Date() < deadline {
                Thread.sleep(forTimeInterval: 0.05)
            }
            if proc.isRunning {
                proc.terminate()
            }
        }
    }

    // MARK: - WKScriptMessageHandler (Theme sync)
    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.frameInfo.isMainFrame else { return }
        guard message.name == "lpTheme", let body = message.body as? [String: Any] else { return }
        if let isDark = body["isDark"] as? Bool {
            DispatchQueue.main.async { [weak self] in
                self?.window?.appearance = NSAppearance(named: isDark ? .darkAqua : .aqua)
            }
        }
    }

    // MARK: - WKUIDelegate
    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping ([URL]?) -> Void) {
        let panel = NSOpenPanel()
        panel.allowsMultipleSelection = parameters.allowsMultipleSelection
        panel.canChooseDirectories = parameters.allowsDirectories
        panel.canChooseFiles = true
        panel.beginSheetModal(for: window) { response in
            if response == .OK {
                completionHandler(panel.urls)
            } else {
                completionHandler(nil)
            }
        }
    }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration, for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        if let url = navigationAction.request.url {
            let scheme = url.scheme?.lowercased() ?? ""
            if scheme == "http" || scheme == "https" {
                NSWorkspace.shared.open(url)
            }
        }
        return nil
    }

    // MARK: - WKNavigationDelegate
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        guard let url = navigationAction.request.url else {
            decisionHandler(.cancel)
            return
        }
        if navigationAction.shouldPerformDownload {
            decisionHandler(.download)
            return
        }
        let scheme = url.scheme?.lowercased() ?? ""
        if scheme == "blob" || scheme == "data" || scheme == "about" {
            decisionHandler(.allow)
            return
        }
        if (scheme == "http" || scheme == "https"),
           let host = url.host?.lowercased(),
           (host == "127.0.0.1" || host == "localhost"),
           url.port == appPort {
            decisionHandler(.allow)
            return
        }
        if scheme == "http" || scheme == "https" {
            if navigationAction.navigationType == .linkActivated &&
               (navigationAction.targetFrame == nil || navigationAction.targetFrame?.isMainFrame == true) {
                NSWorkspace.shared.open(url)
            }
        }
        decisionHandler(.cancel)
    }

    func webView(_ webView: WKWebView, decidePolicyFor navigationResponse: WKNavigationResponse, decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        if !navigationResponse.canShowMIMEType {
            decisionHandler(.download)
            return
        }
        decisionHandler(.allow)
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        download.delegate = self
    }

    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) {
        download.delegate = self
    }

    // MARK: - WKDownloadDelegate
    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse, suggestedFilename: String, completionHandler: @escaping (URL?) -> Void) {
        let fm = FileManager.default
        let downloadsDir = fm.urls(for: .downloadsDirectory, in: .userDomainMask).first ?? URL(fileURLWithPath: NSTemporaryDirectory())
        let safeName = URL(fileURLWithPath: suggestedFilename).lastPathComponent
        let cleanName = safeName.isEmpty ? "download" : safeName
        var dest = downloadsDir.appendingPathComponent(cleanName)
        let ext = dest.pathExtension
        let stem = dest.deletingPathExtension().lastPathComponent
        var idx = 1
        while fm.fileExists(atPath: dest.path) {
            let nextName = ext.isEmpty ? "\(stem) (\(idx))" : "\(stem) (\(idx)).\(ext)"
            dest = downloadsDir.appendingPathComponent(nextName)
            idx += 1
        }
        completionHandler(dest)
    }

    func downloadDidFinish(_ download: WKDownload) {
        // Optional: no-op; WKDownload handles saving into ~/Downloads cleanly
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        let alert = NSAlert()
        alert.messageText = "下载失败"
        alert.informativeText = error.localizedDescription
        alert.alertStyle = .warning
        alert.addButton(withTitle: "确定")
        alert.runModal()
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)
let delegate = AppDelegate()
app.delegate = delegate
app.run()
