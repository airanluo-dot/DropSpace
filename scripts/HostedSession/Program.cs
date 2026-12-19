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
var output = new object();
void Emit(object value)
{
    lock (output)
        File.AppendAllText(Path.Combine(path, "publisher.jsonl"),
            JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, data = value }) + Environment.NewLine);
}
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
        var end = TimeSpan.FromSeconds(duration+5);
        controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
        {
            StartTime = TimeSpan.FromSeconds(5), MinSeekTime = TimeSpan.FromSeconds(5),
            Position = TimeSpan.FromSeconds(seconds), EndTime = end, MaxSeekTime = end
        });
        Emit(new { published = seconds });
    }
    void Status(MediaPlaybackStatus state)
    {
        controls.PlaybackStatus = state;
        Emit(new { state = state.ToString() });
    }

    if (args.Length == 2 && args[1] == "album")
    {
        void Publish(double seconds, double duration)
        {
            var end = TimeSpan.FromSeconds(duration);
            controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero, MinSeekTime = TimeSpan.Zero,
                Position = TimeSpan.FromSeconds(seconds), EndTime = end, MaxSeekTime = end
            });
            Emit(new { published = seconds, duration });
        }
        Metadata("01"); Publish(0,282); Status(MediaPlaybackStatus.Playing);
        await Task.Delay(450); Status(MediaPlaybackStatus.Paused); Publish(0,282);
        File.WriteAllText(Path.Combine(path,"ready.txt"), "ready");
        var startup = Stopwatch.StartNew();
        while(!File.Exists(Path.Combine(path,"start.txt")) && startup.Elapsed.TotalSeconds < 100)
            await Task.Delay(50);
        if (!File.Exists(Path.Combine(path,"start.txt"))) return 4;

        void Signal(int track, int seconds, string action)
        {
            File.WriteAllText(Path.Combine(path,"request.tmp"),
                JsonSerializer.Serialize(new { track, seconds, action, time=DateTimeOffset.UtcNow }));
            File.Move(Path.Combine(path,"request.tmp"),Path.Combine(path,"sample.json"),true);
        }
        // Independent, silent WinRT publisher on an empty hosted desktop.
        // Answer no player-control commands during the hands-off phase.
        if (Environment.GetEnvironmentVariable("PROBE_MODE") == "playback-surfaces")
        {
            Status(MediaPlaybackStatus.Playing);
            Publish(146,282);
            await Task.Delay(700);
            int last=146, priorDuration=282;
            for (int index=2; index<=5; index++)
            {
                var duration=280-5*index;
                int initial=index==3 ? 3 : 0;
                if(index!=3)
                {
                    Metadata(index.ToString("D2"));
                    await Task.Delay(100);
                }
                Publish(initial,duration);
                var timer=Stopwatch.StartNew();
                Emit(new {start=true,index,initial,duration,priorDuration,last});
                for(int ms=25;ms<=184000;ms+=25)
                {
                    await Task.Delay(Math.Max(0,ms-(int)timer.ElapsedMilliseconds));
                    if(requests.Reader.TryRead(out var seek)){Emit(new{unexpectedSeek=seek});return 7;}
                    var second=ms/1000;
                    var tick=ms%1000;
                    var actual=second+initial;
                    if(ms is 2450 or 6425 or 8400 or 12350 or 30400 or 60400 or 90400 or 120400 or 164400 or 182400)
                        Signal(index,ms,"capture");
                    if(index==3 && ms==450){Publish(initial,duration);Metadata(index.ToString("D2"));}
                    if(ms is 71000 or 105000 or 146000)Signal(index,ms,ms==105000?"window":"main");
                    if(ms==178000 && index!=5)Signal(index,ms,index==2?"window":"main");
                    if(second<=6 && ms>0)
                    {
                        if(tick==0)Publish(actual,duration);
                        if(second>0 && tick is 125 or 175)
                        {
                            if(index==2 || index==4 && second%2==0)Publish(0,duration);
                            else if(index==3 || index==4)Publish(last+second,priorDuration);
                            else Publish(actual-1,duration);
                        }
                    }
                    // Accurately timed integer reports for the rest of the song,
                    // 850 ms into their second. A lost phase stays wrong to the end.
                    if(tick==850 && (index!=5 || second<10 || second%5==0)) Publish(actual,duration);
                }
                Emit(new {end=true,index,elapsed=timer.Elapsed.TotalMilliseconds});
                priorDuration=duration;last=initial+184;
                Publish(last,priorDuration);
                await Task.Delay(400);
            }
            Status(MediaPlaybackStatus.Stopped);
            controls.IsEnabled=false;
            return 0;
        }
        if (Environment.GetEnvironmentVariable("PROBE_MODE") == "playback-start")
        {
            // Six interruptions per song in the first seven seconds. Normal
            // samples continue to 16 s so an incorrect final phase is visible.
            Status(MediaPlaybackStatus.Playing);
            Publish(146,282);
            await Task.Delay(700);
            var previous = "01";
            var old = 146;
            var priorDuration = 282;
            foreach (var (index, fault) in new[]{
                (2,"reset"), (3,"old-counter"), (4,"old-length"), (5,"status"), (6,"title"), (7,"counter-first"),
                (8,"one-behind"), (9,"overlap"), (10,"late-audio"), (11,"control"), (12,"seek") })
            {
                var next=index.ToString("D2");
                var duration=280-5*index;
                int initial=fault switch { "overlap" => 4, "counter-first" => 2, _=>0 };
                if(fault!="counter-first")
                {
                    Metadata(next);
                    await Task.Delay(105);
                }
                Publish(initial,duration);
                var timer=Stopwatch.StartNew();
                Emit(new {start=true,index,fault,initial,duration,priorDuration,old});
                const int step=50;
                for(int ms=step;ms<=16000;ms+=step)
                {
                    await Task.Delay(Math.Max(0,ms-(int)timer.ElapsedMilliseconds));
                    if(requests.Reader.TryRead(out var seek)){ Emit(new { unexpectedSeek=seek }); return 7; }
                    if(fault=="counter-first"&&ms==450)Metadata(next);
                    var second=ms/1000;
                    var tick=ms%1000;
                    var actual=initial+second;
                    if(ms is 2400 or 6200 or 8750 or 14400)Signal(index,ms,"capture");
                    if(fault=="late-audio")actual=Math.Max(0,(ms-1100)/1000);
                    if(fault=="seek")
                    {
                        actual=ms switch {<4300 => second,<7600 => 108+(ms-4300)/1000,
                            <10800 => 23+(ms-7600)/1000,_=>(ms-10800)/1000};
                    }
                    var disturbed=second is >=1 and <=6 && fault is not ("late-audio" or "seek" or "control");
                    var width=second switch {1=>100,2=>150,3=>250,4=>350,5=>400,_=>500};
                    if(disturbed && tick>=150 && tick<150+width)
                    {
                        if(tick is 150 or 250 or 350)
                        {
                            switch(fault)
                            {
                                case "reset": Publish(0,duration); break;
                                case "status": Status(MediaPlaybackStatus.Changing); Publish(0,duration); break;
                                case "one-behind": Publish(Math.Max(0,actual-1),duration); break;
                                case "old-length": Publish(actual,priorDuration); break;
                                case "title": Metadata(previous); Publish(old,priorDuration); break;
                                case "counter-first": Publish(old+second,priorDuration); break;
                                case "overlap": Publish(old,duration); break;
                                default: Publish(old+second,priorDuration); break;
                            }
                        }
                        continue;
                    }
                    bool restored=disturbed && tick==150+width;
                    if(restored)
                    {
                        if(fault=="status") Status(MediaPlaybackStatus.Playing);
                        if(fault=="title") Metadata(next);
                    }
                    if(restored || ms%200==0 || ms==450 || ms==2100 || ms==3100 || ms==4300)
                        Publish(actual,duration);
                }
                Emit(new {end=true,index,elapsed=timer.Elapsed.TotalMilliseconds});
                previous=next;
                old=146+index;
                priorDuration=duration;
                Publish(old,priorDuration);
                await Task.Delay(1150);
            }
            Status(MediaPlaybackStatus.Stopped);
            controls.IsEnabled=false;
            return 0;
        }
        bool profile = Environment.GetEnvironmentVariable("PROBE_EVENTS") == "yes";
        for (int track = 1; track <= (profile ? 3 : 6); track++)
        {
            var duration = 282 - (track - 1) * 7;
            var start = track switch { 2 => 3, 4 => 2, _ => 0 };
            var length = profile ? 20 : track switch { 5 => 112, 6 => 74, _ => 36 };
            string title = track.ToString("D2");
            if (track is 2 or 4)
            {
                Publish(start,duration);
                await Task.Delay(220);
                Publish(start,duration);
                Metadata(title);
            }
            else if (track > 1)
            {
                Metadata(title);
                await Task.Delay(90);
                if(track==3) Publish(39, duration+7);
                await Task.Delay(120);
            }
            Status(MediaPlaybackStatus.Playing);
            Publish(start,duration);
            var playing = Stopwatch.StartNew();
            Emit(new {track, begin=true,start, duration});
            int marker = -1;
            for(int i=1;i<=length*5;i++)
            {
                await Task.Delay(Math.Max(0,i*200-(int)playing.ElapsedMilliseconds));
                if (requests.Reader.TryRead(out var seek)) { Emit(new { unexpectedSeek=seek }); return 7; }
                var t = i/5;
                var position = t+start;
                if (i%5 == 0)
                {
                    if(track is 1 or 5 && t == 12)
                    {
                        playing.Stop();
                        Status(MediaPlaybackStatus.Paused);
                        Publish(position,duration);
                        await Task.Delay(3300);
                        Status(MediaPlaybackStatus.Playing);
                        Publish(position,duration);
                        playing.Start();
                    }
                    if(track==5 && t is 39 or 63) Signal(track, t, t==39?"hide":"restore");
                    if(t is 4 or 18 or 32 || track==5 && t is 70 or 104 || track==6 && t==65)
                        Signal(track,t,"capture");
                }
                // Sparse and timestamp-only updates. A batch of deliberately late
                // whole seconds is followed by an on-time sample. Track 6 explicitly
                // skips forwards, backwards, and restarts from the beginning.
                if(track==6)
                {
                    position = t switch { < 12 => t, < 30 => 138+t-12, < 49 => 14+t-30, < 56 => duration-7+t-49, _ => t-56 };
                }
                else if (track is 1 or 3 or 5 && i is >= 65 and <= 76)
                {
                    position = start + (i<76 ? 12 : 13);
                }
                else if (track == 4 && i is >= 53 and < 95) continue;
                if (track == 5 && i is >= 200 and < 310 && i % 25 != 0) continue;
                if (track==5 && t>65 && i%5!=0) continue;
                if (track is 2 or 5 && t>=16 && t<=29 && i%5==1) Metadata(title);
                if (track==4 && t>24)
                {
                    if(i%5==0) Publish(start+playing.Elapsed.TotalSeconds, duration);
                    continue;
                }
                if(marker != position || track != 6) Publish(position,duration);
                marker = position;
            }
            Emit(new {track, completed=true,elapsed=playing.Elapsed.TotalSeconds});
        }
        Status(MediaPlaybackStatus.Stopped);
        controls.IsEnabled = false;
        return 0;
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
        while(requests.Reader.TryRead(out var request))Position(request.TotalSeconds);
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
