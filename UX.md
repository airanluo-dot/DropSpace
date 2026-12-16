# DropSpace UX Specification

## v0.3.1 Beta16 native-translation priority

AI lyrics retain the generation switch, model controls and progressive display.
New installations enable built-in translation and both display switches. A
download is still required for local inference. Music and the Island share
Show secondary lyrics. The Music window has a separate Translation switch.
A timed line in that window seeks to its displayed start if the player allows it.
The independently saved translation target is permanently Simplified Chinese or English;
an explicitly chosen target survives interface switching. Before a manual choice, Chinese
interfaces default to Chinese and all other interfaces to English. Originals already in that
language start no translation-model load, download prompt, queue or inference.
Any valid target-language native translation suppresses AI for the entire track;
partial native coverage displays its original gaps. A late native translation
restores provider content and gaps and removes visible AI from that candidate.
The bundled offline language model adds no setup screen or first-use download.

## Beta 28 Music hierarchy and generic lyrics

Music presents Now Playing and the bounded lyric viewport as separate Windows 11 card surfaces.
The card boundary is the pointer-wheel safety boundary: page scrolling continues outside it and
lyric scrolling is intentionally local inside it without also moving the page. The media source is playback metadata, not an
unlabeled line between sections. Music keeps only a NetEase enhancement navigation entry at the
bottom, after media application settings. Installation and management belong to Settings → DLC.

Lyric loading is player-agnostic. Track and album artists are alternative credits, every online
provider can recover from an overly narrow artist-qualified search with a bounded title-only
search, and a late duration causes one stronger retry when no lyrics were found. Wrong artists,
conflicting versions and stale results remain rejected.

Online source settings read in execution order: preferred source, optional backup source, then a
separate “search remaining providers” switch. No backup plus switch off means preferred-only;
the remaining-provider switch stays available when no backup is selected.

## Beta 27 lyrics and NetEase compatibility

Lyrics should recover from harmless metadata differences instead of showing Not found:
featured-artist/remaster decorations, a primary versus complete artist list, a missing or
reissue album and a small duration offset are acceptable when the remaining identity is
strong. Wrong artists, incompatible live/remix variants and large duration conflicts remain
rejected. The UI state model is unchanged: Loading, Found, Not found and Failed still refer
only to the current media identity, and fallback never displays a stale track's document.

When NetEase exposes duplicate weak/rich SMTC sessions, common artist delimiters and a
publisher title suffix do not prevent selection of the richer timeline/seek session. A real
event-driven position advance counts as live progress even if LastUpdatedTime stays stable.
The progress slider owns its thumb while it is being dragged: playback continues, frame updates
do not overwrite the preview position, and no seek is sent until release. Release submits one
final target and holds it briefly until the player acknowledges it, preventing snap-back flicker.

## NetEase enhancement card

Settings → DLC owns the enhancement card and application-owned state, including install, update,
reinstall and remove actions. It classifies the card under Installed or Not installed using verified
package inventory, like other components. In-flight work retains its position; completed work is
regrouped using the refreshed inventory. Music's bottom entry only navigates to DLC.
One confirmation names InfLink-rs,
independent third-party components, the player restart and brief playback-control verification.
The operation survives navigation and reports detecting/preparing/installing/restarting/verifying
states with an indeterminate progress indicator; no fabricated percentage. Only actual complete
Windows media evidence displays Enhanced. Update/reinstall/remove controls apply to managed
installations. Errors explain recovery without exposing paths or implementation details by default.
Shuffle/repeat controls are removed from this slice's Music surfaces and acceptance flow.
Verification reports the failing stage when Windows connection, session discovery, metadata,
timeline or controls cannot be established; stale pre-restart sessions cannot imply success.

## Beta 26 amended island and settings

Use the existing side rails for Widgets → Music → Files → Clipboard. Hide the
left rail on Widgets and the right rail on Clipboard. Playback updates retain
the selected expanded page. A drag temporarily presents the Files drop target.
The widget editor uses 4 rows by 8 columns. All widgets offer 1×1, 2×1 and 2×2.
The default fills the first two rows with a clock, two wide cards and eight
small shortcuts and indicators. Saved arrangements and empty slots stay intact.
Dragging changes widget position; selecting a widget shows an accent border,
bold label and accessible selected status. Adding from the library scans vacant
contiguous cells and never moves existing widgets. Insufficient space shows a
localized error. Dragging places or moves widgets; dragging back to the library
removes them. The selected widget retains shape buttons for size changes and an
explicit Remove action. Row/column numeric inputs are not part of this editor.
Undo becomes available after a layout change commits, and remains unavailable
while layout edits are still saving. Failed or unchanged edits preserve the
previous successful undo step.
Music is a main-window navigation destination. Settings categories are General,
Island, Widgets, System activities, Devices and sharing, Updates, About. Keep
native control labels, keyboard alternatives, and visible save/action errors.
Settings apply immediately without success notices or Save/Apply actions. Only
island position retains explicit confirmation. Widget position/size changes and
valid exclusion text changes commit directly; language refreshes in place.
Keyboard shortcuts have a dedicated settings page grouped by Global, Main window and
fixed context controls. Global and window commands use click-to-record combinations,
conflict validation and explicit Save/Cancel. Modified main-window shortcuts persist
and rebind immediately; standard context controls retain their native behavior.
The Clipboard page names pin state and record removal explicitly and links to
the full history. These changes are under validation, not a released snapshot.

Beta 26 keeps lyric content tied to the current media identity. Expanded Music
shows loading, not-found and failed states; compact lyric scrolling uses the
track-relative clock and resets on session changes, layout changes, DPI changes
and disabled lyrics.

Artwork load failure leaves the new track's metadata available with no cover;
ShowArtwork applies to both expanded and main Music surfaces. Play/Pause is
enabled only for the action supported in the current playback state. Estimated
position does not rewind merely because metadata callbacks are sparse, and
explicitly timed lyrics disappear during gaps after their declared end.
Translation lines attach to their nearest original once, so opening credits do
not repeat the first sung line's translation when timestamps coincide.

## Widget controls (local development after v0.3.2-beta.3)

The default layout includes the Music window widget. Activating it opens or restores
the single independent music window without changing playback or rearranging existing widgets.
The opt-in Island setting hides automatic island presentations while that window is visible;
minimizing or closing it restores the current presence rules, not the previous expanded state.
Manual retrieval, file dragging and position editing remain usable. Once the temporary interaction
ends, automatic hiding resumes. Resident, logo, fullscreen, activity and media preferences are
retained; none can independently override this suppression.

Focus timer and Timer keep their 25-minute and 5-minute defaults. Activate the
time readout, or open its context menu, to choose Duration: 1, 5, 10, 15, 25,
45 or 60 minutes. Choosing a duration pauses and resets that timer; Start/Pause
remains a separate action. Reset returns to the chosen duration. These timers
and their duration choices last for the current App session and remain independent.
Hiding the island does not pause a running timer. The readout rounds remaining
time up to whole seconds and shows zero only once the deadline is reached.
Timer menus close when their view is hidden, rebuilt or replaced. Their reset action is labeled
“Reset timer”.

Native widgets use consistent system icons alongside their localized names.
Calculator and Pinned Items accept one activation at a time. Retrying a failed
action restores its icon; closing or replacing the widget view prevents a late
result from reopening the main window or replacing current feedback.

## Experience goal

DropSpace should feel like a compact system utility, not a content dashboard. The common path is: capture silently, locate quickly, act once, disappear.

## Information architecture

- **Space**: user-curated staging area and default page.
- **Clipboard**: automatic chronological history with recording status.
- **Pinned**: saved filter spanning both sources.
- **Settings**: behavior, retention, appearance, and privacy.
- **Global search**: searches all collections while preserving source identity.
- **Top Overlay**: one Dynamic Island over the same Temporary Space state and actions.

Pinned is not a store and the Overlay is not a second product or page. Clipboard items never make the Overlay persist.

A system close command on the keyboard-opened island dismisses it so it can be
opened again. Exiting DropSpace still closes its windows normally.

Switching collections retires the previous collection's selection and paging
position while the new destination loads. A failed load shows an operation
message without presenting old items as the new collection. Refreshing the same
collection keeps its existing items available if the replacement query fails.
A newer destination selected from the main window or island retires older pending
navigation feedback and search-focus requests, including requests waiting for a
settings save. Returning to the same destination still counts as a newer request.
Pinned and Clipboard actions also recheck their originating Island view before
opening the main window; hiding or position-editing that view retires the request.
The Clipboard island retains its last accepted cards while refreshing. After all
of its windows hide, reopening ignores results and errors from the old view.
A successful refresh clears a previous refresh error; a failed Copy, Pin or Remove
remains visible until the next user action, since refreshing does not retry it.
A pending Pin action disables that card's Pin control. When the operation ends, its
checked state follows the last known card value again, including after an error.
Refreshing keeps existing cards with the same record ID and their pending action
state. Removed cards retire their old presentation; older snapshots cannot revive
a card already retired in the current view.
An action that finishes after its card or visible session has retired does not
publish an old failure into the current list. Current operation errors remain visible.

## Updates

Settings exposes automatic check/download toggles, Stable/Beta channel, current version, last check, state, manual check, download, install/open-location, and release-notes actions. Automatic checking belongs to the process lifetime and runs at most once after normal Tray/Clipboard/Overlay/database startup; reopening a window never checks again. A failed startup check is quiet and visible only as status. Manual checks can repeat and share an in-flight request.

Stable accepts only final releases. Beta accepts prereleases and final releases and chooses the highest SemVer above the running build, so a Beta user receives a newer Stable and never downgrades after switching channels. Historical Preview tags and settings remain readable for compatibility. Installer users can enable automatic installation of verified official updates, including unsigned releases; it is off by default. Portable shows a verified-download workflow; Package/MSIX says Windows manages updates.

## Main window

- Default size: 980 × 680 effective pixels; minimum 720 × 520.
- Restores last normal bounds only when they intersect a current display work area.
- Custom title bar contains app identity, drag region, search entry, and caption buttons.
- Left `NavigationView` contains Space, Clipboard, Pinned; Settings is footer-aligned.
- Content header contains page title, item count/status, view/filter controls, and one contextual action.
- List is the default density; an image-friendly grid may follow after MVP evidence.

## Navigation

- Selection persists per session.
- Back returns from detail/preview, not between top-level pages.
- Ctrl+1 Space, Ctrl+2 Clipboard, Ctrl+3 Pinned, Ctrl+, Settings.
- Search results open in place and keep the query when returning.

## Space

- Whole content well accepts drops, but interactive controls do not.
- Empty state teaches exactly one action: drag files or folders here.
- A new batch appears together when validation completes.
- Default primary action: Open. Folder opens in Explorer; file uses system association.
- Remove is named “Remove from DropSpace”; no source-delete command exists.
- Missing items retain title/path context and expose Locate, Replace Reference, Remove.

## Clipboard

- Top status strip always says Recording, Paused, or Error.
- Items group into Today, Yesterday, Earlier without hiding exact timestamps from accessibility or details.
- Clicking text selects the row; explicit Copy is the primary action to avoid accidental clipboard loops.
- Images open a local preview dialog/page with Copy and Export.
- Clear menu offers Last hour, Today, All; All requires confirmation and states that pinned items are kept by default.

## Pinned

- Same item components and actions as source pages.
- Every item displays a small Space or Clipboard source label.
- Unpin does not remove the item.

## Search

- Ctrl+F focuses global search; Esc first clears query, second returns focus.
- Query runs after a short debounce and Enter acts on the selected result.
- Result rows highlight matched title/domain fragments without altering accessible names.
- Filters: All, Space, Clipboard; type; pinned; available/missing.
- Search never indexes bytes inside arbitrary files in MVP.

## Top Overlay

- With zero Temporary Space items and no drag, Smart mode leaves every visual Overlay hidden with an empty region and no registered OLE target. It does not create a top-edge input window. Exact Explorer/Desktop item evidence and strong accessibility drag-start evidence take the evidence fast path, but remain invisible until positive file-like OLE evidence arrives. An unknown/non-exact press crossing the Windows drag threshold creates one invisible 60 ms hollow local OLE verification ring. File evidence then commits the matching reveal about 76 physical pixels below the edge; non-file/timeout never reveals it. Traditional top-edge mode restores the former 1/255-alpha 12-physical-pixel compatibility band only when the user explicitly selects it.
- A valid storage-item drag enters `DragApproaching`, grows to `DragReady`, and states that dropping adds references without moving originals.
- A successful drop becomes Compact. One item shows a short title; several show a count. Clipboard captures do not affect visibility.
- Clicking Compact opens a bounded Expanded surface with up to five recent items, Open, Pin, Remove Reference, external drag-out, and Open DropSpace.
- Removing the last Temporary item enters an interruptible dismissal and returns to Hidden. A new drag or item can reverse the target before dismissal completes.
- Dynamic Island has an 8-DIP top gap and full corners. Its Compact, Drop Ready and Expanded states morph without recreating business state.

### Direct placement adjustment (Preview.5)

An enabled right-button hold must remain valid until placement editing starts.
Releasing the button, hiding or suppressing the island, or disabling the gesture
retires its pending request. The explicit Settings entry can still open the editor.

Settings keeps the precise X/Y editor and adds **Adjust Island Position…** for the selected monitor. Activating it arms only that monitor's visible Dynamic Island; every other monitor island is hidden and its native drop target is revoked until the edit ends. The fixed host remains no-activate and no full-screen overlay is created. A pointer press on the island captures the pointer, movement previews physical-pixel deltas converted to monitor-local DIP from the currently clamped projection, including the visible surface's Smart-mode offset, and the hint says “Drag to move · Esc to cancel”. Only the compact footprint limits dragging. Release presents Apply and Cancel beside the compact body. Apply saves the projected coordinates and switches that monitor to Custom. Standard expansion stays centered below its top edge when space permits. At an obstructed edge, the Island opens toward the available space on that axis. Escape restores the saved entry without writing settings. Smart Drag candidate creation, probe verification, and Classic activation surfaces are suppressed for the edit. Runtime-only display identities remain Automatic-only and show a localized explanation while Custom, X/Y, Apply, and Adjust are disabled.

## Settings

On Windows 1.4 Beta 3, General groups language, appearance, window behavior, optional
pages and storage. Clipboard owns recording, limits and retention. The settings search
uses local control labels. Enter selects the first match, opens its group and moves to
the setting. If an option depends on a different mode, expose its controlling choice
without switching modes. The search shortcut in Settings stays on that page.

Music keeps AI translation under its existing expander. Show one source selector.
Built-in mode exposes model and acceleration choices. Connected modes show a saved
profile selector, connection state, usage and profile actions. Open the profile editor
in a native dialog. Keep advanced parameters folded and the key masked by default.
Confirm the destination before activating a connected service. Cancel preserves the
previous choice. Search leads to the controlling setting without changing the source.

Space and Pinned link to Quick Actions, Clipboard links to recording preferences,
and Music offers a menu of sections in the current page. Keep the existing shortcuts,
optional page visibility, native actions and save behavior.

- Uses standard Windows settings rows with label, short description, and control.
- Dangerous clear actions live in Privacy, separated from ordinary toggles.
- “Exclude apps” (V1.1) includes the copy: “Best effort. Some clipboard changes cannot be attributed to an app.”
- Changes apply immediately unless a restart is technically required; required restart is stated before saving.
- Top interface settings provide Smart/Traditional/Disabled file-drag wake, System/Full/Reduced motion, Automatic/Primary monitor, and display language: follow system plus ten native-name choices in `localization/languages.json`. System motion follows Windows `UISettings.AnimationsEnabled`; system language matches ordered preferences, exact codes, Chinese scripts/regions, language aliases and English fallback. Language refreshes windows, menus, dynamic prompts and accessibility live; the separate lyric target remains Simplified Chinese/English. See [interface localization](docs/dev/interface-localization.md).

- Island appearance offers Follow (default), Light, and Dark, applies immediately, and persists independently from the settings-window appearance. Follow uses Windows app appearance when Windows system and app modes differ.
- Island content priority offers Music (default) and Temporary Space. It chooses compact and expanded defaults when both are available. Active user page selections are retained while available, including across expansion and collapse; losing that content falls back to the available content. Changing the setting deliberately reapplies the selected default.

## System tray

- Left click opens/activates the main window.
- Right click opens a native menu: Open, Pause/Resume, Clear history, Exit.
- Closing to tray shows a one-time explanation; it never repeats unless reset.
- Exit is final and stops clipboard capture.

## Context menus

Order: primary action; Copy/Open variants; Pin; Locate/Replace when relevant; Remove last. Use standard icons only for familiar actions. Keyboard invocation opens at focused item.

## Drag and drop

### Drag in

1. On enter, validate advertised formats without reading full payloads.
2. Show a page-level target and action wording.
3. On drop, read storage items, normalize references, and create one batch.
4. Report accepted and rejected counts without blocking successful items.

The main Space well continues to use WinUI `StorageItems`; every native target shares one classifier for `CF_HDROP`, Shell IDLists and virtual-file descriptors. File-system paths and Shell items that resolve to paths converge on `MainViewModel.AddPathsAsync`; Preview.1 recognizes but does not materialize virtual-only data. On multiple displays, the candidate/host receiving the drag becomes the active Overlay display unless Primary is selected.

### Drag out

1. Pointer movement crosses drag threshold.
2. App builds a standard data package containing storage items.
3. Windows owns the cross-process drag loop.
4. UI reports completion/cancellation; the stored reference remains unchanged.

Copy is the advertised operation. DropSpace never claims the target moved the source unless the system result proves it.

## Keyboard model

- Tab follows visual order; arrow keys move within item lists.
- Enter primary action; Space selects; Ctrl+C copies selected item/payload; Delete opens remove confirmation only when ambiguity exists.
- Ctrl+P pin/unpin, Ctrl+L focus search alias, F5 refresh availability.
- Access keys are added to menus and settings labels.
- No keyboard shortcut acts on a hidden or stale selection.

## Mouse and touch

- Single click selects; double click opens files/folders only.
- Hover reveals secondary actions without making them mouse-only.
- Minimum pointer target 32 × 32 effective pixels; primary touch targets aim for 40 × 40.
- Horizontal scrolling is avoided in standard window sizes.

## Preview and details

- Use a right-side details pane on wide windows and a full content page on narrow windows.
- Text preview is selectable but not editable.
- URLs show full destination before Open.
- File details show path, availability, source, dates, and safe actions.
- Image preview loads a display-sized decode rather than the full bitmap when possible.

## Window behavior

- Main window activation redirects to the existing instance.
- Hidden-to-tray is distinct from minimized.
- Modal dialogs are limited to destructive clear operations, unrecoverable migration recovery, file replacement confirmation, and explicit image-action parameters.
- Theme, scale, display changes update without requiring relaunch where supported.
- Closing the main window may hide it to the tray; it does not stop the Overlay or clipboard listener. Only Exit DropSpace ends the process.
- Ordinary visible, uncloaked fullscreen application windows suppress non-drag Overlay presentation. Desktop/Shell classes (`Progman`, `WorkerW`, taskbars), shell identity, hidden/cloaked/iconic/tool windows never count as fullscreen. An explicit storage-item drag into the activation zone is allowed to reveal the target.

## Primary user flows

### Stage and move a file

Explorer → drag to Space → reference appears → later drag item to target app → source remains governed by target operation → record stays until user removes it.

### Recover copied text

Open Clipboard → search/browse → Copy → self-authored clipboard event is suppressed → use in target app.

### Resolve missing file

Open missing item → Locate/Replace Reference → picker returns new path → app confirms identity change → metadata and availability update.

### Pause for privacy

Tray or Clipboard status → Pause → listener stops persisting events → visible paused state → Resume explicitly.

Explorer Copy → `StorageItems` snapshot → configurable item/byte/folder policy → Clipboard file references persisted with `Source=Clipboard` → Copy again emits standard storage items and self-write suppression prevents an immediate duplicate.

### Clear history

Privacy/Clipboard menu → select range → show affected unpinned count → confirm broad deletion → transactional database delete → asynchronous cache cleanup.

## UX acceptance checks

- A first-time user can stage and retrieve a file without reading documentation.
- Space and Clipboard sources are distinguishable in every combined view.
- Paused recording state is visible in main window and tray menu.
- Removing a record never uses wording that implies deleting the source file.
- All primary flows work at 125%, 150%, and 200% scale with keyboard only.

## Drop Tray compatibility and visible drop

When Compact is visible, its complete black surface is a direct file target: valid DragEnter morphs continuously to DragReady, DragLeave reverses to Compact and Drop gives a short confirmation before Compact. When Expanded is visible, its geometry remains Expanded; a contained highlight says “放到 DropSpace”, the list updates immediately after Drop, and the panel remains open.

Settings explains that Windows 11 Drop Tray can own the same top edge. “打开 Windows Drop Tray 设置” opens System → Multitasking. DropSpace never guesses the toggle state. Trusted identity builds additionally state that Windows Share is registered; unsigned/portable deployments state that Share integration is unavailable without weakening the two native drag paths.

The Smart verification ring is never a visible product surface: it must not flash, focus, enter taskbar/Alt+Tab, block the source loop, or remain after its 60 ms budget. A brief forbidden-cursor change from `DROPEFFECT_NONE`, third-party provider coverage, mixed-DPI placement, and false-reveal latency remain explicit hands-on Preview checks rather than automated claims.

## 3.0 Preview consent surfaces

Quick Preview opens from the item More menu and shows bounded text/metadata or a safe fallback. Quick Actions are visible only as real commands and report their output path. Device Handoff/clipboard settings explain Windows-only scope, pairing/SAS, per-peer modes, receive approval, and firewall degraded mode. Devices settings can reopen the active Nearby links list; selecting a link shows its expiry and offers copy, QR and confirmed revocation. Closing the list preserves active links. Disabling new link creation leaves management available; revocation prevents later requests but does not retract downloads already started. Expired or invalidated links leave the list and their QR view closes. Internet Share shows an unavailable state until an HTTPS Worker is configured; the URL fragment key is never displayed in logs or notifications.

## Preview.9 intake, Quick Actions, and Undo

Explorer and SendTo commands acknowledge completion through the existing non-activating projection/overlay path. The acknowledgement is generic (“Added to DropSpace” / count) and contains no path or payload. The main window remains hidden unless the user opens it.

Each item shows the configured available primary Quick Actions directly below its preview. The More menu is the remaining registry projection after those primary IDs are excluded. Settings exposes Automatic/custom controls for Files and folders, Images, Text and code, and URLs; duplicate selections are rejected and Reset returns the profile to Automatic. Hash, ZIP, QR, and image exports use the dedicated DropSpace exports folder unless the user chooses another folder. Resize and conversion default to original dimensions and offer 75%, 50%, 25%, and custom-pixel presets; conversion requires an output format; metadata stripping makes a new export and never overwrites the source.

After Remove, Clear, Pin, or Unpin, an informational Undo surface shows the operation and an Undo button for eight seconds. Only one operation is visible at once; starting a new undoable operation finalizes the previous one. `Ctrl+Z` invokes the same coordinator, and expiry removes the surface without changing source files.

## Preview.10 regression recovery

Smart Drag has a strict invisible-candidate phase. The Dynamic Island does not change opacity, geometry, state, focus, or hit testing for pointer movement, drag-threshold crossing, accessibility drag-start, Explorer/Desktop attribution, or an unverified OLE loop. Only positive file-like OLE formats commit visual ownership. Image resize, conversion, and metadata removal open an explicit parameter surface; exports report their destination, use a new collision-safe file, and leave the current source untouched.

## Preview.14 motion behavior

The Dynamic Island uses one visual target per state and can reverse immediately when drag, drop, dismissal, expansion, or fullscreen suppression changes. Geometry morphs are independent from content opacity and elevation. Incoming content appears after a short 35–60 ms handoff and fades in over 120–167 ms with only a small 4 DIP visual offset; outgoing content leaves in about 83–100 ms. Hover adds a restrained translucent overlay over the existing material, and press briefly compresses content to 0.985 around its current center. A valid accepted drop may compress the island inward to 0.97 and return to 1.0; it never grows outward to communicate acceptance.

Reduced motion follows the Windows preference or the explicit Overlay setting. It removes bounce, overshoot, noticeable scale, and unnecessary translation while preserving state clarity with an immediate/short geometry change, short opacity fades, and a brief border/highlight drop cue. Changing theme, advanced effects, animation preference, or high contrast updates the material without changing Smart Drag authorization, native hit testing, focus, taskbar, or Alt+Tab ownership.

## Preview.21 local settings and action usability update

Settings apply only edited fields to the latest saved snapshot. Unchanged startup and device-host settings do not restart their services. Compensation retries only failed steps; failures identify their stage and restore visible control state. Overlay property notifications are differential, avoiding native reconfiguration for unrelated settings. Cross-device clipboard enables the required Windows device connection; disabling that connection also disables clipboard sync.

Image cards prioritize resize, format conversion, and metadata removal when available. Main item actions occupy a separate row from the item title, and More actions uses a visible text label. Network actions remain discoverable when disabled, with a setup explanation. Hash, ZIP, QR, and metadata removal use the default export folder immediately. Hash results display a selectable SHA-256 value and a Copy checksum button; output results offer Open output folder. Images expose original/75%/50%/25% presets, show output dimensions, and retain custom pixel controls. Outputs never overwrite sources.

Windows visual, keyboard, high contrast, DPI, image codec, startup registration, and two-device acceptance are still required before claiming this update verified on Windows.

Current prerelease naming and compatibility are defined in [Beta migration](docs/dev/beta-migration.md). New releases use Beta; historical Preview identities remain unchanged.

The Music enhancement entry briefly explains that it supplies playback controls and
progress, which may be unavailable without the component. The DLC card reads the
installed InfLink-rs version from the actual plugin manifest. Once per process, the
first visible activation of the main window starts a read-only release check; tray-only
startup does not. No notification, popup, badge elsewhere or automatic install is used.
A newer version is shown only inside the enhancement card. Manual checking reports
its result inline and offers installation separately when a newer version exists.
