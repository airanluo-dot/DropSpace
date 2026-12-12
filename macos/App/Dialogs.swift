import SwiftUI
import AppKit
import DropSpaceCore
import DropSpacePlatform

struct TextIntakeView: View {
    let model: WorkspaceModel
    @Environment(\.dismiss) private var dismiss
    @State private var text = ""
    @FocusState private var focused: Bool
    var body: some View {
        let limit = model.settings.maxTextCharacters
        let overLimit = text.utf16.count > limit
        VStack(alignment: .leading, spacing: 16) {
            Text(model.ui("AddTextUrlTitle")).font(.title2)
            TextEditor(text: $text).font(.body).border(.quaternary).frame(minHeight: 220)
                .overlay(alignment: .topLeading) {
                    if text.isEmpty {
                        Text(model.ui("AddTextUrlPlaceholder")).foregroundStyle(.tertiary).padding(6).allowsHitTesting(false)
                    }
                }
                .focused($focused).onAppear { focused = true }
                .accessibilityLabel(model.ui("AddTextUrlPlaceholder")).accessibilityIdentifier("workspace-text-intake")
            HStack {
                Text(String(text.utf16.count) + " / " + String(limit)).font(.caption).monospacedDigit()
                    .foregroundStyle(overLimit ? Color.red : Color.secondary)
                Spacer()
                Button(model.ui("CommonCancel")) { dismiss() }.keyboardShortcut(.cancelAction)
                Button(model.ui("AddTextUrlConfirm")) { model.addText(text); dismiss() }
                    .keyboardShortcut(.defaultAction).disabled(overLimit || text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }.padding(24).frame(width: 560)
    }
}
struct OnboardingView: View {
    let model: WorkspaceModel
    @State private var clipboard = false
    @State private var login = false
    @State private var saving = false
    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            Label(model.ui("FirstRunPrivacyTitle"), systemImage: "lock.shield").font(.title2.bold())
            Text(model.ui("Mac.FirstRun.Privacy")).fixedSize(horizontal: false, vertical: true)
            VStack(alignment: .leading, spacing: 12) {
                Toggle(model.ui("FirstRunClipboardChoice"), isOn: $clipboard)
                    .accessibilityIdentifier("first-run-clipboard")
                Toggle(model.ui("Mac.StartAtLogin"), isOn: $login)
                    .accessibilityIdentifier("first-run-login")
            }.toggleStyle(.checkbox)
            SettingsError(model: model).font(.callout)
            HStack {
                Button(model.ui("FirstRunSkip")) { save(false) }.keyboardShortcut(.cancelAction)
                    .accessibilityIdentifier("first-run-skip")
                Spacer()
                Button(model.ui("FirstRunContinue")) { save(true) }.keyboardShortcut(.defaultAction)
                    .accessibilityIdentifier("first-run-continue")
            }
        }.padding(26).frame(minWidth: 520, idealWidth: 550)
            .disabled(saving)
    }
    private func save(_ enabled: Bool) {
        saving = true
        let operation = model.update {
            $0.clipboardPaused = !(enabled && clipboard)
            $0.startAtLogin = enabled && login
            $0.privacyChoicesCompleted = true
        }
        Task { await operation.value; saving = false }
    }
}
struct ImageTransformView: View {
    let model: WorkspaceModel
    let request: NativeImageExport.Request
    @State private var folderPanel: NSOpenPanel?
    private var owner: NativeImageExport { model.imageExport }
    var body: some View {
        @Bindable var owner = model.imageExport
        VStack(alignment: .leading, spacing: 16) {
            Text(model.ui(request.action.labelResource)).font(.title2)
            Text(model.ui("QuickActionParametersDescription")).foregroundStyle(.secondary)
            Form {
                LabeledContent(model.ui("QuickActionDestination")) {
                    VStack(alignment: .leading, spacing: 8) {
                        Text(owner.destination?.path ?? model.ui("QuickActionDefaultDestination")).textSelection(.enabled)
                            .accessibilityIdentifier("image-export-destination")
                        Button(model.ui("QuickActionChooseFolder"), systemImage: "folder", action: chooseFolder)
                            .accessibilityIdentifier("image-export-choose-folder")
                    }
                }
                Picker(model.ui("QuickActionOutputFormat"), selection: $owner.format) {
                    Text(model.ui("QuickActionFormatPng")).tag("png")
                    Text(model.ui("QuickActionFormatJpeg")).tag("jpeg")
                    Text(model.ui("QuickActionFormatBmp")).tag("bmp")
                }.accessibilityIdentifier("image-export-format")
                Picker(model.ui("ImageSizePreset"), selection: controlBinding(get: { owner.preset }, set: owner.selectPreset)) {
                    Text(model.ui("ImageSizeOriginal")).tag(100)
                    ForEach([75, 50, 25], id: \.self) { Text("\($0)%").tag($0) }
                    Text(model.ui("ImageSizeCustom")).tag(0)
                }.accessibilityIdentifier("image-export-preset")
                if owner.preset == 0 {
                    TextField(model.ui("QuickActionWidth"), text: $owner.width).accessibilityIdentifier("image-export-width")
                    TextField(model.ui("QuickActionHeight"), text: $owner.height).accessibilityIdentifier("image-export-height")
                    Toggle(model.ui("QuickActionKeepAspectRatio"), isOn: $owner.keepAspect)
                    if request.action == .convertImage { Text(model.ui("QuickActionResizeOptional")).font(.caption) }
                } else if owner.naturalSize != nil {
                    Text(model.ui("ImageSizeOutput", owner.width, owner.height))
                }
            }.formStyle(.grouped).disabled(owner.busy)
            if let key = owner.errorKey {
                Text(model.ui(key)).foregroundStyle(.red).accessibilityIdentifier("image-export-error")
                if let detail = owner.errorDetail { Text(detail).font(.caption).textSelection(.enabled) }
            }
            HStack {
                if owner.busy { ProgressView().controlSize(.small) }
                Spacer()
                Button(model.ui("QuickActionCancel")) { owner.dismiss() }
                    .keyboardShortcut(.cancelAction).accessibilityIdentifier("image-export-cancel")
                Button(model.ui("QuickActionApply")) { owner.apply() }
                    .keyboardShortcut(.defaultAction).disabled(owner.busy || owner.naturalSize == nil)
                    .accessibilityIdentifier("image-export-apply")
            }
        }.padding(24).frame(width: 520)
            .onDisappear { folderPanel?.cancel(nil); folderPanel = nil }
    }
    private func chooseFolder() {
        guard folderPanel == nil, owner.request?.id == request.id, !owner.busy else { return }
        let panel = NSOpenPanel()
        panel.canChooseFiles = false; panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false; panel.canCreateDirectories = true
        panel.prompt = model.ui("QuickActionChooseFolder")
        panel.directoryURL = owner.destination ?? request.defaultDirectory
        folderPanel = panel
        let completed: (NSApplication.ModalResponse) -> Void = { result in
            folderPanel = nil
            guard owner.request?.id == request.id, !model.isQuitting, result == .OK, let url = panel.url else { return }
            owner.destination = url
        }
        if let window = NSApp.keyWindow { panel.beginSheetModal(for: window, completionHandler: completed) }
        else { panel.begin(completionHandler: completed) }
    }
}

struct WorkspaceDialogs: ViewModifier {
    @Bindable var model: WorkspaceModel

    private struct PreviewItem: Identifiable {
        let url: URL
        var id: URL { url }
    }

    func body(content: Content) -> some View {
        content
            .sheet(isPresented: $model.showsTextIntake) { TextIntakeView(model: model) }
            .sheet(isPresented: $model.showsOnboarding) { OnboardingView(model: model).interactiveDismissDisabled() }
            .sheet(item: controlBinding(get: { model.imageExport.request }, set: { if $0 == nil { model.imageExport.dismiss() } })) { request in
                ImageTransformView(model: model, request: request)
            }
            .sheet(item: $model.textPreview) { item in
                VStack(alignment: .leading, spacing: 12) {
                    Text(item.title).font(.title2).lineLimit(1).truncationMode(.middle)
                    NativeTextPreview(text: item.text ?? "", monospaced: item.kind == .code).frame(minWidth: 540, minHeight: 320)
                    HStack {
                        Button(model.ui("CopyItemButton.Content"), systemImage: "doc.on.doc") { model.copy([item]) }
                        if item.canReference {
                            Button(model.ui("RetrievalReference.Content"), systemImage: "rectangle.on.rectangle") {
                                model.textPreview = nil
                                model.openReference(item)
                            }
                        }
                        Spacer()
                        Button(model.ui("CommonClose")) { model.textPreview = nil }.keyboardShortcut(.cancelAction)
                    }
                }.padding(24).frame(idealWidth: 680, idealHeight: 480)
            }
            .sheet(item: controlBinding(get: { model.previewURL.map(PreviewItem.init) }, set: { model.previewURL = $0?.url })) { item in
                VStack(alignment: .leading, spacing: 12) {
                    Text(model.previewItem?.title ?? item.url.lastPathComponent)
                        .font(.title2).lineLimit(1).truncationMode(.middle)
                    QuickLookPreview(url: item.url).frame(minWidth: 540, minHeight: 320)
                    HStack {
                        if let source = model.previewItem {
                            Button(model.ui("CopyItemButton.Content"), systemImage: "doc.on.doc") { model.copy([source]) }
                            if source.file != nil {
                                Button(model.ui("Mac.Workspace.Reveal"), systemImage: "folder") { model.reveal(source) }
                            }
                            if source.canReference {
                                Button(model.ui("RetrievalReference.Content"), systemImage: "rectangle.on.rectangle") {
                                    model.previewURL = nil
                                    model.openReference(source)
                                }
                            }
                            if source.source == .recent {
                                Button(model.ui("RetrievalKeep.Content"), systemImage: "tray.and.arrow.down") {
                                    model.previewURL = nil
                                    model.retainRecent(source)
                                }
                            }
                        }
                        Spacer()
                        Button(model.ui("CommonClose")) { model.previewURL = nil }.keyboardShortcut(.cancelAction)
                    }
                }.padding(20).frame(idealWidth: 760, idealHeight: 540)
            }
            .sheet(isPresented: controlBinding(get: { model.hashResult != nil }, set: { if !$0 { model.hashResult = nil } })) {
                if let digest = model.hashResult {
                    VStack(alignment: .leading, spacing: 16) {
                        Text("SHA-256").font(.title2.weight(.semibold))
                        Text(model.ui("HashResultDescription")).foregroundStyle(.secondary)
                        Text(digest).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                            .padding(12).background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
                        HStack {
                            Button(model.ui("CopyHashResult"), systemImage: "doc.on.doc") {
                                model.copy([DropItem(source: .space, kind: .text, title: "SHA-256", text: digest)])
                            }
                            if let url = model.hashOutputURL {
                                Button(model.ui("OpenOutputFolder"), systemImage: "folder") { NSWorkspace.shared.activateFileViewerSelecting([url]) }
                            }
                            Spacer()
                            Button(model.ui("CommonClose")) { model.hashResult = nil }.keyboardShortcut(.cancelAction)
                        }
                    }.padding(24).frame(width: 600)
                }
            }
            .alert(model.ui("ActionCompleted"), isPresented: controlBinding(get: { model.lastOutput != nil },
                    set: { if !$0 { model.lastOutput = nil } }), presenting: model.lastOutput) { output in
                Button(model.ui("OpenOutputFolder"), systemImage: "folder") { NSWorkspace.shared.activateFileViewerSelecting([output]) }
                Button(model.ui("CommonAcknowledge"), role: .cancel) { }
            } message: { output in Text(model.ui("ActionOutputSaved", output.path)) }
    }
}
