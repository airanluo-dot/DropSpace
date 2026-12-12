import AppKit
import SwiftUI
import QuickLookThumbnailing
import UniformTypeIdentifiers
import DropSpaceCore
import DropSpacePlatform

struct WorkspaceNavigation: View {
    let model: WorkspaceModel
    @State private var expanded = false
    private struct Destination: Identifiable {
        let id: String
        let title: String
        let symbol: String
        let identifier: String
        let select: @MainActor () -> Void
    }

    private var destinations: [Destination] {
        func destination(_ id: String, _ key: String, _ symbol: String) -> Destination {
            Destination(id: id, title: model.ui(key), symbol: symbol, identifier: "navigation-" + id) {
                model.section = id
            }
        }
        var pages = [
            destination("space", "NavSpace.Content", "tray"),
            destination("clipboard", "NavClipboard.Content", "clipboard"),
            destination("pinned", "NavPinned.Content", "pin")
        ]
        if model.settings.recentFiles.hasEnabledFolders || !model.islandRecent.isEmpty || model.section == "recent" {
            pages.append(destination("recent", "ItemSourceRecent", "clock"))
        }
        pages.append(destination("music", "NavMusic.Content", "music.note"))
        for snapshot in model.modules?.active ?? [] {
            guard let manifest = snapshot.manifest else { continue }
            let symbol = manifest.ui.icon == "Document" ? "doc" : manifest.ui.icon == "Tools" ? "gearshape" : "puzzlepiece.extension"
            for page in manifest.ui.pages {
                let title = ModuleContract.text(manifest, page.title, language: model.ui.language)
                pages.append(Destination(id: "module:" + manifest.id + "/" + page.id, title: title, symbol: symbol,
                                         identifier: "navigation-module-" + manifest.id + "-" + page.id) {
                    model.selectModule(manifest, page: page)
                })
            }
        }
        return pages
    }

    private var sidebar: some View {
        let links = destinations
        let selection = controlBinding(get: { Optional(model.section) }, set: { id in
            guard let id, id != model.section else { return }
            links.first { $0.id == id }?.select()
        })
        return List(links, selection: selection) { link in
            Label(link.title, systemImage: link.symbol)
                .labelStyle(NavigationLabel(expanded: expanded))
                .frame(maxWidth: .infinity, alignment: expanded ? .leading : .center)
                .help(link.title).accessibilityLabel(link.title).accessibilityIdentifier(link.identifier)
                .listRowInsets(EdgeInsets(top: 4, leading: 4, bottom: 4, trailing: 4))
        }
        .environment(\.defaultMinListRowHeight, 36)
        .listStyle(.sidebar).scrollContentBackground(.hidden).scrollIndicators(.hidden)
    }

    var body: some View {
        VStack(alignment: expanded ? .leading : .center, spacing: 4) {
            Button(model.ui("Mac.Workspace.ToggleNav"), systemImage: "sidebar.left") { expanded.toggle() }
                .labelStyle(.iconOnly).controlSize(.large).help(model.ui("Mac.Workspace.ToggleNav"))
                .padding(.horizontal, 8).frame(height: 36)
            sidebar
            // Hosts remain mounted while switching between item pages, music,
            // modules and settings. This preserves in-flight sheets and popovers.
            if let shares = model.shares {
                NearbySharesButton(shares: shares, model: model)
                    .modifier(NavigationHost(expanded: expanded, active: model.settings.enableNearbySharing ||
                            shares.showsPanel || !shares.items.isEmpty, label: model.ui("ManageNearbyLinksLabel.Text")))
            }
            if let shares = model.internetShares {
                InternetSharesButton(shares: shares, model: model)
                    .modifier(NavigationHost(expanded: expanded, active: model.settings.enableInternetSharing ||
                            shares.showsPanel || !shares.records.isEmpty, label: model.ui("Mac.InternetManage")))
            }
            if let devices = model.devices {
                FileTransfersButton(devices: devices, ui: model.ui)
                    .modifier(NavigationHost(expanded: expanded, active: model.settings.enableDeviceHandoff ||
                           devices.fileTransfers.showsPanel || !devices.fileTransfers.entries.isEmpty ||
                           devices.activeReceives > 0, label: model.ui("FileTransfersTitle")))
                    .overlay(alignment: .topTrailing) {
                        let count = devices.activeReceives + devices.fileTransfers.activeCount
                        if count > 0 {
                            Text(String(count)).font(.caption2.weight(.medium)).monospacedDigit().foregroundStyle(.white)
                                .frame(minWidth: 16, minHeight: 16).background(.tint, in: Capsule()).allowsHitTesting(false)
                        }
                    }
            }
            Button(model.ui("NavSettings.Content"), systemImage: "gearshape") { model.openSettings?() }
                .labelStyle(NavigationLabel(expanded: expanded))
                .help(model.ui("NavSettings.Content")).accessibilityIdentifier("navigation-settings")
                .padding(.horizontal, 8).frame(height: 36)
        }.buttonStyle(.borderless).padding(.vertical, 4).frame(width: expanded ? 240 : 56).background(.bar)
    }
}

private struct NavigationLabel: LabelStyle {
    let expanded: Bool
    func makeBody(configuration: Configuration) -> some View {
        if expanded { Label(configuration).labelStyle(.titleAndIcon).lineLimit(1) }
        else { Label(configuration).labelStyle(.iconOnly) }
    }
}

private struct NavigationHost: ViewModifier {
    let expanded: Bool
    let active: Bool
    let label: String
    func body(content: Content) -> some View {
        content
            .labelStyle(NavigationLabel(expanded: expanded))
            .padding(.horizontal, 8)
            .frame(height: active ? 36 : 0)
            .clipped().opacity(active ? 1 : 0)
            .accessibilityHidden(!active).allowsHitTesting(active).disabled(!active)
            .help(label)
    }
}

struct WorkspaceHeader: View {
    @Bindable var model: WorkspaceModel
    @Binding var requestSearchFocus: Bool
    let availableWidth: CGFloat
    private var title: some View {
        let page = model.section.capitalized
        return VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 10) {
                Text(model.ui(page == "Recent" ? "ItemSourceRecent" : "PageTitle" + page)).font(.system(size: 28, weight: .semibold))
                if model.isItemSection {
                    Text(model.ui("ItemCount", String(model.items.count)) + (model.hasMoreItems ? "+" : "")).foregroundStyle(.secondary)
                }
            }
            Text(model.ui(page == "Recent" ? "Mac.Workspace.RecentDescription" : "PageDescription" + page))
                .foregroundStyle(.secondary).frame(maxWidth: 520, alignment: .leading)
        }.frame(maxWidth: .infinity, alignment: .leading)
    }

    private var search: some View {
        WorkspaceSearchField(model: model, requestFocus: $requestSearchFocus)
            .fixedSize(horizontal: false, vertical: true)
            .accessibilityIdentifier("workspace-search")
    }

    private var add: some View {
        Menu(model.ui("AddButton.Content"), systemImage: "plus") {
            Button(model.ui("AddFilesMenuItem.Text"), systemImage: "doc.badge.plus") { model.chooseFiles() }
            Button(model.ui("AddFolderMenuItem.Text"), systemImage: "folder.badge.plus") { model.chooseFiles(foldersOnly: true) }
            Button(model.ui("AddTextUrlMenuItem.Text"), systemImage: "text.badge.plus") { model.showsTextIntake = true }
        }.fixedSize().controlSize(.large).accessibilityIdentifier("workspace-add")
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            if availableWidth >= 720 {
                HStack(alignment: .top, spacing: 16) {
                    title
                    if model.isItemSection {
                        search.frame(width: min(320, availableWidth * 0.32))
                        add
                    }
                }
            } else {
                title
                if model.isItemSection { HStack(spacing: 20) { search; add } }
            }
            if model.section == "clipboard", let clipboard = model.clipboard {
                ClipboardStatus(model: model, clipboard: clipboard)
            }
        }.padding(.horizontal, 28).padding(.top, 20).padding(.bottom, 14)
    }
}

private struct ClipboardStatus: View {
    let model: WorkspaceModel
    let clipboard: ClipboardCapture
    var body: some View {
        let paused = clipboard.isPaused
        return HStack(spacing: 10) {
            if !paused && clipboard.accessDenied {
                Label(model.ui("Mac.Workspace.ClipboardDenied"), systemImage: "exclamationmark.triangle")
                    .foregroundStyle(.orange)
                Button(model.ui("Mac.Workspace.Retry"), systemImage: "arrow.clockwise") {
                    Task { do { try await clipboard.retryAccess() } catch { model.error = error.localizedDescription } }
                }
            } else {
                Label(paused ? model.ui("ClipboardPausedStatus") : model.ui("ClipboardRecording", String(clipboard.recordedCount)),
                      systemImage: paused ? "pause.circle" : "record.circle")
                    .foregroundStyle(paused ? Color.secondary : Color.accentColor)
            }
            Spacer(minLength: 0)
            Button(model.ui(paused ? "ClipboardIslandResume" : "ClipboardIslandPause"), systemImage: paused ? "play" : "pause") {
                model.update { $0.clipboardPaused = !paused }
            }.disabled(model.savingSettings).accessibilityIdentifier("workspace-clipboard-toggle")
        }.font(.callout).controlSize(.small)
    }
}

struct ItemThumbnail: View {
    let item: DropItem
    let model: WorkspaceModel
    let side: CGFloat
    @State private var thumbnail: NSImage?
    var body: some View {
        Group {
            if item.kind == .color, let text = item.text, let color = Color(workspaceValue: text) {
                RoundedRectangle(cornerRadius: 8).fill(color)
                    .overlay(RoundedRectangle(cornerRadius: 8).stroke(.quaternary))
            } else if let thumbnail { Image(nsImage: thumbnail).resizable().scaledToFit().padding(2) }
            else { Image(systemName: item.kind.symbol).font(.system(size: 22)) }
        }.frame(width: side, height: side).background(.quaternary, in: RoundedRectangle(cornerRadius: 8)).accessibilityHidden(true)
            .task(id: "\(item.id)-\(item.revision)") {
                thumbnail = nil
                guard item.status != .processing, item.file != nil || item.payloadPath != nil else { return }
                do {
                    let url = try await model.checkedContentURL(item)
                    try Task.checkCancellation()
                    // At row size a rendered text page is usually an empty
                    // white rectangle. Keep Finder's type icon for documents.
                    let type = UTType(filenameExtension: url.pathExtension)
                    guard item.kind == .image || type?.conforms(to: .image) == true ||
                            type?.conforms(to: .movie) == true || type?.conforms(to: .pdf) == true else {
                        thumbnail = NSWorkspace.shared.icon(for: item.kind == .folder ? .folder : (type ?? .data))
                        return
                    }
                    thumbnail = NSWorkspace.shared.icon(for: type ?? .image)
                    let job = ThumbnailJob(url: url, side: side)
                    let result = try await withTaskCancellationHandler {
                        try await job.generate()
                    } onCancel: { Task { @MainActor in job.cancel() } }
                    try Task.checkCancellation(); thumbnail = result.nsImage
                } catch { /* The truthful file-type icon survives unsupported previews. */ }
            }
    }
}
extension ItemKind {
    var labelResource: String { "ItemKind" + String(describing: self).prefix(1).uppercased() + String(describing: self).dropFirst() }
    var symbol: String { switch self { case .folder: "folder"; case .file: "doc"; case .image: "photo"; case .url: "link"; case .color: "paintpalette"; case .code: "curlybraces"; default: "text.alignleft" } }
}

// The generator's Objective-C request is not Sendable. Creation, cancellation,
// and delivery all belong to this one main-actor presentation.
@MainActor private final class ThumbnailJob {
    private let request: QLThumbnailGenerator.Request
    init(url: URL, side: CGFloat) {
        request = QLThumbnailGenerator.Request(fileAt: url, size: .init(width: side, height: side),
                                               scale: NSScreen.main?.backingScaleFactor ?? 2, representationTypes: .all)
    }
    func generate() async throws -> QLThumbnailRepresentation {
        try await QLThumbnailGenerator.shared.generateBestRepresentation(for: request)
    }
    func cancel() { QLThumbnailGenerator.shared.cancel(request) }
}

private extension Color {
    init?(workspaceValue: String) {
        let value = workspaceValue.trimmingCharacters(in: .whitespacesAndNewlines)
        if value.hasPrefix("#") {
            var digits = String(value.dropFirst())
            if digits.count == 3 { digits = digits.map { String(repeating: $0, count: 2) }.joined() }
            guard [6, 8].contains(digits.count), let number = UInt32(digits, radix: 16) else { return nil }
            let hasAlpha = digits.count == 8
            let rgb = hasAlpha ? number >> 8 : number
            self.init(.sRGB, red: Double((rgb >> 16) & 255) / 255, green: Double((rgb >> 8) & 255) / 255,
                      blue: Double(rgb & 255) / 255, opacity: hasAlpha ? Double(number & 255) / 255 : 1)
        } else {
            guard let opening = value.firstIndex(of: "("), value.hasSuffix(")") else { return nil }
            let components = value[value.index(after: opening)...].dropLast().split(separator: ",")
                .compactMap { Double($0.trimmingCharacters(in: .whitespaces)) }
            guard components.count == 3 || components.count == 4 else { return nil }
            self.init(.sRGB, red: components[0] / 255, green: components[1] / 255, blue: components[2] / 255,
                      opacity: components.count == 4 ? components[3] : 1)
        }
    }
}
