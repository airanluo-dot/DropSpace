# Windows Integration Feasibility

## NetEase enhancement verification boundary

Beta 27 keeps discovery and verification event-driven. A valid timeline whose position
advances plausibly across subscribed events establishes LiveProgress even when the publisher
does not advance LastUpdatedTime; a frozen position still fails. Same-source duplicate
sessions compare normalized publisher-suffix-free titles and complete artist-credit tokens
across common separators, without substring matching. Up to eight same-source candidates
remain subscribed while weak/native and rich/plugin renderers report a track change in
different orders. A late rich-renderer event therefore triggers reselection instead of leaving
controls stuck on the weak renderer; a briefly empty preferred renderer does not evict the
still-live selected control session. Slider dragging is local UI state: 33 ms playback-clock
frames never overwrite the thumb and do not issue native seek calls. Release sends one bounded
seek and temporarily holds the target until the Windows session acknowledges it or the two-second
deadline expires; playback itself is never paused for dragging.

The new enhancement manager uses official independent BetterNCM/InfLink components
and verifies their output through Windows GSMTC. Shuffle/repeat expansion and its acceptance
requirements are removed by D-064. Player restart is bounded and scoped to the verified executable path;
closing to tray is followed by termination of those exact processes when necessary.
Actual native timeline advances, control effects and restored playback preferences are
acceptance evidence. File deployment or enabled-control flags alone are insufficient.
NetEase 3.1.40 is outside upstream documented test ranges; see
`docs/dev/netease-enhancement.md` for the actual target-machine result. No claim of
compatibility with every NetEase version or privilege configuration is made.

Native testing found simultaneous weak/native and richer/plugin sessions with the same
source. The generic selector preserves cross-player priority and prefers the richer session
only when source and nonempty title/artist match (with album/duration conflict checks).
Comparison has a two-second budget; commands and subscriptions use the selected object.
InfLink 3.2.11's initial Shuffle/Repeat state remains null on this host; upstream handlers
toggle rather than honor the requested absolute mode. That historical limitation no longer
blocks the revised core-function acceptance. Verification after restart must rediscover a
live session objects, retiring pre-restart sessions and discarding invalid COM candidates
immediately before re-enumeration. A healthy manager may remain connected. Use separate
connection/discovery/capability diagnostics;
reusing a stale session or treating deployment as success is prohibited.
Windows may temporarily retain DLL mappings after process exit; owned-file replacement and
removal retry only actual access/sharing failures, at most seven attempts/3.15 seconds of
backoff. Persistent failures stay visible; no successful stage receives a fixed sleep.

## Beta.25 runtime and ownership boundary

Beta.25 keeps the x64 Windows build 20348 minimum and treats WinUI native
smoke, real Apple Music/SMTC behavior, Explorer/OLE, mixed-DPI, multi-monitor,
lock/sleep and installer evidence as target-machine gates. Non-async virtual-file
OLE sources synchronously transfer only bounded `STGMEDIUM` ownership before the
source callback returns; byte copying remains on the background import path.
Async-capable sources use their documented start/end operation lifetime. Neither
path moves or deletes the external source.

## Windows 1.4 Beta 5 media and lyrics

`Position` describes the timeline at `LastUpdatedTime`. The session read time and
UI dispatch time are separate. Keep the monotonic anchor through timestamp-only
observations. Treat a new title with the exact old sample as provisional until
the position or timestamp changes. Nonzero media starts apply once at the lyric
boundary. LRC offsets are parsed into the file timing, then the user delay
applies once when selecting a cue. Refresh on foreground return and OS resume.
Minimization suspends hidden drawing, while a Windows power suspension excludes
the sleeping interval from interpolation. If the Island does not observe media,
hiding the final presentation detaches SMTC. One timed original can cover the
first resumed frame after exact metadata, settings and cache checks. Normal
source revalidation still runs. The preview never holds an active player or
publishes an earlier asynchronous translation.

For an opt-in local measurement, start the portable executable with
`DROPSPACE_LYRICS_TRACE` set to a new absolute JSONL path. Use
`scripts/Measure-LyricsTrace.ps1` to summarize the prepared frames. Keep the
original file private. It may contain song metadata, local paths and candidate
IDs. Independent screen and vocal onset markers are optional. See the
[verification record](docs/dev/1.4-beta5-verification.md) for the test sequence
and the distinction between a prepared line and a visibly highlighted one.

## Windows 1.4 Beta 5 translation integration

`AiLyricsService` owns the selected provider and source retirement. Saved keys
are Generic Credentials persisted for this Windows user on this computer.
Endpoint and preset scope are checked on read. Profile metadata is protected
with DPAPI. The connected client does not start a local listener. It can use
a configured OpenAI-compatible service, including a private LAN destination.
Cloud requests require HTTPS and explicit user choice.

The resident worker speaks protocol 1 for translation. It confirms the model
profile and backend before a request. The host validates the selected weight,
CPU or Vulkan executable, or CUDA worker and its DLLs under read-only Windows
file handles. These handles are retained through process exit. A CUDA update
can verify local copies of both cuBLAS files and download only the worker.
Deleting one package must leave the other packages, caches and user files intact.

## Preview.24 Apple Music findings (2026-09-13)

Native playback on Windows build 26200 showed Apple Music updating SMTC timestamps
several times per second while Position advances in whole seconds. Timestamp-only
updates must not reset interpolation; small forward quantization corrections must
not move the word highlight backward. Real seeks remain authoritative. A steady
30-sample native replay using the corrected clock produced no backward steps.
Title and timeline changes can arrive separately; steady-playback evidence does
not prove atomic cross-track metadata/timeline delivery.

Apple Music's audio renderer is package AUMID
`AppleInc.AppleMusicWin_nzyj5cx40ttqa!LibraryServer`. Its UI uses `!App`, and the
renderer is not a child of the UI process. Capturing only the UI tree produced
zero PCM energy. Resolving the exact LibraryServer identity produced 87 spectrum
frames and peak 0.769 in four seconds. Keep application icons tied to the UI
identity; only audio resolution selects the renderer. No whole-device audio
capture or synthetic frequency bars are substituted.

Status labels: **Supported**, **Supported with Win32 interop**, **Complex/validate**, **Limited**, **Deferred**.

## Platform baseline

WinUI 3 is the native UI layer shipped with the Windows App SDK. DropSpace
Beta.25 supports x64 Windows build 20348 and later, including Windows 11. The
app compiles against the pinned 26100 SDK but probes runtime OS/API availability
before using newer capabilities. It supports the recommended per-user Inno Setup
installer, the same unpackaged self-contained single-file x64 EXE as a portable
option, and an MSIX package as an alternative. No deployment path stores runtime
data beside the executable.

The compatibility boundary is implemented in `DropSpace.Core.Compatibility` and
the App-layer Windows adapters. Build 20348 is declared in the target
framework, platform minimum, MSIX/identity manifests, Inno Setup, and update
manifest. A direct Portable launch below that build exits with a diagnostic
marker. Windows 10 keeps the solid base visual, existing Clipboard/Overlay/OLE
paths, and Classic Drag fallback; Mica, modern DWM attributes, Windows Share
identity, and optional PDF/media APIs are capability-gated rather than assumed.
See [compatibility-baseline.md](compatibility-baseline.md) for the evidence
matrix.

## Capability matrix

| Capability | Assessment | Plan |
|---|---|---|
| WinUI 3 shell, controls, theme | Supported | Native XAML/Fluent resources |
| Mica primary window | Supported on Windows 11; fallback on Windows 10 | Runtime capability probe; solid base visual |
| Acrylic transient surfaces | Supported | Use sparingly on flyouts/menus |
| Clipboard change event | Supported with Win32 interop | `AddClipboardFormatListener` + `WM_CLIPBOARDUPDATE` on a stable message-pump HWND |
| Text/image/file clipboard reads | Supported, format-dependent | Snapshot `DataPackageView`, prefer `StorageItems`, handle transient failures |
| Clipboard source app | Limited/best effort | Win32 clipboard-owner window may be absent/stale/indirect |
| Drag files into app | Supported | XAML drag/drop with `StorageItems` |
| Drag files out to Explorer/apps | Supported, compatibility test required | Standard data package/storage items; test targets |
| Global hotkey | Supported with Win32 interop | Dedicated `RegisterHotKey` message thread; configurable Preview.2 Quick Panel shortcut |
| Tray icon | Supported with Win32 interop | `Shell_NotifyIcon`, native menu and restart recovery |
| Hide-to-tray background operation | Supported | Keep desktop process alive; not an OS background task |
| Startup at sign-in | Supported | Per-user `HKCU` Run value, default on, Settings-controlled, `--startup` hidden launch |
| Single instance | Supported | Windows App SDK AppInstance redirection |
| Hidden file-drag reveal | Experimental Smart mode plus Classic fallback | Accessibility drag signals + bounded UIA/MSAA item and input observation create an invisible candidate only; positive OLE file evidence is required before a temporary visible `IDropTarget` is revealed; legacy transparent top-edge target is opt-in |
| Dynamic Island | Supported with WinUI Composition and shaped HWND | Single Compact/Drop Ready/Expanded visual surface |
| Per-monitor DPI placement | Supported with Win32 interop | Physical monitor bounds + effective DPI; DIP-to-pixel conversion at window boundary |
| Persistent monitor identity | Supported with DisplayConfig interop, fallback marked | `DisplayIdentityService` maps GDI/HMONITOR enumeration to a normalized target device path; hashed `MonitorDescriptor.Id` is the settings key and `Handle` remains runtime-only |
| Portable single-file EXE | Supported on Windows App SDK 1.5+ | Unpackaged, Windows App SDK self-contained, .NET self-contained, content extraction enabled |
| SQLite | Supported via library | `Microsoft.Data.Sqlite`, local database |
| File picker | Supported | WinRT picker initialized with HWND where required |
| System file thumbnails | Supported, async | Storage/Shell thumbnail APIs; bounded cache |
| Track arbitrary file moves | Not reliably supported | Explicit Missing and Locate/Replace flow |
| Explorer context menu | Complex | Not MVP/V1.1 unless strong evidence |

## Persistent display identity and placement editing

`MonitorLayoutService` owns runtime bounds, work area, effective DPI and the native `HMONITOR` handle. `DisplayIdentityService` separately calls `GetDisplayConfigBufferSizes`, `QueryDisplayConfig`, and `DisplayConfigGetDeviceInfo` to map the GDI device name to the active target's monitor device path. The normalized path is hashed into a `display:` settings key; if DisplayConfig cannot resolve it, the app uses an explicitly marked `runtime:` fallback for the current process rather than pretending that a handle is a durable identity.

Current settings schema 14 retains `OverlayPlacements`, introduced in schema 9, keyed by that persistent ID. No entry means Automatic; only a `Custom` entry supplies saved X/Y DIP coordinates. Runtime projection clamps to the current work area without writing the clamp back. A schema-8 HMONITOR key is migrated only when its hexadecimal value matches a currently enumerated handle; an unresolved old key is ignored without blocking startup.

The Settings **Adjust Island Position…** action keeps only the selected visual window visible and no-activate, revokes native drop targets on all other monitor islands, captures only the fixed island host, and converts physical pointer deltas to monitor-local DIP from the clamped projection. Automatic projection includes the resolved visible surface offset, while Custom projection has no additional offset. It commits on release and rolls back to saved coordinates on Escape. The Smart observer remains available for the global Escape hook but suppresses candidate creation for the edit; Classic activation hosts are disabled until the edit ends. Runtime-only identities reject Custom placement and expose Automatic-only controls.

## Clipboard monitoring

The unpackaged desktop build registers its stable main-window HWND with `AddClipboardFormatListener` and receives `WM_CLIPBOARDUPDATE` through a narrow window-subclass adapter. The main HWND remains alive while hidden to the tray. The native handler emits only sequence/time metadata; the bounded async capture pipeline reads the current value through WinRT `DataPackageView` on the UI thread. It prefers `StandardDataFormats.StorageItems` for Explorer file/folder copies, then bitmap, then text. Clipboard content can be delayed-rendered, locked, replaced again before async reads complete, or offer several formats.

Implementation requirements:

- Prefer supported standard formats in policy order.
- Bound retries and payload size before decoding where possible; retry only a finite number of times and abandon the old generation if the sequence advances.
- Use `GetClipboardSequenceNumber` to coalesce duplicate notifications and fingerprint information to suppress self-copy loops.
- Treat event occurrence as a hint, not proof that content can be persisted.
- Capture only while the DropSpace process is running.
- Surface listener registration, last notification, observed updates, successful captures, failed reads, dropped signals, and pause state in diagnostics.

Official references: [AddClipboardFormatListener](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-addclipboardformatlistener), [WM_CLIPBOARDUPDATE](https://learn.microsoft.com/en-us/windows/win32/dataxchg/wm-clipboardupdate), [GetClipboardSequenceNumber](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getclipboardsequencenumber), and [Copy and paste in WinUI apps](https://learn.microsoft.com/en-us/windows/apps/develop/communication/copy-and-paste).

## Source-app attribution and exclusions

Win32 `GetClipboardOwner` can return the window that owns the clipboard, but ownership may be null, may change, and may belong to an intermediary/broker rather than the app the user thinks of as the source. Mapping HWND → process → packaged app identity is also not universally stable.

Therefore Smart Drag app exclusions are **best effort** and never marketed as a secure password-manager boundary. Preview.2 exposes comma-separated process exclusions with explicit text that elevated, protected, or short-lived apps may evade identification. Pause recording and clear history remain the reliable controls.

Official reference: [GetClipboardOwner](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getclipboardowner).

## File drag and drop

### Smart Overlay activation (v0.3 Preview)

DropSpace separates two lifecycles per enabled display:

- Smart mode is the default Preview setting. While idle, every visual Overlay is `SW_HIDE`, has an empty HRGN and has revoked `RegisterDragDrop`; no DropSpace HWND owns the monitor's top-center hit point. Display-topology broadcasts use a never-shown, zero-sized ordinary message window, not a topmost edge surface.
- A dedicated observer thread uses `SetWinEventHook(WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS)` for the documented `EVENT_OBJECT_DRAGSTART`, `EVENT_OBJECT_DRAGCANCEL`, and `EVENT_OBJECT_DRAGCOMPLETE` range plus the provider-supplied `EVENT_SYSTEM_DRAGDROPSTART/END` range. Callbacks only enqueue bounded source-window/point signals; they never inspect content, block, suppress, or rewrite input.
- The previous low-level `UiaAddEvent` root subscription was removed: Microsoft marks that API deprecated, and synchronous registration could delay the observer before it entered `GetMessage`. UI Automation and Microsoft Active Accessibility are now bounded point-in-time file-item classifiers on the serialized worker, not message-pump prerequisites.
- `WH_MOUSE_LL`/`WH_KEYBOARD_LL` remain observation-only supporting signals. Mouse-down first records the source surface and, when available, an exact UI Automation/MSAA item. Observation no longer stops merely because the source is unknown. An exact Explorer/Desktop item plus `SM_CXDRAG`/`SM_CYDRAG` takes the evidence fast path, but it still remains invisible until OLE verification. An unknown or non-exact source that crosses the same threshold becomes an invisible generic candidate requiring OLE verification. A documented accessibility drag-start is strong intent evidence even when its provider cannot be classified by process or window class; it is never file-payload proof.
- The asynchronous worker initializes COM on the exact thread used for each UIA inspection. `ElementFromPoint` may be a deeply nested icon/text child, so the worker walks a maximum of sixteen raw-view parents to locate the enclosing Explorer ListItem/TreeItem/DataItem. Blank file-view movement may form only an invisible generic threshold candidate; it cannot reveal a target without positive OLE acceptance.
- Every candidate remains fully invisible while the bounded OLE check is pending. After the probe resolves acceptable file-system/Shell paths or verifies virtual-file materialization support, the Dynamic Island reveals on the pointer's display, offset about 76 physical pixels below the top so it does not compete for the primary Windows Drop Tray strip. One placement policy supplies this same physical anchor to DragApproaching, DragReady, Compact, Expanded, and Dismissing. The fixed host is 440 DIP tall so the offset Expanded surface and native region remain aligned even at 100% DPI.
- Every candidate creates at most one `EphemeralOleDragProbe` centered on the physical pointer point. Its 144×144-pixel window has a real 12-pixel center hole cut with `SetWindowRgn`; the pointer begins in the hole and can cross the ring naturally. It uses `WS_POPUP`, `WS_EX_LAYERED|NOACTIVATE|TOOLWINDOW|TOPMOST`, uniform alpha 1/255 and `MA_NOACTIVATE`, exists for no more than 60 ms, always reports `DROPEFFECT_NONE`, and posts its result so revoke/destroy occur outside `DragEnter`. The service permits one probe and destroys it on result, timeout, release, mode switch, new session, display rebuild, or shutdown.
- `OleFileDataClassifier` is shared by the probe, Classic host and visible Island. It queries `CF_HDROP`, `Shell IDList Array`, and `FileGroupDescriptorW` + `FileContents`, then reads bounded file-path metadata for file-system/Shell acceptance without reading file content. Shell resolution prefers `SHCreateShellItemArrayFromDataObject`; virtual files materialize only after real Drop through bounded indexed streams into a confined, rollback-safe staging batch.
- Classic mode retains the former uniform-alpha 1/255, 960-DIP × 12-physical-pixel `HTCLIENT` top-edge host for compatibility. It is default-off, explicitly warns about title-bar/Drop Tray conflicts, and is destroyed immediately when the user changes mode. Disabled mode provides only main-window, already-visible Overlay and Windows Share entry points.

The accepting OLE targets advertise `DROPEFFECT_COPY`, verify bounded path metadata before Drop, and import accepted paths or materialized virtual files only on Drop. They report only monitor/DPI/bounds/classification/item-count diagnostics. Compact/Expanded and a Smart-revealed target use the same visual registration, classifier and business intake paths. The Smart reveal event is emitted only after the probe resolves acceptable file-system/Shell paths or verifies that virtual-file data supports materialization on Drop; pointer movement, threshold crossing, Explorer/Desktop attribution, accessibility drag events, and `DROPEFFECT_NONE` never reveal it. The low-level hooks observe only session boundaries; there is no injection, input suppression, permanent hot zone, full-screen transparent window, mouse-button scan or cursor polling loop.

The visual Overlay HWND is configured through one checked Win32 boundary. Its WinUI top-level style is preserved, with `WS_EX_TOOLWINDOW|WS_EX_NOACTIVATE`, frame-bearing styles removed and DWM non-client rendering disabled. Windows 11 corner/border attributes are capability-gated. `SetWindowLongPtr`, `SetWindowPos`, `SetWindowRgn`, `ShowWindow`, region construction/combination, client-size alignment, and DWM HRESULTs are checked. A critical failure leaves that Overlay hidden and logs only monitor, scale, OS build, operation, and numeric error values. The physical-pixel client geometry is verified after every placement update.

Preview.24 maps client Surface coordinates to window-relative HRGN coordinates
using the actual client origin. Regions use exclusive right/bottom bounds. A real
WinUI run at 125% DPI exposed the old inset/extra-pixel dark rim; native regression
and light/dark screenshots verify the correction. Surface material and native
radius derive from IslandGeometry's animated values. A bounded SystemBackdropElement
owns the acrylic controller; the fixed host never receives a DWM backdrop. Its
input-active material configuration preserves blur when another window has focus,
while high contrast/disabled effects retain the solid fallback.

### Fullscreen classification

Monitor bounds alone do not imply a full-screen application: the Windows desktop itself covers the monitor. The foreground classifier requires a visible, uncloaked, non-iconic, top-level non-tool window on the target monitor and excludes desktop/shell handles plus `Progman`, `WorkerW`, `Shell_TrayWnd`, and `Shell_SecondaryTrayWnd`. Fullscreen suppression morphs to Hidden and restores from the retained spring state; it does not snap. Drag states override passive suppression.

When a shell drag enters, the known host identifies the monitor, the Core state machine changes targets, and the separate visual surface reveals. Non-active monitors retain only their enabled hosts. Monitor coordinates are physical pixels; host and UI dimensions are DIPs scaled with each monitor's effective DPI. `WM_DISPLAYCHANGE` rebuilds monitor-bound hosts and visual windows.

Official references: [RegisterDragDrop](https://learn.microsoft.com/en-us/windows/win32/api/ole2/nf-ole2-registerdragdrop), [IDropTarget](https://learn.microsoft.com/en-us/windows/win32/api/oleidl/nn-oleidl-idroptarget), and [DragQueryFile](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-dragqueryfilew).

Smart detection uses only documented observation surfaces: [drag event constants](https://learn.microsoft.com/en-us/windows/win32/winauto/event-constants), [SetWinEventHook](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwineventhook), [UI Automation drag support](https://learn.microsoft.com/en-us/windows/win32/winauto/ui-automation-support-for-drag-and-drop), [AccessibleObjectFromPoint](https://learn.microsoft.com/en-us/windows/win32/api/oleacc/nf-oleacc-accessibleobjectfrompoint), [LowLevelMouseProc](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelmouseproc), and the system drag thresholds exposed by [GetSystemMetrics](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getsystemmetrics). Provider coverage is best effort; these signals never replace final OLE validation.

### Drag in

Set `AllowDrop`, inspect advertised formats during `DragOver`, accept copy semantics, and retrieve StorageItems, text, WebLink, or bitmap on Drop/Share. Packaged Share Target advertises `StorageItems`, `Text`, `Uri`, and `Bitmap`; portable/installer builds without package identity disclose that the Windows Share target is unavailable while native DropSpace intake remains available.

### External drag out

Set `CanDrag`/handle `DragStarting`, populate a standard data package with storage items, and let the Windows drag loop negotiate with the target. This is real cross-application transfer, not an in-app animation.

Compatibility matrix must include Explorer/Desktop, common browsers, Office, Photoshop or an available image editor, VS Code, network targets, and elevated/non-elevated boundaries. Some targets may reject folders, virtual items, or cross-integrity interactions.

Official reference: [Windows drag and drop](https://learn.microsoft.com/en-us/windows/apps/design/input/drag-and-drop).

## Global hotkeys

`RegisterHotKey` registers system-wide combinations and reports failure when unavailable. A WinUI window/message hook receives `WM_HOTKEY`; registration must be removed on exit. Reserved combinations and collisions are expected.

- Do not default to `Alt+Space` because Windows window menus and PowerToys Run make it conflict-prone.
- Preview.2 default: `Win+Shift+Space`, configurable.
- Show conflict state and retain a Settings button to test alternatives.
- Elevated foreground apps may create focus/interaction limitations.

Official reference: [RegisterHotKey](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerhotkey).

## System tray

WinUI 3 does not remove the need for Win32 notification-area integration. Use `Shell_NotifyIcon` through a narrow adapter. Re-add after the taskbar/Explorer restart message, support keyboard activation, and destroy icon/menu resources on exit.

Official reference: [Shell_NotifyIcon](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shell_notifyiconw).

## Background operation and lifecycle

“Background” means the desktop process remains alive with no main window and a tray icon. It is not a suspended UWP-style background task or Windows service. Choosing Exit stops capture and closes every Overlay window.

The main window, tray, clipboard service, and Overlay share the same process and single-instance key. Overlay windows are always-on-top only while their surfaces are enabled, never request elevation, and are no-activate except while the user explicitly expands one for controls.

## DropLink and browser sharing

DropLink is Windows-only in Preview.7. Kestrel uses the device certificate for HTTPS, the app advertises `_dropspace._tcp.local` through standard mDNS at `224.0.0.251:5353` when available, and a firewall-degraded state exposes manual pairing/elevated-helper guidance rather than creating a rule silently. Pairing requires bilateral SAS confirmation before DPAPI peer-secret persistence. Nearby Share binds a private IPv4 address only; Internet Share is a separate client-encryption path and does not depend on Windows Share Target registration. Explicit text/URL handoff writes to Temporary Space rather than Clipboard History or the system clipboard.

Use Windows App SDK application lifecycle APIs for activation and single-instance redirection. A second launch redirects to the existing process and activates the window. Shutdown and logoff allow only bounded flushing.

Official references: [App lifecycle activation](https://learn.microsoft.com/en-us/windows/apps/develop/launch/activate-an-app), [App instancing](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/applifecycle/applifecycle-instancing).

## Startup

Installed and portable builds use the current user's standard Run key with an explicitly quoted executable plus `--startup`. It is enabled by default, can be disabled/re-enabled in Settings, follows a moved portable executable on the next manual launch, starts with the main window hidden, and uses the existing single-instance/tray lifecycle. It does not request elevation. The Inno uninstaller deletes only DropSpace's value. Windows may still let the user disable startup centrally; DropSpace never changes system security policy.

## SQLite

SQLite is preferable to JSON because DropSpace needs indexed multi-field search, retention queries, atomic multi-record updates, migrations, and concurrent reads. Use `Microsoft.Data.Sqlite` and parameterized SQL. EF Core is unnecessary for this small schema and adds mapping/startup complexity.

Official reference: [Use SQLite in a Windows app](https://learn.microsoft.com/en-us/windows/apps/develop/data-access/sqlite-data-access).

## Thumbnails

- File/folder: request system thumbnails/icons asynchronously; results can be absent.
- Clipboard images: encode an app-owned original within limits, then create bounded display thumbnails.
- Decode to target size to avoid full-bitmap memory spikes.
- Include DPI/size in cache keys and regenerate on corruption.
- Never block the UI on shell thumbnail providers, especially network/NAS locations.

## File references

Store paths and observed metadata, not `StorageFile` objects across sessions. Files can move, disappear, become inaccessible, or be cloud placeholders. Existence is checked lazily; failed operations update status. Automatic tracking across arbitrary moves is not promised.

## File picker and HWND interop

Desktop WinUI pickers and some shell UI require initialization with the owning HWND. Centralize this in the Windows adapter layer and verify cancellation, multi-window ownership, and DPI behavior.

## Mica and Acrylic

Use Mica for the primary window and Acrylic mainly for transient surfaces; support system fallback and high contrast. Official reference: [System backdrops](https://learn.microsoft.com/en-us/windows/apps/develop/ui/system-backdrops).

## Notifications

MVP prefers inline/tray feedback. App notifications are reserved for failures requiring action while the window is hidden and must not contain clipboard payloads. Packaging identity and activation handling are prerequisites.

## Explorer integration

Preview.9 uses two per-user, static integrations owned by the Installer deployment: the `HKCU\\Software\\Classes\\AllFileSystemObjects\\shell\\DropSpace.SendToSpace` verb and a `DropSpace.lnk` under the current user's `Microsoft\\Windows\\SendTo` folder. Both invoke the installed executable directly with the bounded `--shell-add --source <source> -- <paths>` contract; no Explorer DLL, HKLM registration, elevation, or portable self-registration is used. The classic verb may appear under Windows 11 **Show more options** for the unpackaged Installer route.

Shell intake is handled before normal activation and is relayed through the existing `AppInstance` single-instance owner. It adds normal Space references through `MainViewModel.AddPathsBatchAsync`, never moves/copies/deletes source files, never writes Clipboard History, and never activates the main window solely because Explorer invoked it. Diagnostics contain only source/count/error categories, never paths or filenames. The parser bounds item count and command-line size and accepts Unicode/quoted paths and the SendTo trailing-argument form.

The two integration tasks are opt-in in the Installer UI but default on for new per-user installs: `explorercontext` and `sendtointegration`. Upgrade actions rewrite only DropSpace's exact verb/shortcut targets; uninstall removes only those exact owned entries. Portable accepts the internal command contract for controlled testing but does not register persistent shell integration.

## Biggest technical risks

1. Cross-application drag-out behavior across target apps and integrity levels.
2. Clipboard burst/delayed-rendering behavior without loops or UI-thread stalls.
3. Tray/window lifecycle and clean single-instance activation.
4. Source-app attribution giving users a false privacy guarantee.
5. Image memory/disk growth and thumbnail providers on remote locations.
6. Real Explorer/Desktop drag semantics and mixed-DPI geometry across GPU/display-driver combinations.

Each risk has a dedicated vertical-spike phase before the affected feature is declared committed.

## Windows 11 Drop Tray and Share Target

Drop Tray is Windows Shell UI at the top-center edge formerly shared with DropSpace's passive reveal host. Smart mode avoids that contest by recognizing a bounded candidate first and revealing the temporary target below the primary Drop Tray strip. DropSpace does not fight Shell with larger transparent topmost windows, injection, polling, registry feature flags or repeated `SetWindowPos`.

Two public paths coexist:

- Smart mode: exact Explorer/Desktop items and strong accessibility events use evidence fast paths, but every candidate remains invisible until its short-lived local OLE probe verifies real file data. Classic mode remains available when legacy compatibility is more important than the edge-input trade-off.
- Drop Tray on: a trusted identity build declares `windows.shareTarget` for `StorageItems`. The Share operation uses `ReportStarted`, adds accessible files/folders through `MainViewModel.AddPathsAsync`, then calls `ReportCompleted` or `ReportError`. Redirection through `AppInstance` keeps one database writer.

Microsoft's public Drop Tray description says its **More…** action opens Windows Share. A registered DropSpace target is therefore reachable in the full Share UI. No public contract guarantees that DropSpace is directly pinned in the compact Drop Tray suggestion row; that is Windows version/relevance dependent. No stable public API is documented for querying the Drop Tray toggle. Review the Drop Tray option in Windows Settings → System → Multitasking when troubleshooting a top-edge conflict. The app does not read internal feature flags, change this system setting, or claim to know its current state. The Island settings page keeps the wake-mode selector and compatibility report action without a persistent compatibility warning card.

The external-location identity is `AiranLuo.DropSpace.Identity`, Publisher `CN=airanluo-dot`, Application Id `DropSpace`. The sparse package contains identity/Share metadata and assets; Inno continues to own the self-contained EXE. Trusted signing is mandatory. Unsigned Preview Setup and Portable omit registration and never install certificates. A signed CI build signs EXE, MSIX and identity, verifies the identity, builds Setup with the signed identity, signs Setup, and unregisters identity on uninstall.

Official references: [Receive content with the Share Target contract](https://learn.microsoft.com/en-us/windows/apps/develop/windows-integration/integrate-sharesheet-receive), [grant package identity to an external-location desktop app](https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps), and [Microsoft's Drop Tray Release Preview description](https://blogs.windows.com/windows-insider/2026/04/17/releasing-windows-11-builds-26100-8313-and-26200-8313-to-the-release-preview-channel/).

## In-app update integration

Installer deployments are identified by exact `HKCU\Software\DropSpace\Install\InstallPath` ownership before sparse package identity is considered. Portable has neither a matching installer registration nor package identity. Full MSIX/package deployments remain Windows-managed. The updater launches Inno with structured arguments `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /UPDATE /LOG=<owned path>`; Setup then owns graceful maintenance shutdown and post-success restart. Windows Authenticode validation uses `WinVerifyTrust`, but unattended installation additionally requires the exact compiled DropSpace publisher identity rather than any valid certificate.

Release discovery uses `https://airanluo-dot.github.io/DropSpace/api/v1/releases.json`, then GitHub REST. The official website contract is schema-versioned, bounded to 20 entries and contains only release metadata plus official same-tag GitHub asset identities. GitHub Pages deployment fetches and validates authoritative GitHub Releases metadata and fails closed before build/deploy if that step fails. A response cannot supply an arbitrary executable URL, and later manifest/download verification is unchanged.

## Visible Overlay file drop

Compact/Expanded visible pixels are direct targets. The XAML Surface accepts `StorageItems`; the root HWND uses the shared native classifier for `CF_HDROP` and resolvable Shell IDLists. The Classic top-edge HWND is hidden while stable visible geometry owns input, and any ephemeral Smart verification probe is revoked as soon as the visible target accepts ownership, so targets never overlap. A selected OLE owner is retained through Drop/Leave even if animation changes geometry. Diagnostics record root/descendant `WindowFromPoint`, classification, target kind and accepted counts, never paths or payload content.

D-064 target-machine closeout (2026-09-21): NetEase 3.1.40.205461 with official BetterNCM
1.3.4 / InfLink 3.2.11 passed all 12 required capabilities through one-confirmation install
and reinstall. Both the verifier and generic GSMTC service preserve the dispatcher context
for Windows calls across asynchronous waits; no player-specific command path was added.
Actual DropSpace slider drag, playback and pause passed, and real Apple Music selection,
progress and pause passed. See docs/dev/netease-enhancement.md for evidence and limits.
