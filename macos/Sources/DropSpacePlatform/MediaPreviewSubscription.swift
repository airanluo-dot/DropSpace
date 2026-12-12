import AppKit
import DropSpaceCore

/// A subscription belongs to one live launch. Never reuse an announcement
/// after the source quits, its automation permission changes or it is excluded.
@MainActor final class MediaPreviewSubscription: NSObject {
    private nonisolated let source: String
    private let player: NSRunningApplication
    private let name: Notification.Name
    private let received: @MainActor (MediaPreviewSubscription, MediaPlayerPreview.Update) -> Void
    var latest: MediaSnapshot?

    init?(source: String, received: @escaping @MainActor (MediaPreviewSubscription, MediaPlayerPreview.Update) -> Void) {
        let apps = NSRunningApplication.runningApplications(withBundleIdentifier: source).filter { !$0.isTerminated }
        guard let notification = MediaPlayerPreview.notifications[source], apps.count == 1,
              let app = apps.first, app.launchDate != nil else { return nil }
        self.source = source
        self.player = app
        self.name = Notification.Name(notification)
        self.received = received
        super.init()
        DistributedNotificationCenter.default().addObserver(self, selector: #selector(announcement(_:)),
            name: name, object: nil, suspensionBehavior: .coalesce)
    }

    var current: Bool {
        let apps = NSRunningApplication.runningApplications(withBundleIdentifier: source).filter { !$0.isTerminated }
        return apps.count == 1 && apps.first == player && !player.isTerminated
    }

    @objc private nonisolated func announcement(_ note: Notification) {
        guard let update = MediaPlayerPreview.parse(note.userInfo, source: source) else { return }
        Task { @MainActor [weak self] in
            guard let self else { return }
            received(self, update)
        }
    }
    func stop() {
        DistributedNotificationCenter.default().removeObserver(self, name: name, object: nil)
        latest = nil
    }
}
