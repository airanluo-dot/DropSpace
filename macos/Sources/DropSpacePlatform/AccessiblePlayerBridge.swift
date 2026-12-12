import AppKit
@preconcurrency import ApplicationServices
import DropSpaceCore

struct AccessiblePlayerIdentity: Equatable, Sendable {
    let bundle: String
    let name: String
    let pid: pid_t
    let launched: Date
    var current: Bool {
        guard let app = NSRunningApplication(processIdentifier: pid) else { return false }
        return !app.isTerminated && app.bundleIdentifier == bundle && app.launchDate == launched
    }
}

enum AccessiblePlayerAction: Sendable {
    case transport(NeteaseTransportCommand)
    case seek(Double)
}

struct AccessiblePlayerReading: Sendable {
    let commands: Set<NeteaseTransportCommand>
    let snapshot: MediaSnapshot
    let artworkURL: URL?
}

struct PlayerAXFailure: Error { var code: Int32 }

/// Isolate all synchronous AX work and its non-Sendable elements on one actor.
/// The native menu remains usable when the player doesn't publish a web tree.
actor AccessiblePlayerBridge {
    private struct Control { let element: AXUIElement; let action: String }
    private struct Progress { let element: AXUIElement; let range: ClosedRange<Double> }
    private struct Region {
        var metadata = PlayerMetadata()
        var controls: [NeteaseTransportCommand: Control] = [:]
        var progress: Progress?
    }
    private var accessRequest: (identity: AccessiblePlayerIdentity, attribute: String?)?

    /// Chromium and Electron expose documented assistive-technology switches.
    /// Request once per authorized, explicitly enabled player. Balance only the
    /// attribute changed by this adapter when that connection is retired.
    private func requestPlaybackTree(_ identity: AccessiblePlayerIdentity, app: AXUIElement) {
        guard identity != accessRequest?.identity else { return }
        disconnect()
        AXUIElementSetMessagingTimeout(app, 0.15)
        for attribute in ["AXEnhancedUserInterface", "AXManualAccessibility"] {
            var old: CFTypeRef?
            if AXUIElementCopyAttributeValue(app, attribute as CFString, &old) == .success,
               old as? Bool == true { break }
            if AXUIElementSetAttributeValue(app, attribute as CFString, kCFBooleanTrue) == .success {
                accessRequest = (identity, attribute)
                return
            }
        }
        accessRequest = (identity, nil)
    }

    func disconnect() {
        defer { accessRequest = nil }
        guard let request = accessRequest, let attribute = request.attribute, request.identity.current else { return }
        let app = AXUIElementCreateApplication(request.identity.pid)
        AXUIElementSetMessagingTimeout(app, 0.15)
        AXUIElementSetAttributeValue(app, attribute as CFString, kCFBooleanFalse)
    }

    func read(_ identity: AccessiblePlayerIdentity, includeMetadata: Bool,
              action: AccessiblePlayerAction? = nil, expected: String? = nil) async throws -> AccessiblePlayerReading {
        let deadline = ContinuousClock.now.advanced(by: .seconds(2))
        let app = AXUIElementCreateApplication(identity.pid)
        try check(deadline)
        guard identity.current else { throw CancellationError() }
        if includeMetadata { requestPlaybackTree(identity, app: app) }
        var controls = try menu(app, deadline: deadline)
        var region = Region()
        if includeMetadata {
            let treeDeadline = min(deadline, ContinuousClock.now.advanced(by: .milliseconds(350)))
            region = (try? playback(app, player: identity.bundle, deadline: treeDeadline)) ?? Region()
            controls.merge(region.controls) { menu, _ in menu }
        }
        var snapshot = MediaSnapshot()
        snapshot.sourceID = identity.bundle; snapshot.sourceName = identity.name
        snapshot.title = region.metadata.title; snapshot.artist = region.metadata.artist; snapshot.album = region.metadata.album
        if let timeline = region.metadata.timeline {
            snapshot.position = timeline.position; snapshot.duration = timeline.duration
            snapshot.canSeek = region.progress != nil
        } else { snapshot.positionEstimated = !snapshot.title.isEmpty }

        if let action {
            try check(deadline)
            guard identity.current, expected == nil || expected == snapshot.trackID else { throw CancellationError() }
            switch action {
            case .seek(let seconds):
                guard let progress = region.progress, snapshot.canSeek, (0...snapshot.duration).contains(seconds) else {
                    throw PlayerAXFailure(code: AXError.actionUnsupported.rawValue)
                }
                let span = progress.range.upperBound - progress.range.lowerBound
                let value = progress.range.lowerBound + seconds / snapshot.duration * span
                let result = AXUIElementSetAttributeValue(progress.element, kAXValueAttribute as CFString, NSNumber(value: value))
                guard result == .success else { throw PlayerAXFailure(code: result.rawValue) }
            case .transport(let command):
                guard let control = controls[command] else { throw PlayerAXFailure(code: AXError.actionUnsupported.rawValue) }
                let result = AXUIElementPerformAction(control.element, control.action as CFString)
                guard result == .success else { throw PlayerAXFailure(code: result.rawValue) }
                // A successful AXPress is delivery only. Wait for the actual
                // opposite command, never retry a potentially delivered press.
                if command == .play || command == .pause {
                    let opposite: NeteaseTransportCommand = command == .play ? .pause : .play
                    repeat {
                        try await Task.sleep(for: .milliseconds(50))
                        try check(deadline)
                        guard identity.current else { throw CancellationError() }
                        controls = try menu(app, deadline: deadline)
                        if controls[.play] == nil && controls[.pause] == nil && includeMetadata {
                            let region = try playback(app, player: identity.bundle, deadline: deadline)
                            controls.merge(region.controls) { menu, _ in menu }
                        }
                    } while controls[opposite] == nil || controls[command] != nil
                }
            }
        }
        try Task.checkCancellation()
        snapshot.playing = controls[.pause] != nil && controls[.play] == nil
        snapshot.canPlayPause = (controls[.play] == nil) != (controls[.pause] == nil)
        snapshot.canSkipPrevious = controls[.previous] != nil; snapshot.canSkipNext = controls[.next] != nil
        return .init(commands: Set(controls.keys), snapshot: snapshot, artworkURL: region.metadata.artworkURL)
    }

    private func check(_ deadline: ContinuousClock.Instant) throws {
        try Task.checkCancellation()
        guard ContinuousClock.now < deadline else { throw PlayerAXFailure(code: AXError.cannotComplete.rawValue) }
    }

    private func value(_ element: AXUIElement, _ key: String, deadline: ContinuousClock.Instant) throws -> CFTypeRef? {
        try check(deadline)
        AXUIElementSetMessagingTimeout(element, 0.15)
        var value: CFTypeRef?
        let status = AXUIElementCopyAttributeValue(element, key as CFString, &value)
        guard status == .success || status == .attributeUnsupported || status == .noValue else {
            throw PlayerAXFailure(code: status.rawValue)
        }
        return value
    }

    private func children(_ element: AXUIElement, deadline: ContinuousClock.Instant, menu: Bool = true) throws -> [AXUIElement] {
        try check(deadline)
        AXUIElementSetMessagingTimeout(element, 0.15)
        var count = 0
        let counted = AXUIElementGetAttributeValueCount(element, kAXChildrenAttribute as CFString, &count)
        if counted == .attributeUnsupported || counted == .noValue { return [] }
        guard counted == .success else { throw PlayerAXFailure(code: counted.rawValue) }
        guard count > 0 else { return [] }
        // A truncated menu cannot establish unique actions. Large web lists are
        // excluded from metadata rather than walking all library rows.
        if count > 48 {
            if menu { throw PlayerAXFailure(code: AXError.cannotComplete.rawValue) }
            return []
        }
        var list: CFArray?
        let status = AXUIElementCopyAttributeValues(element, kAXChildrenAttribute as CFString, 0, count, &list)
        guard status == .success || status == .attributeUnsupported || status == .noValue else {
            throw PlayerAXFailure(code: status.rawValue)
        }
        return (list as? [AXUIElement]) ?? []
    }

    private static let commands: [String: NeteaseTransportCommand] = [
        "播放": .play, "暂停": .pause, "暫停": .pause, "上一个": .previous, "下一个": .next,
        "上一首": .previous, "下一首": .next, "上一曲": .previous, "下一曲": .next,
        "上一個": .previous, "下一個": .next, "play": .play, "pause": .pause, "next": .next,
        "next track": .next, "previous": .previous, "previous track": .previous
    ]

    private func usable(_ element: AXUIElement, deadline: ContinuousClock.Instant) throws -> Control? {
        guard try value(element, kAXEnabledAttribute, deadline: deadline) as? Bool == true else { return nil }
        var names: CFArray?
        guard AXUIElementCopyActionNames(element, &names) == .success, let actions = names as? [String],
              let action = [kAXPressAction, kAXPickAction].first(where: { actions.contains($0) }) else { return nil }
        return Control(element: element, action: action)
    }

    private func menu(_ app: AXUIElement, deadline: ContinuousClock.Instant) throws -> [NeteaseTransportCommand: Control] {
        guard let raw = try value(app, kAXMenuBarAttribute, deadline: deadline),
              CFGetTypeID(raw) == AXUIElementGetTypeID() else { return [:] }
        let bar = unsafeDowncast(raw, to: AXUIElement.self)
        var groups: [AXUIElement] = []
        for item in try children(bar, deadline: deadline) {
            if let title = try value(item, kAXTitleAttribute, deadline: deadline) as? String,
               ["控制", "播放", "controls", "control", "playback"].contains(title.lowercased()) { groups.append(item) }
        }
        guard groups.count == 1 else { return [:] }
        var pending = [(groups[0], 0)], visited = 0
        var found: [NeteaseTransportCommand: [Control]] = [:]
        while !pending.isEmpty, visited < 64 {
            try check(deadline)
            let (element, depth) = pending.removeFirst(); visited += 1
            let role = try value(element, kAXRoleAttribute, deadline: deadline) as? String
            if role == kAXMenuItemRole,
               let title = try value(element, kAXTitleAttribute, deadline: deadline) as? String,
               let command = Self.commands[title.lowercased()], let control = try usable(element, deadline: deadline) {
                found[command, default: []].append(control)
            }
            if depth < 3, role == kAXMenuBarItemRole || role == kAXMenuRole {
                for child in try children(element, deadline: deadline) { pending.append((child, depth + 1)) }
            }
        }
        guard pending.isEmpty else { throw PlayerAXFailure(code: AXError.cannotComplete.rawValue) }
        return found.compactMapValues { $0.count == 1 ? $0.first : nil }
    }

    private struct Node {
        let element: AXUIElement
        let ancestors: [Int]
        let role: String
        let field: PlayerControlField
        let command: NeteaseTransportCommand?
    }

    private func playback(_ app: AXUIElement, player: String, deadline: ContinuousClock.Instant) throws -> Region {
        let raw = try? value(app, kAXMainWindowAttribute, deadline: deadline)
        let main = raw.flatMap { CFGetTypeID($0) == AXUIElementGetTypeID() ? unsafeDowncast($0, to: AXUIElement.self) : nil }
        var result = Region()
        if let main {
            result = try playbackRegion(in: main, player: player, deadline: deadline)
            if !result.metadata.title.isEmpty { return result }
        }
        // A background player may not have a main window. A floating mini
        // player can be a second window even when the main one is present.
        // Use window identity only to locate playback controls, never as text.
        guard let windows = try? value(app, kAXWindowsAttribute, deadline: deadline) as? [AXUIElement] else { return result }
        for window in windows.prefix(4) {
            if let main, CFEqual(window, main) { continue }
            if main != nil || windows.count > 1 {
                let names = [kAXIdentifierAttribute, kAXDescriptionAttribute, kAXTitleAttribute]
                let mini = names.contains { key in
                    guard let name = try? value(window, key, deadline: deadline) as? String else { return false }
                    return ["miniplayer", "miniwindow", "迷你播放器", "迷你窗口", "迷你視窗"].contains(name.lowercased().filter(\.isLetter))
                }
                guard mini else { continue }
            }
            guard let region = try? playbackRegion(in: window, player: player, deadline: deadline) else { continue }
            if !region.metadata.title.isEmpty { return region }
            if region.controls.count > result.controls.count { result = region }
        }
        return result
    }

    private func playbackRegion(in root: AXUIElement, player: String, deadline: ContinuousClock.Instant) throws -> Region {
        let keys: [String] = [kAXRoleAttribute, kAXIdentifierAttribute, kAXTitleAttribute, kAXDescriptionAttribute,
                              kAXValueAttribute, kAXValueDescriptionAttribute, kAXURLAttribute]
        var pending: [(AXUIElement, [Int])] = [(root, [])]
        var nodes: [Node] = []
        var index = 0
        while index < pending.count && index < 220 {
            try check(deadline)
            let (element, ancestors) = pending[index]
            index += 1
            AXUIElementSetMessagingTimeout(element, 0.15)
            var result: CFArray?
            guard AXUIElementCopyMultipleAttributeValues(element, keys as CFArray, [], &result) == .success,
                  let attributes = result as? [Any], attributes.count == keys.count else { continue }
            func string(_ slot: Int) -> String { attributes[slot] as? String ?? "" }
            let role = string(0)
            if ["AXList", "AXTable", "AXOutline", "AXMenu", "AXTextArea", "AXTextField", "AXRow"].contains(role) { continue }
            let title = string(2), label = string(3)
            let timed = role == kAXSliderRole || role == "AXProgressIndicator"
            let values = timed ? [string(5), string(4), label, title] : [string(4), string(5), title, label]
            let text = role == "AXImage" ? "" : values.first(where: { !$0.isEmpty }) ?? ""
            let caption = label.isEmpty && (!string(4).isEmpty || timed) ? title : label
            let link = attributes[6] as? URL ?? Self.url(string(6)) ??
                (role == "AXImage" ? (attributes[4] as? URL ?? Self.url(string(4))) : nil)
            let field = PlayerControlField(identifier: string(1), label: caption, text: text, url: link)
            let command = role == kAXButtonRole ? Self.commands[label.lowercased()] ?? Self.commands[title.lowercased()] : nil
            let parent = nodes.count
            nodes.append(Node(element: element, ancestors: ancestors, role: role, field: field, command: command))
            if ancestors.count < 12 && !["AXStaticText", "AXImage", "AXSlider", "AXButton"].contains(role) {
                for child in try children(element, deadline: deadline, menu: false) {
                    pending.append((child, ancestors + [parent]))
                }
            }
        }
        // Prefer the smallest complete transport group. A named player footer
        // can also expose metadata while the actual controls live in the menu.
        let buttons = nodes.filter { $0.command != nil }
        let roots = nodes.indices.filter { i in
            guard ["AXGroup", "AXToolbar", "AXSplitGroup", "AXScrollArea", "AXSection"].contains(nodes[i].role) else { return false }
            let name = nodes[i].field.normalized
            return ["nowplaying", "playbackbar", "playerbar", "playbar", "playerfooter", "playbackcontrols",
                    "播放栏", "播放列", "播放控制", "迷你播放器"].contains(where: name.contains)
        }
        var groups = Set(roots)
        for button in buttons where button.command == .play || button.command == .pause {
            if let parent = button.ancestors.reversed().first(where: { i in
                let actions = buttons.filter { $0.ancestors.contains(i) }.compactMap(\.command)
                return actions.contains(.next) && actions.contains(.previous)
            }) {
                groups.insert(parent)
                if let container = nodes[parent].ancestors.last { groups.insert(container) }
            }
        }
        var transport = Region()
        for group in groups.sorted(by: { nodes[$0].ancestors.count > nodes[$1].ancestors.count }) {
            let fields = nodes.filter { $0.ancestors.contains(group) }
            var region = Region()
            for command in NeteaseTransportCommand.allCases {
                let matches = fields.filter { $0.command == command }
                if matches.count == 1 { region.controls[command] = try usable(matches[0].element, deadline: deadline) }
            }
            if region.controls.count > transport.controls.count { transport.controls = region.controls }
            // A whole window or browser document can contain unrelated song
            // links. Preserve its unambiguous transport, never infer metadata.
            guard !["AXWindow", "AXWebArea", "AXApplication"].contains(nodes[group].role) else { continue }
            let metadataFields = fields.filter {
                ["AXStaticText", "AXLink", "AXHeading", "AXImage", "AXSlider", "AXProgressIndicator"].contains($0.role)
            }
            let metadata = PlayerMetadata.read(metadataFields.map(\.field), player: player)
            guard !metadata.title.isEmpty else { continue }
            region.metadata = metadata
            let sliders = fields.filter { $0.role == kAXSliderRole && $0.field.isProgress }
            if sliders.count == 1, let timeline = metadata.timeline {
                region.progress = try progress(sliders[0].element, timeline: timeline, deadline: deadline)
            }
            return region
        }
        return transport
    }

    private static func url(_ value: String) -> URL? {
        guard value.utf8.count <= 2048, value.hasPrefix("https://") || value.hasPrefix("http://") else { return nil }
        return URL(string: value)
    }

    private func progress(_ element: AXUIElement, timeline: PlaybackTimeline, deadline: ContinuousClock.Instant) throws -> Progress? {
        var settable = DarwinBoolean(false)
        guard AXUIElementIsAttributeSettable(element, kAXValueAttribute as CFString, &settable) == .success, settable.boolValue,
              let low = try value(element, kAXMinValueAttribute, deadline: deadline) as? NSNumber,
              let high = try value(element, kAXMaxValueAttribute, deadline: deadline) as? NSNumber,
              let current = try value(element, kAXValueAttribute, deadline: deadline) as? NSNumber,
              let range = timeline.sliderRange(minimum: low.doubleValue, maximum: high.doubleValue, value: current.doubleValue) else { return nil }
        return .init(element: element, range: range)
    }
}
