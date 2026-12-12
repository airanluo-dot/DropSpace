import SwiftUI
import DropSpaceCore
import DropSpacePlatform

struct WorkspaceNotices: View {
    let model: WorkspaceModel
    var body: some View {
        VStack(spacing: 6) {
            if let counts = model.intakeCounts {
                HStack(spacing: 8) {
                    Image(systemName: counts.rejected == 0 ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                        .foregroundStyle(counts.rejected == 0 ? Color.green : Color.orange).accessibilityHidden(true)
                    Text(counts.rejected == 0 ? model.ui("ItemsAdded", String(counts.accepted)) :
                            model.ui("ItemsAddedWithRejected", String(counts.accepted), String(counts.rejected)))
                    Spacer()
                    Button(model.ui("CommonClose"), systemImage: "xmark") { model.intakeCounts = nil }
                        .buttonStyle(.borderless).labelStyle(.iconOnly).help(model.ui("CommonClose"))
                }.accessibilityIdentifier("file-intake-result")
                    .task(id: model.intakeNoticeID) {
                        guard counts.rejected == 0 else { return }
                        do { try await Task.sleep(for: .seconds(4)) } catch { return }
                        model.intakeCounts = nil
                    }
            }
            if let promises = model.promisedFiles, promises.active || promises.issueKey != nil || promises.result != nil {
                receiving(promises)
            }
            if let receipt = model.undoReceipt {
                HStack {
                    Text(model.ui(undoKey(receipt), String(receipt.count)))
                    Spacer()
                    Button(model.ui("UndoButton.Content"), systemImage: "arrow.uturn.backward", action: model.undo)
                }
                .padding(10).background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
                .accessibilityIdentifier("workspace-undo")
            }
            if model.actionJobs.activeCount > 0 {
                HStack {
                    ProgressView().controlSize(.small)
                    Text(model.ui("QuickActionsSection") + " · " + String(model.actionJobs.activeCount))
                    Spacer()
                    Button(model.ui("CommonCancel"), systemImage: "xmark.circle", action: model.actionJobs.cancelAll)
                }
            }
        }.padding(.horizontal, 28).padding(.bottom, hasContent ? 10 : 0)
    }

    private var hasContent: Bool {
        let promises = model.promisedFiles
        return model.intakeCounts != nil || model.undoReceipt != nil || model.actionJobs.activeCount > 0 ||
            promises?.active == true || promises?.issueKey != nil || promises?.result != nil
    }

    private func undoKey(_ receipt: UndoReceipt) -> String {
        switch receipt.kind {
        case .remove: receipt.count == 1 ? "UndoRemovedItem" : "UndoRemovedItems"
        case .clear: "UndoClearedItems"
        case .pin: receipt.pinValue == false ? "UndoUnpinned" : "UndoPinned"
        }
    }

    private func receiving(_ promises: NativePromisedFiles) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            if promises.active {
                HStack {
                    ProgressView().controlSize(.small)
                    Text(promises.cancelling ? model.ui("Mac.Promise.cancelling") :
                            model.ui("Mac.Promise.receiving", String(promises.received), String(promises.expected)))
                    Spacer()
                    if !promises.cancelling { Button(model.ui("CommonCancel"), systemImage: "xmark.circle", action: promises.cancel) }
                }
            }
            if let message = promises.issueMessage(model.ui) {
                HStack(alignment: .top) {
                    Text(message).textSelection(.enabled)
                    Spacer()
                    if promises.canRetry { Button(model.ui("Mac.Promise.retry"), systemImage: "arrow.clockwise", action: promises.retry) }
                    if !promises.active { Button(model.ui("CommonClose"), systemImage: "xmark", action: promises.dismissIssue) }
                }
            }
        }.accessibilityIdentifier("promised-file-progress")
    }
}
