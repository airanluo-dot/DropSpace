using System.Text.Json;
using System.Globalization;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using DropSpace.Core.Policies;
using DropSpace.Core.Transfer;
using DropSpace.Core.Updates;
using DropSpace.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DropSpace.Infrastructure.Settings;

public sealed class JsonSettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AppStoragePaths _paths;
    private readonly ILogger<JsonSettingsService> _logger;
    private readonly UpdateChannel _freshUpdateChannel;
    private (byte[] Source, ClipboardImageBudget Budget)? _validatedFile;
    private static readonly ClipboardImageBudget DefaultImageBudget = BudgetFor(new AppSettings());

    public JsonSettingsService(AppStoragePaths paths)
        : this(paths, NullLogger<JsonSettingsService>.Instance, UpdateChannel.Stable)
    {
    }

    public JsonSettingsService(AppStoragePaths paths, ILogger<JsonSettingsService> logger)
        : this(paths, logger, UpdateChannel.Stable)
    {
    }

    public JsonSettingsService(
        AppStoragePaths paths,
        ILogger<JsonSettingsService> logger,
        UpdateChannel freshUpdateChannel)
    {
        _paths = paths;
        _logger = logger;
        _freshUpdateChannel = freshUpdateChannel;
    }

    public SettingsRecoveryReport LastLoadRecovery { get; private set; } = SettingsRecoveryReport.None;

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        LoadOrResetAsync(resetUi: false, cancellationToken);

    private static ClipboardImageBudget BudgetFor(AppSettings settings) =>
        ClipboardImageBudgetPolicy.Create(settings.MaxImageBytes, settings.MaxImagePixels);

    public async ValueTask<ClipboardImageBudget> LoadImageBudgetAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_paths.Settings)) return DefaultImageBudget;
            // Limits are checked at decode time. Never trust a timestamp, file
            // length, or a mutable AppSettings object returned to a caller.
            if (_validatedFile is { } cached &&
                await SettingsIoPolicy.ContentMatchesAsync(_paths.Settings, cached.Source, cancellationToken).ConfigureAwait(false))
                return cached.Budget;
        }
        finally { _gate.Release(); }

        // Changed or unreadable settings go through the normal validation,
        // migration, retry and recovery path under the same writer gate.
        return BudgetFor(await LoadAsync(cancellationToken).ConfigureAwait(false));
    }

    public Task<AppSettings> ResetUiSettingsAsync(CancellationToken cancellationToken = default) =>
        LoadOrResetAsync(resetUi: true, cancellationToken);

    private async Task<AppSettings> LoadOrResetAsync(bool resetUi, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _paths.EnsureCreated();
            LastLoadRecovery = SettingsRecoveryReport.None;
            if (!File.Exists(_paths.Settings))
            {
                var defaults = CreateDefaults();
                if (resetUi) await SaveCoreAsync(defaults, cancellationToken).ConfigureAwait(false);
                return defaults;
            }

            AppSettings? settings = null;
            try
            {
                var bytes = await SettingsIoPolicy.ReadBoundedAsync(
                        _paths.Settings,
                        cancellationToken)
                    .ConfigureAwait(false);
                using var document = JsonDocument.Parse(bytes);
                try
                {
                    settings = DeserializeSettings(document.RootElement);
                }
                catch (JsonException error) when (IsShortcutPath(error.Path))
                {
                    // Keep a recovery candidate while the outer handler quarantines the original bytes.
                    settings = MigrateSettings(document.RootElement, ReadWithoutShortcuts(document.RootElement));
                    throw;
                }
                settings = MigrateSettings(document.RootElement, settings);
                if (resetUi)
                {
                    settings = settings with { Version = AppSettings.CurrentVersion };
                    var reset = settings.Validate().WithSafeUiPreferences().Validate();
                    await SaveCoreAsync(reset, cancellationToken).ConfigureAwait(false);
                    return reset;
                }
                var validated = settings.Validate();
                // Record equality can differ solely because validation copied a list.
                // Compare persisted JSON values to retain normalization without rewriting
                // an unchanged file (property order and formatting are irrelevant).
                if (!JsonElement.DeepEquals(document.RootElement, JsonSerializer.SerializeToElement(validated, SerializerOptions)))
                {
                    try
                    {
                        await SaveCoreAsync(validated, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(
                            exception,
                            "Settings schema migration reached version {Version} in memory but could not replace the persisted file.",
                            validated.Version);
                    }
                }
                else
                {
                    _validatedFile = (bytes, BudgetFor(validated));
                }

                _logger.LogInformation("Lyrics preferences loaded: aiEnabled={AiEnabled}; gpuEnabled={GpuEnabled}; gpuBackend={Backend}; model={ModelId}; schema={Schema}.",
                    validated.Lyrics.AiTranslationEnabled, validated.Lyrics.AiLyricsGpuAccelerationEnabled,
                    validated.Lyrics.AiLyricsGpuBackend, validated.Lyrics.AiModelId, validated.Version);
                return validated;
            }
            catch (Exception exception) when (IsRecoverableSettingsFailure(exception))
            {
                var recovered = TryPreserveNonUiPreferences(settings, out var preservedNonUi);
                var quarantinePath = QuarantineSettingsFile();
                await SaveCoreAsync(recovered, cancellationToken).ConfigureAwait(false);
                LastLoadRecovery = new SettingsRecoveryReport(
                    true,
                    preservedNonUi,
                    Path.GetFileName(quarantinePath),
                    exception.GetType().Name);
                _logger.LogError(
                    exception,
                    "Invalid UI settings were quarantined as {QuarantineFileName}; non-UI preferences preserved={PreservedNonUi}. Database and payloads were not changed.",
                    Path.GetFileName(quarantinePath),
                    preservedNonUi);
                return recovered;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings = settings.Validate();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SaveCoreAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AppSettings> UpdateAsync(
        Func<AppSettings, AppSettings> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = (await LoadRawAsync(cancellationToken).ConfigureAwait(false)).Validate();
            var updated = update(current).Validate();
            if (updated != current) await SaveCoreAsync(updated, cancellationToken).ConfigureAwait(false);
            return updated;
        }
        finally { _gate.Release(); }
    }

    private async Task<AppSettings> LoadRawAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_paths.Settings))
        {
            return CreateDefaults();
        }

        var bytes = await SettingsIoPolicy.ReadBoundedAsync(
                _paths.Settings,
                cancellationToken)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        return MigrateSettings(document.RootElement, DeserializeSettings(document.RootElement));
    }

    private static AppSettings DeserializeSettings(JsonElement root) =>
        root.Deserialize<AppSettings>(SerializerOptions) ?? throw new JsonException("Settings must be an object.");

    private static readonly string[] ShortcutFields =
        [nameof(AppSettings.QuickPanelHotkey), nameof(AppSettings.MusicWindowHotkey), nameof(AppSettings.KeyboardShortcuts)];

    private static bool IsShortcutPath(string? path)
    {
        if (path is null || !path.StartsWith("$.", StringComparison.Ordinal)) return false;
        var first = path.AsSpan(2);
        var end = first.IndexOfAny('.', '[');
        if (end >= 0) first = first[..end];
        foreach (var field in ShortcutFields)
            if (first.Equals(field, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static AppSettings ReadWithoutShortcuts(JsonElement root)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
                if (!ShortcutFields.Contains(property.Name, StringComparer.OrdinalIgnoreCase)) property.WriteTo(writer);
            writer.WriteEndObject();
        }
        bytes.Position = 0;
        return JsonSerializer.Deserialize<AppSettings>(bytes, SerializerOptions)!;
    }

    // Every entry point must interpret the same persisted choices before validation or mutation.
    private static AppSettings MigrateSettings(JsonElement root, AppSettings settings)
    {
        var channel = root.EnumerateObject().FirstOrDefault(property =>
            string.Equals(property.Name, nameof(AppSettings.UpdateChannel), StringComparison.OrdinalIgnoreCase)).Value;
        settings = MigrateLanguagePreferences(root, settings);
        settings = SettingsMigration15.Apply(settings, root);
        settings = IslandAppearanceMigration.Apply(settings, root);
        settings = MigratePrivacyChoice(root, settings);
        if (settings.Version is >= 1 and < AppSettings.CurrentVersion)
        {
            settings = SettingsMigration14.Apply(settings) with
            {
                Version = AppSettings.CurrentVersion,
                // A legacy file without a channel belongs to the Preview-era population.
                // Fresh settings retain the channel selected by their release kind.
                UpdateChannel = channel.ValueKind == JsonValueKind.Undefined ? UpdateChannel.Beta : settings.UpdateChannel,
            };
        }

        return settings;
    }

    private async Task SaveCoreAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        settings = settings.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, SerializerOptions);
        // Escaped text can exceed the reader's limit even if every individual
        // field is valid. Preserve the previous file instead of writing a file
        // that the next launch would quarantine and replace with defaults.
        if (bytes.LongLength > SettingsIoPolicy.MaximumSettingsBytes)
            throw new IOException("settings.json exceeds the supported size limit.");
        if (_validatedFile is { } cached && cached.Source.AsSpan().SequenceEqual(bytes) &&
            await SettingsIoPolicy.ContentMatchesAsync(_paths.Settings, bytes, cancellationToken).ConfigureAwait(false))
            return;

        _paths.EnsureCreated();
        var temporaryPath = string.Concat(_paths.Settings, ".tmp");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             16_384,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, _paths.Settings, true);
            _validatedFile = (bytes, BudgetFor(settings));
        }
        finally
        {
            SettingsIoPolicy.TryDeleteTemporary(temporaryPath, _logger);
        }
    }

    private AppSettings TryPreserveNonUiPreferences(AppSettings? candidate, out bool preserved)
    {
        if (candidate is not null)
        {
            try
            {
                var recovered = candidate with { Version = AppSettings.CurrentVersion, PrivacyChoicesCompleted = false };
                try { KeyboardShortcutPolicy.Validate(recovered); }
                catch (ArgumentException)
                {
                    var defaults = new AppSettings();
                    recovered = recovered with { QuickPanelHotkey = defaults.QuickPanelHotkey,
                        MusicWindowHotkey = defaults.MusicWindowHotkey, KeyboardShortcuts = defaults.KeyboardShortcuts };
                }
                recovered = recovered.WithSafeUiPreferences().Validate();
                preserved = true;
                return recovered;
            }
            catch (Exception exception) when (IsRecoverableSettingsFailure(exception))
            {
                // A non-UI field was also invalid. Full settings defaults are safer than carrying
                // malformed retention or payload limits into the running application.
            }
        }

        preserved = false;
        return CreateDefaults();
    }

    private static AppSettings MigratePrivacyChoice(JsonElement root, AppSettings settings)
    {
        if (root.ValueKind != JsonValueKind.Object) return settings;
        var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in root.EnumerateObject()) fields[property.Name] = property.Value;
        // New-install defaults must not silently broaden persisted legacy settings.
        var lyricsFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (fields.TryGetValue(nameof(AppSettings.Lyrics), out var lyrics) && lyrics.ValueKind == JsonValueKind.Object)
            foreach (var property in lyrics.EnumerateObject()) lyricsFields.Add(property.Name);
        var previousLyrics = settings.Lyrics ?? new LyricsSettings();
        // Until Beta 7 the window and the Island shared one visibility switch.
        // Missing legacy fields used to be false, including the AI opt-in.
        var secondary = lyricsFields.Contains(nameof(LyricsSettings.SecondaryLyrics)) && previousLyrics.SecondaryLyrics;
        var persistedLyrics = previousLyrics with
        {
            Enabled = lyricsFields.Contains(nameof(LyricsSettings.Enabled)) && previousLyrics.Enabled,
            AiTranslationEnabled = lyricsFields.Contains(nameof(LyricsSettings.AiTranslationEnabled)) && previousLyrics.AiTranslationEnabled,
            SecondaryLyrics = secondary,
            ShowMusicWindowTranslation = lyricsFields.Contains(nameof(LyricsSettings.ShowMusicWindowTranslation))
                ? previousLyrics.ShowMusicWindowTranslation : secondary,
            SearchRemainingProviders = lyricsFields.Contains(nameof(LyricsSettings.SearchRemainingProviders)) && previousLyrics.SearchRemainingProviders,
        };
        if (persistedLyrics != settings.Lyrics) settings = settings with { Lyrics = persistedLyrics };
        if (fields.ContainsKey(nameof(AppSettings.PrivacyChoicesCompleted))) return settings;
        // Preserve explicitly persisted legacy choices, never infer consent from mere file existence.
        return fields.TryGetValue(nameof(AppSettings.ClipboardPaused), out var paused) && paused.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            fields.TryGetValue(nameof(AppSettings.StartWithWindows), out var startup) && startup.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? settings with { PrivacyChoicesCompleted = true } : settings;
    }

    private static AppSettings MigrateLanguagePreferences(JsonElement root, AppSettings settings)
    {
        var language = Enum.IsDefined(settings.Language) ? settings.Language : AppLanguagePreference.System;
        var hasTarget = root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(property =>
            property.Name.Equals(nameof(AppSettings.LyricsTranslationTarget), StringComparison.OrdinalIgnoreCase));
        var hasExplicit = root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Any(property =>
            property.Name.Equals(nameof(AppSettings.LyricsTranslationTargetExplicit), StringComparison.OrdinalIgnoreCase));
        // This is a one-time top-level settings migration. It does not rewrite Lyrics settings,
        // caches, or the lyric pipeline, and runs before the new interface language is applied.
        var target = hasTarget && Enum.IsDefined(settings.LyricsTranslationTarget)
            ? settings.LyricsTranslationTarget
            : LyricsTranslationTargetPolicy.DefaultForInterface(language, [CultureInfo.CurrentUICulture.Name]);
        // Existing saved targets may be intentional. Never silently replace them on upgrade.
        var explicitTarget = hasExplicit ? settings.LyricsTranslationTargetExplicit : hasTarget && Enum.IsDefined(settings.LyricsTranslationTarget);
        return settings with { Language = language, LyricsTranslationTarget = target, LyricsTranslationTargetExplicit = explicitTarget };
    }

    private AppSettings CreateDefaults() => new()
    {
        UpdateChannel = _freshUpdateChannel,
        AutomaticDownloadConnections = true,
        LyricsTranslationTarget = LyricsTranslationTargetPolicy.DefaultForInterface(
            AppLanguagePreference.System, [CultureInfo.CurrentUICulture.Name]),
    };

    private string QuarantineSettingsFile()
    {
        _paths.EnsureCreated();
        var name = $"settings-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.json";
        var destination = Path.Combine(_paths.Quarantine, name);
        if (File.Exists(_paths.Settings))
        {
            File.Move(_paths.Settings, destination, false);
        }

        SettingsIoPolicy.TrimQuarantine(_paths.Quarantine, _logger);
        return destination;
    }

    private static bool IsRecoverableSettingsFailure(Exception exception) =>
        exception is JsonException or NotSupportedException or InvalidOperationException or ArgumentException;
}
