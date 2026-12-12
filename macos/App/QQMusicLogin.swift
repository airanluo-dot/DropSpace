import AppKit
import SwiftUI
import WebKit
import DropSpaceCore
import DropSpaceInfrastructure
import DropSpacePlatform

struct QQMusicAccountCard: View {
    let model: WorkspaceModel
    let service: NativeLyricsService
    var body: some View {
        SettingsGroup(model.ui("QqMusicLoginTitle")) {
            Text(model.ui(service.qqChecking ? "QqMusicChecking" : stateKey))
                .foregroundStyle(.secondary).accessibilityIdentifier("qq-music-state")
            if let notice = service.qqNoticeKey, notice != stateKey {
                Text(model.ui(notice)).foregroundStyle(.orange)
            }
            ViewThatFits(in: .horizontal) {
                HStack { accountActions }.fixedSize(horizontal: true, vertical: false)
                VStack(alignment: .leading) { accountActions }
            }.disabled(service.qqChecking || model.musicRestart.isRetiring)
        }.task { await service.loadQQMusicStatus() }
    }
    @ViewBuilder private var accountActions: some View {
        let saved = service.qqStatus?.hasSavedSession == true
        if service.qqStatus?.state != .connected && service.qqStatus?.state != .saved {
            Button(model.ui(saved ? "QqMusicSignInAgain" : "QqMusicSignIn"), systemImage: "person.crop.circle") { model.qqMusicLogin.open(model) }
                .accessibilityIdentifier("QqMusicSignIn")
        }
        if saved {
            if service.qqStatus?.state == .rejected || service.qqNoticeKey == "QqMusicCheckFailed" {
                Button(model.ui("QqMusicCheck"), systemImage: "arrow.clockwise") { Task { await service.verifyQQMusic() } }
            }
            Button(model.ui("QqMusicSignOut"), systemImage: "rectangle.portrait.and.arrow.right") {
                model.qqMusicLogin.close()
                Task { await service.signOutQQMusic() }
            }.accessibilityIdentifier("QqMusicSignOut")
        }
    }
    private var stateKey: String {
        switch service.qqStatus?.state {
        case .connected: "QqMusicStateConnected"
        case .expired: "QqMusicStateExpired"
        case .rejected: "QqMusicStateRejected"
        case .saved: "QqMusicStateSaved"
        case .signedOut: "QqMusicStateSignedOut"
        case .storageError: "QqMusicStateStorageError"
        case nil: "QqMusicChecking"
        }
    }
}

/// WebKit presents only the site's own account flow. The rest of the window
/// is native and both the Music card and local Agent open this same owner.
@MainActor final class QQMusicLoginWindow: NSObject, NSWindowDelegate {
    private var window: NSWindow?
    private var flow: QQMusicLoginFlow?
    func open(_ model: WorkspaceModel) {
        guard !model.isQuitting, let service = model.lyrics else { return }
        if window == nil {
            let flow = QQMusicLoginFlow()
            let panel = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 960, height: 680),
                                 styleMask: [.titled, .closable, .resizable, .miniaturizable], backing: .buffered, defer: true)
            panel.identifier = .init("qq-music-login")
            panel.title = model.ui("QqMusicLoginTitle")
            panel.isReleasedWhenClosed = false
            panel.delegate = self
            panel.contentView = NSHostingView(rootView: QQMusicLoginView(model: model, service: service, flow: flow))
            panel.contentMinSize = .init(width: 600, height: 460)
            panel.center()
            self.flow = flow
            window = panel
            flow.start()
        }
        NSApp.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
    }
    func close() { window?.close() }
    func windowShouldClose(_ sender: NSWindow) -> Bool { flow?.saving != true }
    func windowWillClose(_ notification: Notification) {
        flow?.stop()
        window?.contentView = nil
        flow = nil; window = nil
    }
}
private struct QQMusicLoginView: View {
    let model: WorkspaceModel
    let service: NativeLyricsService
    let flow: QQMusicLoginFlow
    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(model.ui("QqMusicLoginHelp")).font(.headline)
            LoginBrowser(webView: flow.webView)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .clipShape(RoundedRectangle(cornerRadius: 8))
            ViewThatFits(in: .horizontal) {
                HStack { status.fixedSize(horizontal: true, vertical: false); Spacer(); loginActions.fixedSize() }
                VStack(alignment: .leading, spacing: 8) {
                    status
                    HStack { Spacer(); loginActions }
                }
            }
        }.padding(16)
    }
    private var status: some View {
        HStack {
            if flow.saving { ProgressView().controlSize(.small) }
            Text(model.ui(flow.saving ? "QqMusicChecking" : flow.statusKey)).foregroundStyle(.secondary)
        }
    }
    private var loginActions: some View {
        HStack {
            if flow.canRetry {
                Button(model.ui("QqMusicCheck"), systemImage: "arrow.clockwise") { flow.start() }
            }
            Button(model.ui("QqMusicCloseLogin"), systemImage: "xmark") { model.qqMusicLogin.close() }
                .keyboardShortcut(.cancelAction).disabled(flow.saving)
            Button(model.ui("QqMusicUseLogin"), systemImage: "checkmark") { flow.save(service) { model.qqMusicLogin.close() } }
                .buttonStyle(.borderedProminent).accessibilityIdentifier("QqMusicUseLogin")
                .disabled(!flow.ready || flow.saving || service.qqChecking || model.musicRestart.isRetiring)
        }
    }
    private struct LoginBrowser: NSViewRepresentable {
        let webView: WKWebView
        func makeNSView(context: Context) -> WKWebView { webView }
        func updateNSView(_ nsView: WKWebView, context: Context) {}
    }
}

@MainActor @Observable private final class QQMusicLoginFlow: NSObject, WKNavigationDelegate, WKUIDelegate, WKHTTPCookieStoreObserver {
    let webView: WKWebView
    private(set) var statusKey = "QqMusicOpening"
    private(set) var ready = false
    private(set) var saving = false
    private var closed = false
    private var operation: Task<Void, Never>?
    var canRetry: Bool { statusKey == "QqMusicPageFailed" || statusKey == "QqMusicNavigationBlocked" }
    private var store: WKHTTPCookieStore { webView.configuration.websiteDataStore.httpCookieStore }

    override init() {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.mediaTypesRequiringUserActionForPlayback = .all
        configuration.preferences.javaScriptCanOpenWindowsAutomatically = false
        webView = WKWebView(frame: .zero, configuration: configuration)
        super.init()
        webView.navigationDelegate = self
        webView.uiDelegate = self
        store.add(self)
    }
    func start() {
        statusKey = "QqMusicOpening"
        webView.load(URLRequest(url: URL(string: "https://y.qq.com/n/ryqq_v2/search?w=Happier")!))
    }
    func stop() {
        closed = true
        operation?.cancel(); operation = nil
        store.remove(self)
        webView.navigationDelegate = nil; webView.uiDelegate = nil
        webView.stopLoading()
    }
    func save(_ service: NativeLyricsService, completed: @escaping @MainActor () -> Void) {
        guard !saving, ready, !closed else { return }
        saving = true
        operation = Task { [weak self] in
            guard let self else { return }
            defer { saving = false; operation = nil }
            let proposed = QQMusicCookiePolicy.loginSession(await store.allCookies())
            guard !closed, !Task.isCancelled else { return }
            guard QQMusicCookiePolicy.usable(proposed) else { ready = false; statusKey = "QqMusicLoginMissing"; return }
            if await service.saveQQMusic(proposed) {
                if !closed { completed() }
            } else { statusKey = "QqMusicSaveFailed" }
        }
    }
    func cookiesDidChange(in cookieStore: WKHTTPCookieStore) {
        cookieStore.getAllCookies { [weak self] cookies in
            guard let self, !closed, !saving else { return }
            ready = QQMusicCookiePolicy.usable(QQMusicCookiePolicy.loginSession(cookies))
            if ready || !canRetry { statusKey = ready ? "QqMusicLoginReady" : "QqMusicCompleteLogin" }
        }
    }
    private static func trusted(_ url: URL?) -> Bool {
        guard let url, url.scheme == "https", url.port == nil || url.port == 443, url.user == nil, url.password == nil else { return false }
        return ["y.qq.com", "graph.qq.com", "xui.ptlogin2.qq.com", "ui.ptlogin2.qq.com", "ssl.ptlogin2.qq.com",
                "ptlogin2.qq.com", "open.weixin.qq.com"].contains(url.host?.lowercased() ?? "")
    }
    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction) async -> WKNavigationActionPolicy {
        guard !closed, !action.shouldPerformDownload else { return .cancel }
        if action.targetFrame?.isMainFrame == false {
            // The official site embeds its own QR/CAPTCHA frames.
            return ["https", "about"].contains(action.request.url?.scheme ?? "") ? .allow : .cancel
        }
        guard Self.trusted(action.request.url) else { statusKey = "QqMusicNavigationBlocked"; return .cancel }
        return .allow
    }
    func webView(_ webView: WKWebView, decidePolicyFor response: WKNavigationResponse) async -> WKNavigationResponsePolicy {
        guard response.canShowMIMEType, !response.isForMainFrame || Self.trusted(response.response.url) else { return .cancel }
        return .allow
    }
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for action: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        if Self.trusted(action.request.url) { webView.load(action.request) }
        else { statusKey = "QqMusicNavigationBlocked" }
        return nil
    }
    func webView(_ webView: WKWebView, decideMediaCapturePermissionsFor origin: WKSecurityOrigin,
                 initiatedBy frame: WKFrameInfo, type: WKMediaCaptureType) async -> WKPermissionDecision { .deny }
    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters,
                 initiatedByFrame frame: WKFrameInfo) async -> [URL]? { nil }
    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) { cookiesDidChange(in: store) }
    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: any Error) { failed(error) }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: any Error) { failed(error) }
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { statusKey = "QqMusicPageFailed" }
    private func failed(_ error: any Error) {
        if !ready, (error as NSError).code != NSURLErrorCancelled { statusKey = "QqMusicPageFailed" }
    }
}
