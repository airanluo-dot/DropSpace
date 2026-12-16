# DropSpace Architecture

## Windows presentation in 1.4

[Windows motion and material ownership](docs/dev/windows-motion.md) covers the physical
Island region, desktop sampling, native composition, interruptible music and list transitions,
and the manual desktop registration check. The Island and main window share the explicit
file-drop reader. The repository and staging services retain ownership of admission and storage.

## v0.3.1 Beta16 whole-track admission

The Core whole-track policy decides Target or Unknown from one prediction of the
cleaned original body, then checks provider translations as independent content
roles. App-language target mapping precedes either step. Unknown is eligible for
the original Hy-MT2 flow only after bounded normal provider queries leave no valid
target translation. Any valid native coverage vetoes the entire track, including
gaps, and late native coverage cancels or fences the entire AI result.

Infrastructure owns a single background fastText adapter for bundled `lid.176.bin`,
serialized native calls, integrity checks and bounded prediction caching. Cache keys
bind content role/fingerprint, model digest, native/wrapper versions and preprocessing;
stored labels and real scores are remapped after app-language changes. Original and
translation tracks never share a prediction role. Missing/corrupt assets give a
diagnosed Unknown result; runtime does not download or substitute a different model.

App scheduling, backend preflight, progress/final publication and AI cache reads/writes
reuse the current whole-track decision and candidate/target/content/generation identity.
Only AllowAi can resolve/load translation resources or queue inference. Stable row IDs,
timestamps and repeated occurrence identity remain the per-line output protocol;
per-line outputs cannot override the whole-track veto. Prior per-line admission rules
and their historical evidence describe those releases only.

## DLC inventory and execution verification

DLC presentation uses read-only file metadata: the catalog's hash-addressed model
filename and exact size, and the reviewed CUDA component manifest's required
files, licenses and exact sizes. Owned partials are still counted for removal and
resume. An installed inventory entry is not an integrity certificate. Model
resolution, CUDA worker leases and download/install publication retain their full
SHA256 and path/trust checks; no persisted display cache can authorize execution.

`DlcManagerService` refreshes inventory on a background thread at startup without
blocking window construction. Page loads coalesce with an active scan and reuse
the current session snapshot for 30 seconds. Explicit refresh/retry and package
changes bypass that interval. Metadata work and CUDA driver admission probing stay
off the UI thread; the AI settings card reads the resulting snapshot. Passive
inspection never calls runtime materialization or reads model/DLL payloads.

## Beta 28 media identity and passive installation inspection

### Local translation backend boundary

`AiLyricsService` receives a contextual verified package resolver and an inference backend through
DI. Cache preflight belongs to that backend; one strategy cannot consume another strategy's cache.
The default source is the built-in runner. New model downloads use Tencent's original
Hy-MT3 1.8B and 7B Q8_0 weights. An installed Hy-MT2 Q8_0 of the corresponding tier
can continue until replacement. No update deletes downloaded models, changes GPU
preferences or triggers a silent transfer. The older Q4 and IQ3 files remain removable.

CPU, AVX2 and Vulkan executables are embedded, extracted on demand by their own hash
and verified under retained read handles. The resident path avoids staging the
one-shot completion CLI. Each cold worker validates the selected weight file and
retains its read lease until process exit. Every ready frame must confirm the protocol,
actual backend and model profile. The worker uses four CPU threads and a 3 GiB or
12 GiB process cap. CPU admission also requires 1 GiB of reserve in both physical
and commit headroom. The host checks before reading a cold CPU model and again under
the inference gate before launching. Rejected resource admission preserves useful
progress and does not count as a failed model response. Cold readiness and first
generation have separate bounded deadlines of 60 seconds.
The whole-song processing ceiling is 600 seconds (10 minutes), independent of audio duration.
Track changes, disabling AI and user cancellation still cancel immediately. A timeout restores
source/provider lyrics and never caches a partial song; the ceiling is not a performance claim.
First generation can take several minutes; known semantic errors remain possible under the Beta label.
Beta16 host admission excludes recognized credits from the original sample and uses
one fastText dominant-language result for the whole body. Model scores retain their
actual values; target acceptance is centralized and versioned. Original line IDs remain
stable across cache, progress and final publication, and the admission version binds
the cache key. Fixture annotations never reach production.
Any valid matching source translation bypasses AI for the whole document before cache/resolver
activity, including old source-v2 cache entries after conservative reclassification; blank source
translation lines remain blank. Unchanged names/same-target/unknown output is neutral. Invalid, missing, multiline,
cancelled, or failed output never becomes a complete translation or persistent partial-song cache.
No-useful complete outcomes are memoized only in a bounded 64-entry, ten-minute session cache tied to
the current clear generation. Existing matching provider translations take precedence.

Built-in cache keys follow the resident ABI, verified weight, prompt, sampler, recording,
source timing, language admission and mapping version. Previous Q8 cache entries have
a read-only compatibility path for their corresponding weights. A different model
or an unrelated provider cannot supply a cache hit.

### Connected translations

The Music preference card and its native editor use the same settings rows,
keyboard navigation and disclosure as the rest of the app. Only source and active
profile IDs enter settings. The protected profile store uses immutable snapshots
and Windows Credential Manager. The Agent settings projection omits connection data.
HTTP access is confined to the user-selected service. See [privacy](PRIVACY.md).

The built-in and connected implementations share `ILyricsTranslationProvider`,
whole-track admission, timed-row scheduling, validated publication and a common cache.
The service adapter sends one line or a bounded batch with local IDs. Unknown IDs,
duplicates, missing lines and truncated responses fail validation. Concurrent
batches complete through the same ordered progress reconciler. The maximum is three
concurrent HTTP requests. The client never retries a translation with ambiguous
delivery. Only explicit 429 refusals qualify for the optional bounded retry policy.
Cache partitions distinguish source, endpoint, account, model, language, prompt and
generation parameters. Unchanged saves keep the current profile. Changing sources
retires old work and drains the native process. Native package maintenance cannot
resubmit a connected request.

The unregistered CT2 candidate resolver/backend remains independently executable with explicitly
injected reviewed route references and a source identifier. Its safe default always abstains on
unknown or mixed-language documents rather than guessing from script. The resolved request binds
source/target, detector policy, direct/pivot route, manifest, engine/runtime/model/tokenizer/decoder
identities. The helper re-verifies expected package identity under retained file leases before launch.
Every bounded batch/route leg must validate before whole-document publication or caching. No CT2
model, detector, download URL, catalog selection, or deletion UI is enabled.

CT2 archives stream to private disk staging under exact reviewed size/hash bounds. Strict inventory,
raw-path/reparse validation and post-extraction private-package verification precede an atomic
same-volume move to a package-ID/manifest-digest directory; different reviewed versions never
overwrite installed payloads. Root-wide install exclusion, cancellation rollback and cleanup gate
release have managed coverage. All selected-backend model/cache maintenance remains fenced by
`AiLyricsWorkLifetime` through actual native exit. The unified cache retains its 1 GiB default and
100 MiB–5 GiB quota bounds. Managed/fake/POSIX checks are distinct from native Windows and real-model
execution evidence; structural smoke success is not semantic-quality approval.

`LyricsQuery` carries generic Windows media evidence, including track and album artist; provider
adapters share bounded search terms and the Core matcher remains the only acceptance authority.
The media experience may retry when the same track gains duration but never branches on a player
name. `LyricsService` starts with the preferred source and may launch permitted supplemental
lookups after a progressive original result. An optional backup has a 150 ms hedge before the
enabled remaining-provider race; a shared short selection budget and provider concurrency bound
the work. Recording evidence and usable synchronization take precedence over source and translation preferences,
and the strategy is part of the cache key. Local
mode never enters the online chain. Online documents (including provider translations) and local-AI
translations share an app-owned persistent lyrics cache. The host requests
`LyricsSelectionMode.Rules` regardless of retired diagnostic settings. The v8
recording matcher compares traditional and simplified titles and releases.
NetEase can retry a successful but opaque web envelope with the same public
catalogue query. Only a usable match can establish a temporary format preference.
A manual refresh, clearing the response cache or ten minutes retires it. Both
formats share provider throttling. QQ Music queries use no account state.
Only its specific filtered empty desktop response can request public suggestions.
Each suggested ID must match returned song details. In the remaining term budget,
a matching album ID and title can recover a bilingual title. Every track still
passes the same recording rules. The persistent cache identity includes track evidence,
provider strategy, target language, pinned model hash, source content, and translation prompt version.

Beta3 embeds a bounded factual artist/title alias table. It enriches at most three search terms
without rewriting media metadata; cross-language title admission additionally requires the
mapped complete artist identity, compatible recording variants and independent duration evidence.
Providers rank catalog metadata before fetching lyrics for at most six candidates in a pool.
Usable results can appear progressively. The shared ranking compares independent recording
evidence and usable synchronization before choosing among equally suitable sources. Request-stage health temporarily skips
repeated transport failures; manual refresh does not bypass server rate limiting.

The cache uses atomic replacement, generation-fenced clearing and access-time LRU eviction.
The quota defaults to 1 GB and can be set to 0–10 decimal GB. Zero turns off disk cache reads
and writes. User LRC files and model packages are outside the cache. Persistent lyric identity excludes the random
SMTC session identifier while retaining player, track metadata, track number, and exact duration;
the runtime session identity and duration also govern publication. Each observed
track change advances a UI revision. Pending sliders, delayed replies and lyric
rows cannot revive when an earlier title returns. Verified timed Beta 4 records
and confirmed instrumentals remain readable after recording validation. Old AI cache identities cannot
bypass the current whole-track gate; directly incompatible AI entries are regenerated on
demand without clearing unrelated user data. Cleanup runs off the
UI thread, rejects reparse traversal, and exposes retryable failures without blocking startup.
Valid model output with no useful LocalAi secondary is a neutral result, not a successful
translation. It is suppressed only in a bounded 64-entry, ten-minute session cache keyed by the
full versioned identity and clear generation; invalid, timed-out, and canceled work is not
suppressed this way. This check does not assess language or semantic translation quality.
NetEase passive inspection is separate from update preparation and live capability
verification: committed managed files are hash-checked locally, while independent loader/plugin
presence can project an Installed state without projecting Enhanced capability.

## NetEase enhancement boundary

`NeteaseEnhancementService` orchestrates separate installation/profile probes, official artifact
deployment, prerequisite installation and event-driven `NeteaseSmtcVerifier` acceptance. A dedicated
ViewModel projects installation state into the DLC enhancement card; Music only links to DLC.
The general WindowsMediaSessionService has no
installer or NetEase-specific branch; Windows remains the sole runtime media protocol. Deployment
receipts are local operational state under the DropSpace application-data root, independent of the
item database and settings schema. Restart verification retires pre-restart sessions and
rediscovers live sessions; a healthy manager may remain connected. Retained pre-restart COM
session objects are not valid evidence. Connection,
session discovery and capability validation have separate diagnostic stages. Shuffle/repeat
expansion is outside the amended scope. See D-063/D-064 and `docs/dev/netease-enhancement.md`.

## Architecture goals

- Native Windows behavior and predictable resource use.
- One source of truth for items across Space, Clipboard, Pinned, Search, and future Quick Panel.
- Clear boundaries around OS APIs, persistence, payload files, and UI.
- Recoverable migrations and failures without silently losing source files or clipboard history.
- Enough extension points for future actions without introducing an AI abstraction in MVP.

## Technology baseline

- C# and current supported .NET for the chosen Windows App SDK release.
- WinUI 3 / Windows App SDK with one unpackaged self-contained single-file payload delivered by the recommended Inno Setup installer or as a portable EXE, plus a retained MSIX package.
- MVVM with `CommunityToolkit.Mvvm` for observable state and commands.
- `Microsoft.Data.Sqlite` with explicit SQL and repository mappings.
- Microsoft.Extensions dependency injection and logging abstractions only if compatible with the final template.

Exact versions are selected and recorded in Phase 0; do not write “latest” into project files without verification.

## Windows compatibility boundary

The Beta 26 runtime baseline is 64-bit Windows build 20348
or later, including Windows 11. The app continues to compile against
the pinned Windows SDK Build Tools 10.0.26100.8249; compile-time API availability
is not treated as proof that an API exists on the current OS.

Beta 26 keeps the existing three-project, local-first architecture and settings
schema 14. Infrastructure validates provider-owned lyric identities, preserves
provider-specific duration units, bounds same-origin HTTPS redirects, and uses
search when LRCLIB exact-query metadata is incomplete. Core preserves explicit
timed-line ends; App separates optional artwork failure from current metadata
and observes estimated playback time on visible frames. Native virtual-file
marshaling owns every interface/packet and batch destination; payload operations
and their deferred journal share reparse-safe ownership checks. Cleanup retries
order by attempt age to avoid starvation. See the Beta 26 sub-audits under
`docs/dev` for the regressions and evidence boundaries.

`DropSpace.Core.Compatibility` owns the platform-neutral policy constants,
capability states, and contracts (`IOsVersionPolicy`,
`IApiAvailabilityService`, `IRuntimeDependencyProbe`, and
`IWindowsCapabilityService`). `DropSpace.App` provides the Windows adapters:
it reads the real kernel build, probes the Windows App SDK runtime and optional
WinRT types, and gates Mica, modern DWM attributes, PDF/media preview, and the
Windows Share contract. `DropSpace.Infrastructure` uses the same minimum-build
policy when parsing update manifests. No platform capability check is allowed
to move business ownership out of Core or to create a second drop/persistence
path.

On Windows 10, the main window uses its solid theme visual, modern DWM corner
and border attributes are skipped, and optional APIs report an unavailable
capability while normal Clipboard, Dynamic Island, visible OLE drop, and
Classic/Smart Drag paths remain available. A direct Portable launch below
Build 20348 exits with a diagnostic marker; MSIX and Inno Setup also declare
the minimum so ordinary installation is blocked before launch. See
[compatibility-baseline.md](compatibility-baseline.md) for the required OS,
DPI, monitor, deployment, and evidence matrix.

## Solution structure

```text
DropSpace.sln
src/
  DropSpace.App/             WinUI startup, views, resources, composition root
  DropSpace.Core/            Domain models, policies, interfaces, pure logic
  DropSpace.Infrastructure/  SQLite, file/cache, Windows and Win32 adapters
  DropSpace.MusicBackground/ Windows music-background and Liquid Glass rendering
tests/
  DropSpace.Core.Tests/      Focused Windows behavior checks
docs/                        Optional future ADR/archive location
```

The three host layers remain App, Core and Infrastructure. The existing
MusicBackground project isolates Windows visual rendering and is referenced only
by App; it is not an additional business or persistence layer. Do not create a
project per service or feature.

## Application layers

```text
Views -> ViewModels -> Use cases/domain policies -> Service interfaces
                                                -> Repositories
Infrastructure implements Windows, file-system, cache, and SQLite boundaries.
```

- Views own visual state and platform events that cannot be bound cleanly.
- ViewModels coordinate user intent, cancellation, and presentation models.
- Core owns item classification, retention, capability decisions, fingerprints, and search contracts.
- Infrastructure owns WinRT/Win32 calls, SQLite transactions, file IO, and clocks.

## MVVM rules

- No database, clipboard, shell, or file-system access from Views/ViewModels.
- Code-behind is allowed for title bars, drag event bridging, focus, window messages, and accessibility wiring.
- ViewModels expose immutable item presentation records where practical.
- Commands are asynchronous, cancellation-aware, and prevent unintended parallel execution.
- Global mutable service locators are prohibited.

## Domain model

Use composition with a single `DropItem` aggregate and type-specific payload records, not a deep inheritance tree.

`DropItem` owns identity and lifecycle:

- identity, source, kind, title, timestamps
- pin and retention state
- availability/status
- normalized searchable text
- metadata version
- optional payload reference

Typed payloads (`FileReference`, `TextPayload`, `ImagePayload`, `UrlMetadata`) are discriminated by `Kind`. Behavior is expressed through services and capability policies rather than virtual methods. This maps cleanly to SQLite, avoids nullable subclass tables, and lets one item surface serve all collections.

## Major services

### ClipboardCaptureService

- Subscribes/unsubscribes to event-based clipboard changes.
- Reads supported formats through a serialized bounded channel.
- Retries transient clipboard-busy errors with short bounded backoff.
- Tags self-authored writes to prevent feedback loops.
- Produces capture candidates; it does not write UI state directly.

### ClipboardIngestionPipeline

- Selects preferred format, enforces size/policy limits, computes fingerprint, classifies content, writes payload/cache, then commits the database record.
- A failed payload write must not create a normal database item.
- Queue capacity is bounded; overflow increments diagnostics and coalesces/skips safely.

### DragDropService

- Converts incoming `DataPackageView` storage items to file-reference candidates.
- Creates outgoing standard data packages for storage items.
- Exposes capability/result objects so ViewModels do not depend on platform data types.

### FileReferenceService

- Normalizes display/canonical paths without assuming case sensitivity rules beyond Windows semantics.
- Checks existence/permissions lazily and before actions.
- Resolves shortcuts only when explicitly needed; retains original shortcut reference.
- Replaces a reference transactionally and preserves audit timestamps.

### ThumbnailService

- Requests system thumbnails for files/folders and decodes clipboard images to bounded sizes.
- Uses memory LRU plus disk cache keyed by item/payload revision, scale, and theme-independent variant.
- Deduplicates concurrent requests and supports cancellation.

### SearchService

- Builds parameterized SQLite queries against normalized fields and optional FTS table after Phase 6 validation.
- MVP may begin with indexed `LIKE` prefix/contains queries if the 1,000-item target meets latency criteria.
- Returns stable result IDs and scores; UI resolves live item state.

### GlobalQuickPanelHotkeyService

- Owns a dedicated message thread around `RegisterHotKey`/`UnregisterHotKey` and dispatches `WM_HOTKEY` back to the UI queue.
- Uses configurable `Win+Shift+Space` by default; registration failure does not prevent pointer access to the Island.

### WindowService

- Owns the main window and top Overlay windows, activation, bounds validation, per-monitor DPI/display placement, and foreground behavior.
- Coordinates single-instance activation redirection.

### Overlay services and state

- `OverlayStateMachine` in Core is the single lifecycle authority: `Hidden`, `DragApproaching`, `DragReady`, `Compact`, `Expanded`, and `Dismissing`.
- `OverlayViewModel` projects that state over the existing `MainViewModel`/repository; it does not create a second Temporary Space store.
- `OverlayWindowService` creates one initially hidden no-taskbar visual window per monitor, selects the active monitor, and rebuilds surfaces after display-topology changes. A zero-sized, never-shown message recipient replaces the former activation-host dependency for display broadcasts.
- `MonitorLayoutService` converts physical monitor bounds and effective DPI; `DisplayIdentityService` maps each runtime HMONITOR/GDI name to a stable DisplayConfig target identity when available. `MonitorDescriptor.Id` is the persistent settings key and `Handle` is process-lifetime native state; `OverlayWindowInterop` contains all HWND styles, topmost/no-activate behavior, and shaped regions.
- `DragSessionDetector` is the default Smart candidate detector. A dedicated message thread registers documented out-of-context `EVENT_OBJECT_DRAGSTART/CANCEL/COMPLETE`, provider-supplied `EVENT_SYSTEM_DRAGDROPSTART/END`, and read-only low-level mouse/keyboard observers. A single ordered queue coalesces adjacent pointer moves at its tail. Each critical signal commits the preceding move before it is enqueued, so a later drag cannot replace the threshold move that preceded a release. Only failed critical writes after shutdown count as critical failures. `DragIntentConfidence` and `PayloadConfidence` are independent: accessibility proves drag intent, never file payload. Pointer release enters `AwaitingOleCompletion`; a new pointer-down supersedes the prior session immediately and stale callbacks are session-gated.
- `OverlayWindowService` keeps every Smart candidate invisible until the OLE probe authorizes visual ownership: file-system or Shell data must resolve to bounded paths, while virtual-file data must support materialization on Drop. Each candidate creates at most one `EphemeralOleDragProbe`: a 144-physical-pixel, 1/255-alpha, `NOACTIVATE|TOOLWINDOW|TOPMOST` popup with a real center Region hole and a bounded lifetime. Cleanup uses `PostMessage`, owner-context work-queue fallback, and a forced watchdog; every path revokes OLE, destroys the HWND, removes registry ownership, and disposes timers. Placement is physical-monitor-aware and biased inward at edges/negative coordinates.
- `OleFileDataClassifier` is the single query/parse authority for the probe, Classic host, and visible Island. Classification exposes `IsFileLikeEvidence`, `CanAcceptNow`, and `CanMaterialize`. Shell data prefers `SHCreateShellItemArrayFromDataObject` and uses bounded CIDA only as fallback. `VirtualFileMaterializer` starts async-capability ownership inside Drop, returns the OLE callback promptly, then copies `FileGroupDescriptorW`/`FileContents` in bounded yielding chunks on the supplying COM apartment into a confined staging batch. Imported bytes move into app-owned payload storage so record removal reclaims them; failure rolls back the batch.
- The legacy 1/255-alpha, 960-DIP × 12-physical-pixel `HTCLIENT` activation host remains only for user-selected `ClassicTopEdge` mode. `Disabled` creates neither the detector nor classic host. Mode changes create/destroy native resources immediately.
- `OverlayMotionController` continuously integrates Dynamic Island width, height, offset, radii, opacity, shadow, content reveal, and drop feedback toward replaceable spring targets. `OverlayVisualPhase` distinguishes Invisible/Entering/Visible/Exiting/Reversing; hide waits for opacity and geometry settlement. Current settings schema 14 retains the global hotkey, best-effort exclusions, and per-monitor `OverlayPlacements` introduced in schema 9; legacy schema-8 global placement fields are deserialized only for one-time best-effort migration. Transient clamping never mutates saved coordinates, and the no-activate Adjust Position interaction suppresses Smart candidate creation until commit or Escape.

### Clipboard notification and capture

- `ClipboardNotificationService` subclasses the stable main-window HWND and registers `AddClipboardFormatListener`; it converts `WM_CLIPBOARDUPDATE` plus `GetClipboardSequenceNumber` into a content-free notification.
- `ClipboardCaptureService` owns the bounded serialized channel, pause generation, self-write fingerprint, finite transient retry, WinRT snapshot read/normalization, repository commit, retention, and health metrics. `ConsecutiveClipboardCaptureCoordinator` atomically compares the current canonical fingerprint with the immediately previous observed and successfully persisted identities: only an adjacent successful repeat is suppressed, while policy-rejected/intervening observations end the run and repository failures remain retryable. Clear History and Resume reset the process-local state. `StorageItems` is selected before bitmap/text for Explorer copies; file and folder references use `Source=Clipboard`, never enumerate folder contents, and share the existing file-reference table without entering Temporary Space.
- Listener registration failure is an Error state rather than a false “Recording” state. Diagnostics expose registration, last notification time, observed/captured/failed/dropped counts without payload text or file paths.

### TrayService

- Wraps notification-area icon lifecycle, native menu commands, Explorer restart recovery, and teardown.
- Contains no business logic; commands call application use cases.

### SettingsService

- Typed validated settings with defaults and versioned migration.
- `JsonSettingsService` shares one persisted-settings migration path across load, atomic update and UI reset. Language, schema, appearance, privacy and legacy update-channel migrations run in the same order before validation, so changing an unrelated preference cannot bypass upgrade rules. Fresh-install defaults remain separate from persisted legacy choices.
- UI candidates are preflighted through the running Overlay before atomic persistence. Invalid/malformed UI preferences quarantine only `settings.json`, preserve valid non-UI preferences when possible, fall back to Dynamic Island/System motion/Automatic monitor, and never delete the SQLite database or payloads.
- `--reset-ui-settings` and `--safe-mode` reset only UI/Overlay preferences.
- Small preferences use app-local settings; complex policies can live in SQLite.
- Never stores clipboard payloads in settings.

### Localization

- `AppSettings` schema 15 independently persists the ten-language UI preference and permanent Simplified Chinese/English lyric target, alongside existing Quick Panel/exclusion/monitor preferences. Strict `Validate` is separate from language-policy fallback.
- `AppLanguageService` applies the preference before windows/services. Ordered Windows preferences use the shared `localization/languages.json`, exact/script/region matching and final English fallback; all ten locale resource sets ship offline.
- `Strings/en-US/Resources.resw` is the complete base; all nine translations match required keys. XAML uses `XamlResourceOverride.Uid` from the explicit context; imperative UI uses `IAppStringLocalizer`. Long-lived owners store `AppUiMessage` keys/copied raw arguments, nested messages, explicit literals or raw bytes; display renders in the current context without reverse-string identity lookup.
- `App` registers the custom XAML attached property in its constructor before any page is parsed, as required by WinUI; its provider is a `DependencyObject` service type with static attached-property accessors, and the app then initializes the resource-backed localizer before creating the first window.
- Portable/unpackaged publishing stages `Strings`, XAML, and assets while excluding the MSIX manifest (so it keeps the unpackaged `Application` root), regenerates a single packaging-free `DropSpace.resources.pri` with MakePri, bundles it into the self-extracting EXE, and opens it only through an explicit `ResourceManager` context. The non-default filename avoids replacing WinUI's framework resource index while preserving the single-EXE distribution contract.
- The portable app does not call `ApplicationLanguages.PrimaryLanguageOverride`: that Windows App SDK API is unsupported for unpackaged processes. The app-owned resource context therefore supplies both the selected XAML surface and imperative text after startup, while native tray and service strings use the same localizer.
- Settings persists language and updates the localizer. Main/Island/tray resources refresh through existing ownership; retained messages rerender while literal file names, external errors and lyric text remain unchanged. Display refresh never restarts lyric/model work.

### Installation and maintenance

- `DropSpaceSetup.exe` is produced by pinned Inno Setup 7.0.2 from the exact portable `DropSpace.exe` payload. Stable AppId `E11EC281-BCE7-4F98-8EEF-2387E202CF0F` and `UsePreviousAppDir` make later installers the same per-user application and preserve a custom path.
- A named maintenance event requests the normal disposal path; Setup/uninstall wait for Overlay, clipboard, tray, settings, SQLite and logging teardown instead of using forced process termination.
- Program files live below the selected install root; mutable state remains below `%LOCALAPPDATA%\DropSpace`. Normal uninstall preserves that data. Complete uninstall deletes only this exact app-owned root, install files, shortcuts and DropSpace registry keys; it never opens the database to discover paths.
- `StartupRegistrationService` owns the single per-user `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\DropSpace` value. Settings persistence applies/rolls back that external state transactionally, every launch reconciles moved portable paths, `--startup` starts hidden to tray, and uninstall removes only that value.

### RetentionService

- Deletes expired/unpinned records in bounded batches and schedules cache cleanup.
- Runs at startup after migration and at low-frequency safe checkpoints, not continuously.

## Repositories and unit of work

- `IItemRepository`: CRUD, page queries, pin/status updates, clear ranges.
- `ISearchRepository`: search projections only.
- `IMigrationRunner`: ordered transactional schema migrations.
- `IPayloadStore`: atomic write/read/delete/export for image or large-text payload files.
- `IFileReferenceService`: asynchronous local file inspection and availability checks behind the platform boundary.
- `ILocalStorageMetrics`: user-scoped storage location and asynchronous byte accounting without filesystem access from ViewModels.
- `IThumbnailCache`: replaceable derived cache.

Use short-lived connections and explicit transactions. Serialize writes through one application-owned queue to reduce lock contention; reads can use separate connections under WAL mode if verified.

## Database and storage

```text
%LOCALAPPDATA%/DropSpace/
  data/dropspace.db
  payloads/images/<sharded-id>.bin
  payloads/text/<sharded-id>.txt   only above inline threshold
  cache/thumbnails/<key>.img
  backups/pre-migration-<version>-<UTC timestamp>-<id>.db
  logs/
```

- Database stores metadata and small text.
- Clipboard image originals live as app-owned payload files; thumbnails are disposable cache.
- Source files are never copied into this structure merely because they are in Space.
- Writes use temp-file + atomic rename where supported.

## Dependency injection

- Compose services once in `App` startup.
- Singleton: clock, settings, window/tray coordination, capture listener.
- Scoped/unit-of-work: repository connection boundaries where useful.
- Transient: ViewModels and use-case handlers unless state must persist.
- Interfaces exist for OS/storage boundaries and meaningful substitution, not every class.

## Threading and async

- UI dispatcher is used only for observable/UI updates.
- Clipboard, database, hashing, image decode, and file metadata run off the UI thread.
- No `.Result`, `.Wait()`, or `async void` except platform event handlers that immediately delegate and contain exceptions.
- All long operations accept `CancellationToken`.
- Bounded channels protect memory during clipboard bursts and thumbnail scrolling.
- State updates carry item IDs/revisions to avoid stale completion overwriting current state.
- Search failure feedback uses the same captured projection revision and request identity
  as successful rows; cancelled or superseded queries cannot replace newer status.
- Stop/disposal closes new admission before draining existing owners. Managed lifecycle
  gates remain available to already queued stop callers until the owner can be collected;
  native hotkey resources still stop and join through the existing shared completion.
- Download persistence publishes accepted work and closes admission under one short gate.
  Its idle-wait decision shares that gate with coalesced progress publication, while
  repository IO, cancellation and retirement run outside it; disposal completion is shared.

## Caching

- Memory cache has item-count and byte budgets.
- Disk thumbnail cache is derived and can be completely rebuilt.
- Preview-cache path/IO failures do not replace an otherwise valid source preview.
  Persisted descriptors must include required metadata collections before UI publication;
  invalid entries are closed, removed and regenerated within the same confined cache root.
- Original clipboard image payload is not “cache”; retention deletion must remove it.
- File availability cache has a short TTL and is invalidated before operations.
- No `FileSystemWatcher` over arbitrary user folders in MVP.

## Logging and diagnostics

- Structured local logs with event IDs and rolling size limits.
- Default logs exclude clipboard content, full text, URLs with query strings, and full file paths; use item IDs and coarse error categories.
- Crash marker records startup stage/schema version, not payload.
- Diagnostics export is explicit and redacts user content.

## Error handling and recovery

- Boundary exceptions map to domain errors and user-safe messages.
- Before a download response is handed to its caller, its transport owns disposal on
  observer/redirect failure. Reapplying unchanged aggregate bandwidth settings preserves
  spent tokens rather than granting another burst to active transfers.
- Staging renewal and completion verify the active durable lease identity before touching
  its root. A completed handle cannot reclaim a pathname subsequently reused by new work.
- Resolving an existing lease-record path is side-effect free. Cleanup must not initialize
  unrelated application storage directories before removing its owned plaintext.
- Clipboard failure pauses/degrades capture; Space remains operational.
- Database open/migration failure starts a recovery screen, not a blank database overwrite.
- Pre-migration backup is retained until the next successful launch.
- Corrupt derived thumbnails are deleted and regenerated.
- Nearby-share input is validated before allocating a listener. Handoff replay reservations
  cover the complete accepted timestamp window, including permitted future clock skew,
  while retaining per-peer and process-wide entry limits.
- Disk-full errors stop ingestion before committing orphan metadata and present cleanup guidance.

## Future action extensibility

Define an `IItemAction` discovery model only when a second non-core action provider exists. Future AI actions consume an explicit user-selected snapshot and must declare network/data handling. MVP uses direct application use cases to avoid premature plugin architecture.

## Architecture acceptance criteria

- Core tests run without WinUI or Windows APIs.
- Record removal cannot invoke source-file deletion through any interface.
- Clipboard capture is event-driven and bounded.
- Schema upgrades migrate existing data and keep a recoverable copy if migration fails.
- Main window and Overlay share repositories and use cases, not duplicate stores.
- Smart/Disabled Hidden idle owns no top-edge or OLE target window and has no continuous frame timer. Classic mode's disclosed compatibility host is the only exception.

## v0.2.0 → v0.3 Smart drag evolution

v0.2 intentionally chose false negatives over false positives. Explorer/Desktop file-item classification and system drag thresholds were the bounded fallback because accessibility providers are not required to raise every Drag event; third-party and virtual-file providers were not inferred from mouse movement alone. Accessibility/mouse signals only revealed a temporary target and `CF_HDROP` was the final content boundary. Escape, pointer release, accessibility completion, OLE completion and a 30-second watchdog converged on one idempotent session close. No Explorer injection, Shell modification, undocumented Drop Tray state, input suppression, cursor polling, permanent render loop or source-path diagnostic was used.

Current v0.3 revises the conservative source gate without weakening the content boundary. Unknown pointer origins may form a generic threshold candidate; documented accessibility drag-start evidence may take the strong intent path without provider-name rules. Every candidate remains invisible until the ephemeral OLE probe authorizes acceptance. `CF_HDROP` and Shell IDLists must resolve to bounded file-system paths; the virtual descriptor/content pair authorizes a target that materializes bounded streams only on real Drop. Non-file, unresolved-path, and timeout results leave the candidate invisible.

Preview.2 corrected COM ownership but still allowed one exact UIA item hit-test to become an effective gate. Preview.3 separates Shell-surface evidence from exact-item evidence and adds documented object drag events carrying the accessibility source HWND. The event callback performs no classification; the serialized worker validates the HWND as Explorer/Desktop and promotes the retained press surface when necessary. `ElementFromPoint` remains the strict mouse-only fallback and now walks at most sixteen ancestors. Recognition/rejection/COM-failure/object-event counters are path-free diagnostics.

Preview.3 also removes the split placement coordinate system. DragApproaching/DragReady no longer use a private offset that Compact, Expanded, Dismissing, or fullscreen suppression immediately discard. One policy derives the physical Drop Tray offset from monitor scale, and the enlarged fixed host contains the complete surface while HRGN hit testing remains limited to visible geometry.
- Logs contain no raw clipboard payload in automated redaction tests.

## v0.3.0-preview.3 targeted hardening

- Critical Smart Drag lifecycle signals use an unbounded reliable queue. Only consecutive `PointerMoved` entries share a replaceable slot. One asynchronous wake notifies the worker when an empty queue becomes readable, and one cancellation registration retires the reader for each run.
- `OverlayPlacements` is the schema-9 per-monitor source of truth. Missing entries and `Automatic` entries resolve through the automatic policy; only `Custom` entries project saved DIP coordinates, and runtime clamp never writes back.
- Display settings keys use a normalized, hashed DisplayConfig target device path. HMONITOR values remain runtime handles; legacy schema-8 HMONITOR keys are mapped only when the current enumeration provides a best-effort match.
- Settings can arm direct Dynamic Island placement editing on the selected monitor. The fixed visual host accepts pointer capture, converts physical deltas to DIP, suppresses Smart Drag/Classic activation interference, commits once on release, and restores the prior position on Escape.

## Drag ownership and projection serialization

The visual Overlay and any wake mechanism have exclusive input ownership. Smart/Disabled Hidden and Dismissing states own no top-edge target; Classic alone uses the disclosed bounded `DragActivationHost`. Stable Compact/Expanded disables that Classic host and exposes the XAML `Surface` (`AllowDrop`) plus the temporary root native OLE registration. This matters because WinUI content can be hosted by a descendant HWND: a successful `RegisterDragDrop` on the top-level HWND alone did not prove that `WindowFromPoint` over visible pixels reached that target. Compact uses the common DragReady geometry; Expanded preserves its geometry and projects `ExpandedDropActive` as an in-place highlight. Both call `MainViewModel.AddPathsAsync`.

Temporary Space mutations are authoritative in `MainViewModel`. Each mutation reserves a revision before requesting the current count. A `SerializedProjectionRefreshCoordinator` combines overlapping reads and publishes the accepted count with its `SpaceRevision` in `SpaceProjectionChanged`. Startup revision zero sets the initial count without announcing a mutation.

`OverlayViewModel` uses a separate coordinator for the recent cards. A newer request during a load supersedes the older snapshot. Callers waiting on the same revision can cancel their waits independently. Collection updates run on the UI dispatcher and `ProjectionCollection.SynchronizeById` preserves item identity. No view queries the repository as an independent mutation owner.

## Stable update architecture

`IUpdateSource`, `IUpdateDownloader`, `IUpdateVerifier`, `ITrustedUpdateVerifier`, `IUpdateInstallerLauncher`, and `IDeploymentModeService` isolate the network-to-execution boundary from `MainViewModel`. `ReleaseVersion` is the single SemVer ordering model used by channel selection and mirrored by `scripts/ReleaseVersion.ps1` for EXE, Inno, MSIX, identity and release automation. Stable filters prereleases; Beta retains prereleases and final releases; both require candidate > current. Historical Preview channel values migrate to Beta and published Preview tags remain readable.

The Windows updater reads up to 20 entries from the GitHub Pages feed at `https://airanluo-dot.github.io/DropSpace/api/v1/releases.json`. If that feed fails or yields no entries, `ResilientUpdateSource` tries the repository’s releases endpoint on `api.github.com`. The manifest and executable come from the selected GitHub Release. Each source is bounded and the website contract accepts only exact official GitHub release/tag/asset identities. `UpdateManifestParser` accepts one bounded exact-schema manifest, fixed executable names, official same-release GitHub asset URLs, exact channel/tag/version metadata, and no remote executable URL field. `HttpUpdateDownloader` uses the application singleton `HttpRangeDownloader` for validated parallel ranges into `%LOCALAPPDATA%\DropSpace\Updates\<version>\*.download`, verifies the assembled size/SHA-256, and atomically renames. Update payloads share connection, transfer and bandwidth budgets with files and DLC; every redirect retains a GitHub release-asset trust policy. Recovery and manifest parsing use the same executable names and release identities. A pending package can be verified while the main workspace loads. Update actions await recovery. Installation verifies the payload again and holds the same read-only handle through publisher checks and installer launch. Inno `/UPDATE` requests the existing maintenance handshake and restarts only after success; Portable never invokes Inno and Package/MSIX remains Windows-managed. Installer users can opt into automatic installation after these same source, size and SHA-256 checks. WinVerifyTrust remains diagnostic and does not disable unsigned official updates.

Windows Share activation is a separate input contract, not Clipboard capture. `ShareTargetActivationService` receives `StorageItems`, reports the Share lifecycle, dispatches to the existing main instance and calls the same `AddPathsAsync`. It never writes Clipboard History.

## v0.3.0-preview.7 architecture additions

Preview providers, item actions, bilateral DropLink pairing/transfer, explicit text/URL handoff, clipboard pause barriers, and share servers are documented in [docs/architecture](docs/architecture). The application layer owns lifecycle and user consent; infrastructure owns HTTPS/mDNS/DNS-SD/DPAPI/R2 adapters; Core owns manifest, limits, handoff policies, crypto-independent domain contracts, and loop policies. The `SqliteDatabase` migration is forward-only through schema 5; schema 5 adds explicit peer trust lifecycle state. PDF rasterization is an App-owned Windows API boundary, and the Worker remains a source-only operator deployment.

## v0.3.0-preview.9 architecture additions

`ShellIntakeCommandLineParser` is the single typed policy for Explorer and SendTo requests. `ShellIntakeActivationService` handles direct and redirected Launch activation before the ordinary foreground fallback, labels the acquisition kind, and calls the existing batch intake use case. Static per-user registration is owned by Inno Setup; Portable has no persistent registration.

`QuickActionPreferencePolicy` separates the content-profile decision from the action registry. Automatic takes the registry's available order; Custom projects only configured available IDs into the three primary slots, skips unavailable IDs without replacement, and computes More from the remaining available capabilities. The Main page and Dynamic Island use the same projection.

Schema 3 adds nullable pending-delete token/expiry columns and an index to `items`. `UndoCoordinator` owns one eight-second operation, while `SqliteItemRepository` atomically marks pending rows, hides them from ordinary queries, restores them by token, or finalizes them. Finalization returns only DropSpace-owned payload paths that were actually unreferenced; the App payload store performs confined physical cleanup. Startup recovers expired transactions and graceful shutdown finalizes the active one.

## v0.3.0-preview.10 architecture additions

Smart Drag now has an explicit invisible candidate phase. Pointer thresholds,
source attribution, and accessibility drag-start signals can create a bounded
candidate, but only the shared query-only OLE classifier can promote it to
visual ownership. Late, duplicate, rejected, and post-release probe callbacks
are ignored by the Core session policy, so the Dynamic Island cannot reopen from
an old session.

The Dynamic Island's AppWindow presenter is followed by a narrow native HWND
adapter that forces popup/no-caption/non-client-free styles, disables non-client
DWM rendering, checks every critical Win32/HRESULT result, and validates the
physical client surface before applying each HRGN. A critical failure leaves
the window hidden and records only numeric/native diagnostics.

Quick Action exports share one user-writable output policy. It resolves omitted
destinations to the DropSpace-owned exports directory, reserves names with
`FileMode.CreateNew`, and maps action exceptions to localized categories. Image
resize, conversion, and metadata stripping share one bounded Windows Imaging
Component transform path and require explicit parameters at the UI/action
boundary; outputs are always new files.

## v0.3.0-preview.14 architecture additions

`OverlayMotionOrchestrator` owns one interruptible semantic controller and the compositor adapter. `OverlayMotionProfileSet` separates `GeometryMorphProfile`, `SurfaceOpacityProfile`, `ContentTransitionProfile`, `InteractionFeedbackProfile`, and `ShadowElevationProfile`; the controller clamps exposed values and preserves velocity only inside its bounded frame contract. `OverlayTransitionDescriptor` records the previous/next state, cause, and requested motion preference so every interruption remains explainable.

`OverlayCompositionAnimator` handles opacity/content choreography, hover tint, and press feedback through WinUI Composition. The UI thread continues to own layout, fixed-host placement, visibility/lifecycle, and all precise OLE hit-region decisions. `OverlayNativeRegionController` converts the projected surface to a DPI-aware physical `OverlayRegionSignature` and skips repeated `SetWindowRgn` calls, including repeated empty-region application.

`SystemVisualPreferenceService` holds one `UISettings`/`AccessibilitySettings` subscription set for animation, advanced-effects, color/theme, and high-contrast changes. `OverlayMaterialController` owns the island background only. Beta4 selects `LiquidGlassSurface` for the requested default, using Windows Graphics Capture and an original Direct3D 11 shader in the existing GPU-support assembly (`DropSpace.MusicBackground/LiquidGlass`). Desktop sampling is memory-only, stops when hidden, and excludes the island HWND to prevent feedback. Geometry comes from the existing native region signature; content and hit testing are not filtered or moved. Capture/driver failures return to the previous bounded `SystemBackdropElement` + `DesktopAcrylicBackdrop`; system high contrast, reduced effects, disabled transparency and unsupported APIs retain the established fallback. The main window owns its separate focus-independent Desktop Acrylic policy. None of these materials alter drag authorization.


## Preview.17 ownership and consistency audit

The three-project graph is unchanged. SqliteDatabase owns the shared repository write gate; JsonSettingsService owns atomic mutations; query/projection revisions distinguish requested from successfully applied state. App, UpdateService and Undo expose shared asynchronous shutdown completion, and Overlay drains projection work. Automatic cross-device clipboard uses a 16-event newest-retained queue with one consumer. StagedFileImportService owns confined staging admission, streaming payload copy, commit and rollback outside the ViewModel. FilePreviewCache is bounded by count/bytes/age and invalidates by generation; external references bypass cache. Deletion and retention invalidate derived previews. See [the full architecture audit](docs/audit/2026-09-07/architecture-audit-zh.md) for state/data/thread/lifecycle models, regression evidence and remaining platform gates.

## Beta release naming

`RELEASE_VERSION` is the single source for the current development target;
`Directory.Build.props` derives assembly and package versions from it. New
prereleases use `vMAJOR.MINOR.PATCH-beta.N`; the update channel is Beta.
Historical Preview releases remain immutable. Each release's notes identify its
immediate upgrade baseline. Upgrades preserve data/settings and follow the user's
update preferences.
See [migration contract](docs/dev/beta-migration.md).

## Shared package downloads and DLC registration

Every optional HTTP file/package download must inject the application singleton
`HttpRangeDownloader`, supply its fixed managed staging path and trust/size/hash
policy, and retain verification/installation ownership above transport. Do not add
a private HttpClient copy loop or independent connection/bandwidth/transfer budget.
Small API responses (release metadata, lyrics) and authenticated device/share protocols
are separate from artifact transfers. Unknown-size packages must supply an upper bound.

The connection setting covers ordinary Windows files, models, updates and
components. New installations use automatic mode. Existing profiles keep their
manual ceiling until the user switches modes. In automatic mode the saved number
is ignored. Range transfers share up to 256 HTTP requests, start with up to 32
each and adjust concurrency from throughput, active transfers and server
feedback. Retries and fresh ranges use the same admission rules. The separate
task count and user bandwidth limit apply in both modes.

For an ordinary Windows file with a strong ETag, range workers write disjoint offsets of one
private `.ranges/ranges.partial` file. The file is sized up front. Only the flushed
`identity.json` checkpoint tracks missing intervals, bound to the source digest,
ETag and length. Older equal-part caches are imported once. A slow tail request
can be retired once and its unwritten suffix redistributed after the writer
releases its lease. The engine checks complete coverage before renaming into
staging. The ordinary-file journal checkpoints the resolved name, length and
last-write time before the same-volume rename. Only legacy recovery reads the
old SHA-256. Package downloads keep their own range plan and hash verification.

Existing downloadable model/runtime/dependency assets register an `IDlcPackageProvider` so they
appears in Settings → DLC, including NetEase enhancement and Visual C++ prerequisite.
App-version update payloads are the exception: they remain in Settings → Updates.
NetEase actions retain restart consent, deployment receipts, rollback and verification.
The Microsoft runtime is a shared Windows component: registry inventory is lightweight
and DropSpace does not offer its removal or count it as exclusively owned storage.

The schema 3 CUDA descriptor belongs to the component. It records protocol and
profile, platform and exact hashes for the worker, libraries, notices and archives.
`Test-CudaBuildBinding.ps1` checks the embedded copies against reviewed originals.
The App requests only missing worker or cuBLAS archives. Compatible prior files
are verified and copied locally, keeping rollback possible. The public full archive
remains available for inspection. The source commit is recorded in build evidence
and the App publication receipt. It does not participate in worker activation.

## Official optional feature modules

Independent optional code follows [feature-modules.md](docs/dev/feature-modules.md), the single
implemented v1 standard mapped in the canonical repository skill. Core owns declaration/compatibility;
Infrastructure owns the official source/hash catalog, confined immutable packages, process/IPC; App's
`FeatureModuleRuntime` owns installed/enabled/running/transaction state and generation retirement.
Host controls render dynamic page/settings/actions, with immediate safe withdrawal. Bounded
expiring Island content stays below built-in priorities and never owns windows or state machines.
The separate `modules/templates/worker` and `modules/sample` show real delivery/lifecycle contracts.
Future official versions work on compatible old hosts and retain offline package records. v1 rejects
cross-format data migrations; process/job limits are not a permissions sandbox. Existing built-ins
and providers continue unchanged; a no-module App starts no optional worker or idle polling loop.
