// Ephemeral runner only. Publishes its own silent transport without opening
// an audio device. Never reads metadata from or sends commands to another app.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Media;
using Windows.Media.Control;
using Windows.Media.Playback;

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" || args.Length != 1)
    return 1;
var path = Path.GetFullPath(args[0]);
Directory.CreateDirectory(path);
void Emit(object value) => File.AppendAllText(Path.Combine(path,"publisher.jsonl"),
    JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, data = value }) + Environment.NewLine);
var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
if (manager.GetSessions().Count != 0) { Emit(new { skipped = "existing sessions" }); return 2; }
try
{
    using var player = new MediaPlayer();
    player.CommandManager.IsEnabled = false;
    var controls = player.SystemMediaTransportControls;
    controls.IsEnabled = true;
    controls.IsPlayEnabled = true;
    controls.IsPauseEnabled = true;
    var requests = System.Threading.Channels.Channel.CreateUnbounded<TimeSpan>();
    controls.PlaybackPositionChangeRequested += (_, e) =>
    {
        Emit(new { seekTo = e.RequestedPlaybackPosition.TotalMilliseconds });
        requests.Writer.TryWrite(e.RequestedPlaybackPosition);
    };
    controls.ButtonPressed += (_, e) => Emit(new { button = e.Button.ToString() });
    controls.PlaybackRate = 1;
    void Metadata(string suffix)
    {
        var updater = controls.DisplayUpdater;
        updater.Type = MediaPlaybackType.Music;
        updater.MusicProperties.Artist = "Frozen Fixture";
        updater.MusicProperties.AlbumTitle = "QA Session";
        updater.MusicProperties.Title = "Transport " + suffix;
        updater.Update();
        Emit(new { metadata = suffix });
    }
    void Position(double seconds)
    {
        var end = TimeSpan.FromSeconds(282);
        controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
        {
            StartTime = TimeSpan.Zero, MinSeekTime = TimeSpan.Zero,
            Position = TimeSpan.FromSeconds(seconds), EndTime = end, MaxSeekTime = end
        });
        Emit(new { published = seconds });
    }
    void Status(MediaPlaybackStatus state)
    {
        controls.PlaybackStatus = state;
        Emit(new { state = state.ToString() });
    }
    Metadata("A");
    Position(30);
    Status(MediaPlaybackStatus.Playing);
    var wait = Stopwatch.StartNew();
    GlobalSystemMediaTransportControlsSession? publisher = null;
    while (wait.Elapsed.TotalSeconds < 12)
    {
        var sessions = manager.GetSessions();
        if (sessions.Count > 1) throw new InvalidOperationException("Unexpected media sessions");
        if (sessions.Count == 1 && (await sessions[0].TryGetMediaPropertiesAsync()).Title == "Transport A")
        {
            publisher = sessions[0];
            break;
        }
        await Task.Delay(250);
    }
    if (publisher is null) { Emit(new { skipped = "no manual SMTC publication" }); return 3; }
    void Read()
    {
        var timeline = publisher.GetTimelineProperties();
        var playback = publisher.GetPlaybackInfo();
        Emit(new { observed = timeline.Position.TotalSeconds, duration = timeline.EndTime.TotalSeconds,
            stamp = timeline.LastUpdatedTime, state = playback.PlaybackStatus.ToString(), rate = playback.PlaybackRate });
    }
    Read();
    Status(MediaPlaybackStatus.Paused);
    Position(30);
    File.WriteAllText(Path.Combine(path,"ready.txt"),"Manual SMTC, no audio");
    wait.Restart();
    while (!File.Exists(Path.Combine(path,"start.txt")) && wait.Elapsed.TotalSeconds < 65)
        await Task.Delay(40);
    if (!File.Exists(Path.Combine(path,"start.txt"))) return 4;
    var timer = Stopwatch.StartNew();
    foreach (var (time, pos) in new (int,double)[] {
        (0,30),(250,30),(500,30),(750,30),(1000,31),(2000,32),(3000,33),(8000,38),(9000,12),(9750,12.75),
        (10800,12.75),(11100,13.05),(12100,14.05),(12400,0),(12500,0),(12600,0),
        (13500,.9),(14500,1.9),(15500,2.9),(19500,6.9),(20500,7.9),(20900,281),(21900,0),(22900,1),(23900,2) })
    {
        var delay = time - timer.ElapsedMilliseconds;
        if (delay > 0) await Task.Delay((int)delay);
        if (time is 0 or 10800) Status(MediaPlaybackStatus.Playing);
        if (time == 9750) Status(MediaPlaybackStatus.Paused);
        if (time is 12400 or 12500 or 12600)
        {
            Metadata(time == 12500 ? "A" : "B");
            // Exercise a real metadata notification before a timeline reset.
            if (time == 12400) await Task.Delay(40);
        }
        if (time == 14500) File.WriteAllText(Path.Combine(path,"minimize.txt"),"minimize");
        if (time == 19500) File.WriteAllText(Path.Combine(path,"restore.txt"),"restore");
        Position(pos);
        await Task.Delay(55);
        Read();
    }
    File.WriteAllText(Path.Combine(path,"seek.txt"), "fixture controls");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
    var received = new List<double>();
    for (int i=0; i<2; i++)
    {
        var requested = await requests.Reader.ReadAsync(timeout.Token);
        received.Add(requested.TotalSeconds);
        await Task.Delay(150);
        Position(requested.TotalSeconds);
        await Task.Delay(60);
        Read();
    }
    await Task.Delay(800);
    if (requests.Reader.TryPeek(out _)) throw new InvalidOperationException("Duplicate seek");
    if (Math.Abs(received[0] - 120) > 4 || Math.Abs(received[1] - 45) > .5)
        throw new InvalidOperationException("Unexpected seek position");
    Status(MediaPlaybackStatus.Stopped);
    controls.IsEnabled = false;
    Emit(new { complete = true });
    return 0;
}
catch(Exception e)
{
    Emit(new { exception = e.GetType().FullName, hr = e.HResult, message = e.Message });
    return 5;
}
