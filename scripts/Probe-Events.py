# Isolated Windows preview only. Count events at the subscription, read,
# publication and UI boundaries. No song, publisher or user identifiers.
import os
from pathlib import Path
assert os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted"
assert Path('.local/preview-id').exists()
root = Path('src/DropSpace.App/Services/Media')
def add(source, before, after):
    assert source.count(before)==1, before
    return source.replace(before, after)
def start(source, head, line):
    key = '    '+head
    assert source.count(key) == 1, key
    pt = source.index('\n    {',source.index(key))+6
    return source[:pt]+'\n        '+line+source[pt:]
p = root/'WindowsMediaSessionService.cs'
s = p.read_text()
fields=[]
for key,marker in {
    'metaEvents':'private void OnMediaPropertiesChanged(',
    'playEvents':'private void OnPlaybackInfoChanged(',
    'timeEvents':'private void OnTimelinePropertiesChanged(',
    'managerEvents':'private void OnManagerChanged(',
    'scans':'private async Task<GlobalSystemMediaTransportControlsSession[]> DiscoverSessionsAsync(',
    'metadata':'private async Task<NativeTrack> ReadNativeTrackAsync(',
    'art':'private async Task<byte[]?> ReadArtworkAsync(',
    'published':'private void NotifyChanged(',
}.items():
    fields.append(key)
    s=start(s, marker, f'Interlocked.Increment(ref {key});')
if 'TryReadProgressAsync' in s:
    fields.extend(['progressReads', 'aliases', 'duplicates'])
    s=add(s, '            var next = await _metadataReads.RunAsync(owner, readToken =>', '''            Interlocked.Increment(ref progressReads);
            var next = await _metadataReads.RunAsync(owner, readToken =>''')
    s=add(s, '        var ordered = discovery.Sessions;', '''        if (discovery.Sessions.Length == 1 && !ReferenceEquals(discovery.Sessions[0],discovery.Current)) Interlocked.Increment(ref aliases);
        var ordered = discovery.Sessions;''')
    s=add(s, 'if (next.Timeline == previous.Timeline) return previous;', 'if (next.Timeline == previous.Timeline) { Interlocked.Increment(ref duplicates); return previous; }')
keys=', '.join(fields)
s=add(s,'    private const int MaximumMetadataCharacters',f'''    private int {keys};
    private void DumpCounts()
    {{
        var destination = Environment.GetEnvironmentVariable("PROBE_COUNTERS");
        if (destination == null) return;
        var payload = new {{ {keys}, playback=DropSpace.Core.Media.MediaPlaybackClock.ProbeCount,
            simulation=DropSpace.Core.Media.MediaPlaybackClock.SimulationCount,
            allocated=GC.GetTotalAllocatedBytes(), collections=GC.CollectionCount(0),
            at=DateTimeOffset.UtcNow }};
        File.AppendAllText(destination,System.Text.Json.JsonSerializer.Serialize(payload)+Environment.NewLine);
    }}
    private const int MaximumMetadataCharacters''')
s=start(s,'private async Task StopAsync()', 'DumpCounts();')
p.write_text(s)
p=Path('src/DropSpace.Core/Media/MediaPlaybackClock.cs')
s=p.read_text()
# Feed only this disposable publisher into the Apple-specific clock code for
# a separate simulation. Do not change any actual Windows process identity.
s=add(s,'    private readonly TimeProvider _time', '''    public static int ProbeCount, SimulationCount;
    private static readonly bool Simulate = Environment.GetEnvironmentVariable("PROBE_APPLE") == "yes";
    private readonly TimeProvider _time''')
s=add(s,'        var apple = MediaProcessIdentityPolicy.IsAppleMusic(session.SourceAppUserModelId);',"""        Interlocked.Increment(ref ProbeCount);
        var apple = MediaProcessIdentityPolicy.IsAppleMusic(session.SourceAppUserModelId);""")
p.write_text(s)
for item in p.parent.glob("MediaPlaybackClock*.cs"):
    code=item.read_text().replace('MediaProcessIdentityPolicy.IsAppleMusic(', 'ProbeUsesAppleClock(')
    if item == p:
        code=add(code,'    public static int ProbeCount, SimulationCount;',"""    private static bool ProbeUsesAppleClock(string source)
    {
        if (Simulate && source.Contains("HostedSession", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref SimulationCount);
            return true;
        }
        return MediaProcessIdentityPolicy.IsAppleMusic(source);
    }
    public static int ProbeCount, SimulationCount;""")
    item.write_text(code)

if os.environ.get("PROBE_MODE") in ("playback-start", "playback-surfaces"):
    # Preserve the production trace size ceiling. In this test only collect
    # frame telemetry. 282-row lyric detail records can fill it very quickly.
    p=Path('src/DropSpace.Infrastructure/Lyrics/LyricsRequestTrace.cs')
    s=start(p.read_text(),'private static void Enqueue(', 'if (request != "playback") return;')
    p.write_text(s)
