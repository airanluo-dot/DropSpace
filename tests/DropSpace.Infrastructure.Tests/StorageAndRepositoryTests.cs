using System.Text;
using System.Text.Json;
using System.Reflection;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using DropSpace.Core.Updates;
using DropSpace.Infrastructure.Data;
using DropSpace.Infrastructure.Settings;
using DropSpace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DropSpace.Infrastructure.Tests;

[TestClass]
public sealed class StorageAndRepositoryTests
{
    private string _root = null!;
    private AppStoragePaths _paths = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "DropSpace-tests", Guid.NewGuid().ToString("N"));
        _paths = new AppStoragePaths(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SpaceReferenceDeduplicationUsesUnicodeWindowsPathComparison()
    {
        Directory.CreateDirectory(_root);
        var sourcePath = Path.Combine(_root, "Résumé.txt");
        await File.WriteAllTextAsync(sourcePath, "same file");
        var candidate = await new LocalFileReferenceService().InspectAsync(sourcePath);
        var repository = CreateRepository();
        var first = await repository.AddFileAsync(candidate);
        var second = await repository.AddFileAsync(candidate with { NormalizedPath = candidate.NormalizedPath.ToUpperInvariant() });
        Assert.AreEqual(first.Id, second.Id);
    }

    [TestMethod]
    public async Task Settings_RoundTripTypedValuesAtomically()
    {
        var service = new JsonSettingsService(_paths);
        var expected = new AppSettings
        {
            ClipboardPaused = true,
            CaptureImages = false,
            CaptureFiles = false,
            CaptureFolders = false,
            StartWithWindows = false,
            MaxImageBytes = 64L * 1024 * 1024,
            MaxImagePixels = 75_000_000,
            MaxClipboardFileBytes = 512L * 1024 * 1024,
            MaxClipboardFileTotalBytes = 4L * 1024 * 1024 * 1024,
            MaxClipboardFileItems = 42,
            RetentionDays = 14,
            RetentionItemCount = 250,
            Theme = ThemePreference.Dark,
            Language = AppLanguagePreference.SimplifiedChinese,
            CloseBehavior = CloseBehavior.Exit,
            OverlayMotion = OverlayMotionPreference.Reduced,
            OverlayMonitor = OverlayMonitorPreference.Primary,
            FileDragWakeMode = FileDragWakeMode.ClassicTopEdge,
            OverlayPlacementMode = OverlayPlacementMode.Custom,
            CustomOverlayPlacements = new Dictionary<string, OverlayCustomPlacement>
            {
                ["DISPLAY-1"] = new(640, 24),
            },
            OverlayPlacements = new Dictionary<string, OverlayMonitorPlacement>
            {
                ["display:MONITOR-1"] = new(OverlayPlacementMode.Custom, 640, 24),
            },
            QuickPanelHotkey = "Ctrl+Shift+D",
            SmartDragExcludedProcesses = ["example"],
            AutoCheckForUpdates = false,
            AutoDownloadUpdates = false,
            UpdateChannel = UpdateChannel.Beta,
            LastUpdateCheckUtc = DateTimeOffset.Parse("2026-08-10T00:00:00Z"),
        };

        await service.SaveAsync(expected);
        var actual = await service.LoadAsync();

        Assert.AreEqual(expected with
        {
            IslandActivity = expected.IslandActivity with { AllowedMediaSourceAppIds = actual.IslandActivity.AllowedMediaSourceAppIds },
            CustomOverlayPlacements = actual.CustomOverlayPlacements,
            OverlayPlacements = actual.OverlayPlacements,
            ClipboardPeerModes = actual.ClipboardPeerModes,
            SmartDragExcludedProcesses = actual.SmartDragExcludedProcesses,
        }, actual);
        Assert.AreEqual(new OverlayCustomPlacement(640, 24), actual.CustomOverlayPlacements["DISPLAY-1"]);
        Assert.AreEqual(
            new OverlayMonitorPlacement(OverlayPlacementMode.Custom, 640, 24),
            actual.OverlayPlacements["display:MONITOR-1"]);
        CollectionAssert.AreEqual(expected.SmartDragExcludedProcesses, actual.SmartDragExcludedProcesses);
        CollectionAssert.AreEqual(expected.IslandActivity.AllowedMediaSourceAppIds, actual.IslandActivity.AllowedMediaSourceAppIds);
        Assert.IsFalse(File.Exists(string.Concat(_paths.Settings, ".tmp")));
    }

    [TestMethod]
    [DataRow("\"Preview\"")]
    [DataRow("\"preview\"")]
    [DataRow("1")]
    public async Task LegacyUpdateChannelIsMigratedOnDiskWithoutReset(string channel)
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(_paths.Settings, $$"""{"Version":14,"UpdateChannel":{{channel}},"ClipboardPaused":true,"RetentionDays":42}""");
        var service = new JsonSettingsService(_paths);
        var settings = await service.LoadAsync();
        Assert.AreEqual(UpdateChannel.Beta, settings.UpdateChannel);
        Assert.IsTrue(settings.ClipboardPaused);
        Assert.AreEqual(42, settings.RetentionDays);
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(_paths.Settings));
        Assert.AreEqual("Beta", document.RootElement.GetProperty("UpdateChannel").GetString());
    }

    [TestMethod]
    public async Task Settings_VersionOneMigratesWithSafeOverlayDefaults()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(
            _paths.Settings,
            """
            {
              "Version": 1,
              "ClipboardPaused": true,
              "RetentionDays": 21,
              "RetentionItemCount": 300
            }
            """);

        var actual = await new JsonSettingsService(_paths).LoadAsync();

        Assert.AreEqual(AppSettings.CurrentVersion, actual.Version);
        Assert.AreEqual(OverlayMotionPreference.System, actual.OverlayMotion);
        Assert.AreEqual(OverlayMonitorPreference.Automatic, actual.OverlayMonitor);
        Assert.AreEqual(FileDragWakeMode.SmartExperimental, actual.FileDragWakeMode);
        Assert.AreEqual(OverlayPlacementMode.Automatic, actual.OverlayPlacementMode);
        Assert.AreEqual("Win+Shift+Space", actual.QuickPanelHotkey);
        Assert.AreEqual(AppLanguagePreference.System, actual.Language);
        Assert.IsTrue(actual.ClipboardPaused);
        Assert.AreEqual(UpdateChannel.Beta, actual.UpdateChannel);
        using var persisted = JsonDocument.Parse(await File.ReadAllTextAsync(_paths.Settings));
        Assert.AreEqual(AppSettings.CurrentVersion, persisted.RootElement.GetProperty("Version").GetInt32());
    }

    [TestMethod]
    public async Task Settings_VersionFourMigratesToSmartDragWithoutChangingExistingPreferences()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(
            _paths.Settings,
            """
            {
              "Version": 4,
              "Theme": 2,
              "OverlayDisplayMode": 1,
              "UpdateChannel": 1,
              "StartWithWindows": false
            }
            """);

        var actual = await new JsonSettingsService(_paths).LoadAsync();

        Assert.AreEqual(AppSettings.CurrentVersion, actual.Version);
        Assert.AreEqual(FileDragWakeMode.SmartExperimental, actual.FileDragWakeMode);
        Assert.AreEqual(ThemePreference.Dark, actual.Theme);
        Assert.AreEqual(UpdateChannel.Beta, actual.UpdateChannel);
        Assert.IsFalse(actual.StartWithWindows);
    }

    [TestMethod]
    public async Task Settings_InvalidShortcutPreservesNonUiPreferences()
    {
        _paths.EnsureCreated();
        var invalid = new AppSettings
        {
            KeyboardShortcuts = new() { ["Search"] = "Ctrl+1" },
            ClipboardPaused = true, RetentionDays = 42,
        };
        await File.WriteAllTextAsync(_paths.Settings, JsonSerializer.Serialize(invalid));

        var service = new JsonSettingsService(_paths);
        var actual = await service.LoadAsync();

        Assert.IsTrue(service.LastLoadRecovery.PreservedNonUiPreferences);
        Assert.IsEmpty(actual.KeyboardShortcuts);
        Assert.IsTrue(actual.ClipboardPaused);
        Assert.AreEqual(42, actual.RetentionDays);
    }

    [TestMethod]
    public async Task Settings_InvalidDragWakeModeIsQuarantinedToSafeSmartDefault()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(
            _paths.Settings,
            """
            {
              "Version": 5,
              "FileDragWakeMode": 999,
              "RetentionDays": 21,
              "RetentionItemCount": 300
            }
            """);

        var service = new JsonSettingsService(_paths);
        var actual = await service.LoadAsync();

        Assert.AreEqual(FileDragWakeMode.SmartExperimental, actual.FileDragWakeMode);
        Assert.AreEqual(21, actual.RetentionDays);
        Assert.IsTrue(service.LastLoadRecovery.Recovered);
    }

    [TestMethod]
    public async Task Settings_LegacyNotchFieldIsIgnoredAndMigratedWithoutCrash()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(
            _paths.Settings,
            """
            {
              "Version": 5,
              "OverlayDisplayMode": 1,
              "OverlayMotion": 1,
              "RetentionDays": 21
            }
            """);
        var service = new JsonSettingsService(_paths);
        var actual = await service.LoadAsync();

        Assert.AreEqual(OverlayMotionPreference.Full, actual.OverlayMotion);
        Assert.AreEqual(21, actual.RetentionDays);
        Assert.AreEqual(AppSettings.CurrentVersion, actual.Version);
        Assert.IsFalse(service.LastLoadRecovery.Recovered);
    }

    [TestMethod]
    public async Task Settings_VersionTwoMigratesClipboardFilesAndStartupToSafeDefaults()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(
            _paths.Settings,
            """
            {
              "Version": 2,
              "CaptureImages": false,
              "MaxImageBytes": 33554432,
              "MaxImagePixels": 60000000
            }
            """);

        var actual = await new JsonSettingsService(_paths).LoadAsync();

        Assert.AreEqual(AppSettings.CurrentVersion, actual.Version);
        Assert.IsFalse(actual.CaptureImages);
        Assert.AreEqual(33_554_432, actual.MaxImageBytes);
        Assert.IsTrue(actual.CaptureFiles);
        Assert.IsTrue(actual.CaptureFolders);
        Assert.IsTrue(actual.StartWithWindows);
        Assert.AreEqual(UpdateChannel.Beta, actual.UpdateChannel);
    }

    [TestMethod]
    public async Task Settings_FreshStableDefaultsToStable_WhileExistingPreviewSchemaMigratesToPreview()
    {
        var fresh = await new JsonSettingsService(_paths).LoadAsync();
        Assert.AreEqual(UpdateChannel.Stable, fresh.UpdateChannel);
        Assert.IsTrue(fresh.AutoCheckForUpdates);
        Assert.IsTrue(fresh.AutoDownloadUpdates);
        Assert.IsFalse(fresh.AutoInstallUpdates);
        Assert.AreEqual(AppLanguagePreference.System, fresh.Language);

        _paths.EnsureCreated();
        await File.WriteAllTextAsync(
            _paths.Settings,
            """
            {
              "Version": 3,
              "Theme": 2,
              "StartWithWindows": false,
              "RetentionDays": 45
            }
            """);

        var migrated = await new JsonSettingsService(_paths).LoadAsync();
        Assert.AreEqual(AppSettings.CurrentVersion, migrated.Version);
        Assert.AreEqual(UpdateChannel.Beta, migrated.UpdateChannel);
        Assert.AreEqual(ThemePreference.Dark, migrated.Theme);
        Assert.IsFalse(migrated.StartWithWindows);
        Assert.AreEqual(45, migrated.RetentionDays);
    }

    [TestMethod]
    public async Task Settings_FreshPreviewBuildDefaultsToPreviewChannel()
    {
        var service = new JsonSettingsService(
            _paths,
            NullLogger<JsonSettingsService>.Instance,
            UpdateChannel.Beta);

        var fresh = await service.LoadAsync();

        Assert.AreEqual(UpdateChannel.Beta, fresh.UpdateChannel);
        Assert.IsTrue(fresh.AutoCheckForUpdates);
        Assert.IsTrue(fresh.AutoDownloadUpdates);
        Assert.IsFalse(fresh.AutoInstallUpdates);
    }

    [TestMethod]
    public async Task Settings_RemovedOverlayModeValueIsIgnoredWithoutQuarantine()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(
            _paths.Settings,
            """
            {
              "Version": 2,
              "ClipboardPaused": true,
              "RetentionDays": 21,
              "RetentionItemCount": 300,
              "OverlayDisplayMode": 999,
              "OverlayMotion": 0,
              "OverlayMonitor": 0
            }
            """);
        var databaseSentinel = Path.Combine(_paths.Data, "database-sentinel.bin");
        await File.WriteAllTextAsync(databaseSentinel, "do not delete");
        var service = new JsonSettingsService(_paths);

        var actual = await service.LoadAsync();

        Assert.AreEqual(OverlayMotionPreference.System, actual.OverlayMotion);
        Assert.AreEqual(OverlayMonitorPreference.Automatic, actual.OverlayMonitor);
        Assert.IsTrue(actual.ClipboardPaused);
        Assert.AreEqual(21, actual.RetentionDays);
        Assert.IsFalse(service.LastLoadRecovery.Recovered);
        Assert.IsTrue(File.Exists(databaseSentinel));
        Assert.AreEqual(0, Directory.GetFiles(_paths.Quarantine, "settings-*.json").Length);
    }

    [TestMethod]
    public async Task Settings_MalformedJsonFallsBackWithoutDeletingDatabaseOrPayloads()
    {
        _paths.EnsureCreated();
        await File.WriteAllTextAsync(_paths.Settings, "{ definitely not JSON");
        var databaseSentinel = Path.Combine(_paths.Data, "dropspace.db");
        var payloadSentinel = Path.Combine(_paths.Payloads, "keep.bin");
        await File.WriteAllTextAsync(databaseSentinel, "database");
        await File.WriteAllTextAsync(payloadSentinel, "payload");
        var service = new JsonSettingsService(_paths);

        var actual = await service.LoadAsync();

        Assert.AreEqual(new AppSettings
        {
            CustomOverlayPlacements = actual.CustomOverlayPlacements,
            OverlayPlacements = actual.OverlayPlacements,
            ClipboardPeerModes = actual.ClipboardPeerModes,
            SmartDragExcludedProcesses = actual.SmartDragExcludedProcesses,
        }, actual);
        Assert.IsTrue(service.LastLoadRecovery.Recovered);
        Assert.IsFalse(service.LastLoadRecovery.PreservedNonUiPreferences);
        Assert.IsTrue(File.Exists(databaseSentinel));
        Assert.IsTrue(File.Exists(payloadSentinel));
    }

    [TestMethod]
    public async Task Settings_ResetUiOnlyPreservesClipboardAndRetentionPreferences()
    {
        var service = new JsonSettingsService(_paths);
        await service.SaveAsync(new AppSettings
        {
            ClipboardPaused = true,
            CaptureImages = false,
            CaptureFiles = false,
            CaptureFolders = false,
            StartWithWindows = false,
            MaxClipboardFileItems = 12,
            RetentionDays = 45,
            Theme = ThemePreference.Dark,
            Language = AppLanguagePreference.SimplifiedChinese,
            OverlayMotion = OverlayMotionPreference.Full,
            OverlayMonitor = OverlayMonitorPreference.Primary,
        });

        var actual = await service.ResetUiSettingsAsync();

        Assert.IsTrue(actual.ClipboardPaused);
        Assert.IsFalse(actual.CaptureImages);
        Assert.IsFalse(actual.CaptureFiles);
        Assert.IsFalse(actual.CaptureFolders);
        Assert.IsFalse(actual.StartWithWindows);
        Assert.AreEqual(12, actual.MaxClipboardFileItems);
        Assert.AreEqual(45, actual.RetentionDays);
        Assert.AreEqual(ThemePreference.System, actual.Theme);
        Assert.AreEqual(AppLanguagePreference.System, actual.Language);
        Assert.AreEqual(OverlayMotionPreference.System, actual.OverlayMotion);
        Assert.AreEqual(OverlayMonitorPreference.Automatic, actual.OverlayMonitor);
    }

    [TestMethod]
    public async Task PayloadStore_WritesHashesReadsAndDeletes()
    {
        var store = new FilePayloadStore(_paths);
        var bytes = Encoding.UTF8.GetBytes("local payload");
        await using var source = new MemoryStream(bytes);

        var record = await store.WriteAsync("images", source, 1_024);
        using var copy = new MemoryStream();
        await using (var read = await store.OpenReadAsync(record.RelativePath))
        {
            await read.CopyToAsync(copy);
        }

        CollectionAssert.AreEqual(bytes, copy.ToArray());
        Assert.AreEqual(FingerprintService.ForBytes(bytes), record.ContentHash);

        var exportPath = Path.Combine(_root, "export.png");
        await store.ExportAsync(record.RelativePath, exportPath);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(exportPath));

        await store.DeleteAsync(record.RelativePath);
        Assert.IsFalse(File.Exists(store.ResolvePath(record.RelativePath)));
    }

    [TestMethod]
    public async Task PayloadStore_DeletesPartialFileWhenLimitIsExceeded()
    {
        var store = new FilePayloadStore(_paths);
        await using var source = new MemoryStream(new byte[256]);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.WriteAsync("images", source, 32));

        var files = Directory.Exists(_paths.Payloads)
            ? Directory.EnumerateFiles(_paths.Payloads, "*", SearchOption.AllDirectories).ToArray()
            : [];
        Assert.AreEqual(0, files.Length);
    }

    [TestMethod]
    public void PayloadStore_SegmentedJournalRetainsMoreThanTenThousandObligationsAcrossRestart()
    {
        var store = new FilePayloadStore(_paths);
        var obligations = Enumerable.Range(0, 10_001)
            .Select(index => Path.Combine("images", "aa", string.Concat(index.ToString("D5"), ".bin")))
            .ToArray();
        var rewrite = typeof(FilePayloadStore).GetMethod(
            "RewriteDeferredDeleteJournal",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(rewrite);

        rewrite!.Invoke(store, [obligations]);

        var segmentPaths = Directory.EnumerateFiles(_paths.Data, "payload-delete.queue.*", SearchOption.TopDirectoryOnly)
            .Where(path => !path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.IsTrue(segmentPaths.Length >= 10);
        Assert.AreEqual(
            obligations.Length,
            segmentPaths.SelectMany(File.ReadLines).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // Construction is the restart/drain boundary. Missing payloads are already
        // resolved, so the durable queue can be compacted away without truncation.
        _ = new FilePayloadStore(_paths);
        Assert.IsFalse(Directory.EnumerateFiles(_paths.Data, "payload-delete.queue.*", SearchOption.TopDirectoryOnly).Any());
    }

    [TestMethod]
    public async Task Repository_BatchPinCapturesMixedStatesAndUndoRestoresOnlyAffectedItems()
    {
        var repository = CreateRepository();
        var alreadyPinned = await repository.AddSpaceTextAsync(ContentClassifier.CreateTextCandidate("already pinned"));
        var firstUnpinned = await repository.AddSpaceTextAsync(ContentClassifier.CreateTextCandidate("first unpinned"));
        var secondUnpinned = await repository.AddSpaceTextAsync(ContentClassifier.CreateTextCandidate("second unpinned"));
        await repository.SetPinnedAsync(alreadyPinned.Id, true);

        var missingId = Guid.NewGuid();
        var result = await repository.SetPinnedManyAsync(
            [alreadyPinned.Id, firstUnpinned.Id, missingId, secondUnpinned.Id],
            true);

        Assert.AreEqual(2, result.AffectedCount);
        Assert.AreEqual(2, result.PreviousStates.Count);
        Assert.IsFalse(result.PreviousStates.ContainsKey(alreadyPinned.Id));
        Assert.IsFalse(result.PreviousStates.ContainsKey(missingId));
        Assert.IsFalse(result.PreviousStates[firstUnpinned.Id]);
        Assert.IsFalse(result.PreviousStates[secondUnpinned.Id]);
        Assert.IsTrue((await repository.GetAsync(alreadyPinned.Id))!.IsPinned);
        Assert.IsTrue((await repository.GetAsync(firstUnpinned.Id))!.IsPinned);
        Assert.IsTrue((await repository.GetAsync(secondUnpinned.Id))!.IsPinned);

        Assert.AreEqual(2, await repository.RestorePinnedStatesAsync(result.PreviousStates));
        Assert.IsTrue((await repository.GetAsync(alreadyPinned.Id))!.IsPinned);
        Assert.IsFalse((await repository.GetAsync(firstUnpinned.Id))!.IsPinned);
        Assert.IsFalse((await repository.GetAsync(secondUnpinned.Id))!.IsPinned);
    }

    [TestMethod]
    public async Task Repository_BatchPinCancellationBeforeTransactionLeavesRowsUnchanged()
    {
        var repository = CreateRepository();
        var item = await repository.AddSpaceTextAsync(ContentClassifier.CreateTextCandidate("cancelled batch"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            repository.SetPinnedManyAsync([item.Id], true, cancellation.Token));

        Assert.IsFalse((await repository.GetAsync(item.Id))!.IsPinned);
    }

    [TestMethod]
    public async Task Repository_BatchPinSupportsSelectionsBeyondSqliteParameterLimit()
    {
        var repository = CreateRepository();
        var item = await repository.AddSpaceTextAsync(ContentClassifier.CreateTextCandidate("large selection"));
        var ids = Enumerable.Range(0, 32_767).Select(_ => Guid.NewGuid()).Append(item.Id).ToArray();

        var result = await repository.SetPinnedManyAsync(ids, true);

        Assert.AreEqual(1, result.AffectedCount);
        Assert.IsTrue((await repository.GetAsync(item.Id))!.IsPinned);
        Assert.AreEqual(1, await repository.RestorePinnedStatesAsync(result.PreviousStates));
        Assert.IsFalse((await repository.GetAsync(item.Id))!.IsPinned);
    }

    [TestMethod]
    public async Task Repository_BatchPinFailureInLaterCommandRollsBackEarlierChanges()
    {
        var database = new SqliteDatabase(_paths, NullLogger<SqliteDatabase>.Instance);
        var repository = new SqliteItemRepository(database, NullLogger<SqliteItemRepository>.Instance);
        var ids = new List<Guid>();
        for (var index = 0; index < 1_001; index++)
        {
            ids.Add((await repository.AddSpaceTextAsync(ContentClassifier.CreateTextCandidate("atomic selection"))).Id);
        }
        await using (var connection = await database.OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            var rejectedId = Convert.ToHexString(ids[^1].ToByteArray());
            command.CommandText = $"""
                CREATE TRIGGER reject_late_pin BEFORE UPDATE OF is_pinned ON items
                WHEN NEW.id = X'{rejectedId}'
                BEGIN SELECT RAISE(ABORT, 'late pin failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsExactlyAsync<SqliteException>(() => repository.SetPinnedManyAsync(ids, true));

        Assert.AreEqual(0, await repository.CountAsync(ItemSource.Space, pinnedOnly: true));
        Assert.AreEqual(1, (await repository.GetAsync(ids[0]))!.Revision);
    }

    [TestMethod]
    public async Task Repository_PreservesNonConsecutiveClipboardTextAndSupportsSearch()
    {
        var repository = CreateRepository();
        var candidate = ContentClassifier.CreateTextCandidate("https://example.com/docs?q=drop");

        var first = await repository.AddTextAsync(candidate);
        await repository.AddTextAsync(ContentClassifier.CreateTextCandidate("intervening clipboard value"));
        var repeated = await repository.AddTextAsync(candidate);
        var results = await repository.QueryAsync(new ItemQuery(Search: "EXAMPLE"));

        Assert.AreNotEqual(first.Id, repeated.Id);
        Assert.AreEqual(1, repeated.Revision);
        Assert.AreEqual(3, await repository.CountAsync(ItemSource.Clipboard));
        Assert.AreEqual(2, results.Count);
        Assert.AreEqual(ItemKind.Url, results[0].Kind);
        Assert.AreEqual("example.com", results[0].Url?.Host);
    }

    [TestMethod]
    public async Task Database_LoadsAPatchedSQLiteRuntime()
    {
        var database = new SqliteDatabase(_paths, NullLogger<SqliteDatabase>.Instance);
        await using var connection = await database.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version();";

        var value = (string)(await command.ExecuteScalarAsync())!;

        Assert.IsTrue(Version.Parse(value) >= new Version(3, 50, 2), $"SQLite {value} is below the patched baseline.");
    }

    [TestMethod]
    public async Task FileReferenceService_ReportsAvailableThenMissing()
    {
        Directory.CreateDirectory(_root);
        var sourcePath = Path.Combine(_root, "availability.txt");
        await File.WriteAllTextAsync(sourcePath, "source");
        var service = new LocalFileReferenceService();

        var candidate = await service.InspectAsync(sourcePath);
        var reference = new FileReference(
            candidate.OriginalPath,
            candidate.NormalizedPath,
            candidate.EntryKind,
            candidate.Extension,
            candidate.KnownSize,
            candidate.KnownModifiedAtUtc,
            DateTimeOffset.UtcNow,
            candidate.AvailabilityReason);
        var available = await service.CheckAvailabilityAsync(reference);
        File.Delete(sourcePath);
        var missing = await service.CheckAvailabilityAsync(reference);

        Assert.AreEqual(ItemStatus.Available, candidate.Status);
        Assert.AreEqual(ItemStatus.Available, available.Status);
        Assert.AreEqual(ItemStatus.Missing, missing.Status);
    }

    [TestMethod]
    public async Task Repository_FileRemovalNeverDeletesSourceFile()
    {
        Directory.CreateDirectory(_root);
        var sourcePath = Path.Combine(_root, "source.txt");
        await File.WriteAllTextAsync(sourcePath, "keep me");
        var repository = CreateRepository();
        var fileReferences = new LocalFileReferenceService();

        var item = await repository.AddFileAsync(await fileReferences.InspectAsync(sourcePath));
        var duplicate = await repository.AddFileAsync(await fileReferences.InspectAsync(sourcePath));
        await repository.RemoveAsync(item.Id);

        Assert.AreEqual(item.Id, duplicate.Id);
        Assert.IsTrue(File.Exists(sourcePath));
        Assert.IsNull(await repository.GetAsync(item.Id));
    }

    [TestMethod]
    public async Task Repository_ClipboardFileIsSeparateFromTemporarySpaceAndPreservesDistinctCaptureEvents()
    {
        Directory.CreateDirectory(_root);
        var sourcePath = Path.Combine(_root, "clipboard-source.txt");
        await File.WriteAllTextAsync(sourcePath, "keep me");
        var repository = CreateRepository();
        var candidate = await new LocalFileReferenceService().InspectAsync(sourcePath);
        var fingerprint = FingerprintService.ForText($"clipboard-file\0{candidate.NormalizedPath}");

        var space = await repository.AddFileAsync(candidate);
        var clipboard = await repository.AddClipboardFileAsync(candidate, fingerprint, "{\"batchItemCount\":1}");
        var duplicate = await repository.AddClipboardFileAsync(candidate, fingerprint, "{\"batchItemCount\":1}");

        Assert.AreNotEqual(space.Id, clipboard.Id);
        Assert.AreEqual(ItemSource.Space, space.Source);
        Assert.AreEqual(ItemSource.Clipboard, clipboard.Source);
        Assert.AreNotEqual(clipboard.Id, duplicate.Id);
        Assert.AreEqual(1, duplicate.Revision);
        Assert.AreEqual(1, await repository.CountAsync(ItemSource.Space));
        Assert.AreEqual(2, await repository.CountAsync(ItemSource.Clipboard));
        await repository.RemoveAsync(clipboard.Id);
        Assert.IsTrue(File.Exists(sourcePath));
        Assert.IsNotNull(await repository.GetAsync(space.Id));
    }

    [TestMethod]
    public async Task Repository_ClipboardFileBatchPreservesDropBatchMetadata()
    {
        Directory.CreateDirectory(_root);
        var firstPath = Path.Combine(_root, "clipboard-batch-one.txt");
        var secondPath = Path.Combine(_root, "clipboard-batch-two.txt");
        await File.WriteAllTextAsync(firstPath, "one");
        await File.WriteAllTextAsync(secondPath, "two");
        var repository = CreateRepository();
        var references = new LocalFileReferenceService();
        var first = await references.InspectAsync(firstPath);
        var second = await references.InspectAsync(secondPath);
        var batchId = Guid.NewGuid();
        var candidates = new[]
        {
            new ClipboardFileCandidate(
                first,
                FingerprintService.ForText($"clipboard-file\0{first.NormalizedPath}"),
                System.Text.Json.JsonSerializer.Serialize(new DropBatchMetadata(batchId, null, 0, 2, "clipboard-files"))),
            new ClipboardFileCandidate(
                second,
                FingerprintService.ForText($"clipboard-file\0{second.NormalizedPath}"),
                System.Text.Json.JsonSerializer.Serialize(new DropBatchMetadata(batchId, null, 1, 2, "clipboard-files"))),
        };

        var items = await repository.AddClipboardFilesAsync(candidates);

        Assert.AreEqual(2, items.Count);
        var batch = await repository.QueryAsync(new ItemQuery(Source: ItemSource.Clipboard, Limit: 10));
        Assert.AreEqual(2, batch.Count);
        var queriedBatch = await repository.QueryDropBatchAsync(batchId);
        CollectionAssert.AreEquivalent(items.Select(item => item.Id).ToArray(), queriedBatch.Select(item => item.Id).ToArray());
        var metadata = batch
            .Select(item => System.Text.Json.JsonSerializer.Deserialize<DropBatchMetadata>(item.MetadataJson!)!)
            .OrderBy(value => value.ItemIndex)
            .ToArray();
        Assert.AreEqual(batchId, metadata[0].DropBatchId);
        Assert.AreEqual(0, metadata[0].ItemIndex);
        Assert.AreEqual(1, metadata[1].ItemIndex);
    }

    [TestMethod]
    public async Task Repository_SpaceTextAndDropBatchMetadataRemainSeparateFromClipboardHistory()
    {
        var repository = CreateRepository();
        var batchId = Guid.NewGuid();
        var metadata = System.Text.Json.JsonSerializer.Serialize(
            new DropBatchMetadata(batchId, 42, 0, 1, "manual-text-url"));

        var item = await repository.AddSpaceTextAsync(
            ContentClassifier.CreateTextCandidate("https://example.com/path"),
            metadata);

        Assert.AreEqual(ItemSource.Space, item.Source);
        Assert.AreEqual(ItemKind.Url, item.Kind);
        Assert.AreEqual(metadata, item.MetadataJson);
        Assert.AreEqual(1, await repository.CountAsync(ItemSource.Space));
        Assert.AreEqual(0, await repository.CountAsync(ItemSource.Clipboard));
    }

    [TestMethod]
    public async Task Repository_OwnedFileBatchIsAuthoritativeAndReturnsPayloadForCleanup()
    {
        var repository = CreateRepository();
        var store = new FilePayloadStore(_paths);
        await using var source = new MemoryStream([1, 2, 3, 4]);
        var payload = await store.WriteFileAsync("files", ".bin", source, 1_024);
        var ownedPath = store.ResolvePath(payload.RelativePath);
        var batchId = Guid.NewGuid();
        var metadata = System.Text.Json.JsonSerializer.Serialize(
            new DropBatchMetadata(batchId, 9, 0, 1, "virtual-file"));
        var item = await repository.AddOwnedSpaceFileAsync(
            new FileCandidate(
                ownedPath,
                Path.GetFullPath(ownedPath),
                FileEntryKind.File,
                "attachment.bin",
                ".bin",
                4,
                DateTimeOffset.UtcNow,
                ItemStatus.Available,
                null),
            payload,
            metadata);

        var batch = await repository.QueryDropBatchAsync(batchId);
        Assert.AreEqual(1, batch.Count);
        Assert.AreEqual(item.Id, batch[0].Id);
        Assert.AreEqual(payload.RelativePath, await repository.RemoveAsync(item.Id));
    }

    [TestMethod]
    public async Task Repository_ClearClipboardPreservesPinnedItemsAndReturnsPayloads()
    {
        var repository = CreateRepository();
        var text = await repository.AddTextAsync(ContentClassifier.CreateTextCandidate("ordinary text"));
        await repository.SetPinnedAsync(text.Id, true);
        var payload = new PayloadRecord(
            Guid.NewGuid(),
            "images",
            Path.Combine("images", "aa", "image.bin"),
            4,
            FingerprintService.ForBytes([1, 2, 3, 4]),
            DateTimeOffset.UtcNow,
            1);
        await repository.AddImageAsync(new ImageCandidate(
            payload.ContentHash,
            1,
            1,
            4,
            "image/png",
            true,
            payload));

        var result = await repository.ClearClipboardAsync(fromUtc: null, includePinned: false);

        Assert.AreEqual(1, result.RemovedCount);
        CollectionAssert.Contains(result.PayloadPaths.ToArray(), payload.RelativePath);
        Assert.IsNotNull(await repository.GetAsync(text.Id));
        Assert.AreEqual(1, await repository.CountAsync(ItemSource.Clipboard, pinnedOnly: true));
    }

    private SqliteItemRepository CreateRepository()
    {
        var database = new SqliteDatabase(_paths, NullLogger<SqliteDatabase>.Instance);
        return new SqliteItemRepository(database, NullLogger<SqliteItemRepository>.Instance);
    }
}
