// Ephemeral runner only. Publishes its own silent transport without opening
// an audio device. Never reads metadata from or sends commands to another app.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Media;
using Windows.Media.Control;
using Windows.Media.Playback;

if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" || args.Length is < 1 or > 2)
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
        Emit(new { seekTo = e.RequestedPlaybackPosition.TotalMilliseconds, ticks = e.RequestedPlaybackPosition.Ticks });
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
    void Position(double seconds, double duration=282, TimeSpan? direct=null)
    {
        var end = TimeSpan.FromSeconds(duration+5);
        controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
        {
            StartTime = TimeSpan.FromSeconds(5), MinSeekTime = TimeSpan.FromSeconds(5),
            Position = direct ?? TimeSpan.FromSeconds(seconds), EndTime = end, MaxSeekTime = end
        });
        Emit(new { published = seconds });
    }
    void Status(MediaPlaybackStatus state)
    {
        controls.PlaybackStatus = state;
        Emit(new { state = state.ToString() });
    }

    Metadata("Blue"); Position(17); Status(MediaPlaybackStatus.Playing);
    await Task.Delay(420); Status(MediaPlaybackStatus.Paused); Position(17);
    File.WriteAllText(Path.Combine(path,"ready.txt"), "ready");
    var elapsed=Stopwatch.StartNew();
    var untimed=false;
    while(!File.Exists(Path.Combine(path,"finish"))&&elapsed.Elapsed.TotalSeconds<110){
        if(!untimed && File.Exists(Path.Combine(path,"untimed"))){
            untimed=true;
            Metadata("Plain");Position(17);
        }
        while(requests.Reader.TryRead(out var request))Position(request.TotalSeconds,direct:request);
        await Task.Delay(45);
    }
    Status(MediaPlaybackStatus.Stopped);
    controls.IsEnabled = false;
    return 0;
}
catch(Exception e)
{
    Emit(new { exception = e.GetType().FullName, hr = e.HResult, message = e.Message });
    return 5;
}
