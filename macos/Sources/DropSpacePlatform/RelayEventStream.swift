import Foundation
import CoreServices
import DropSpaceCore

/// One subscription per explicitly selected folder. FSEvents receives paths,
/// so no list or scan of pre-existing files is needed when enabling or resuming.
@MainActor final class RelayEventStream {
    struct Notice: Sendable {
        let url: URL
        let isNew: Bool
    }
    typealias Receiver = @MainActor ([Notice], String?) -> Void
    private let stream: FSEventStreamRef

    private final class Sink: Sendable {
        let folder: String
        let receive: @MainActor @Sendable ([Notice], String?) -> Void
        init(folder: String, receive: @escaping @MainActor @Sendable ([Notice], String?) -> Void) {
            self.folder = folder
            self.receive = receive
        }
    }

    init?(folder: String, receive: @escaping @MainActor @Sendable ([Notice], String?) -> Void) {
        let sink = Sink(folder: folder, receive: receive)
        var context = FSEventStreamContext(version: 0, info: Unmanaged.passUnretained(sink).toOpaque(),
            retain: { pointer in
                if let pointer { _ = Unmanaged<Sink>.fromOpaque(pointer).retain() }
                return pointer
            }, release: { pointer in
                if let pointer { Unmanaged<Sink>.fromOpaque(pointer).release() }
            }, copyDescription: nil)
        let flags = FSEventStreamCreateFlags(kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagWatchRoot)
        let created = withExtendedLifetime(sink) {
            FSEventStreamCreate(nil, { _, info, count, rawPaths, flags, _ in
                guard let info else { return }
                let sink = Unmanaged<Sink>.fromOpaque(info).takeUnretainedValue()
                let paths = rawPaths.assumingMemoryBound(to: UnsafePointer<CChar>.self)
                var notices = [Notice]()
                var issue: String?
                for index in 0..<count {
                    let flag = Int(flags[index])
                    if flag & (kFSEventStreamEventFlagRootChanged | kFSEventStreamEventFlagUnmount) != 0 {
                        issue = "RelayReasonDirectoryUnavailable"
                        break
                    }
                    if flag & (kFSEventStreamEventFlagMustScanSubDirs | kFSEventStreamEventFlagUserDropped | kFSEventStreamEventFlagKernelDropped) != 0 {
                        // Preserve the opt-in boundary even after overflow. Never
                        // rescan a folder to guess which files are new.
                        issue = "RelayReasonEventsOverflow"
                    }
                    guard flag & (kFSEventStreamEventFlagItemCreated | kFSEventStreamEventFlagItemRemoved |
                                  kFSEventStreamEventFlagItemRenamed | kFSEventStreamEventFlagItemModified |
                                  kFSEventStreamEventFlagItemInodeMetaMod) != 0 else { continue }
                    let url = URL(fileURLWithPath: String(cString: paths[index]), isDirectory: false)
                    guard url.deletingLastPathComponent().path == sink.folder, RecentFilePolicy.allowsName(url) else { continue }
                    if notices.count == RecentFilePolicy.maximumPending {
                        issue = "RelayReasonEventsOverflow"
                        break
                    }
                    let isNew = flag & (kFSEventStreamEventFlagItemCreated | kFSEventStreamEventFlagItemRenamed) != 0
                    notices.append(Notice(url: url, isNew: isNew))
                }
                if !notices.isEmpty || issue != nil {
                    MainActor.assumeIsolated { sink.receive(notices, issue) }
                }
            }, &context, [folder] as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow), 0.2, flags)
        }
        guard let created else { return nil }
        FSEventStreamSetDispatchQueue(created, .main)
        guard FSEventStreamStart(created) else {
            FSEventStreamInvalidate(created)
            FSEventStreamRelease(created)
            return nil
        }
        stream = created
    }

    func stop() {
        FSEventStreamStop(stream)
        FSEventStreamInvalidate(stream)
        FSEventStreamRelease(stream)
    }
}
