using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Storage;

namespace DropSpace.Infrastructure.Lyrics;

// This object never goes through the settings serializer. Its normal string
// representation, properties and exceptions cannot disclose the bearer token.
public sealed class TranslationAccess
{
    private readonly string _key;
    public TranslationConnection Connection { get; }
    public bool HasKey => _key.Length > 0;

    public TranslationAccess(TranslationConnection connection, string? key)
    {
        Connection = connection.Validate(requireModel: false);
        _key = key ?? string.Empty;
        if (_key.Length > TranslationCredentials.MaximumBytes || _key.Any(c => c is < '!' or > '~'))
            throw new TranslationServiceException(TranslationFailure.InvalidOptions);
    }

    // Reject a misconfigured server echoing our Authorization value as a
    // model ID or as a translation, before any UI, cache or export sees it.
    internal bool ContainsCredential(string value) => HasKey &&
        (value.Equals(_key, StringComparison.Ordinal) ||
        value.Contains("Bearer " + _key, StringComparison.OrdinalIgnoreCase) ||
        _key.Length >= 8 && value.Contains(_key, StringComparison.Ordinal));

    public TranslationAccess AsEditOf(TranslationAccess previous)
    {
        var prior = previous.Connection;
        var normalized = Connection with { Id = prior.Id, CachePartition = prior.CachePartition };
        if (!prior.SameCredentialScope(normalized) || _key != previous._key) return this;
        if (normalized == prior) return previous;
        var partition = prior.CachePartition == Guid.Empty ? prior.Id : prior.CachePartition;
        return new TranslationAccess(Connection with { CachePartition = partition }, _key);
    }

    public string RevealKey(TranslationConnection intended)
    {
        if (!Connection.SameCredentialScope(intended))
            throw new TranslationServiceException(TranslationFailure.AccessDenied);
        return _key;
    }

    public override string ToString() => Connection.Source.ToString();
}

public sealed class TranslationProfileStore
{
    private readonly string _root;
    private const int MaximumBytes = 32 * 1024;
    private readonly SemaphoreSlim _writer = new(1, 1);

    public TranslationProfileStore(AppStoragePaths paths) =>
        _root = Path.Combine(paths.Root, "AiLyrics", "Connections");

    private static string Name(Guid id) => id.ToString("N") + ".bin";

    private static byte[] Protect(byte[] input, Guid id, bool encrypt)
    {
        if (!OperatingSystem.IsWindows()) throw new TranslationServiceException(TranslationFailure.Storage);
        // A copied ciphertext cannot be substituted for a different profile ID.
        var entropy = Encoding.ASCII.GetBytes("DropSpace/translation/v1/" + id.ToString("N"));
        return encrypt ? ProtectedData.Protect(input, entropy, DataProtectionScope.CurrentUser)
            : ProtectedData.Unprotect(input, entropy, DataProtectionScope.CurrentUser);
    }

    public Task<IReadOnlyList<TranslationProfileSummary>> ListAsync(LyricsTranslationSource source, CancellationToken token) =>
        Task.Run<IReadOnlyList<TranslationProfileSummary>>(() =>
        {
            List<TranslationProfileSummary> profiles = [];
            try
            {
                if (!Directory.Exists(_root)) return profiles;
                foreach (var path in Directory.EnumerateFiles(_root, "*.bin", SearchOption.TopDirectoryOnly))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
                    try
                    {
                        var summary = Read(id);
                        if (summary.Connection.Source == source) profiles.Add(summary);
                    }
                    catch (TranslationServiceException) { } // A bad entry must not hide the others.
                }
                return profiles.OrderBy(item => item.Connection.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            }
            catch (Exception ex) when (IsStorageFailure(ex)) { throw Storage(); }
        }, token);

    public Task<TranslationAccess> OpenAsync(Guid id, LyricsTranslationSource source, CancellationToken token) =>
        Task.Run(() =>
        {
            if (id == Guid.Empty) throw new TranslationServiceException(TranslationFailure.NotConfigured);
            var summary = Read(id);
            if (summary.Connection.Source != source) throw new TranslationServiceException(TranslationFailure.AccessDenied);
            token.ThrowIfCancellationRequested();
            return new TranslationAccess(summary.Connection, summary.HasKey ? TranslationCredentials.Read(summary.Connection) : null);
        }, token);

    private TranslationProfileSummary Read(Guid id)
    {
        try
        {
            var path = ReparseSafePathPolicy.ResolveExistingContainedPath(_root, Path.Combine(_root, Name(id)));
            using var input = ReparseSafeFileOpen.OpenRead(path);
            if (input.Length is <= 0 or > MaximumBytes) throw Storage();
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            var plain = Protect(bytes, id, false);
            try
            {
                var summary = JsonSerializer.Deserialize<TranslationProfileSummary>(plain);
                if (summary?.Connection?.Id != id) throw Storage();
                return summary with { Connection = summary.Connection.Validate() };
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { throw Storage(); }
    }

    // Each edit stages a new snapshot before its ID can become active. A failed
    // settings commit can therefore roll back without overwriting a working key.
    public async Task SaveAsync(TranslationAccess access, CancellationToken token)
    {
        var connection = access.Connection.Validate();
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var target = ReparseSafePathPolicy.PrepareContainedFileDestination(_root, Name(connection.Id));
                var tmp = ReparseSafePathPolicy.PrepareContainedFileDestination(_root, Guid.NewGuid().ToString("N") + ".tmp");
                if (File.Exists(target)) throw Storage();
                var plain = JsonSerializer.SerializeToUtf8Bytes(new TranslationProfileSummary(connection, access.HasKey));
                var storedKey = false;
                try
                {
                    var cipher = Protect(plain, connection.Id, true);
                    if (cipher.Length > MaximumBytes) throw Storage();
                    using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        output.Write(cipher);
                        output.Flush(flushToDisk: true);
                    }
                    token.ThrowIfCancellationRequested();
                    ReparseSafePathPolicy.RevalidatePreparedDestination(_root, target);
                    if (access.HasKey)
                    {
                        TranslationCredentials.Save(access);
                        storedKey = true;
                    }
                    File.Move(tmp, target, overwrite: false);
                    storedKey = false;
                }
                catch
                {
                    if (storedKey) TranslationCredentials.Delete(connection.Id);
                    throw;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plain);
                    try { File.Delete(tmp); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { throw Storage(); }
        finally { _writer.Release(); }
    }

    public async Task DeleteAsync(Guid id, CancellationToken token)
    {
        if (id == Guid.Empty) return;
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            TranslationCredentials.Delete(id);
            if (Directory.Exists(_root))
                File.Delete(ReparseSafePathPolicy.ResolveOwnedFilePathForDeletion(_root, Name(id)));
        }
        catch (Exception ex) when (IsStorageFailure(ex)) { throw Storage(); }
        finally { _writer.Release(); }
    }

    private static bool IsStorageFailure(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException;
    private static TranslationServiceException Storage() => new(TranslationFailure.Storage);
}
