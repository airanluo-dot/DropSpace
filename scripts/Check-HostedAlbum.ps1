param([Parameter(Mandatory)][string]$Candidate)
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {throw 'Requires the isolated hosted desktop'}
$ErrorActionPreference='Stop'
$target="$PWD/receipts/album"
$null=New-Item -ItemType Directory $target
$root=Join-Path ([IO.Path]::GetTempPath()) ('DropSpace-album-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory "$root/data","$root/songs"
$settings=@{
 Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;CaptureFiles=$false;CaptureImages=$false
 CloseBehavior=1;CloseExplanationShown=$true;EnableDeviceHandoff=$false;EnableCrossDeviceClipboard=$false;EnableNearbySharing=$false;EnableInternetSharing=$false
 AutoCheckForUpdates=$false;Lyrics=@{Enabled=$true;Mode=1;LocalLrcDirectory=("$root/songs");SearchRemainingProviders=$false;AiTranslationEnabled=$false}
 IslandAppearance=@{Resident=$false;MaterialStyle=0;CompactScale=1;ExpandedScale=1}
 IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
}
$surfaces=$env:PROBE_MODE -eq 'playback-surfaces'
$observer=$null
$second=[IntPtr]::Zero
if ($surfaces) {
  $settings.IslandActivity.EnableMediaActivity=$true
  $settings.IslandAppearance.HideWhileMusicWindowVisible=$true
}
$settings|ConvertTo-Json -Depth 6|Set-Content "$root/data/settings.json" -Encoding utf8NoBOM
foreach($number in 1..12){
  $song=("{0:d2}" -f $number)
  $body=@("[ti:Transport $song]",'[ar:Frozen Fixture]','[al:QA Session]')
  foreach ($i in 0..281) {
    $pos=$i
    $body+=("[{0:d2}:{1:d2}.00]Track {2} cue {3:d3}" -f [int][math]::Floor($pos/60),($pos%60),$song,$i)
  }
  [IO.File]::WriteAllLines("$root/songs/Transport $song.lrc",[string[]]$body)
}
. "$PSScriptRoot/HostedWindow.ps1"
$app=$null
$trace="$root/trace.jsonl"
$publisher=Start-Process -PassThru -FilePath "$PWD/.local/player/HostedSession.exe" -ArgumentList @($target,'album')
$handle=0;$count=0;$albumWatch=[Diagnostics.Stopwatch]::StartNew()
try {
  while(!(Test-Path "$target/ready.txt")){
    if($publisher.HasExited -or $albumWatch.Elapsed.TotalSeconds -gt 40){throw 'Cannot start isolated SMTC publisher'}
    Start-Sleep -Milliseconds 150
  }
  $env:DROPSPACE_TEST_DATA_ROOT=$root
  $timingOnly=$env:PROBE_MODE -in 'playback-start','playback-surfaces' -and $env:REFERENCE_PLAYER -ne 'yes'
  if($timingOnly){
    $env:DROPSPACE_PLAYBACK_TRACE=$trace
    $env:DROPSPACE_LYRICS_TRACE="$root/verbose.jsonl"
  }else{
    $env:DROPSPACE_LYRICS_TRACE=$trace
  }
  $app=Start-Process -PassThru -FilePath $Candidate -WorkingDirectory (Split-Path $Candidate) -ArgumentList @('--test-mode','--smoke-language','en-US')
  while(!(Test-Path $trace) -or !(Select-String -Path $trace -Pattern '"request":"playback"' -Quiet)){
    if($app.HasExited -or $albumWatch.Elapsed.TotalSeconds -gt 70){throw 'No playback frames'}
    Start-Sleep -Milliseconds 200
  }
  Start-Sleep -Seconds 3
  $handle=[OwnScreen]::FindOwnedWindow($app.Id)
  if($handle -eq 0){throw 'Missing main window'}
  $null=[OwnScreen]::ShowWindowAsync($handle,3);$null=[OwnScreen]::SetForegroundWindow($handle)
  $main=$handle
  if($surfaces){
    powershell.exe -NoProfile -STA -File ./scripts/Open-HostedMusicWindow.ps1 -Process $app.Id -Main $main.ToInt64() -Dest "$root/second.txt"
    if($LASTEXITCODE){throw 'Cannot open second window'}
    $second=[IntPtr][long]([IO.File]::ReadAllText("$root/second.txt"))
    $null=[OwnScreen]::ShowWindowAsync($main,6)
    $null=[OwnScreen]::ShowWindowAsync($second,3)
    $null=[OwnScreen]::SetForegroundWindow($second)
    $handle=$second
    $observer=Start-Process -WindowStyle Hidden -PassThru -FilePath powershell.exe -ArgumentList @('-NoProfile','-STA','-File',"$PWD/scripts/Measure-HostedSurfaces.ps1",'-Owner',$app.Id,'-Main',$main.ToInt64(),'-Window',$second.ToInt64(),'-Folder',$target)
    Start-Sleep -Seconds 3
  }
  Set-Content "$target/start.txt" 'begin'
  $albumWatch.Restart()
  $last=-60
  $hidden=$false
  while(!$app.HasExited -and !$publisher.HasExited -and $albumWatch.Elapsed.TotalMinutes -lt 14) {
    if (Test-Path "$target/sample.json"){
      $request=Get-Content "$target/sample.json" -Raw | ConvertFrom-Json
      [IO.File]::Delete("$target/sample.json")
      $key=('{0:d2}-{1:d3}' -f $request.track,$request.seconds)
      if($surfaces -and ($request.action -in 'main','window')){
         $handle=if($request.action -eq 'main'){$main}else{$second}
         $inactive=if($request.action -eq 'main'){$second}else{$main}
         $null=[OwnScreen]::ShowWindowAsync($handle,3)
         $null=[OwnScreen]::SetForegroundWindow($handle)
         $null=[OwnScreen]::ShowWindowAsync($inactive,6)
         [IO.File]::AppendAllText("$target/surfaces.jsonl",(($request|ConvertTo-Json -Compress)+[Environment]::NewLine))
      }
      switch($request.action){
        'hide' {
          $null=[OwnScreen]::ShowWindowAsync($handle,6)
          $hidden=$true
        }
        'restore' {
          $wasHidden=[OwnScreen]::IsIconic($handle)
          Write-Host "Album $key hidden before restore $wasHidden"
          $null=[OwnScreen]::ShowWindowAsync($handle,3)
          $null=[OwnScreen]::SetForegroundWindow($handle)
          $hidden=$false
        }
        'capture'{
          $area=[OwnScreen]::Read($handle,$app.Id)
          if($area) {
            $pic=[Drawing.Bitmap]::new($area[2],$area[3])
            $g=[Drawing.Graphics]::FromImage($pic)
            try {
              $stamp=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
              $g.CopyFromScreen($area[0],$area[1],0,0,$pic.Size)
              $pic.Save("$target/cue-$key-$stamp.png",[Drawing.Imaging.ImageFormat]::Png)
              $count++
            }finally{$g.Dispose();$pic.Dispose()}
          }
          Write-Host "Album $key total captures $count"
        }
      }
    }
    if ($albumWatch.Elapsed.TotalSeconds-$last -gt 2){
      $app.Refresh()
      $last=$albumWatch.Elapsed.TotalSeconds
      $row=[ordered]@{seconds=$last;timestamp=[DateTimeOffset]::UtcNow;hidden=$hidden;minimized=[OwnScreen]::IsIconic($handle);cpuMs=$app.TotalProcessorTime.TotalMilliseconds;privateBytes=$app.PrivateMemorySize64;workingSet=$app.WorkingSet64;handles=$app.HandleCount;threads=$app.Threads.Count;responding=$app.Responding}
      [IO.File]::AppendAllText("$target/resources.jsonl",($row|ConvertTo-Json -Compress)+"`n")
    }
    Start-Sleep -Milliseconds 120
  }
  if($app.HasExited -or !$publisher.HasExited -or $publisher.ExitCode -ne 0 -or $count -lt $(if($env:PROBE_EVENTS -eq 'yes'){4}else{15})){throw 'Review incomplete album'}
} finally {
  if($observer){
     Set-Content "$target/finish-monitor" 'finish'
     if(!$observer.WaitForExit(6500)){ $observer.Kill($true) }
  }
  if($surfaces -and $main){ $handle=$main }
  if($app -and !$app.HasExited){
     if($handle -ne 0){$null=[OwnScreen]::Post($handle,16,0,0)}
     if(!$app.WaitForExit(32000)){ $app.Kill($true);$app.WaitForExit() }
     Write-Host "Album host exit $($app.ExitCode)"
  }
  if(!$publisher.HasExited){$publisher.Kill($true);$publisher.WaitForExit()}
  if(Test-Path $trace){
    if($timingOnly){
      if(Test-Path "$root/verbose.jsonl"){throw 'Timing-only mode unexpectedly created a verbose trace'}
      $rows=@(Get-Content $trace)
      if(!($rows.Count -gt 50) -or ($rows | Where-Object {$_ -notlike '*"request":"playback"*' -or $_ -match 'Transport [0-9]|Frozen Fixture|HostedSession|QA Session|Track [0-9]|localLrcDirectory|TrackTitle|candidateId|[A-Z]:\\'})){
         throw 'Unexpected lookup metadata, path, lyric text or empty timing trace'
      }
      if(!($rows|Where-Object {$_ -match '"heldReports":[1-9]'})){throw 'No provisional reports observed during timed disturbances'}
      @{Rows=$rows.Count;NoMetadata=$true;HeldReadings=$true;NoOtherFile=$true}|ConvertTo-Json|Set-Content "$target/privacy.json"
    }
    $numbers=Get-Content $trace | Where-Object {$_ -like '*"request":"playback"*'}
    $numbers|Set-Content "$target/playback.jsonl"
    ./scripts/Measure-LyricsTrace.ps1 -Path $trace|Set-Content "$target/timing.json"
  }
}
