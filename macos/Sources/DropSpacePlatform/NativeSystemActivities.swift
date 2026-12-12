import AppKit
import CoreAudio
import AudioToolbox
import Observation
import UserNotifications
import DropSpaceCore

public struct VolumeSnapshot: Equatable, Sendable {
    public let percent: Int
    public let muted: Bool
}

/// Public Core Audio properties, bound to the current default output device.
/// Initial attachment/device switching updates current state without inventing a user change.
@MainActor @Observable public final class NativeVolumeObserver {
    public private(set) var current: VolumeSnapshot?
    public private(set) var unavailableReason: String?
    public var onChange: ((VolumeSnapshot) -> Void)?
    public private(set) var canWriteVolume = false
    public private(set) var canMute = false
    public private(set) var outputRevision = 0
    private var volumeProperty: AudioObjectPropertyAddress?
    private var enabled = false
    private var observeActivities = false
    private var controls = Set<UUID>()
    private var device: AudioObjectID = 0
    private var generation = 0
    private var systemListener: AudioObjectPropertyListenerBlock?
    private var listeners: [(AudioObjectPropertyAddress, AudioObjectPropertyListenerBlock)] = []
    private var readScheduled = false
    public init() {}

    public func setEnabled(_ value: Bool) {
        observeActivities = value
        updateObservation()
    }

    /// Activity display and explicit controls share the same listener. Attaching
    /// for a music window or an agent read does not emit an activity.
    public func setControl(_ owner: UUID, active: Bool) {
        if active { controls.insert(owner) } else { controls.remove(owner) }
        updateObservation()
    }

    private func updateObservation() {
        let value = observeActivities || !controls.isEmpty
        guard enabled != value else { return }
        detach(); enabled = value
        guard value else { return }
        var address = Self.address(kAudioHardwarePropertyDefaultOutputDevice, scope: kAudioObjectPropertyScopeGlobal)
        let listener: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            Task { @MainActor in self?.attach() }
        }
        let status = AudioObjectAddPropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, .main, listener)
        guard status == noErr else { unavailableReason = "Cannot observe output devices (\(status))"; return }
        systemListener = listener; attach()
    }

    private func attach() {
        detachDevice()
        guard enabled else { return }
        var output = AudioObjectID(0)
        var address = Self.address(kAudioHardwarePropertyDefaultOutputDevice, scope: kAudioObjectPropertyScopeGlobal)
        var bytes = UInt32(MemoryLayout<AudioObjectID>.size)
        guard AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &bytes, &output) == noErr, output != 0 else {
            unavailableReason = "No default audio output"; return
        }
        device = output; generation += 1; let run = generation
        // Virtual main volume preserves channel balance on devices without
        // a physical master control. HDMI and fixed-level outputs stay read-only.
        let master = [Self.address(kAudioHardwareServiceDeviceProperty_VirtualMainVolume),
                      Self.address(kAudioDevicePropertyVolumeScalar)]
        volumeProperty = master.first(where: { writable($0) })
        canWriteVolume = volumeProperty != nil
        canMute = writable(Self.address(kAudioDevicePropertyMute))
        let candidates = master + [Self.address(kAudioDevicePropertyVolumeScalar, element: 1),
                                   Self.address(kAudioDevicePropertyVolumeScalar, element: 2),
                                   Self.address(kAudioDevicePropertyMute)]
        for var property in candidates where AudioObjectHasProperty(device, &property) {
            let listener: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
                Task { @MainActor in self?.scheduleRead(run: run) }
            }
            if AudioObjectAddPropertyListenerBlock(device, &property, .main, listener) == noErr { listeners.append((property, listener)) }
        }
        current = read()
        unavailableReason = current == nil ? "This output device does not expose volume through Core Audio" : nil
    }

    private func writable(_ property: AudioObjectPropertyAddress) -> Bool {
        var address = property, result = DarwinBoolean(false)
        return AudioObjectHasProperty(device, &address) &&
            AudioObjectIsPropertySettable(device, &address, &result) == noErr && result.boolValue
    }

    @discardableResult public func setVolume(percent: Int) throws -> VolumeSnapshot {
        guard (0...100).contains(percent), var address = volumeProperty else {
            throw DropSpaceError.unavailable("System volume control unavailable")
        }
        try checkOutput()
        var scalar = Float32(percent) / 100
        let status = AudioObjectSetPropertyData(device, &address, 0, nil, UInt32(MemoryLayout<Float32>.size), &scalar)
        guard status == noErr else { throw DropSpaceError.unavailable("System volume update failed (\(status))") }
        if percent > 0, current?.muted == true { return try setMuted(false) }
        return try readAfterWrite()
    }

    @discardableResult public func setMuted(_ muted: Bool) throws -> VolumeSnapshot {
        guard canMute else { throw DropSpaceError.unavailable("Mute unavailable") }
        try checkOutput()
        var address = Self.address(kAudioDevicePropertyMute)
        var flag: UInt32 = muted ? 1 : 0
        let status = AudioObjectSetPropertyData(device, &address, 0, nil, UInt32(MemoryLayout<UInt32>.size), &flag)
        guard status == noErr else { throw DropSpaceError.unavailable("Mute failed (\(status))") }
        return try readAfterWrite()
    }

    private func checkOutput() throws {
        var address = Self.address(kAudioHardwarePropertyDefaultOutputDevice, scope: kAudioObjectPropertyScopeGlobal)
        var output: AudioObjectID = 0, bytes = UInt32(MemoryLayout<AudioObjectID>.size)
        guard enabled, device != 0,
              AudioObjectGetPropertyData(AudioObjectID(kAudioObjectSystemObject), &address, 0, nil, &bytes, &output) == noErr,
              output == device else { throw DropSpaceError.unavailable("Audio output changed") }
    }

    private func readAfterWrite() throws -> VolumeSnapshot {
        guard let value = read() else { throw DropSpaceError.unavailable("System volume unavailable") }
        if value != current { current = value; onChange?(value) }
        return value
    }

    private func scheduleRead(run: Int) {
        guard enabled, generation == run, !readScheduled else { return }
        readScheduled = true
        Task { @MainActor [weak self] in
            await Task.yield()
            guard let self, enabled, generation == run else { return }
            readScheduled = false
            guard let value = read(), value != current else { return }
            current = value; onChange?(value)
        }
    }
    private func read() -> VolumeSnapshot? {
        func scalar(_ element: AudioObjectPropertyElement, property selector: AudioObjectPropertySelector = kAudioDevicePropertyVolumeScalar) -> Float32? {
            var property = Self.address(selector, element: element)
            var value: Float32 = 0; var bytes = UInt32(MemoryLayout<Float32>.size)
            guard AudioObjectGetPropertyData(device, &property, 0, nil, &bytes, &value) == noErr, value.isFinite else { return nil }
            return value
        }
        let master = scalar(kAudioObjectPropertyElementMain, property: volumeProperty?.mSelector ?? kAudioDevicePropertyVolumeScalar)
        let volume: Float32
        if let master { volume = master }
        else {
            let channels = [scalar(1), scalar(2)].compactMap { $0 }
            guard !channels.isEmpty else { return nil }
            volume = channels.reduce(0, +) / Float32(channels.count)
        }
        var muted: UInt32 = 0; var muteBytes = UInt32(MemoryLayout<UInt32>.size)
        var muteProperty = Self.address(kAudioDevicePropertyMute)
        _ = AudioObjectGetPropertyData(device, &muteProperty, 0, nil, &muteBytes, &muted)
        return VolumeSnapshot(percent: Int((min(1, max(0, Double(volume))) * 100).rounded(.toNearestOrEven)), muted: muted != 0)
    }
    private func detachDevice() {
        generation += 1; outputRevision &+= 1; readScheduled = false
        volumeProperty = nil; canMute = false; canWriteVolume = false
        for (var address, listener) in listeners { AudioObjectRemovePropertyListenerBlock(device, &address, .main, listener) }
        listeners.removeAll(); device = 0; current = nil
    }
    public func stop() {
        observeActivities = false; controls.removeAll()
        detach()
    }
    private func detach() {
        enabled = false; detachDevice()
        if let systemListener {
            var address = Self.address(kAudioHardwarePropertyDefaultOutputDevice, scope: kAudioObjectPropertyScopeGlobal)
            AudioObjectRemovePropertyListenerBlock(AudioObjectID(kAudioObjectSystemObject), &address, .main, systemListener)
        }
        systemListener = nil; unavailableReason = nil
    }
    private static func address(_ selector: AudioObjectPropertySelector, scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeOutput,
                                element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: element)
    }
}

public struct NativeActivity: Identifiable, Sendable {
    public enum Kind: Sendable { case notification, volume }
    public let id = UUID()
    public let kind: Kind
    public let title: String
    public let body: String
    public let volume: VolumeSnapshot?
    public let expiresAt: Date
}

@MainActor @Observable public final class NativeSystemActivities {
    public let volume = NativeVolumeObserver()
    public private(set) var notificationAuthorization: UNAuthorizationStatus = .notDetermined
    public private(set) var error: String?
    public let bannerMirror = NativeBannerMirror()
    private var localNotification: NativeActivity?
    private var visibleBanner: NativeActivity?
    public var notification: NativeActivity? {
        if let visibleBanner, visibleBanner.expiresAt > Date() { return visibleBanner }
        return localNotification
    }
    public var agentVisible: NativeActivity? {
        let now = Date()
        if let localNotification, localNotification.expiresAt > now { return localNotification }
        if let volumeActivity, volumeActivity.expiresAt > now { return volumeActivity }
        return nil
    }
    public private(set) var volumeActivity: NativeActivity?
    public var onChange: (() -> Void)?
    public var onOutputChange: (() -> Void)?
    private var settings = SystemActivitySettings()
    private var expiry: Task<Void, Never>?
    private var generation = 0
    public init() {
        bannerMirror.onBanner = { [weak self] event in
            guard let self else { return }
            // A screen change invalidates the text synchronously during
            // layout. Schedule the lifecycle refresh outside the layout stack.
            visibleBanner = event
            Task { @MainActor [weak self] in self?.publish() }
        }
        volume.onChange = { [weak self] value in
            guard let self else { return }
            onOutputChange?()
            guard settings.showVolumeChanges else { return }
            volumeActivity = NativeActivity(kind: .volume, title: value.muted ? "Muted" : "Volume", body: "\(value.percent)%", volume: value,
                                            expiresAt: Date().addingTimeInterval(1.8))
            publish()
        }
    }
    public var current: NativeActivity? {
        let now = Date()
        if let notification, notification.expiresAt > now { return notification }
        if let volumeActivity, volumeActivity.expiresAt > now { return volumeActivity }
        return nil
    }
    public func configure(_ value: SystemActivitySettings, requestPermission: Bool = false) async {
        generation += 1; let run = generation
        settings = value; volume.setEnabled(value.showVolumeChanges)
        if !value.showApplicationNotifications { localNotification = nil }
        if !value.mirrorVisibleBanners { visibleBanner = nil }
        bannerMirror.configure(value.mirrorVisibleBanners)
        if !value.showVolumeChanges { volumeActivity = nil }
        publish()
        guard value.showApplicationNotifications else { return }
        let center = UNUserNotificationCenter.current()
        if requestPermission {
            do { _ = try await center.requestAuthorization(options: [.alert, .sound]) }
            catch { if generation == run { self.error = error.localizedDescription } }
        }
        let status = await center.notificationSettings().authorizationStatus
        guard generation == run else { return }
        notificationAuthorization = status
    }
    /// Only activities produced by DropSpace or its connected modules enter this method.
    public func notify(title: String, body: String) async {
        guard settings.showApplicationNotifications else { return }
        let run = generation
        let event = NativeActivity(kind: .notification, title: String(title.prefix(160)), body: String(body.prefix(2048)), volume: nil,
                                   expiresAt: Date().addingTimeInterval(5))
        localNotification = event; publish()
        let status = await UNUserNotificationCenter.current().notificationSettings().authorizationStatus
        guard generation == run else { return }
        notificationAuthorization = status
        guard settings.showApplicationNotifications, [.authorized, .provisional].contains(status) else { return }
        let content = UNMutableNotificationContent(); content.title = event.title; content.body = event.body
        do { try await UNUserNotificationCenter.current().add(UNNotificationRequest(identifier: event.id.uuidString, content: content, trigger: nil)) }
        catch { self.error = error.localizedDescription }
    }
    private func publish() {
        expiry?.cancel(); onChange?()
        let now = Date()
        let dates = [localNotification?.expiresAt, visibleBanner?.expiresAt, volumeActivity?.expiresAt].compactMap { $0 }.filter { $0 > now }
        guard let next = dates.min() else { return }
        expiry = Task { [weak self] in
            do { try await Task.sleep(for: .seconds(max(0, next.timeIntervalSinceNow))) } catch { return }
            guard let self, !Task.isCancelled else { return }
            let now = Date()
            if let localNotification, localNotification.expiresAt <= now { self.localNotification = nil }
            if let visibleBanner, visibleBanner.expiresAt <= now { self.visibleBanner = nil }
            if let volumeActivity, volumeActivity.expiresAt <= now { self.volumeActivity = nil }
            publish()
        }
    }
    public func clear() {
        localNotification = nil; visibleBanner = nil; volumeActivity = nil; publish()
    }
    #if DEBUG && DROPSPACE_WINDOW_REVIEW
    /// Exercise the compact view without changing output volume or posting
    /// a notification to the host Mac.
    public func showReviewActivity(_ kind: NativeActivity.Kind) {
        let expiry = Date().addingTimeInterval(15)
        switch kind {
        case .volume:
            volumeActivity = NativeActivity(kind: kind, title: "Volume", body: "68%",
                volume: VolumeSnapshot(percent: 68, muted: false), expiresAt: expiry)
        case .notification:
            localNotification = NativeActivity(kind: kind, title: "传输完成", body: "研究手记.txt",
                volume: nil, expiresAt: expiry)
        }
        publish()
    }
    #endif
    public func stop() {
        generation += 1; bannerMirror.stop(); volume.stop(); clear()
    }
}
