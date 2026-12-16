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
    void Position(double seconds, double duration=282)
    {
        var end = TimeSpan.FromSeconds(duration);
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
    if (args.Length == 2 && args[1] == "stacks")
    {
        Metadata("Init"); Position(12); Status(MediaPlaybackStatus.Playing);
        await Task.Delay(200); Status(MediaPlaybackStatus.Paused); Position(12);
        File.WriteAllText(Path.Combine(path,"ready.txt"), "ready");
        var stall=Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(path,"start.txt")) && stall.Elapsed.TotalSeconds < 80)
            await Task.Delay(60);
        if(!File.Exists(Path.Combine(path,"start.txt")))return 4;
        Status(MediaPlaybackStatus.Playing);
        foreach(var entry in File.ReadAllLines(Path.Combine(path,"playlist.txt")))
        {
            var count=int.Parse(entry.Split('-')[0]);
            var position=12.23;
            Metadata(entry); Position(position, 3*count);
            var t=Stopwatch.StartNew();
            await Task.Delay(900);Position(position+t.Elapsed.TotalSeconds, 3*count);
            await Task.Delay(1650);
        }
        Status(MediaPlaybackStatus.Stopped);
        controls.IsEnabled=false;
        return 0;
    }
    if (args.Length == 2 && args[1] == "translate")
    {
        var watchdog=Stopwatch.StartNew();
        var cue=Path.Combine(path,"fixture.txt");
        var last=File.Exists(cue) ? File.ReadAllText(cue).Trim() : "Blue";
        if (last is not ("Lantern" or "Blue" or "Automatic" or "Vulkan" or "Cuda")) return 9;
        Metadata(last); Position(12); Status(MediaPlaybackStatus.Playing);
        await Task.Delay(200);
        Status(MediaPlaybackStatus.Paused); Position(12);
        File.WriteAllText(Path.Combine(path,"ready.txt"),"ready");
        var elapsed=Stopwatch.StartNew();
        while (watchdog.Elapsed.TotalMinutes < 14)
        {
            await Task.Delay(100);
            if (File.Exists(Path.Combine(path,"done.txt"))) break;
            var command=Path.Combine(path,"command.txt");
            if (File.Exists(command))
            {
                var title=File.ReadAllText(command).Trim();
                File.Delete(command);
                if (title is not ("Red" or "Blue" or "Lantern")) return 9;
                last=title;
                Metadata(last);
                Status(MediaPlaybackStatus.Paused);
                Position(12);
                elapsed.Restart();
            }
            if (elapsed.Elapsed.TotalSeconds >= 5)
            {
                // The current lyric is the same line over the short fixture.
                Position(12);
                elapsed.Restart();
            }
        }
        Status(MediaPlaybackStatus.Stopped);
        controls.IsEnabled=false;
        return File.Exists(Path.Combine(path,"done.txt")) ? 0 : 8;
    }
    if (args.Length == 2 && args[1] == "album")
    {
        Metadata("01");
        Position(0);
        Status(MediaPlaybackStatus.Playing);
        await Task.Delay(250);
        Status(MediaPlaybackStatus.Paused);
        Position(0);
        File.WriteAllText(Path.Combine(path, "ready.txt"), "Clock ready");
        var start = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(path, "start.txt")) && start.Elapsed.TotalSeconds < 120)
            await Task.Delay(80);
        if (!File.Exists(Path.Combine(path,"start.txt"))) return 4;

        void Signal(int track, int seconds, string action)
        {
            File.WriteAllText(Path.Combine(path,"request.tmp"),
                JsonSerializer.Serialize(new { track, seconds, action, time=DateTimeOffset.UtcNow }));
            File.Move(Path.Combine(path,"request.tmp"),Path.Combine(path,"sample.json"),true);
        }

        for (int track = 1; track <= 14; track++)
        {
            if (track != 1) Metadata(track.ToString("D2"));
            Status(MediaPlaybackStatus.Playing);
            Position(0);
            var trackTime = Stopwatch.StartNew();
            Emit(new { track, begin = true });
            for(int i=1;i<=282;i++)
            {
                if (i==1)
                    for (int q=1;q<=3;q++)
                    {
                        await Task.Delay(Math.Max(0, q*250-(int)trackTime.ElapsedMilliseconds));
                        Position(0);
                    }
                await Task.Delay(Math.Max(0,i*1000-(int)trackTime.ElapsedMilliseconds));
                if(i==282) break;
                if ((i is 1 or 2 or 3 or 8 || i>=10 && i % 5 == 0) && !(track is 5 or 11 && i is >=181 and <205))
                    Position(i);
                if(track%3==0 && i==55)
                {
                    trackTime.Stop();
                    Status(MediaPlaybackStatus.Paused);
                    Position(i);
                    await Task.Delay(4000);
                    Status(MediaPlaybackStatus.Playing);
                    Position(i);
                    trackTime.Start();
                }
                if (track%4==0 && i==80) Signal(track,i,"hide");
                if (track%4==0 && i==130) Signal(track,i,"restore");
                if (i is 12 or 142 or 276) Signal(track,i,"capture");
                if (track is 5 or 11 && i is >=181 and <205)
                {
                    if (i is 181 or 185 or 190 or 195 or 200) Position(i-13);
                }
            }
            Emit(new { track, end = true, elapsedMs=trackTime.Elapsed.TotalMilliseconds });
        }
        Status(MediaPlaybackStatus.Stopped);
        controls.IsEnabled=false;
        Emit(new { complete = true });
        return 0;
    }
    if (args.Length == 2 && args[1] is "public" or "combined")
    {
        int index = 0;
        foreach (var (title, artist, album, duration) in new (string,string,string,double)[] {
            ("又是艷陽天","郭靜","陪著我的時候想著她",282.32),
            ("Rolling in the Deep","Adele","21",228.093),
            ("...Baby One More Time","Britney Spears","...Baby One More Time",211.069),
            ("晴天","周杰伦","叶惠美",269),
            ("불장난","BLACKPINK","SQUARE TWO",197.288),
            ("Hotel California (Live on MTV, 1994)","Eagles","Hell Freezes Over",432.04) })
        {
            var updater = controls.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Artist = artist;
            updater.MusicProperties.AlbumTitle = album;
            updater.MusicProperties.Title = title;
            updater.Update();
            var end = TimeSpan.FromSeconds(duration);
            controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero, MinSeekTime = TimeSpan.Zero, EndTime = end, MaxSeekTime = end, Position = TimeSpan.FromSeconds(30)
            });
            controls.PlaybackStatus = MediaPlaybackStatus.Playing;
            if (index++ == 0)
            {
                File.WriteAllText(Path.Combine(path,"ready.txt"),"Public metadata, no audio");
                var start = Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(path,"start.txt")) && start.Elapsed.TotalSeconds < 70)
                    await Task.Delay(50);
                if (!File.Exists(Path.Combine(path,"start.txt"))) return 4;
            }
            await Task.Delay(args[1] == "combined" ? 20000 : 12500);
        }
        controls.PlaybackStatus = MediaPlaybackStatus.Stopped;
        controls.IsEnabled = false;
        return 0;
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
