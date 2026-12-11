using System.Buffers;
using System.Text;
using System.Text.Json;

namespace DropSpace.Core.Models;

public sealed record RelayDirectorySetting(string Path, bool IsPaused = false);
public sealed record RelayDirectoryStatus(string Path, bool IsPaused, bool IsAvailable, string? Reason);

public sealed record RecentFileSettings
{
    // No directory is subscribed until the user explicitly selects one.
    public IReadOnlyList<RelayDirectorySetting> Directories { get; init; } = [];
    public int RetentionDays { get; init; } = 30;
    public int CountLimit { get; init; } = 500;

    public bool HasEnabledDirectories() => Directories.Any(directory => !directory.IsPaused);

    public RecentFileSettings Validate() => this with
    {
        Directories = (Directories ?? []).Where(value => value is not null &&
            !string.IsNullOrWhiteSpace(value.Path) && value.Path.Length <= 32_767)
            .DistinctBy(value => value.Path.TrimEnd('\\', '/'), StringComparer.OrdinalIgnoreCase)
            .Take(16).ToArray(),
        RetentionDays = Math.Clamp(RetentionDays, 1, 365),
        CountLimit = Math.Clamp(CountLimit, 10, 5_000),
    };
}

/// <summary>Lives in the existing item's metadata; preserving that item's other metadata is mandatory.</summary>
public sealed record RecentItemMetadata(string? WatchDirectory, string? Operation, bool IsOutput, bool IsPartial)
{
    public static RecentItemMetadata? Read(string? metadataJson)
    {
        using var document = Parse(metadataJson);
        return ReadRecent(document);
    }

    private static JsonDocument? Parse(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        try { return JsonDocument.Parse(metadataJson); }
        catch (JsonException) { return null; }
    }

    private static RecentItemMetadata? ReadRecent(JsonDocument? document)
    {
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("recent"u8, out var value) || value.ValueKind != JsonValueKind.Object) return null;
        try { return value.Deserialize<RecentItemMetadata>(); }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    public static string Merge(string? metadataJson, RecentItemMetadata incoming)
    {
        using var document = Parse(metadataJson);
        var existing = ReadRecent(document);
        var merged = new RecentItemMetadata(
            incoming.WatchDirectory ?? existing?.WatchDirectory,
            incoming.Operation ?? existing?.Operation,
            incoming.IsOutput || existing?.IsOutput == true,
            incoming.IsOutput ? incoming.IsPartial : existing?.IsPartial == true);
        if (merged == existing) return metadataJson!;
        if (document?.RootElement is not { ValueKind: JsonValueKind.Object } root)
            return JsonSerializer.Serialize(new { recent = merged });

        // Preserve unrelated properties, including duplicate keys in legacy
        // metadata. TryGetProperty reads the last recent value. Replace all
        // its occurrences with a single entry at the original position.
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            var written = false;
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals("recent"u8)) property.WriteTo(writer);
                else if (!written)
                {
                    writer.WritePropertyName("recent"u8);
                    JsonSerializer.Serialize(writer, merged);
                    written = true;
                }
            }
            if (!written)
            {
                writer.WritePropertyName("recent"u8);
                JsonSerializer.Serialize(writer, merged);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
