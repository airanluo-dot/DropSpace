import AppKit
import SwiftUI
import DropSpaceCore
import DropSpacePlatform

extension WorkspaceModel {
    func requestRemoval(_ values: [DropItem]) {
        guard let first = values.first, let window = NSApp.keyWindow, window.attachedSheet == nil else { return }
        let alert = NSAlert()
        alert.messageText = ui("RemoveConfirmTitle")
        if values.count == 1 {
            let key = first.file == nil || first.payloadPath != nil ? "RemoveStoredItemContent" : "RemoveFileReferenceContent"
            alert.informativeText = ui(key, first.title)
        } else { alert.informativeText = ui("Mac.Workspace.RemoveMany", String(values.count)) }
        alert.addButton(withTitle: ui("RemoveConfirmButton")).hasDestructiveAction = true
        alert.addButton(withTitle: ui("CommonCancel"))
        alert.beginSheetModal(for: window) { [weak self] response in
            if response == .alertFirstButtonReturn { self?.remove(values) }
        }
    }
    func actionSelection(for item: DropItem) -> [DropItem] {
        selection.count > 1 && selection.contains(item.id) ? selected : [item]
    }
}

struct WorkspaceItemMenu: View {
    let item: DropItem
    let model: WorkspaceModel
    let useSelection: Bool
    var hidePrimary = false

    var body: some View {
        let values = useSelection ? model.actionSelection(for: item) : [item]
        let pin = values.contains { !$0.isPinned }
        if item.canOpen { Button(model.ui("OpenItemButton.Content"), systemImage: QuickAction.open.symbol) { model.open(item) } }
        if item.status == .available { Button(model.ui("PreviewItemMenuItem.Text"), systemImage: QuickAction.preview.symbol) { model.preview(item) } }
        if item.canReference { Button(model.ui("RetrievalReference.Content"), systemImage: "rectangle.on.rectangle") { model.openReference(item) } }
        if item.source == .recent { Button(model.ui("RetrievalKeep.Content"), systemImage: "tray.and.arrow.down") { model.retainRecent(item) } }
        if item.canLocate { Button(model.ui("LocateItemButton.Content"), systemImage: "folder.badge.questionmark") { model.replaceReference(item) } }
        if item.file != nil, item.status == .available {
            Button(model.ui("Mac.Workspace.Reveal"), systemImage: QuickAction.showInFolder.symbol) { model.reveal(item) }
        }
        if item.kind == .url { Button(model.ui("DownloadUrl"), systemImage: "arrow.down.circle") { model.downloadItem(item) } }
        if item.kind == .image, item.payloadPath != nil {
            Button(model.ui("ExportItemButton.Content"), systemImage: "square.and.arrow.up") { model.exportImage(item) }.disabled(!item.canCopy)
        }
        Divider()
        Button(model.ui("CopyItemButton.Content"), systemImage: QuickAction.copy.symbol) { model.copy(values) }.disabled(!ItemSelection.supportsCopy(values))
        if values.allSatisfy({ $0.file != nil }) {
            Button(model.ui("RetrievalCopyPath.Content"), systemImage: QuickAction.copyPath.symbol) { model.copy(values, pathOnly: true) }
                .disabled(!ItemSelection.supportsCopy(values))
        }
        Button(model.ui(pin ? "ItemPin" : "ItemUnpin"), systemImage: pin ? "pin" : "pin.slash") { model.pin(values, pin) }
        localActions(values)
        networkActions(values)
        Divider()
        Button(model.ui("RemoveItemMenuItem.Text"), systemImage: "trash", role: .destructive) {
            if useSelection { model.requestRemoval(values) } else { model.remove(values) }
        }
    }

    @ViewBuilder private func localActions(_ values: [DropItem]) -> some View {
        let partition = QuickActionRules.partition(available: QuickActionRules.localCapabilities(values),
                                                   items: values, preferences: model.settings.quickActionPreferences)
        let actions = hidePrimary ? partition.more : partition.primary + partition.more
        if !actions.isEmpty {
            Divider()
            ForEach(actions, id: \.self) { action in
                Button(model.ui(action.labelResource), systemImage: action.symbol) { model.perform(action, values) }
            }
        }
    }

    @ViewBuilder private func networkActions(_ values: [DropItem]) -> some View {
        let available = values.allSatisfy(\.canCopy)
        let devices = model.settings.enableDeviceHandoff && model.devices?.enabled == true
        let nearby = model.settings.enableNearbySharing && model.shares != nil
        let secure = model.settings.enableInternetSharing && model.internetShares?.isConfigured == true
        Divider()
        Button(model.ui("Mac.SystemShare"), systemImage: "square.and.arrow.up") { model.shareUsingSystem(values) }
            .disabled(!model.canShareUsingSystem(values))
        if devices, model.settings.enableCrossDeviceClipboard, values.count == 1,
           let peers = model.devices, peers.canSendToClipboard(values[0]) {
            Button(model.ui("Mac.SendToClipboard"), systemImage: "clipboard") {
                model.presentWorkspaceForAction()
                model.sendToPeerClipboard(values[0])
            }
        }
        networkAction(.sendToDevice, values, enabled: devices && available && (values.count == 1 || values.allSatisfy { $0.file != nil }))
        networkAction(.nearbyLink, values, enabled: nearby && available)
        networkAction(.internetLink, values, enabled: secure && available)
        let paired = model.devices?.peers.contains(where: { $0.trustState == .trusted }) == true
        let ready = devices && nearby && secure && model.settings.enableCrossDeviceClipboard && paired
        Button(model.ui("DevicesSharingSection.Text") + "…", systemImage: "gearshape") { model.settingsSection = "Devices"; model.openSettings?() }
            .help(model.ui(ready ? "DevicesSharingSection.Text" : "NetworkActionSetupRequired"))
    }

    private func networkAction(_ action: QuickAction, _ items: [DropItem], enabled: Bool) -> some View {
        Button(model.ui(action.labelResource), systemImage: action.symbol) { model.perform(action, items) }
            .disabled(!enabled).help(model.ui(enabled ? action.labelResource : "NetworkActionSetupRequired"))
    }
}

struct WorkspaceItemRow: View {
    let item: DropItem
    let model: WorkspaceModel
    let isHeader: Bool
    private var locale: Locale { Locale(identifier: model.ui.language) }
    private var selected: Bool { model.selection.contains(item.id) }

    var body: some View {
        let values = model.actionSelection(for: item)
        HStack(alignment: .center, spacing: 12) {
            ItemThumbnail(item: item, model: model, side: 48).frame(width: 52)
            VStack(alignment: .leading, spacing: 6) {
                if isHeader, let id = item.batchID { batchControls(id) }
                HStack(spacing: 8) {
                    if item.isPinned { Image(systemName: "pin.fill").foregroundStyle(.tint).accessibilityLabel(model.ui("NavPinned.Content")) }
                    Text(item.title).font(.system(size: 14, weight: .semibold)).lineLimit(1).truncationMode(.middle)
                    Spacer(minLength: 0)
                    actionIcons(values)
                }
                let preview = item.cardSubtitle(in: locale)
                if !preview.isEmpty {
                    Text(preview).font(.system(size: 13, design: item.kind == .code ? .monospaced : .default))
                        .foregroundStyle(.secondary).lineLimit(1).truncationMode(item.file == nil ? .tail : .middle)
                }
                metadata
                controls(values)
            }.frame(maxWidth: .infinity, alignment: .leading)
        }
        .padding(.horizontal, 12).padding(.vertical, 10).frame(minHeight: 76)
        .background {
            if !selected {
                let card = RoundedRectangle(cornerRadius: 10)
                card.fill(.background.opacity(0.55)).overlay(card.stroke(.quaternary))
            }
        }
        .contentShape(RoundedRectangle(cornerRadius: 10))
        .padding(.vertical, 4)
        .buttonStyle(.borderless)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("workspace-item-" + item.id.uuidString)
    }

    private func batchControls(_ id: UUID) -> some View {
        let expanded = model.expandedBatches.contains(id)
        let pinned = model.fullyPinnedBatches.contains(id)
        return HStack(spacing: 8) {
            Button { model.toggleBatch(id) } label: {
                Label(model.ui("DropBatchLabel", String(item.batchCount ?? 1)), systemImage: expanded ? "chevron.down" : "chevron.right")
                    .font(.system(size: 11, weight: .semibold))
            }
            .help(model.ui(expanded ? "CollapseBatch" : "ExpandBatch"))
            .accessibilityIdentifier("batch-toggle-" + id.uuidString)
            Spacer(minLength: 0)
            Button(model.ui(pinned ? "Mac.Workspace.UnpinGroup" : "PinBatchButton.Content"), systemImage: pinned ? "pin.slash" : "pin") {
                model.pinBatch(id)
            }
                .accessibilityIdentifier("batch-pin-" + id.uuidString)
            Button(model.ui("RemoveBatchButton.Content"), systemImage: "xmark") { model.removeBatch(id) }
                .accessibilityIdentifier("batch-remove-" + id.uuidString)
        }.font(.caption).lineLimit(1).controlSize(.small)
    }

    private var metadata: some View {
        HStack(spacing: 8) {
            Text(model.ui(item.sourceResource))
            Text(model.ui(item.kind.labelResource))
            if let bytes = item.file?.size {
                Text(bytes.formatted(.byteCount(style: .file).locale(locale)))
            }
            if let status = item.statusResource {
                Text(model.ui(status)).fontWeight(.medium)
                    .foregroundStyle(item.status == .available ? Color.secondary : item.status == .processing ? Color.orange : Color.red)
            }
            Spacer(minLength: 0)
            Group {
                if Calendar.autoupdatingCurrent.isDateInToday(item.createdAt) {
                    Text(item.createdAt, format: .dateTime.hour().minute())
                } else {
                    Text(item.createdAt, format: .dateTime.month(.abbreviated).day().hour().minute())
                }
            }.help(item.createdAt.formatted(date: .long, time: .standard))
        }.font(.system(size: 12)).foregroundStyle(.secondary).lineLimit(1)
    }

    private func actionIcons(_ values: [DropItem]) -> some View {
        let actions = QuickActionRules.partition(available: QuickActionRules.localCapabilities(values), items: values,
                                                 preferences: model.settings.quickActionPreferences).primary
        return HStack(spacing: 6) {
            ForEach(actions, id: \.self) { action in
                let title = model.ui(action.labelResource)
                Button(title, systemImage: action.symbol) { model.perform(action, values) }
                    .help(title)
                    .accessibilityIdentifier("workspace-action-" + action.rawValue + "-" + item.id.uuidString)
            }
        }.labelStyle(.iconOnly).buttonStyle(.borderless).controlSize(.large).fixedSize()
    }

    private func controls(_ values: [DropItem]) -> some View {
        HStack(spacing: 8) {
            ViewThatFits(in: .horizontal) {
                primaryControls(values).labelStyle(.titleAndIcon).fixedSize()
                primaryControls(values).labelStyle(.titleOnly).fixedSize()
                primaryControls(values).labelStyle(.iconOnly).fixedSize()
            }
            Spacer(minLength: 0)
            Menu(model.ui("MoreItemButton.Content"), systemImage: "ellipsis.circle") {
                WorkspaceItemMenu(item: item, model: model, useSelection: true, hidePrimary: true)
            }.fixedSize()
        }.buttonStyle(.bordered).controlSize(.regular).lineLimit(1)
    }

    private func primaryControls(_ values: [DropItem]) -> some View {
        let pin = values.contains { !$0.isPinned }
        return HStack(spacing: 6) {
            if item.canOpen {
                actionButton("OpenItemButton.Content", QuickAction.open.symbol) { model.open(item) }
            } else if item.status == .available {
                actionButton("PreviewItemMenuItem.Text", QuickAction.preview.symbol) { model.preview(item) }
            }
            actionButton("CopyItemButton.Content", QuickAction.copy.symbol) { model.copy(values) }
                .disabled(!ItemSelection.supportsCopy(values))
            actionButton(pin ? "ItemPin" : "ItemUnpin", pin ? "pin" : "pin.slash") { model.pin(values, pin) }
            if item.canLocate {
                actionButton("LocateItemButton.Content", "folder.badge.questionmark") { model.replaceReference(item) }
            }
            if item.kind == .image, item.payloadPath != nil {
                actionButton("ExportItemButton.Content", "square.and.arrow.up") { model.exportImage(item) }
                    .disabled(!item.canCopy)
            }
            if item.source == .recent {
                actionButton("RetrievalKeep.Content", "tray.and.arrow.down") { model.retainRecent(item) }
            }
        }
    }

    private func actionButton(_ resource: String, _ symbol: String, perform: @escaping @MainActor () -> Void) -> some View {
        let title = model.ui(resource)
        return Button(title, systemImage: symbol, action: perform).help(title)
    }
}
