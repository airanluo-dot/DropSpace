<#
.SYNOPSIS
Summarize DROPSPACE_PLAYBACK_TRACE or DROPSPACE_LYRICS_TRACE without printing track identities or lyrics.
.DESCRIPTION
Measures prepared UI frames. External seeks and repeats count as backward
steps. Compare screen and audio separately. The input may contain private
metadata. Share only the summary. Run while the app is open or after closing.
Optional CSV columns audioMs and screenMs are independently marked vocal
and visible line onsets in one recording. Positive deltas mean late highlights.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)][string]$Path,
    [string]$ReferenceCsv
)

$ErrorActionPreference = 'Stop'
$summary = [ordered]@{
    playbackSamples = 0; visiblePlayingSamples = 0; backwards = 0
    largestBackwardMs = 0; stationaryIntervals = 0; longestStationaryMs = 0
    heldReports = 0; forwardStepsAtLeast250Ms = 0; largestForwardMs = 0
    longFrameIntervals = 0; longestObservedFrameMs = 0
    acceptedSeeks = 0; seekConfirmations = 0; longestConfirmationMs = 0
    estimatedSamples = 0; nativeSnapshots = 0
    timestampOnlyUpdates = 0; olderTimestamps = 0; malformedRecords = 0
}
$previous = $null
$raw = $null
$pending = $null
$stationarySince = $null
$stream = [IO.File]::Open((Get-Item -LiteralPath $Path).FullName, 'Open', 'Read', 'ReadWrite')
$reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
try {
    while ($null -ne ($line = $reader.ReadLine())) {
        if (!$line.Contains('"request":"playback"')) { continue }
        try { $eventRow = $line | ConvertFrom-Json -ErrorAction Stop }
        catch { $summary.malformedRecords++; continue }
        if ($eventRow.stage -ne 'frame' -or $eventRow.request -ne 'playback') { continue }
        $s = $eventRow.data
        $summary.playbackSamples++
        if ($s.PSObject.Properties['heldReports']) { $summary.heldReports += [int]$s.heldReports }
        if ($s.PSObject.Properties['forwardMs']) {
            if ($s.forwardMs -ge 250) { $summary.forwardStepsAtLeast250Ms++ }
            $summary.largestForwardMs = [Math]::Max([double]$summary.largestForwardMs, [double]$s.forwardMs)
        }
        if ($s.seek) { $summary.acceptedSeeks++; $pending = $s }
        if ($null -ne $pending -and ($pending.track -ne $s.track -or !$s.awaiting)) {
            if ($s.track -eq $pending.track -and $s.canSeek -and !$s.estimated -and $s.reported) {
                $summary.seekConfirmations++
                $summary.longestConfirmationMs = [Math]::Max([double]$summary.longestConfirmationMs, [double]($s.ms - $pending.ms))
            }
            $pending = $null
        }
        if ($s.estimated) { $summary.estimatedSamples++ }
        if ($s.snapshot -and $s.reported) {
            $summary.nativeSnapshots++
            if ($null -ne $raw -and $raw.track -eq $s.track) {
                $dt = $s.ms - $raw.ms - ($s.ageMs + $s.dispatchMs - $raw.ageMs - $raw.dispatchMs)
                if ($dt -gt 1 -and $s.rawMs -eq $raw.rawMs) { $summary.timestampOnlyUpdates++ }
                if ($dt -lt -1) { $summary.olderTimestamps++ }
            }
            $raw = $s
        }
        if (!$s.visible -or $s.state -ne 'Playing') {
            $previous = $null
            $stationarySince = $null
            continue
        }
        $summary.visiblePlayingSamples++
        if ($s.frameMs -ge 100) { $summary.longFrameIntervals++ }
        $summary.longestObservedFrameMs = [Math]::Max([double]$summary.longestObservedFrameMs, [double]$s.frameMs)
        if ($null -ne $previous -and $previous.track -eq $s.track -and !$s.seek) {
            $back = $previous.positionMs - $s.positionMs
            $step = if ($null -eq $s.backwardMs) { $back } else { $s.backwardMs }
            if ($step -gt 0.01) {
                $summary.backwards++
                $summary.largestBackwardMs = [Math]::Max([double]$summary.largestBackwardMs, [double]$step)
            }
            if ([Math]::Abs($back) -lt 0.01 -and ($s.durationMs -le 0 -or $s.positionMs -lt $s.durationMs)) {
                if ($null -eq $stationarySince) {
                    $stationarySince = $previous.ms
                    $summary.stationaryIntervals++
                }
                $summary.longestStationaryMs = [Math]::Max([double]$summary.longestStationaryMs, [double]($s.ms - $stationarySince))
            } else { $stationarySince = $null }
        } else { $stationarySince = $null }
        $previous = $s
    }
} finally { $reader.Dispose() }
if (!$summary.playbackSamples) { throw 'No playback samples found.' }
if ($ReferenceCsv) {
    $onsets = @(Import-Csv -LiteralPath $ReferenceCsv)
    if (!$onsets.Count) { throw 'No reference onsets.' }
    $errors = foreach ($onset in $onsets) {
        if ($onset.audioMs -notmatch '^[0-9]+(\.[0-9]+)?$' -or $onset.screenMs -notmatch '^[0-9]+(\.[0-9]+)?$') {
            throw 'Expected nonnegative audioMs and screenMs on each reference row.'
        }
        [double]$onset.screenMs - [double]$onset.audioMs
    }
    $absolute = @($errors | ForEach-Object { [Math]::Abs($_) } | Sort-Object)
    $summary.screenVsVoice = [ordered]@{
        samples = $onsets.Count
        meanSignedMs = ($errors | Measure-Object -Average).Average
        p95AbsoluteMs = $absolute[[Math]::Ceiling(.95 * $onsets.Count) - 1]
        worstAbsoluteMs = $absolute[-1]
    }
}
$summary | ConvertTo-Json
