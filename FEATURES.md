# DropSpace Feature Catalogue

## Windows 1.4 Beta 7 music and translation

In the Music window, select a timed line to seek when the player supports the
progress slider. The window controls its own translation visibility. Show
secondary lyrics applies to Music and the Island. Both display options and
built-in AI translation start enabled on new installations. Inference needs a
verified model. Upgrades preserve the old visibility and generation choices.

## Windows 1.4 Beta 5 translation sources

Choose a translation source in Music → AI lyrics. The built-in option uses
Hy-MT3 1.8B or 7B Q8_0 with CPU, Vulkan, or optional CUDA 13. Existing Hy-MT2
Q8_0 users can keep listening while deciding whether to download a new model.

External local servers and cloud APIs share an OpenAI-compatible model list and
chat-completions client. Presets cover LM Studio, Ollama, llama.cpp, LocalAI,
vLLM, OpenAI, DeepSeek, Gemini, Qwen, GLM and OpenRouter. A custom base URL
and manual model ID work without discovery. Multiple saved profiles, a connection
test and a short translation test are available. Advanced options control timeout,
retries, concurrent requests, batch size, context, temperature and output length.
The current session shows usage when reported by the service.

## Windows 1.4 Beta 3 album duet matching

When a player reports one track artist, a catalogue duet may qualify if that artist
comes first, the normalized title and nonempty album agree, and the durations differ
by at most one second. Explicit guest credits, version conflicts, and missing or
reversed performers remain subject to the full-credit rules. This fallback earns
no full artist evidence. Competing guests require comparison before selection.
The rule does not change provider budgets, model behavior or local LRC files.

## 1.1 Beta3 lyric discovery and selection

- Explicit English/Chinese artist and song-name mappings improve catalog discovery while
  retaining original metadata and bounded fallback terms. The bundled Jay Chou table has 153
  song-title pairs. Cross-language identity requires complete artist and duration evidence.
- Online sources compare up to six admitted candidates per result pool while the first usable
  result remains progressive. Effective timing coverage and duration closeness break ties after
  target-language/native-translation requirements and configured source priority.
- LRCLIB searches after an unusable exact response. Repeated endpoint failures receive bounded
  temporary backoff; manual refresh can retry transient failures but respects rate limiting.
- Existing wrong-artist, incomplete-collaboration, version, language and duration rejection,
  source switches, offline local lyrics, native translation priority and optional AI are retained.

## v0.3.1 Beta16 AI lyrics

- Bundled `lid.176.bin` identifies the whole original once, offline on CPU; no
  separate component, first-use download, per-line language detection or mixed-language splitting.
- Originals already in the app language skip AI. Any valid target-language native
  translation, including partial coverage and foreign names/ad-libs, protects the
  entire track and leaves missing translations blank.
- Only Unknown originals without valid target translations use existing optional
  Hy-MT2 progressive translation. Cache, resource resolution and all asynchronous
  results retain current track/candidate/target/revision/generation protection.

## Beta 28 media interoperability and Music hierarchy

- Player-agnostic lyric identity uses complete track artist credits, falling back to album artist only when track artist is absent,
  plus album and duration corroboration, while retaining hard wrong-artist and version rejection.
- NetEase, QQ Music, Kugou, LRCLIB and AMLL all use bounded title normalization and title-only
  recovery; a failed early query is retried when the same Windows session later gains duration.
- Online lookup follows a configured preferred source, optional backup source, then—only when
  enabled—the remaining unselected sources. The remaining-source switch works without a backup.
- Passive NetEase enhancement inspection performs no update request. Managed files are locally
  hash-checked; an existing BetterNCM loader and InfLink plugin can be recognized as installed.
- Now Playing and lyrics are distinct native cards. The bounded lyric scroll area consumes wheel
  input independently from page scrolling, the media source belongs to Now Playing, and an installed
  enhancement card moves to the bottom of Music.

## NetEase enhancement slice (revised core capability acceptance)

- Music-page one-confirmation official InfLink-rs/BetterNCM component management,
  automatic prerequisite handling, player restart, Windows verification and rollback.
- Managed update, reinstall and removal preserve unrelated existing components.
- Native complete SMTC capability skips third-party installation.
- Restart verification rediscovers live Windows sessions and distinguishes connection,
  discovery and capability failures. Beta 26 acceptance/publication remains historical evidence;
  Beta 27 adds the compatibility fixes described below.

Shuffle/repeat controls and their acceptance requirements are removed by the latest user
amendment. Their upstream limitations no longer block the revised scope. Actual one-click
results remain in `docs/dev/netease-enhancement.md`; this catalogue does not establish success.

## Beta 26 amended scope

- Four island pages: Widgets → Music → Files → Clipboard, without wrapping at either end.
- Widget editor: 8 columns × 4 rows, add/remove/move/reset, and 1×1, 2×1 and 2×2 choices for every widget. Existing saved arrangements are preserved.
- Real clock, calendar, CPU/memory, battery/AC and uptime data; stopwatch start/pause/reset; settings and clipboard recording controls.
- Clipboard page: most recent 20 canonical records with copy, pin/unpin, remove from DropSpace, pause/resume, and full-history navigation.
- Music settings retain provider, translation, timing, artwork, spectrum and explicit player allowlist choices. No valid native timeline means estimated position and unavailable seeking, not a fabricated seek capability.
- Beta 27 introduced validation against provider identity and multiple metadata signals before display. Current matching tolerates harmless title decorations, equivalent complete artist credits, reissue or missing albums and bounded duration drift while rejecting wrong or missing collaborators, conflicting live/remix variants and large duration differences. Generic title typos alone do not establish recording identity. Stale asynchronous results cannot replace the current track, and Loading/Not found/Failed states are visible in expanded Music. NetEase remains preferred; Beta 28 makes backup and remaining-provider recovery explicit, while Local LRC remains offline-only.
- Incomplete LRCLIB metadata uses search; Kugou preserves duration units and hash-verified album identity. Optional artwork failure cannot suppress a new song's metadata, and explicit lyric end times survive instrumental gaps.
- Beta 26 bounds clipboard, manual file drops, virtual OLE materialization, batch persistence, native-window recovery, updater cancellation and integrity failures without changing the local-first or source-file-safe boundary. Virtual-file batches reserve distinct names, payload operations reject linked-directory escapes, and failed cleanup obligations cannot starve later work.
- ZIP exports retain hierarchy and empty folders. Installer/update artifacts must match RELEASE_VERSION; cancellation before installer launch restores a retryable state or exposes a rollback failure.

The repository's current Beta target is recorded in `RELEASE_VERSION`. Historical
Beta 28 validation evidence is recorded in `docs/dev/beta28-media-ui-audit.md`. Beta 27 evidence remains in
`docs/dev/beta27-lyrics-netease-audit.md`. Beta 26 publication and native acceptance remain
in `docs/dev/beta26-rc-audit.md`. Feature contracts do not imply that
every physical display, music player, source application or network is verified.

This document is the behavior contract. MVP and V1.1 boundaries come from `PRODUCT.md`.

## v0.3.0-preview.3 targeted hardening

- Smart Drag lifecycle signals are reliable under burst pressure: `PointerMoved` may coalesce, while press/release/cancel/completion/probe signals enter an unbounded critical lane without hook-thread blocking.
- Dynamic Island placement is per-monitor in settings schema 9. A monitor with no placement entry remains Automatic; Reset removes only the selected monitor's entry; runtime clamping never overwrites saved coordinates.
- The Settings Island Placement section includes **Adjust Island Position…**. It keeps the selected island no-activate, translates physical pointer movement into monitor-local DIP preview coordinates, previews the compact body on release, saves the visible position on Apply and cancels without persistence on Escape.
- Monitor placement keys are derived from stable DisplayConfig target identities, with process-lifetime HMONITOR handles retained only for native calls and best-effort schema-8 migration.

## v0.3.0-preview.4 targeted placement fix

- Direct placement editing exclusively arms the selected monitor island. Other monitor islands are hidden and revoke native drop targets until Commit or Cancel, with suppression cleared on topology refresh and shutdown.
- Dragging begins from the currently clamped projection while Cancel still restores the saved coordinates; the first movement therefore has no hidden jump.
- Runtime-only display identities reject Custom placement defensively and expose Automatic-only, disabled coordinate/edit controls with a localized explanation.

## Shared item behavior

### User behavior

Open, preview, copy, drag, pin/unpin, search, or remove a record.

### App behavior

Every item shows type, title, source collection, creation time, status, and available actions. Actions are capability-driven; an action is hidden or disabled when the payload cannot support it.

### States

- Normal: compact row/card with primary action and overflow menu.
- Selected: accent indicator and keyboard focus remain distinct.
- Loading: skeleton only for content that truly requires asynchronous loading.
- Error: inline status with retry or corrective action.
- Missing: file reference retained, destructive-looking actions avoided.
- Unsupported: metadata is retained only when safe and useful.

### Edge cases

Duplicate events, stale paths, unavailable drives, inaccessible payloads, large images/text, database read-only mode, and clipboard re-entrancy.

## Space

### User behavior

Drag one or more files/folders into the page; open, copy, drag out, pin, or remove them.

### App behavior

Store normalized references and metadata without copying source content. Validate existence lazily and before operations. Never interpret record removal as source deletion.

### States

- Empty: one short explanation and a real drop target.
- Drag over: page-level border and copy/link wording; no layout jump.
- Importing: per-batch progress only when metadata work is noticeable.
- Partial success: accepted items appear; rejected items are summarized.
- Missing: “File no longer exists” with Locate, Replace Reference, Remove.

### Edge cases

Mixed files/folders, shortcuts, duplicate paths, long paths, removable media, network drives, cloud placeholders, permission denial, symlinks/reparse points, and drag cancellation.

Preview.2 adds an explicit manual text/HTTPS URL command and accepts those formats through visible Drop and packaged Windows Share. These paths write directly to Space and never masquerade as Clipboard History.

## Clipboard

### User behavior

Browse by date, search, preview, copy again, export an image, pin, delete, pause, or clear history.

### App behavior

Subscribe to clipboard change events. Snapshot supported formats off the UI thread through a bounded queue, assign a content fingerprint, suppress self-authored loops, enforce limits, and persist only accepted payloads. Collapse only adjacent identical snapshots (`A, A → A`); an intervening observation restores normal history (`A, B, A → A, B, A`).

### States

- Empty enabled: “Copied text and images will appear here.”
- Empty paused: strong paused status and Resume action.
- Capturing: no global spinner; new record appears after persistence.
- Skipped: local diagnostic/optional transient notice for too-large or inaccessible content.
- Error: recording can degrade to paused while Space remains usable.

### Edge cases

Bursts, delayed rendering, clipboard locked by another process, empty formats, multiple simultaneous formats, duplicate content, self-copy loop, huge payload, source owner unavailable, session lock, restart.

## Type presentation

### Text

- Plain preview, length, copy time.
- Size limit and truncation indicator; full payload retained only within policy.
- Monospace presentation when basic heuristics label code or JSON.

### URL

- Domain plus safe display URL.
- Open only after explicit action.
- No favicon network request in MVP.
- Explorer file, folder, multiple-item, and mixed file/folder copy capture as Clipboard references, separate from Temporary Space.
- User controls for image enable/byte/pixel limits and file enable/folder/single-byte/total-byte/item-count limits.

### Image

- Locally generated thumbnail, dimensions, size, timestamp.
- Copy again and Export As.
- Corrupt or missing cached image shows a recoverable placeholder.

### Color

- Recognize strict HEX and RGB patterns.
- Show swatch and conversions computed locally.
- Recognition never changes the original text payload.

### File/folder

- Name, path, kind, availability, and optional system thumbnail.
- Open, show in folder, copy path, drag out, locate/replace.

## Pinned

### User behavior

Pin from any item menu or keyboard command; browse all pinned items in one view.

### App behavior

Pinning changes retention state on the same item. It does not create a second item or copy a source file.

### States and edge cases

- Empty: explain pinning without a separate onboarding flow.
- Missing pinned file remains pinned until user resolves/removes it.
- Unpin returns the item to its original collection and retention rules.

## Search

### User behavior

Type a query, filter by source/type/status/pinned, open or act on results.

### App behavior

Debounce briefly, query indexed normalized fields, rank exact title/domain matches before body/path matches, and preserve source labels.

### States

- Empty query: recent items for the current collection.
- Loading: only after 150 ms to prevent flicker.
- No results: show active filters and Clear filters.
- Error: retain query and offer retry.

### Edge cases

Unicode, case folding, paths, punctuation, very long text, stale index after migration, and deleted items during results display.

## Top Overlay

### User behavior

In Smart mode, an exact Explorer/Desktop item, a strong accessibility drag signal, or a generic threshold crossing creates an invisible candidate. Every candidate uses at most one 60 ms hollow local OLE probe. The temporary Dynamic Island reveals below the top edge only after file-system or Shell data resolves to bounded paths, or virtual-file data supports materialization on Drop. Drop into Temporary Space or click Compact to expand recent items. Traditional top-edge compatibility and disabled automatic-wake modes remain available.

### App behavior

Keep the surface hidden when Temporary Space is empty, reveal from standard file drag events, remain Compact while items exist, and expose at most five recent items with Open, Pin, Remove Reference, drag-out, and Open DropSpace. It shares repository/use-case state with the main window and does not react to Clipboard item count.

### Edge cases

Cancelled/rejected/timed-out candidate, stale probe callback, last-item dismissal interrupted by a new drag, completion-grace supersession, rapid exit/reveal reversal, full-screen apps, elevated integrity boundaries, multiple displays/DPI, display removal, remote desktop, virtual-file staging rollback, and system Reduced Motion.

## Settings

### General

Close behavior, run in background explanation, tray availability, default-on per-user startup, launch page.

### Clipboard

Master toggle, retention age/count, image/file capture, size limits, duplicate policy, and best-effort Smart Drag process exclusions with explicit limitation copy.

### Appearance

Display language: follow system plus ten native-name choices in `localization/languages.json`. Match ordered system preferences, distinct Chinese scripts/regions and English fallback; saving refreshes windows, menus, dynamic text and accessibility. The lyric target is independently persisted and permanently Simplified Chinese/English. See [interface localization](docs/dev/interface-localization.md). Appearance also includes System/light/dark, System/Full/Reduced Dynamic Island motion, Automatic/Primary monitor, and material fallback. Mica is automatic preference, not a user performance promise.

Dynamic Island appearance is independent from the settings window: Follow Windows (default), Light, or Dark. Follow retains the WinUI Windows app-appearance source, including Windows Custom mode. Both compact and expanded surfaces update immediately; artwork, glow, and the main-window theme keep their own settings.
On upgrade, a previous fixed main-window Light/Dark choice is migrated once into the independent island choice, preserving its prior appearance. Existing System choices and fresh installations use Follow.

Island content priority is Music (default) or Temporary Space. When playing music and temporary files are both available, the choice selects the default compact and expanded content. An explicit page selection remains in effect while its content is available; lyrics and position refreshes do not change it. Both choices persist across restarts.

### Privacy

Current recording state, pause/resume, data location, clear ranges, exclusion limitation, and a copyable path-free Smart Drag report with P50/P90/P95/P99 probe latency, velocity buckets, timeout and false-reveal proxy counts.

### States

Settings save immediately after validation. Failed saves revert the control and show an inline error. Display-language changes refresh the main and Dynamic Island surfaces after saving; existing transient status/error messages and in-flight operation text can retain the previous language until replaced.

## Tray

- Open DropSpace.
- Pause/Resume Clipboard with visible checked state.
- Clear clipboard history with confirmation for broad deletion.
- Exit, which stops recording and removes the icon.
- Recreate the icon after Explorer restarts.

## Window and lifecycle

- Single process/instance owns the database and clipboard listener.
- Close follows the explicit setting: hide to tray or exit.
- OS shutdown uses a bounded flush; uncommitted queue entries may be lost rather than blocking shutdown.
- Crash restart verifies schema and cache consistency before recording resumes.

## Notifications and feedback

- Prefer inline InfoBar or tray status over toast spam.
- Notify only for actionable failures: recording paused, migration recovery, hotkey conflict, storage full.
- Never display clipboard payload content in notifications by default.

## 3.0 Preview additions

- Quick Preview probes image, PDF, bounded text/code/JSON/Markdown, media metadata, URL metadata, and unknown fallback providers with cancellation and cache keys.
- Quick Actions expose at most three available commands and keep hash, ZIP, QR, resize, conversion, and metadata handling source-safe.
- DropLink provides opt-in Windows-only pairing, device handoff, resumable 4 MiB chunks, explicit receive approval, and cross-device clipboard modes.
- DropLink source preparation limits visited entries across the complete selection to the configured file limit plus 4096, including empty folders. File and folder relative paths respect the configured path limit. Excessive selections stop before sending with localized guidance; they are never silently truncated.
- Explicit file sends have a native progress panel that remains observable after navigation or an interface-language change. It reports preparation, receiver approval, acknowledged bytes and final saving; only the receiver's completed response indicates success.
- File sends can be canceled before final saving. Cancellation remains visible while the operation closes, and the sender explains when the remote result may be uncertain. Closing the panel does not stop a transfer; finished results are bounded to ten records for the current app session and can be cleared without deleting files.
- Nearby Share uses a private address, 192-bit token, TTL, receiver cap, range reads, and revoke. Devices settings retain access to active links for copying, QR display and revocation, including while creation is disabled. Expiry, revocation and network changes withdraw links; downloads already started may continue. Internet Share encrypts the manifest and chunks in the client; a missing Worker configuration is a hard unavailable state.

## v0.3.0-preview.9 additions

- Explorer's classic per-user **Send to DropSpace** verb and the per-user **SendTo → DropSpace** shortcut feed files/folders into normal Temporary Space records without elevation, source movement, clipboard writes, or main-window activation.
- Quick Actions support independent File, Image, Text, and URL profiles. Each profile is Automatic or a validated custom order of up to three registry actions; unavailable choices are skipped and remaining registry actions stay in More.
- Remove item/batch, clear unpinned Clipboard history, and pin/unpin operations share one eight-second Undo slot. Pending removals are hidden transactionally, preserve the original record identity/metadata, and delete only DropSpace-owned payloads after expiry/finalization.

## v0.3.0-preview.10 additions

- Smart Drag keeps every candidate invisible until the ephemeral OLE probe positively classifies `CF_HDROP`, Shell Item array, or the virtual-file descriptor pair. Pointer threshold, accessibility drag-start, Explorer/Desktop attribution, and rejected/late/duplicate probe callbacks cannot reveal or reopen a session.
- The Dynamic Island HWND uses checked Win32/DWM/non-client/region operations, verifies client geometry after placement, and remains hidden when a critical native operation fails. Windows 10 retains the base visual; Windows 11 DWM corner/border enhancements are optional and HRESULT-checked.
- Hash, ZIP, QR, resize, conversion, and metadata exports default to a dedicated DropSpace exports folder, reserve names atomically, surface localized access/source/output/parameter errors, and never overwrite the current source. Image actions collect explicit output format and size choices; conversion preserves source dimensions when optional resize fields are blank.

Current prerelease naming and compatibility are defined in [Beta migration](docs/dev/beta-migration.md). New releases use Beta; historical Preview identities remain unchanged.
