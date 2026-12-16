using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Lyrics;
using DropSpace.Core.Models;
using DropSpace.Infrastructure.Lyrics;

internal static class TranslationServiceChecks
{
    public static async Task RunAsync(string folder, Action<bool, string> check)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        await using var server = new Loopback();
        using var client = new ChatTranslationClient();
        var connection = new TranslationConnection(Guid.NewGuid(), LyricsTranslationSource.LocalService, "Test", "custom",
            server.Url, "manual") { TimeoutSeconds = 3, Concurrency = 2, BatchSize = 2, ContextLines = 0 };
        var secret = Guid.NewGuid().ToString("N");
        TranslationAccess Access(TranslationConnection? profile = null) => new(profile ?? connection, secret);
        var access = Access();
        var edited = connection with { Id = Guid.NewGuid() };
        var renamed = Access(edited with { Name = "Renamed", TimeoutSeconds = 25 }).AsEditOf(access);
        check(ReferenceEquals(Access(edited).AsEditOf(access), access), "No-op saves preserve the active request and credential");
        check(renamed.Connection.Id != connection.Id && renamed.Connection.InferenceIdentity("zh") == connection.InferenceIdentity("zh"),
            "Rename retains the completed translation cache");
        check(new TranslationAccess(edited, Guid.NewGuid().ToString("N")).AsEditOf(access).Connection.InferenceIdentity("zh") !=
            connection.InferenceIdentity("zh") && Access(edited with { BaseUrl = server.Url + "/second" })
            .AsEditOf(access).Connection.CachePartition == Guid.Empty, "Account and URL changes cannot inherit cached translations");
        async Task Failure(Func<Task> operation, TranslationFailure expected)
        {
            try { await operation(); }
            catch (TranslationServiceException failure)
            {
                check(failure.Failure == expected && !failure.ToString().Contains(secret, StringComparison.Ordinal), "Service error " + expected);
                return;
            }
            throw new InvalidOperationException("Expected a service failure: " + expected);
        }

        check(new LyricsSettings().TranslationSource == LyricsTranslationSource.BuiltIn, "Offline translation stays the default");
        foreach (var previous in new[] { AiLyricsModelCatalog.PreviousPlain, AiLyricsModelCatalog.PreviousLargePlain })
        {
            var old = new LyricsSettings { AiModelId = previous.Id, AiTranslationEnabled = true,
                AiLyricsGpuAccelerationEnabled = false, AiLyricsGpuBackend = LyricsGpuBackend.Cuda };
            var normalized = NativeIslandSettingsPolicy.Normalize(new() { Lyrics = old }).Lyrics;
            check(normalized.AiModelId == AiLyricsModelCatalog.UpgradeSelection(previous.Id) &&
                normalized with { AiModelId = old.AiModelId } == old, "Model tier retains GPU preferences " + previous.Name);
        }
        var modelFolder = Directory.CreateDirectory(Path.Combine(folder, "previous-models")).FullName;
        using (var packages = new AiModelPackageService(modelFolder))
        {
            var old = AiLyricsModelCatalog.PreviousPlain;
            var current = AiLyricsModelCatalog.ExperimentalPlain;
            File.WriteAllBytes(Path.Combine(modelFolder, old.Sha256 + ".gguf"), [0]);
            var inspected = await packages.InspectAsync(old.Id, token);
            check(inspected is { HasArtifacts: true, IsInstalled: false } &&
                packages.ResolveInstalledSelection(current.Id) == current.Id,
                "A truncated previous model is repairable and never activated");
            await packages.DeleteAsync(old.Id, token);
            File.WriteAllBytes(Path.Combine(modelFolder, old.Sha256 + ".partial"), [1, 2, 3]);
            inspected = await packages.InspectAsync(old.Id, token);
            check(inspected is { HasArtifacts: true, IsInstalled: false, InstalledBytes: 3 } &&
                !packages.HasArtifacts(current.Id), "Previous Q8 partial remains separate from its replacement");
        }
        var native = new LyricsSettings { Enabled = true, AiTranslationEnabled = true, AiLyricsGpuAccelerationEnabled = true };
        check(LyricsReloadPolicy.UsesNativeResource(native, AiLyricsModelCatalog.PreviousPlain.Id) &&
            !LyricsReloadPolicy.UsesNativeResource(native, AiLyricsModelCatalog.ExperimentalLargePlain.Id) &&
            !LyricsReloadPolicy.UsesNativeResource(native with { AiLyricsGpuBackend = LyricsGpuBackend.Vulkan }, null),
            "Reload only for the selected model tier or relevant accelerator");
        foreach (var origin in new[] { LyricsTranslationSource.LocalService, LyricsTranslationSource.CloudApi })
        {
            var connected = native with { TranslationSource = origin };
            check(!LyricsReloadPolicy.UsesNativeResource(connected, native.AiModelId) &&
                !LyricsReloadPolicy.UsesNativeResource(connected, null), "DLC changes never resubmit to " + origin);
        }
        var selection = new AppSettings { Lyrics = new() { LocalTranslationProfile = connection.Id,
            CloudTranslationProfile = Guid.NewGuid(), TranslationSource = LyricsTranslationSource.LocalService } };
        var json = JsonSerializer.Serialize(selection);
        check(JsonSerializer.Deserialize<AppSettings>(json)?.Lyrics == selection.Lyrics &&
            !json.Contains(server.Url, StringComparison.Ordinal) && !JsonSerializer.Serialize(access).Contains(secret, StringComparison.Ordinal),
            "Preferences contain no address or key");
        var cloud = selection with { Lyrics = selection.Lyrics with { TranslationSource = LyricsTranslationSource.CloudApi } };
        check(LyricsReloadPolicy.RequiresReload(selection, cloud) && LyricsReloadPolicy.RequiresReload(cloud, selection) &&
            !LyricsReloadPolicy.RequiresReload(selection, selection with { Lyrics = selection.Lyrics with { AiModelId = "inactive" } }),
            "Active source changes reload immediately without reacting to inactive model changes");
        foreach (var address in new[] { "http://203.0.113.12/v1", "http://user@localhost:8080/v1", "http://localhost/v1?token=hidden" })
            await Failure(() => client.ListModelsAsync(Access(connection with { BaseUrl = address }), token), TranslationFailure.InvalidAddress);
        await Failure(() => client.ListModelsAsync(Access(connection with { Source = LyricsTranslationSource.CloudApi }), token),
            TranslationFailure.InvalidAddress);
        await Failure(() => Task.FromResult(access.RevealKey(connection with { BaseUrl = server.Url + "/other" })), TranslationFailure.AccessDenied);
        await Failure(() => Task.FromResult(access.RevealKey(connection with { Preset = "other" })), TranslationFailure.AccessDenied);
        check(server.Calls == 0, "Invalid endpoints and cross-profile credentials never reach the network");
        var models = await client.ListModelsAsync(access, token);
        check(models.SequenceEqual(["manual", "second"]) && server.Authenticated, "Model discovery and duplicate removal");
        var direct = await client.TestTranslationAsync(new TranslationAccess(connection, null), "zh-Hans", token);
        check(direct == "末班车在日出时出发。" && !server.Authenticated, "Local service works with no key and no sticky authorization header");

        async Task<string> Probe(string model, int retries = 0) =>
            await client.TestTranslationAsync(Access(connection with { Model = model, Retries = retries }), "zh", token);
        var calls = server.Calls;
        await Failure(() => Probe("redirect"), TranslationFailure.Redirect);
        check(server.Calls == calls + 1, "A redirect never gets another request");
        await Failure(() => client.ListModelsAsync(Access(connection with { BaseUrl = server.Url + "/echo" }), token),
            TranslationFailure.InvalidResponse);
        await Failure(() => Probe("echo"), TranslationFailure.InvalidResponse);
        await Failure(() => Probe("key"), TranslationFailure.AccessDenied);
        await Failure(() => Probe("missing"), TranslationFailure.ModelUnavailable);
        await Failure(() => Probe("overload"), TranslationFailure.RateLimited);
        await Failure(() => Probe("credits", 2), TranslationFailure.InsufficientBalance);
        await Failure(() => Probe("invalid"), TranslationFailure.InvalidResponse);
        await Failure(() => Probe("truncated"), TranslationFailure.InvalidResponse);
        calls = server.Calls;
        await Failure(() => Probe("failed", 2), TranslationFailure.ServiceUnavailable);
        check(server.Calls == calls + 1, "A server fault after a POST cannot cause duplicate billing");
        calls = server.Calls;
        check(await Probe("retry", 1) == direct && server.Calls == calls + 2, "Explicit temporary 429 can retry once");
        calls = server.Calls;
        await Failure(() => Probe("slow", 2), TranslationFailure.Timeout);
        check(server.Calls == calls + 1, "Translation timeout never resends a POST");
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var pending = client.TestTranslationAsync(Access(connection with { Model = "slow" }), "zh", stop.Token);
            stop.CancelAfter(120);
            try { await pending; throw new InvalidOperationException("Cancelled translation unexpectedly completed."); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { check(true, "Skip cancels service reads"); }
        }

        var query = new LyricsQuery("Synthetic", "Fixture", "Test", TimeSpan.FromSeconds(180));
        var input = new[] { "Leaves drift past the station.", "Nobody saw us go.", "The light is fading.", "The rain came back." };
        var source = LyricsLanguagePolicy.Prepare(new LyricsDocument(input.Select((s, i) =>
            new LyricsLine(TimeSpan.FromSeconds(i * 10), TimeSpan.FromSeconds((i + 1) * 10), s, null, [])).ToArray(),
            LyricsProviderKind.LocalLrc), "zh", new("__label__en", .99));
        server.Input = input;
        var cache = new AiLyricsCache(folder);
        var coordinator = new PlainHyLyricsCoordinator(cache);
        ILyricsTranslationProvider Make(TranslationConnection config) => new ConnectedTranslationProvider(Access(config), client, coordinator);
        foreach (var invalid in new[] { "duplicate", "unknown", "missing-row", "bad-line" })
        {
            var bad = Make(connection with { Model = invalid });
            var failed = await bad.TranslateAsync(query, source, "zh", cache.Generation, null, token);
            check(failed.ServiceFailure == TranslationFailure.InvalidResponse &&
                failed.Document.Lines.Select(l => (l.Text, l.Start, l.End, l.Secondary)).SequenceEqual(
                    source.Lines.Select(l => (l.Text, l.Start, l.End, l.Secondary))) &&
                await bad.ReadCacheAsync(query, source, "zh", token) is null, "Excluded malformed batch " + invalid);
        }
        var live = Make(connection);
        var order = new List<int>();
        var progress = new LyricsTranslationProgressContext(() => TimeSpan.FromSeconds(21), () => true,
            (update, _) => { order.Add(update.LineId); return Task.CompletedTask; });
        calls = server.Calls;
        var result = await live.TranslateAsync(query, source, "zh", cache.Generation, progress, token);
        check(result.Outcome == LyricsTranslationOutcome.Translated && order.Count == 4 && order[0] == 2 &&
            result.Document.Lines.Select((row, i) => row.Start == source.Lines[i].Start && row.End == source.Lines[i].End &&
                row.Text == input[i] && row.Secondary == "译文" + i).All(valid => valid),
            "Out-of-order service replies map to the original occurrence and timeline");
        check(server.Calls == calls + 2 && server.PeakBatches == 2, $"Batch count and parallelism stay bounded ({server.Calls - calls} calls, {server.PeakBatches} peak)");
        check(client.Usage(connection.Id) is { TotalTokens: > 0 }, "Reported token usage is available");
        var archive = new ConnectedTranslationProvider(access, client, new PlainHyLyricsCoordinator(new AiLyricsCache(folder)));
        calls = server.Calls;
        check((await archive.ReadCacheAsync(query, source, "zh", token))?.FromCache == true &&
            await Make(connection with { Model = "another" }).ReadCacheAsync(query, source, "zh", token) is null &&
            await Make(connection with { ContextLines = 1 }).ReadCacheAsync(query, source, "zh", token) is null &&
            await Make(connection with { Temperature = .3 }).ReadCacheAsync(query, source, "zh", token) is null &&
            await Make(connection with { Id = Guid.NewGuid() }).ReadCacheAsync(query, source, "zh", token) is null &&
            server.Calls == calls, "Disk reuse and per-model, per-context, per-profile cache separation");
        check(connection.InferenceIdentity("en") != connection.InferenceIdentity("zh") &&
              connection.InferenceIdentity("zh") != (connection with { Source = LyricsTranslationSource.CloudApi,
                  BaseUrl = "https://example.invalid/v1" }).InferenceIdentity("zh"), "Cache separates languages and providers");
        var translated = await Make(connection with { ContextLines = 1 }).TranslateAsync(query, source, "zh", cache.Generation, progress, token);
        check(translated.Outcome == LyricsTranslationOutcome.Translated && server.ContextObserved,
            "Only previous original lines are supplied for optional context");
        server.StopListening();
        await Failure(() => client.ListModelsAsync(access, token), TranslationFailure.Unreachable);
    }

    // HTTP loopback only. Accept no non-local connections and never persist
    // request bodies, addresses or headers.
    private sealed class Loopback : IAsyncDisposable
    {
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _end = new();
        private readonly Task _listener;
        private int _attempt, _active, _peak, _calls;
        public string[] Input { get; set; } = [];
        public string Url { get; }
        public int Calls => Volatile.Read(ref _calls);
        public int PeakBatches => Volatile.Read(ref _peak);
        public bool Authenticated { get; private set; }
        public bool ContextObserved { get; private set; }

        public Loopback()
        {
            _server.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_server.LocalEndpoint).Port + "/v1";
            _listener = RunAsync();
        }

        private async Task RunAsync()
        {
            var active = new List<Task>();
            try
            {
                while (!_end.IsCancellationRequested)
                    active.Add(ReplyAsync(await _server.AcceptTcpClientAsync(_end.Token), _end.Token));
            }
            catch (Exception e) when (_end.IsCancellationRequested && e is OperationCanceledException or SocketException or ObjectDisposedException) { }
            finally { await Task.WhenAll(active); }
        }

        private async Task ReplyAsync(TcpClient socket, CancellationToken token)
        {
            using (socket)
            {
                try
                {
                    using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var first = await reader.ReadLineAsync(token);
                    if (first is null) return;
                    Interlocked.Increment(ref _calls);
                    var length = 0;
                    Authenticated = false;
                    string? echoed = null;
                    while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                    {
                        if (header.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase)) length = int.Parse(header[16..]);
                        if (header.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase))
                        {
                            Authenticated = true;
                            echoed = header["Authorization: Bearer ".Length..];
                        }
                    }
                    if (length is < 0 or > 262144) return;
                    var status = 200;
                    var response = "{\"data\":[{\"id\":\"second\"},{\"id\":\"manual\"},{\"id\":\"second\"}]}";
                    if (first.StartsWith("GET /v1/echo/models ", StringComparison.Ordinal))
                        response = JsonSerializer.Serialize(new { data = new[] { new { id = "model/" + echoed } } });
                    if (first.StartsWith("POST /v1/chat/completions ", StringComparison.Ordinal))
                    {
                        var chars = new char[length];
                        if (await reader.ReadBlockAsync(chars.AsMemory(), token) != length) return;
                        using var json = JsonDocument.Parse(new string(chars));
                        var mode = json.RootElement.GetProperty("model").GetString();
                        status = mode switch
                        {
                            "redirect" => 307, "key" => 401, "missing" => 404, "overload" or "credits" => 429,
                            "retry" when Interlocked.Increment(ref _attempt) == 1 => 429, "failed" => 503, _ => 200,
                        };
                        if (mode == "slow") await Task.Delay(4500, token);
                        var content = mode == "echo" ? "Received " + echoed : "末班车在日出时出发。";
                        if (json.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() is { } payload &&
                            payload.StartsWith('['))
                        {
                            using var lines = JsonDocument.Parse(payload);
                            var items = lines.RootElement.EnumerateArray().ToArray();
                            var active = Interlocked.Increment(ref _active);
                            Interlocked.CompareExchange(ref _peak, active, active - 1);
                            try
                            {
                                var ids = new List<object>();
                                foreach (var item in items)
                                {
                                    var source = Array.IndexOf(Input, item.GetProperty("text").GetString());
                                    if (item.GetProperty("previous").GetArrayLength() > 0) ContextObserved = true;
                                    var id = item.GetProperty("id").GetInt32();
                                    if (mode == "missing-row" && id == 1) continue;
                                    ids.Add(new { id = mode switch { "duplicate" => 0, "unknown" => 9999, _ => id },
                                        text = mode == "bad-line" ? "one\ntwo" : "译文" + source });
                                }
                                ids.Reverse();
                                content = JsonSerializer.Serialize(new { translations = ids });
                                await Task.Delay(payload.Contains("light", StringComparison.Ordinal) ? 130 : 45, token);
                            }
                            finally { Interlocked.Decrement(ref _active); }
                        }
                        response = mode switch
                        {
                            "credits" => "{\"error\":{\"code\":\"insufficient_quota\"}}",
                            "invalid" => "{broken",
                            _ => JsonSerializer.Serialize(new
                            {
                                choices = new[] { new { message = new { content }, finish_reason = mode == "truncated" ? "length" : "stop" } },
                                usage = new { prompt_tokens = 30, completion_tokens = 4, total_tokens = 34 },
                            }),
                        };
                    }
                    var bytes = Encoding.UTF8.GetBytes(response);
                    var extra = status == 307 ? "Location: " + Url + "/other\r\n" : string.Empty;
                    var headers = $"HTTP/1.1 {status} Fixture\r\n{extra}Content-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
                    await stream.WriteAsync(bytes, token);
                }
                catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
            }
        }

        public void StopListening() { _end.Cancel(); _server.Stop(); }
        public async ValueTask DisposeAsync()
        {
            StopListening();
            await _listener;
            _end.Dispose();
        }
    }
}
