using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DropSpace.Core.Dlc;
using DropSpace.Infrastructure.Processes;

namespace DropSpace.Infrastructure.Dlc;

/// <summary>One owned process/session, one bounded outstanding request. This is fault isolation, not an OS sandbox.</summary>
public sealed class ModuleWorkerClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _input;
    private readonly StreamReader _output, _errors;
    private readonly ModuleProcessJob _job;
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly string _session = Guid.NewGuid().ToString("N");
    private readonly Task _stderr;
    // _requests serializes the pipe. Keep read-ahead private to this
    // session, including any read that finishes after a cancellation.
    private byte[] _response = new byte[4096];
    private int _buffered;
    private long _nextId;
    private int _stopping, _retired, _activeRequests, _disposed, _asyncResourcesDisposed;
    private Task<bool>? _stopTask;
    private readonly object _stopSync = new();
    public bool IsAlive { get { try { return Volatile.Read(ref _stopping) == 0 && !_process.HasExited; } catch (InvalidOperationException) { return false; } } }
    public event EventHandler? Exited;

    private ModuleWorkerClient(string executable, string dataDirectory, int dataVersion)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Official modules require Windows.");
        var start = new ProcessStartInfo(executable);
        start.ArgumentList.Add("--module-session"); start.ArgumentList.Add(_session);
        start.ArgumentList.Add("--data-version"); start.ArgumentList.Add(dataVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _job = new();
        try
        {
            var child = WindowsJobProcess.Start(start, _job.Handle, Path.GetFullPath(dataDirectory), retainStandardInput: true);
            _process = child.Process;
            _input = child.Input!;
            _output = child.Output;
            _errors = child.Errors;
            // The line terminator is outside the UTF-8 payload limit.
            _input.NewLine = "\n";
            _process.Exited += OnExited;
            _process.EnableRaisingEvents = true;
            _stderr = DrainStderrAsync();
        }
        catch
        {
            _job.Dispose();
            _process?.Dispose();
            DisposePipes();
            throw;
        }
    }

    private void DisposePipes()
    {
        _output?.Dispose();
        _errors?.Dispose();
        try { _input?.Dispose(); }
        catch (IOException) { /* The worker may have closed its pipe before a buffered write. */ }
    }

    public static async Task<ModuleWorkerClient> StartAsync(string executable, string dataDirectory, ModuleManifest manifest,
        CancellationToken token, Action<ModuleWorkerClient>? retainOnStopFailure = null)
    {
        // A canceled activation must not acquire a native job or start an executable.
        token.ThrowIfCancellationRequested();
        var worker = new ModuleWorkerClient(executable, dataDirectory, manifest.Data.Version);
        try
        {
            var result = await worker.RequestAsync("hello", JsonSerializer.SerializeToElement(new
            {
                moduleId = manifest.Id, moduleVersion = manifest.Version, hostInterface = ModuleContract.HostInterface,
                protocol = ModuleContract.Protocol, dataVersion = manifest.Data.Version,
                capabilities = manifest.RequiredCapabilities.Concat(manifest.OptionalCapabilities)
                    .Where(c => c.Version > 0 && ModuleContract.Capabilities.TryGetValue(c.Id, out var version)
                        && c.Version <= version).ToArray(),
            }), token).ConfigureAwait(false);
            if (result.Result.GetProperty("moduleId").GetString() != manifest.Id ||
                result.Result.GetProperty("moduleVersion").GetString() != manifest.Version ||
                result.Result.GetProperty("protocol").GetInt32() != ModuleContract.Protocol ||
                result.Result.GetProperty("dataVersion").GetInt32() != manifest.Data.Version)
                throw new InvalidDataException("ModuleHandshakeMismatch");
            return worker;
        }
        catch (Exception error)
        {
            // A failed hello still owns a native process. The runtime must not
            // remove its package until a later stop can confirm physical exit.
            if (!await worker.StopAsync().ConfigureAwait(false))
            {
                retainOnStopFailure?.Invoke(worker);
                throw new IOException("ModuleStopUnconfirmed", error);
            }
            await worker.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ModuleReply> RequestAsync(string method, JsonElement payload, CancellationToken token)
    {
        var entered = false;
        var exchanging = false;
        lock (_stopSync)
        {
            if (!IsAlive || Volatile.Read(ref _disposed) != 0) throw new IOException("ModuleNotRunning");
            Interlocked.Increment(ref _activeRequests);
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            await _requests.WaitAsync(deadline.Token).ConfigureAwait(false);
            entered = true;
            if (!IsAlive) throw new IOException("ModuleNotRunning");
            var request = PrepareRequest(method, payload);
            deadline.Token.ThrowIfCancellationRequested();
            exchanging = true;
            return await ExchangeAsync(request, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Retire the entire session. A late result can never update a later generation.
            // A request canceled before admission has sent nothing and cannot leave a late result.
            if (exchanging) RetireSession();
            throw new OperationCanceledException(token.IsCancellationRequested ? "ModuleCanceled" : "ModuleTimeout", token);
        }
        catch { if (exchanging) RetireSession(); throw; }
        finally
        {
            if (entered) _requests.Release();
            Interlocked.Decrement(ref _activeRequests);
            DisposeAsyncResourcesWhenIdle();
        }
    }

    private (string Id, string Message) PrepareRequest(string method, JsonElement payload)
    {
        var id = Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var request = JsonSerializer.Serialize(new ModuleEnvelope(ModuleContract.Protocol, _session, id, method, payload));
        if (Encoding.UTF8.GetByteCount(request) > ModuleContract.MaximumMessageBytes) throw new InvalidDataException("ModuleMessageTooLarge");
        return (id, request);
    }

    private async Task<ModuleReply> ExchangeAsync((string Id, string Message) request, CancellationToken token)
    {
        await AwaitPipeAsync(_input.WriteLineAsync(request.Message.AsMemory(), token), token).ConfigureAwait(false);
        await AwaitPipeAsync(_input.FlushAsync(token), token).ConfigureAwait(false);
        var reply = await ReadEnvelopeAsync(_output.BaseStream, token).ConfigureAwait(false);
        if (reply.Protocol != ModuleContract.Protocol || reply.Session != _session || reply.Id != request.Id || reply.Method != "result")
            throw new InvalidDataException("ModuleResultExpired");
        if (reply.ErrorCode is not null) throw new IOException("ModuleError:" + reply.ErrorCode);
        return reply.Payload.Deserialize<ModuleReply>() ?? throw new InvalidDataException("ModuleProtocolInvalid");
    }

    private async Task<ModuleEnvelope> ReadEnvelopeAsync(Stream output, CancellationToken token)
    {
        var scanned = 0;
        while (true)
        {
            var end = Array.IndexOf(_response, (byte)'\n', scanned, _buffered - scanned);
            if (end >= 0)
            {
                var reply = JsonSerializer.Deserialize<ModuleEnvelope>(_response.AsSpan(0, end))
                    ?? throw new InvalidDataException("ModuleProtocolInvalid");
                _buffered -= end + 1;
                if (_buffered > 0) _response.AsSpan(end + 1, _buffered).CopyTo(_response);
                return reply;
            }

            // The extra byte accepts a newline immediately after a full
            // payload. Never grow or decode an unterminated line past it.
            if (_buffered > ModuleContract.MaximumMessageBytes)
                throw new InvalidDataException("ModuleMessageTooLarge");
            if (_buffered == _response.Length)
                Array.Resize(ref _response, Math.Min(_response.Length * 2 + 1, ModuleContract.MaximumMessageBytes + 1));

            scanned = _buffered;
            var read = output.ReadAsync(_response.AsMemory(_buffered), token);
            var count = read.IsCompletedSuccessfully ? read.Result :
                await AwaitPipeAsync(read.AsTask(), token).ConfigureAwait(false);
            if (count == 0) throw new IOException("ModuleDisconnected");
            _buffered += count;
        }
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            var buffer = new char[1024]; var total = 0;
            while (await _errors.ReadAsync(buffer.AsMemory(), _lifetime.Token).ConfigureAwait(false) is var count && count > 0)
            { total += count; if (total > 1024 * 1024) { _job.Terminate(); break; } }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException) { }
    }
    private void OnExited(object? sender, EventArgs args)
    {
        _job.Terminate();
        Exited?.Invoke(this, EventArgs.Empty);
    }

    private void RetireSession()
    {
        Volatile.Write(ref _retired, 1);
        Interlocked.Exchange(ref _stopping, 1);
        _lifetime.Cancel();
        _job.Terminate();
    }
    private async Task AwaitPipeAsync(Task operation, CancellationToken token)
    {
        try { await operation.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            RetireSession();
            await SettlePipeAsync(operation).ConfigureAwait(false);
            throw;
        }
    }
    private async Task<int> AwaitPipeAsync(Task<int> operation, CancellationToken token)
    {
        try { return await operation.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            RetireSession();
            await SettlePipeAsync(operation).ConfigureAwait(false);
            throw;
        }
    }
    private static async Task SettlePipeAsync(Task operation)
    {
        try { await operation.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
        catch (TimeoutException)
        {
            // The session is already retired/killed. Observe any eventual completion without
            // retaining a module/runtime owner or allowing another exchange on this stream.
            _ = operation.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
    public Task<bool> StopAsync()
    {
        lock (_stopSync)
        {
            if (_stopTask is { IsCompletedSuccessfully: true, Result: false })
                _stopTask = null; // later physical exit must be confirmable by cleanup retry
            return _stopTask ??= StopCoreAsync();
        }
    }
    private async Task<bool> StopCoreAsync()
    {
        var graceful = Interlocked.Exchange(ref _stopping, 1) == 0;
        _lifetime.Cancel();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var entered = false;
        try
        {
            entered = await _requests.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            // A timed-out exchange can still be completing one pipe read.
            // Only an intact session can accept a graceful stop request.
            if (entered && graceful && Volatile.Read(ref _retired) == 0 && !_process.HasExited)
                await ExchangeAsync(PrepareRequest("stop", JsonSerializer.SerializeToElement(new { })), deadline.Token).ConfigureAwait(false);
            await _process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or OperationCanceledException or InvalidOperationException) { }
        finally { if (entered) _requests.Release(); }
        _job.Terminate();
        using var confirmation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { return await _job.ConfirmExitAsync(_process.SafeHandle, confirmation.Token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!await StopAsync().ConfigureAwait(false)) return; // retain process handle until exit can actually be confirmed
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _process.Exited -= OnExited;
        try { await _stderr.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch (TimeoutException) { }
        _process.Dispose();
        _job.Dispose();
        DisposeAsyncResourcesWhenIdle();
    }
    private void DisposeAsyncResourcesWhenIdle()
    {
        if (Volatile.Read(ref _disposed) != 0 && Volatile.Read(ref _activeRequests) == 0 &&
            Interlocked.Exchange(ref _asyncResourcesDisposed, 1) == 0)
        {
            DisposePipes();
            _requests.Dispose();
            _lifetime.Dispose();
        }
    }
}
