using System.Net;
using System.Security.Cryptography;
using DropSpace.Core.Downloads;
using DropSpace.Infrastructure.Downloads;

// A live connection can trickle forever without hitting the ordinary 30 s idle timeout.
// Run manually with dotnet run --project tests/DropSpace.DownloadTail -c Release.
const int length = 16 * 1024 * 1024 + 3;
const int slowFrom = length - 128 * 1024;
const string tag = "\"fixture-v1\"";
var bytes = new byte[length];
new Random(42).NextBytes(bytes);
var tailRequests = 0;
var resumedAt = 0;
var servingPackages = 0;
var rejected = 0;
var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
await using var server = builder.Build();
server.MapGet("/{payload}", async (HttpContext context, string payload) =>
{
    var range = context.Request.GetTypedHeaders().Range?.Ranges.Single();
    if (range?.From is not long from || range.To is not long to || to >= length ||
        (to > 0 && context.Request.Headers.IfRange != tag))
    {
        context.Response.StatusCode = 400;
        return;
    }
    // Automatic mode also governs trusted packages. A burst of simultaneous
    // retries used to exhaust all attempts on a source with a small ceiling.
    if (payload == "package" && to > 0)
    {
        try
        {
            if (Interlocked.Increment(ref servingPackages) > 4)
            {
                Interlocked.Increment(ref rejected);
                context.Response.StatusCode = 429;
                context.Response.Headers.RetryAfter = "1";
                return;
            }
            await Task.Delay(200, context.RequestAborted);
        }
        finally { Interlocked.Decrement(ref servingPackages); }
    }
    context.Response.StatusCode = 206;
    context.Response.Headers.ETag = tag;
    context.Response.Headers.ContentRange = $"bytes {from}-{to}/{length}";
    context.Response.ContentLength = to - from + 1;
    var offset = (int)from;
    if (payload == "file" && to == length - 1)
    {
        if (Interlocked.Increment(ref tailRequests) == 1)
        {
            await context.Response.Body.WriteAsync(bytes.AsMemory(offset, slowFrom - offset), context.RequestAborted);
            for (offset = slowFrom; offset < length; offset += 1024)
            {
                await Task.Delay(100, context.RequestAborted);
                await context.Response.Body.WriteAsync(bytes.AsMemory(offset, 1024), context.RequestAborted);
            }
            return;
        }
        Volatile.Write(ref resumedAt, offset);
    }
    await context.Response.Body.WriteAsync(bytes.AsMemory(offset, (int)to - offset + 1), context.RequestAborted);
});

var root = Directory.CreateTempSubdirectory();
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
try
{
    await server.StartAsync(deadline.Token);
    await RetryCheck.RunAsync(server.Urls.Single() + "/file", root.FullName);
    using var engine = new HttpRangeDownloader();
    engine.Connections.SetLimit(1, automatic: true);
    await using var manager = new DownloadManager(engine, new DownloadTaskRepository(Path.Combine(root.FullName, "journal")));
    await manager.EnqueueAsync(server.Urls.Single() + "/file", root.FullName, "test.bin");
    long previous = 0;
    while (true)
    {
        var task = manager.Tasks.Single();
        if (task.State == DownloadTaskState.Failed) throw new IOException(task.ErrorCode);
        if (task.DownloadedBytes < previous || task.DownloadedBytes > length || task.ActiveConnections > engine.Connections.Limit)
            throw new InvalidDataException("Invalid progress or connection count.");
        previous = task.DownloadedBytes;
        if (task.State == DownloadTaskState.Completed)
        {
            if (Volatile.Read(ref tailRequests) != 2 || Volatile.Read(ref resumedAt) < slowFrom ||
                task.Stage != DownloadStage.Completed || task.TotalBytes != length || previous != length ||
                task.FinalSha256 is not null || task.FinalWriteTimeUtcTicks != File.GetLastWriteTimeUtc(task.OutputPath).Ticks ||
                !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(task.OutputPath)) ||
                engine.Connections.Active != 0 || engine.Transfers.Active != 0)
                throw new InvalidDataException("Tail takeover, publication or cleanup failed.");
            Console.WriteLine($"Resumed at {resumedAt}/{length}, validated output and released all leases.");
            break;
        }
        await Task.Delay(10, deadline.Token);
    }
    var package = Path.Combine(root.FullName, "package.download");
    var sha256 = Convert.ToHexString(SHA256.HashData(bytes));
    await engine.DownloadAsync(new Uri(server.Urls.Single() + "/package"), package, engine.OrdinaryPolicy,
        null, deadline.Token, expectedBytes: length, sha256: sha256);
    if (Volatile.Read(ref rejected) == 0 || engine.Connections.Active != 0 || engine.Transfers.Active != 0 ||
        !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(package)))
        throw new InvalidDataException("Automatic admission or recovery from HTTP 429 failed.");
    engine.Connections.SetLimit(1, automatic: false);
    if (engine.Connections.Limit != 1) throw new InvalidDataException("Manual connection limit was not restored.");
    Console.WriteLine("Verified the package after server throttling and restored the manual ceiling.");
}
finally
{
    await server.StopAsync();
    root.Delete(recursive: true);
}
