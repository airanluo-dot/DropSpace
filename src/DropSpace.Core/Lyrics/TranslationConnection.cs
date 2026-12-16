using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using DropSpace.Core.Models;

namespace DropSpace.Core.Lyrics;

public enum TranslationFailure
{
    None, NotConfigured, InvalidAddress, InvalidOptions, MissingKey, Storage,
    AccessDenied, ModelUnavailable, RateLimited, InsufficientBalance, Timeout,
    Unreachable, InvalidResponse, RequestRejected, Redirect, ServiceUnavailable,
}

public sealed class TranslationServiceException(TranslationFailure failure) : Exception(failure.ToString())
{
    public TranslationFailure Failure { get; } = failure;
}

public sealed record TranslationPreset(string Id, string Name, string BaseUrl)
{
    public static IReadOnlyList<TranslationPreset> Local { get; } =
    [
        new("lmstudio", "LM Studio", "http://localhost:1234/v1"),
        new("ollama", "Ollama", "http://localhost:11434/v1"),
        new("llama", "llama.cpp", "http://localhost:8080/v1"),
        new("localai", "LocalAI", "http://localhost:8080/v1"),
        new("vllm", "vLLM", "http://localhost:8000/v1"),
    ];

    public static IReadOnlyList<TranslationPreset> Cloud { get; } =
    [
        new("openai", "OpenAI", "https://api.openai.com/v1"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1"),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai"),
        new("qwen", "Qwen", "https://dashscope.aliyuncs.com/compatible-mode/v1"),
        new("glm", "GLM", "https://open.bigmodel.cn/api/paas/v4"),
        new("openrouter", "OpenRouter", "https://openrouter.ai/api/v1"),
    ];
}

// A connection snapshot is immutable once saved. A different endpoint or key
// requires a new ID. Only the ID, never this configuration, lives in AppSettings.
public sealed record TranslationConnection(
    Guid Id, LyricsTranslationSource Source, string Name, string Preset, string BaseUrl, string Model)
{
    // Edits use a fresh immutable credential snapshot. A rename or transport
    // adjustment can retain the same cache partition within that account.
    public Guid CachePartition { get; init; }
    public int TimeoutSeconds { get; init; } = 45;
    public int Retries { get; init; }
    public int Concurrency { get; init; } = 1;
    public int BatchSize { get; init; } = 4;
    public int ContextLines { get; init; } = 1;
    public double? Temperature { get; init; }
    public int? MaxOutputTokens { get; init; }
    public const string PromptVersion = "ordered-lyrics-json-v1";

    public TranslationConnection Validate(bool requireModel = true)
    {
        if (Id == Guid.Empty || Source is not (LyricsTranslationSource.LocalService or LyricsTranslationSource.CloudApi) ||
            !IsField(Name, 80) || !IsField(Preset, 64) || (requireModel || !string.IsNullOrEmpty(Model)) && !IsField(Model, 256) ||
            TimeoutSeconds is < 3 or > 300 || Retries is < 0 or > 2 || Concurrency is < 1 or > 3 ||
            BatchSize is < 1 or > 12 || ContextLines is < 0 or > 3 ||
            Temperature is { } value && (!double.IsFinite(value) || value is < 0 or > 2) ||
            MaxOutputTokens is < 32 or > 8192)
            throw new TranslationServiceException(TranslationFailure.InvalidOptions);
        return this with { BaseUrl = CanonicalAddress(Source, BaseUrl) };
    }

    public static bool IsField(string? value, int limit) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= limit && !value.Any(char.IsControl) && value == value.Trim();

    public static string CanonicalAddress(LyricsTranslationSource source, string value)
    {
        if (source is not (LyricsTranslationSource.LocalService or LyricsTranslationSource.CloudApi) ||
            !IsField(value, 1024) || value.AsSpan().IndexOfAny("?#\\@") >= 0 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Scheme is not ("http" or "https") || uri.Port is <= 0 or > 65535 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            source == LyricsTranslationSource.CloudApi && uri.Scheme != "https" ||
            source == LyricsTranslationSource.LocalService && IPAddress.TryParse(uri.IdnHost, out var literal) && !IsLocalAddress(literal))
            throw new TranslationServiceException(TranslationFailure.InvalidAddress);

        return uri.AbsoluteUri.TrimEnd('/');
    }

    public static bool IsLocalAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return (bytes[0] & 0xfe) == 0xfc;
        return address.AddressFamily == AddressFamily.InterNetwork &&
            (bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168);
    }

    public bool SameCredentialScope(TranslationConnection other) => Id == other.Id && Source == other.Source &&
        string.Equals(Preset, other.Preset, StringComparison.Ordinal) &&
        CanonicalAddress(Source, BaseUrl) == CanonicalAddress(other.Source, other.BaseUrl);

    public string InferenceIdentity(string target) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            provider = Source, Preset, endpoint = CanonicalAddress(Source, BaseUrl),
            Id = CachePartition == Guid.Empty ? Id : CachePartition, Model,
            target = LyricsLanguagePolicy.NormalizeTarget(target), prompt = PromptVersion,
            BatchSize, ContextLines, Temperature, MaxOutputTokens,
        })));

    public override string ToString() => Source.ToString();
}

public sealed record TranslationProfileSummary(TranslationConnection Connection, bool HasKey);
public readonly record struct TranslationUsage(long InputTokens, long OutputTokens, long TotalTokens);
