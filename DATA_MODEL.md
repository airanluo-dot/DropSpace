# DropSpace Data Model

## Beta 25 settings schema 14

Settings JSON advances from 11/12/13 to 14; SQLite remains unchanged. Preserve
existing item, clipboard, placement, sharing, action and update preferences.
Native sections are IslandActivity, Lyrics, IslandAppearance, SystemActivities
and Widgets. Valid provider, delay, app allowlist and custom layout survive migration.
Invalid native fields normalize independently instead of quarantining the whole file.
Whole-host material, widget idle keepalive and saved expanded-page state are not fields.
Fresh defaults enable media/artwork/lyrics/FFT with NetEase lyrics and a 3-second
pause delay; notifications and volume observation are off. The widget layout is
8 columns by 4 rows with explicit compact slots; it carries no automatic visibility authority.
Compact slots remain round-trippable for compatibility. The optional compact-widget
feature from plan section 36.4 is not exposed; the editor controls the expanded grid.
The September 12 user amendment supersedes the original 6 by 3 specification.
Existing widget IDs 0–3 retain their meaning; Battery, Uptime, Stopwatch and
ClipboardPause append IDs 4–7. Each widget has a bounded catalog of supported
sizes. The editor rejects changes that cannot retain every existing widget.
`IslandActivity.UseMediaSourceAllowList=true` with an empty list means no allowed
players; false with an empty list means all players. This distinction survives restart.
Clipboard island items remain references to canonical Clipboard source records;
pinning changes state, and removing a record never deletes a source file.

## Modeling decision

Use one aggregate plus composed payload records. `ClipboardItem`, `FileItem`, `ImageItem`, `TextItem`, and `UrlItem` are conceptual projections, not persistence subclasses.

## Core types

### DropItem

| Field | Type | Notes |
|---|---|---|
| Id | GUID/16-byte key | Stable application identity |
| Source | enum | `Space`, `Clipboard` |
| Kind | enum | `File`, `Folder`, `Text`, `Image`, `Url`, `Color`, `Code`, `Unknown` |
| Title | string | User-facing, bounded length |
| CreatedAtUtc | timestamp | Capture/add time |
| LastUsedAtUtc | timestamp nullable | Updated on meaningful action |
| IsPinned | bool | Retention exemption/filter state |
| Status | enum | `Available`, `Missing`, `Unavailable`, `Processing`, `Error` |
| Fingerprint | bytes/string nullable | Duplicate/self-loop support |
| SearchText | string | Normalized bounded search projection |
| PayloadId | GUID nullable | References app-owned payload |
| MetadataJson | JSON nullable | Versioned non-query-critical metadata only |
| Revision | integer | Optimistic stale-result protection |

### FileReference

- `ItemId`
- `OriginalPath`
- `NormalizedPath`
- `EntryKind` file/folder/shortcut/other
- `Extension`
- `KnownSize` nullable
- `KnownModifiedAtUtc` nullable
- `VolumeHint` nullable; never treated as stable identity
- `LastCheckedAtUtc` nullable
- `AvailabilityReason` nullable

The path is a reference, not a guaranteed identifier. MVP does not promise rename/move tracking.

### TextPayload

- `ItemId`
- `InlineText` nullable
- `PayloadId` nullable for large text
- `CharacterCount`
- `DetectedSubtype` plain/url/color/code/json/path/email/phone/unknown
- `DetectionConfidence` low/medium/high for presentation only
- `LanguageHint` nullable

Subtype detection never grants security trust or changes the original string.

### ImagePayload

- `ItemId`
- `PayloadId` required
- `PixelWidth`, `PixelHeight`
- `EncodedBytes`
- `MimeType`
- `HasAlpha` nullable
- `ThumbnailRevision`

### UrlMetadata

- `ItemId`
- `NormalizedUrl`
- `DisplayUrl`
- `Host`
- `Scheme`

No remote title/favicon fetch in MVP.

File/folder records can use either source. `Source=Space` means deliberate Temporary Space staging; `Source=Clipboard` means an automatic Explorer copy-history reference. Both use `file_references`, but duplicate checks are source-scoped so the same external file may legitimately appear once in each product surface. Clipboard batch metadata contains only a fingerprint, count and item index; it never owns or copies the referenced source.

### PayloadRecord

- `Id`
- `Kind` image/large-text
- `RelativePath`
- `ByteLength`
- `ContentHash`
- `CreatedAtUtc`
- `StorageVersion`

Only relative app-owned paths are stored. Resolve them against one controlled payload root and reject traversal.

## Relationships

```text
DropItem 1 --- 0..1 FileReference
DropItem 1 --- 0..1 TextPayload
DropItem 1 --- 0..1 ImagePayload
DropItem 1 --- 0..1 UrlMetadata
DropItem 0..1 --- 1 PayloadRecord
DropItem 1 --- 0..* ItemTag (future, not MVP UI)
```

Pinned is a field on `DropItem`; there is no Pinned table or copied item.

## SQLite schema v1

```sql
CREATE TABLE schema_info (
  version INTEGER NOT NULL,
  applied_at_utc TEXT NOT NULL
);

CREATE TABLE items (
  id BLOB PRIMARY KEY,
  source INTEGER NOT NULL,
  kind INTEGER NOT NULL,
  title TEXT NOT NULL,
  created_at_utc TEXT NOT NULL,
  last_used_at_utc TEXT NULL,
  is_pinned INTEGER NOT NULL DEFAULT 0,
  status INTEGER NOT NULL,
  fingerprint BLOB NULL,
  search_text TEXT NOT NULL,
  payload_id BLOB NULL,
  metadata_json TEXT NULL,
  revision INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE file_references (
  item_id BLOB PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
  original_path TEXT NOT NULL,
  normalized_path TEXT NOT NULL,
  entry_kind INTEGER NOT NULL,
  extension TEXT NULL,
  known_size INTEGER NULL,
  known_modified_at_utc TEXT NULL,
  volume_hint TEXT NULL,
  last_checked_at_utc TEXT NULL,
  availability_reason TEXT NULL
);

CREATE TABLE text_payloads (
  item_id BLOB PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
  inline_text TEXT NULL,
  character_count INTEGER NOT NULL,
  detected_subtype INTEGER NOT NULL,
  detection_confidence INTEGER NOT NULL,
  language_hint TEXT NULL
);

CREATE TABLE image_payloads (
  item_id BLOB PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
  pixel_width INTEGER NOT NULL,
  pixel_height INTEGER NOT NULL,
  encoded_bytes INTEGER NOT NULL,
  mime_type TEXT NOT NULL,
  has_alpha INTEGER NULL,
  thumbnail_revision INTEGER NOT NULL DEFAULT 1
);

CREATE TABLE url_metadata (
  item_id BLOB PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
  normalized_url TEXT NOT NULL,
  display_url TEXT NOT NULL,
  host TEXT NOT NULL,
  scheme TEXT NOT NULL
);

CREATE TABLE payloads (
  id BLOB PRIMARY KEY,
  kind INTEGER NOT NULL,
  relative_path TEXT NOT NULL UNIQUE,
  byte_length INTEGER NOT NULL,
  content_hash BLOB NOT NULL,
  created_at_utc TEXT NOT NULL,
  storage_version INTEGER NOT NULL
);

-- Schema v6: logical deletion records the physical cleanup obligation in the
-- same transaction. A row is removed only after the file is gone or confirmed
-- missing; failures remain retryable.
CREATE TABLE payload_delete_outbox (
  id TEXT PRIMARY KEY,
  relative_path TEXT NOT NULL UNIQUE,
  created_at_utc TEXT NOT NULL,
  attempt_count INTEGER NOT NULL DEFAULT 0,
  last_attempt_at_utc TEXT NULL,
  last_error_category TEXT NULL
);

CREATE INDEX ix_payload_delete_outbox_retry
  ON payload_delete_outbox(last_attempt_at_utc, created_at_utc, id);
```

Foreign-key reference from `items.payload_id` is enforced in the final migration SQL after ordering/cycle behavior is verified; deletion uses an application transaction plus deferred physical cleanup.

### Preview.19 lifecycle additions

The `paired_devices.trust_state` column is introduced by schema migration 5.
Legacy rows are mapped from `is_blocked` to `Trusted`/`Blocked`, then startup
reconciliation downgrades a row to `PairingPending` when its DPAPI secret is
not usable. `UnpairPending` is durable until both secret deletion and row
deletion complete. Only a row in `Trusted` state with a readable secret may
authorize DropLink traffic.

The old global overlay placement fields are a read-only schema-8 migration
input. The schema-9 per-monitor map is the sole active source of truth. During
the Preview.19 migration window, `JsonSettingsService` may first persist the
current settings version while the application still has to resolve legacy
monitor handles; `MainViewModel.InitializeAsync` then maps those handles to
stable monitor identities and saves a record with the legacy fields cleared.
The CLR properties remain deserializable through the current settings schema
(11) so an interrupted upgrade can recover. They may be removed in the next
settings-schema bump after the Preview.19 migration window, once supported
upgrade paths no longer accept pre-schema-9 settings; the last schema-8 input
and clear-on-startup behavior are covered by migration tests.

## Indexes

- `items(source, created_at_utc DESC)` for collection paging.
- `items(is_pinned, created_at_utc DESC)` partial/compound pinned query.
- `items(kind, created_at_utc DESC)` for type filtering.
- `items(fingerprint, source, created_at_utc DESC)` for fingerprint chronology/diagnostics; it is not used to globally suppress Clipboard history.
- `file_references(normalized_path)` for duplicate/reference refresh.
- `url_metadata(host)` for URL filtering.
- Search: begin with indexed projections and measured queries; add FTS5 only after confirming deployment availability and migration cost.

## Limits and normalization

- Titles capped at 512 characters.
- Inline text default threshold 64 KiB; total accepted text default 2 MiB.
- `search_text` is normalized/case-folded and capped; full text remains in payload.
- Metadata JSON has a schema/version field and a size cap; query-critical data gets columns.
- Timestamps stored in UTC ISO 8601 with invariant parsing.
- Paths preserve original display form and a comparison form; do not lowercase blindly for all providers.

## Duplicate policy

- Space: exact normalized duplicate prompts/merges by default rather than silently adding.
- Clipboard: a process-local serialized coordinator collapses only consecutive identical observed snapshots after a successful persistence. `A → B → A` creates three rows; no historical fingerprint query, uniqueness constraint, recency rewrite, or duplicate counter is used.
- A fingerprint is not a security boundary and may use SHA-256 over canonicalized content.

## Migrations

1. Acquire the single-instance/database writer boundary.
2. Verify integrity pragmas appropriate to startup budget.
3. Create a pre-migration backup for destructive or complex migrations.
4. Execute one numbered migration in a transaction.
5. Update schema version only in the same transaction.
6. Validate required tables/indexes and reopen repositories.
7. On failure, preserve the original and show recovery; never create a blank replacement silently.

Migrations are forward-only in production. Downgrade means restoring a compatible backup, not reverse-running SQL.

## SQLite schema v7

Windows 1.4 Beta 1 rebuilds indexes inside the existing migration transaction.
Each attempt to upgrade a v6 database finishes its own backup before the first
change. The `pre-migration-6-*.db` file appears after SQLite closes the backup.
The migration keeps the tables, item IDs, payloads, search text, settings and
retention limits unchanged. The first upgrade needs
space for that backup and the new indexes. Earlier Windows releases reject a v7
database. A rollback requires the matching backup and does not include later edits.

- File reference lookup and its index share the registered `DROPSPACE_PATH`
  ordinal case-insensitive comparison. All writers must register that collation.
- Active timelines order ties by the stored GUID bytes. Source, status, pending
  deletion, non-null payload and drop batch lookups have separate indexes.
  Invalid legacy JSON is excluded from the batch key by the guarded expression.
- The active search index stores the first eight Unicode characters under
  SQLite NOCASE and the byte length of the normalized text. Bounded counts
  identify possible exact and prefix hits. On dense searches a recent window
  can supply a page only after accounting for all possible stronger matches
  and the continuation row. A short window falls back to full ranking.
  Sparse searches reuse their complete set of FTS row IDs. Each page uses
  one read snapshot and sorts by match rank, timestamp and stored GUID bytes.
- Cancellable searches install a SQLite progress handler on their private
  reader. The handler is removed before returning the connection to the pool.
- Cleanup uses the retry index in last-attempt, creation and ID order. Each
  bounded pass acknowledges only files successfully deleted or already missing.
  Other entries stay in the outbox. The separate file journal covers payloads
  outside a committed removal.
- WAL connections use private page caches so active readers hold independent
  snapshots without taking table locks across pooled connections.
- Pin changes return only rows whose boolean changed. Bulk requests use the
  same GUID byte order as single-item writes. Clipboard retention returns the
  deleted IDs so visible and pending pages can retire exactly those records.
  Recent retention also returns the IDs it removed, allowing pending arrivals
  without a row to finish.

## Cache and payload consistency

- Database commit happens after durable payload write.
- Deletion commits logical removal first and queues physical cleanup.
- Startup orphan scan is bounded and moves unknown payloads to quarantine before deletion.
- Schema v6 stores every app-owned physical-delete obligation in
  `payload_delete_outbox` in the same transaction as logical removal. The
  cleanup coordinator validates the relative path, treats a missing file as
  idempotent success, and retains failed rows for retry. The startup
  `OwnedPayloadReconciler` only walks the app-owned payload root, skips reparse
  points, honors a grace period, deletes stale `.tmp` files, and quarantines
  unknown final payloads; external source references are never entered into the
  outbox.
- Thumbnail files contain no authority; missing/corrupt files regenerate.
- Cache keys include item revision, requested logical size, rasterization scale, and decoder version.

## Retention queries

- Only `Source=Clipboard AND IsPinned=0` is eligible for automatic retention.
- Apply age cutoff, then count cap from newest to oldest.
- Clear-range operations use `CreatedAtUtc`, display affected count, and default to preserving pinned items.
- Space items have no automatic expiry in MVP.

## v2 transfer schema

Schema version 2 adds `paired_devices` and `transfer_sessions`. Peer rows contain only a device ID, display name, Windows platform, pinned certificate fingerprint, DPAPI secret-key ID, capability flags, timestamps, and blocked state. Transfer rows contain direction/mode/state, peer ID, item/byte totals, progress, completion time, and a coarse error category. Pairing secrets and receive staging bytes are stored outside SQLite under application data and are never included in search or diagnostics.

## v3 pending removal state

Schema 3 adds the following nullable columns to `items`:

- `pending_delete_token TEXT NULL`
- `pending_delete_expires_at_utc TEXT NULL`

`ix_items_pending_delete` indexes the token and expiry. A pending row remains fully intact (same ID, metadata, payload reference, timestamps, pin state, and batch metadata) but is excluded from normal queries/counts and mutation projections. `UndoPendingRemovalAsync(token)` clears both columns atomically. `FinalizePendingRemovalAsync(token)` deletes the rows and unreferenced payload metadata in one transaction, returning relative paths only for payload records that were actually removed; the App-owned payload store then performs confined cleanup. Startup finalizes expired tokens. The user-facing Clear Clipboard operation uses the same pending path and excludes pinned rows by default.

Beta 25 does not add a schema migration. Current prerelease naming and
compatibility are defined in [Beta migration](docs/dev/beta-migration.md). New
releases use Beta; historical Preview identities remain unchanged.
