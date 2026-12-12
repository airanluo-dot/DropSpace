import Foundation

/// Public commands, input types and mutations correspond to the Windows v1 domains.
/// Only this finite catalog is callable. UI-only authorization is deliberately absent.
public struct AgentCommand: Sendable {
    public enum Domain: Sendable { case content, windows, settings, media, lyrics, packages, transfer }
    public let name: String
    public let domain: Domain
    private let description: String
    private let mutates: Bool
    private let parameters: [String: String]
    private let required: Set<String>

    private init(_ domain: Domain, _ name: String, _ arguments: String, _ mutates: Bool, _ description: String) {
        self.name = name
        self.domain = domain
        self.description = description
        self.mutates = mutates
        var required = Set<String>(), types = [String: String]()
        for field in arguments.split(separator: ",") {
            let parts = field.split(separator: ":")
            let key = String(parts[0].prefix(while: { $0 != "!" }))
            if parts[0].hasSuffix("!") { required.insert(key) }
            types[key] = String(parts[1])
        }
        self.parameters = types
        self.required = required
    }
    public func arguments(_ object: AgentJSON) throws -> AgentArguments {
        let values = try object.fields()
        guard required.isSubset(of: values.keys) else { throw AgentError.invalid("A required argument is missing.") }
        for (key, value) in values {
            switch (parameters[key], value) {
            case ("string", .string), ("boolean", .boolean), ("array", .array), ("object", .object): break
            case ("number", .number(let raw)) where Double(raw)?.isFinite == true: break
            case ("integer", .number(let raw)) where Int(raw) != nil: break
            default: throw AgentError.invalid("Unknown argument or invalid type.")
            }
        }
        return AgentArguments(values)
    }
    private var descriptor: AgentJSON {
        let schema = AgentJSON.object([
            "type": .string("object"),
            "properties": .object(parameters.mapValues { .object(["type": .string($0)]) }),
            "required": .array(required.sorted().map(AgentJSON.string)),
            "additionalProperties": .bool(false)
        ])
        return .object(["name": .string(name), "parameters": schema, "mutates": .bool(mutates), "description": .string(description)])
    }
    public static let catalog: AgentJSON = .object([
        "protocolVersion": .int(AgentProtocol.version),
        "commands": .array(all.values.sorted { $0.name < $1.name }.map(\.descriptor))
    ])
    public static let all = Dictionary(uniqueKeysWithValues: commands.map { ($0.name, $0) })
    private static let commands: [Self] = [
        .init(.content, "items.query", "search:string,source:string,pinnedOnly:boolean,kind:string,status:string,limit:integer,offset:integer", false, "Search stored names and text across Space, Clipboard, pinned, Recent and successful outputs; no disk indexing. Sources: Space, Clipboard, Recent. Limit 1..250, offset 0..100000."),
        .init(.content, "items.get", "id!:string", false, "Read a stored content object and metadata without activating windows. Inline text is capped at 65536 characters; text.characterCount reports total. Use items.read_text/read_bytes for complete paginated content."),
        .init(.content, "items.read_text", "id!:string,offset:integer,count:integer", false, "Read original text by UTF-16 offset (count 1..65536). Start on a character boundary and advance by the returned UTF-16 length. File objects use items.read_bytes or items.preview."),
        .init(.content, "items.read_bytes", "id!:string,offset:integer,count:integer", false, "Read original content bytes from an existing item only. count 1..524288, offset in bytes. Returns base64; no arbitrary path reads. External active writers are rejected."),
        .init(.content, "space.add_text", "text!:string", true, "Add text to Space through its existing content classifier. Maximum follows the configured text limit."),
        .init(.content, "space.add_paths", "paths!:array", true, "Add existing file or directory references to Space. Originals remain in place. Returns the accepted count."),
        .init(.content, "items.copy", "id!:string", true, "Copy text as text or files as native file objects. Availability and recent-file stability are checked."),
        .init(.content, "items.copy_path", "id!:string", true, "Explicitly copy a file path as plain text; separate from copying a file object."),
        .init(.content, "items.open", "id!:string", true, "Open an available item using its default macOS application."),
        .init(.content, "items.reveal", "id!:string", true, "Reveal a referenced file in Finder."),
        .init(.content, "items.relocate", "id!:string,path!:string", true, "Replace a missing file reference using the existing relocation validator; does not move external files."),
        .init(.content, "items.pin", "id!:string,pinned!:boolean", true, "Set an object's pinned state using shared undo and mutation ownership."),
        .init(.content, "items.remove", "id!:string", true, "Remove a record through the existing undo flow. Never deletes the external original."),
        .init(.content, "items.undo", "", true, "Undo the current reversible workspace operation."),
        .init(.content, "items.export_image", "id!:string,path!:string", true, "Export a stored clipboard image using the existing payload exporter. An existing destination requires native overwrite confirmation."),
        .init(.content, "items.preview", "id!:string,page:integer,width:integer,includeBytes:boolean", false, "Read a bounded existing preview. Image bytes are omitted unless includeBytes is true; width 64..2048, page 1..10000."),
        .init(.content, "clipboard.status", "", false, "Read capture pause state and clear undo status."),
        .init(.content, "clipboard.pause", "paused!:boolean", true, "Pause or resume existing clipboard capture."),
        .init(.content, "clipboard.clear_preview", "range!:string", false, "Count records affected by LastHour, Today or All clipboard cleanup."),
        .init(.content, "clipboard.clear", "range!:string", true, "Show the existing cleanup warning in the native app, then clear clipboard history with undo. External files are unaffected."),
        .init(.content, "recent.directories", "", false, "List explicitly selected relay folders and availability reasons. No directory is enabled by this read."),
        .init(.content, "recent.directory_add", "path!:string", true, "Enable relay for one selected local folder's current level. Existing files are not imported."),
        .init(.content, "recent.directory_pause", "path!:string,paused!:boolean", true, "Pause or resume a configured relay folder."),
        .init(.content, "recent.directory_remove", "path!:string", true, "Stop watching a folder. Retained content and original files are unaffected."),
        .init(.content, "recent.retain", "id!:string", true, "Keep the same Recent object in Space, preserving identity."),
        .init(.content, "recent.remove", "id!:string", true, "Remove a recent candidate record without deleting its original."),
        .init(.content, "recent.refresh", "id!:string", true, "Recheck a recent or retained file's stability and availability."),
        .init(.content, "recent.cleanup", "", true, "Apply configured age/count limits to unprotected Recent candidates; never deletes external originals."),
        .init(.content, "reference.open", "id!:string", true, "Explicitly open the single image/text reference window for the same stored object. Missing or waiting content shows its current availability state."),
        .init(.content, "reference.state", "", false, "Read reference-window identity and presentation state without activating it."),
        .init(.content, "reference.close", "", true, "Close reference viewing; the content record remains."),
        .init(.content, "reference.topmost", "enabled!:boolean", true, "Set whether the existing reference window stays above other windows; does not activate it."),
        .init(.content, "reference.zoom", "scale:number,fit:boolean", true, "Set image scale 0.05..8 or fit to window. Does not activate the reference."),
        .init(.content, "reference.move_resize", "x!:integer,y!:integer,width!:integer,height!:integer", true, "Move and resize the existing reference window without activating it, using macOS points."),
        .init(.content, "reference.scroll", "horizontal:integer,vertical!:integer", true, "Scroll long text or a zoomed image in the existing reference window (DIPs, 0..100000000). Does not activate it."),
        .init(.content, "actions.list", "id!:string", false, "Discover existing action descriptors and per-item availability."),
        .init(.content, "actions.execute", "id:string,ids:array,action!:string,destinationDirectory:string,outputFormat:string,width:integer,height:integer,keepAspectRatio:boolean", true, "Execute a declared built-in item action (including ZIP and image processing) with shared validation/output registration. Transfer/share actions use their dedicated commands."),
        .init(.windows, "app.state", "", false, "Read the current app version, main section, status and undo availability without showing windows."),
        .init(.windows, "windows.show", "", true, "Explicitly show the existing main window."),
        .init(.windows, "windows.hide", "", true, "Hide the main window while keeping DropSpace running in the menu bar."),
        .init(.windows, "windows.navigate", "section!:string", true, "Show Space, Clipboard, Pinned, Recent or Music in the workspace, or open Settings."),
        .init(.windows, "windows.exit", "", true, "Request normal application shutdown. The connection can close as shutdown completes."),
        .init(.settings, "settings.open", "page!:string", true, "Open a native settings page: General, Island, Shortcuts, Relay, Widgets, DLC, Downloads, SystemActivities, Devices, Updates or About."),
        .init(.settings, "settings.get", "", false, "Read app preferences and writable top-level fields. Agent credentials, bindings and account session secrets are never included. Relay directories use recent commands."),
        .init(.settings, "settings.patch", "patch!:object", true, "Merge camelCase preferences through the existing settings coordinator. Unknown/internal fields fail. No credentials or authorization settings. Native privacy prompts are retained; missing AI resources open DLC and apply no part of the patch."),
        .init(.windows, "island.state", "", false, "Read the shared island state, retrieval query, filter and selected content identity without activating it."),
        .init(.windows, "island.search", "query:string,filter:integer", true, "Explicitly open unified retrieval through the same global-hotkey path. Filter: 0 all, 1 recent, 2 pinned."),
        .init(.windows, "island.open", "page:string", true, "Open the island on Widgets, Music, Files or Clipboard using its existing state owner."),
        .init(.windows, "island.collapse", "", true, "Collapse the island without closing an independent reference window."),
        .init(.windows, "island.dismiss", "", true, "Dismiss the island using its existing state policy."),
        .init(.settings, "widgets.state", "", false, "Read currently sampled widgets and timer states. This read does not start background sampling."),
        .init(.settings, "widgets.timer", "timer!:string,operation!:string,minutes:integer", true, "Operate FocusTimer or Countdown: toggle, reset or duration (minutes 1..1440)."),
        .init(.settings, "widgets.stopwatch", "operation!:string", true, "Toggle or reset the existing stopwatch."),
        .init(.settings, "widgets.calculator", "", true, "Open the macOS Calculator app using its system location."),
        .init(.windows, "activities.state", "", false, "Read the current DropSpace notification or volume activity. Third-party system banner text is never returned."),
        .init(.windows, "activities.dismiss", "", true, "Dismiss the current Island activity. Notification Center is unchanged."),
        .init(.settings, "storage.status", "", false, "Read the app storage location and refreshed storage summary."),
        .init(.media, "music.state", "", false, "Read current media capabilities, source, position and availability; album image bytes are excluded."),
        .init(.media, "music.window_state", "", false, "Read the independent music window state without opening it."),
        .init(.media, "music.window_open", "", true, "Explicitly open or activate the single shared-session music window."),
        .init(.media, "music.window_close", "", true, "Close only the independent music window; playback and the island continue."),
        .init(.media, "music.window_lyrics", "visible!:boolean", true, "Show or hide the lyrics column in an already open music window."),
        .init(.media, "music.window_translation", "enabled!:boolean", true, "Set the shared secondary-lyrics preference from an already open music window."),
        .init(.media, "volume.state", "", false, "Read macOS system master volume, distinct from any player's volume."),
        .init(.media, "volume.set", "percent!:integer", true, "Set macOS system master volume from 0 to 100; a nonzero level also unmutes the endpoint."),
        .init(.media, "volume.mute", "muted!:boolean", true, "Mute or unmute the macOS system output endpoint."),
        .init(.media, "music.play_pause", "", true, "Request play/pause from the existing macOS media-session owner. Fails if the publisher does not expose the required capability."),
        .init(.media, "music.next", "", true, "Request the next track from the current media publisher."),
        .init(.media, "music.previous", "", true, "Request the previous track from the current media publisher."),
        .init(.media, "music.seek", "seconds!:number", true, "Seek to seconds from the start of the current track within its known duration."),
        .init(.media, "music.restart", "", true, "Run the existing bounded media reconnect operation."),
        .init(.lyrics, "lyrics.get", "", false, "Read current lyrics, translated lines, status and active line. Settings use settings.patch."),
        .init(.lyrics, "lyrics.clear_cache", "", true, "Ask in the native app before clearing the existing lyrics/translation cache."),
        .init(.lyrics, "ai.status", "", false, "Read actual AI execution/backend state and cache status; this is not a capability claim about untested hardware."),
        .init(.lyrics, "ai.resume", "", true, "Resume translation after its existing circuit pause."),
        .init(.lyrics, "ai.retry_gpu", "", true, "Run the existing GPU retry path and report resulting execution state."),
        .init(.lyrics, "ai.model_inspect", "id!:string", false, "Inspect a declared local lyric model's installed resources. Model downloads/deletion use dlc commands."),
        .init(.lyrics, "music.qq_status", "", false, "Read QQ Music sign-in state without cookies, credentials or browser data."),
        .init(.lyrics, "music.qq_login", "", true, "Open the existing native QQ Music login window. The user completes sign-in; no credentials are accepted over this API."),
        .init(.lyrics, "music.qq_verify", "", true, "Verify the currently saved QQ Music session without exposing credentials."),
        .init(.lyrics, "music.qq_sign_out", "", true, "Sign out of the existing QQ Music session."),
        .init(.media, "music.netease_inspect", "", false, "Inspect the installed Mac NetEase player and native playback capabilities."),
        .init(.media, "music.netease_install", "reinstall:boolean", true, "Ask to enable or reconnect the native NetEase controls. Accessibility permission remains a System Settings choice."),
        .init(.media, "music.netease_update", "", true, "Refresh the active macOS NetEase adapter after a player update."),
        .init(.media, "music.netease_remove", "", true, "Disconnect the native NetEase adapter. The player and system permissions are unchanged."),
        .init(.packages, "downloads.list", "historyLimit:integer", false, "Read ordinary downloads and bounded completed history (limit 0..500)."),
        .init(.packages, "downloads.get", "id!:string", false, "Read an ordinary download by task identifier."),
        .init(.packages, "downloads.enqueue", "url!:string,directory:string,fileName:string", true, "Queue an ordinary HTTP(S) download using existing filename/conflict handling and configured output location. Does not claim completion."),
        .init(.packages, "downloads.pause", "id!:string", true, "Pause an existing ordinary download."),
        .init(.packages, "downloads.resume", "id!:string", true, "Resume an existing paused or failed ordinary download using its existing state policy."),
        .init(.packages, "downloads.cancel", "id!:string", true, "Cancel an existing ordinary download through the downloader's cleanup owner."),
        .init(.packages, "downloads.remove_history", "id!:string", true, "Remove completed/cancelled history only; the published file is retained."),
        .init(.packages, "dlc.list", "", false, "Read built-in optional resource package inventory and actual installation/operation state."),
        .init(.packages, "dlc.refresh", "", true, "Refresh resource package inspection through the existing DLC owner."),
        .init(.packages, "dlc.download", "id!:string", true, "Confirm a package download or enable the native NetEase connection in the app. Returns actual package state."),
        .init(.packages, "dlc.delete", "id!:string", true, "Confirm deletion of an app-owned resource package or disconnect the native NetEase integration. Original files and the music app are preserved."),
        .init(.packages, "dlc.cancel", "id!:string", true, "Request cancellation of a resource download through its existing owner."),
        .init(.packages, "modules.list", "", false, "Discover official modules, installed states, declared UI actions and settings. No arbitrary package/assembly loading."),
        .init(.packages, "modules.refresh", "", true, "Refresh the existing official module catalog."),
        .init(.packages, "modules.install", "id!:string", true, "Install/update a declared official module through verified package staging and compatibility checks."),
        .init(.packages, "modules.enable", "id!:string", true, "Enable an installed official module through its existing runtime."),
        .init(.packages, "modules.disable", "id!:string", true, "Disable a module and retire its worker/UI contributions using the runtime lifecycle owner."),
        .init(.packages, "modules.uninstall", "id!:string", true, "Uninstall a module while retaining module data, using its existing bounded worker retirement and cleanup."),
        .init(.packages, "modules.retry_cleanup", "id!:string", true, "Retry pending module cleanup through the scoped package owner."),
        .init(.packages, "modules.clear_data", "id!:string", true, "Ask in the native app before clearing a disabled module's own data. Never deletes host or other module data."),
        .init(.packages, "modules.settings_get", "id!:string", false, "Read an official module's declared local settings."),
        .init(.packages, "modules.settings_set", "id!:string,key!:string,value!:string", true, "Write a declared module setting through the existing schema and running-generation validator."),
        .init(.packages, "modules.invoke", "id!:string,action!:string,input!:object", true, "Invoke only an action declared by a running official module's manifest. The runtime validates identity, bounded protocol and generation."),
        .init(.packages, "updates.status", "", false, "Read current update status, candidate and downloaded package validation state; no network request."),
        .init(.packages, "updates.check", "", true, "Run the existing manual update check against the configured update channel."),
        .init(.packages, "updates.download", "", true, "Download the current update candidate through the existing verified updater."),
        .init(.packages, "updates.install", "", true, "Ask in the native app before requesting normal installation of a ready verified update; the connection may close as the app exits."),
        .init(.packages, "updates.open_location", "", true, "Reveal the ready update's local download directory through the existing shell action."),
        .init(.packages, "updates.release_notes", "", true, "Open the current update release notes through the existing validated link action."),
        .init(.transfer, "devices.status", "", false, "Read device handoff and cross-device clipboard status."),
        .init(.transfer, "devices.list", "", false, "List known peers without exposing device secrets."),
        .init(.transfer, "devices.discover", "seconds:integer", false, "Discover nearby devices using the existing enabled handoff service."),
        .init(.transfer, "devices.pair", "deviceId!:string", true, "Pair a discovered device. The user must compare and confirm the short code in DropSpace."),
        .init(.transfer, "devices.unpair", "peerId!:string", true, "Remove trust and clipboard selection for a paired device after native confirmation."),
        .init(.transfer, "transfers.list", "", false, "Read active outgoing transfers."),
        .init(.transfer, "transfers.history", "offset:integer,limit:integer", false, "Read persisted send/receive history with bounded pagination."),
        .init(.transfer, "transfers.cancel", "id!:string", true, "Request cancellation of an outgoing transfer; inspect the task for its final outcome."),
        .init(.transfer, "transfers.clear_completed", "", true, "Clear completed outgoing task cards; does not delete files."),
        .init(.transfer, "transfers.send_items", "peerId!:string,itemIds!:array", true, "Start sending selected existing file objects to a discovered trusted peer; returns the task ID."),
        .init(.transfer, "transfers.send_text", "peerId!:string,text!:string,kind:string,label:string", true, "Send explicit text or a URL to a discovered trusted peer."),
        .init(.transfer, "transfers.respond", "sessionId!:string,accept!:boolean", true, "Approve or reject a current incoming offer using the existing host validation and native confirmation for acceptance."),
        .init(.transfer, "clipboard.peers", "", false, "Read selected cross-device clipboard channels."),
        .init(.transfer, "clipboard.configure_peer", "peerId!:string,mode!:string", true, "Set a trusted discovered peer's clipboard mode using the existing settings owner."),
        .init(.transfer, "clipboard.remove_peer", "peerId!:string", true, "Remove one cross-device clipboard channel without unpairing the device."),
        .init(.transfer, "clipboard.send_item", "peerId!:string,itemId!:string", true, "Send an existing supported text, URL or image object to a trusted discovered peer."),
        .init(.transfer, "shares.list", "", false, "Read nearby shares and locally revocable encrypted-share IDs; no backend credentials are returned."),
        .init(.transfer, "shares.get_nearby", "id!:string", false, "Read an existing nearby share descriptor, including its user-facing share URL."),
        .init(.transfer, "shares.create_nearby", "itemIds!:array", true, "Create a nearby share for existing objects using the current App share settings."),
        .init(.transfer, "shares.create_internet", "itemIds!:array,lifetimeMinutes:integer", true, "Create an encrypted Internet share using the already configured backend and App limits."),
        .init(.transfer, "shares.revoke_nearby", "id!:string", true, "Revoke a nearby share without deleting its original files."),
        .init(.transfer, "shares.revoke_internet", "id!:string", true, "Revoke an encrypted Internet share using the locally owned revoke handle."),
    ]
}
