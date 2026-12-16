param([Parameter(Mandatory)][string]$Candidate,[switch]$UseTrace,[switch]$MusicWindow)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable desktop required'}
. "$PSScriptRoot/HostedWindow.ps1"
Add-Type @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Collections.Generic;
public static class WakeCheck{
 [DllImport("user32")]static extern uint GetWindowThreadProcessId(IntPtr h,out int pid);
 [DllImport("user32",EntryPoint="SendMessageTimeoutW",SetLastError=true)]static extern IntPtr SendMessageTimeout(IntPtr h,uint msg,IntPtr w,IntPtr l,uint flags,uint wait,out UIntPtr result);
 public static double Sample(IntPtr h, int pid){
   int owner;GetWindowThreadProcessId(h,out owner);
   if(owner!=pid)throw new Exception("Not the fixture window");
   UIntPtr result;
   var sw=Stopwatch.StartNew();
   var ok=SendMessageTimeout(h,0,IntPtr.Zero,IntPtr.Zero,3,4000,out result);
   return ok==IntPtr.Zero?-1:sw.Elapsed.TotalMilliseconds;
 }
}
'@
$null=New-Item -ItemType Directory "$PWD/.local/older"
$previous="$PWD/.local/older/DropSpace.exe"
curl.exe --fail --location --silent --show-error --retry 2 -o $previous 'https://github.com/airanluo-dot/DropSpace/releases/download/v1.4.0-beta.4/DropSpace.exe'
if($LASTEXITCODE -or (Get-FileHash $previous).Hash -ne '9f82fd2aa4c1236fe6928fe2f7a23ee6c38b76916d7f0e19b18d275151765965'){throw 'Unexpected baseline'}
$report=[ordered]@{}
foreach($build in 'b4','b5'){
 $root=Join-Path $env:RUNNER_TEMP ('DropSpace-density-'+[guid]::NewGuid().ToString('N'))
 $null=New-Item -Type Directory "$root/songs","$root/data","$root/transport"
 $items=@('50-A','100-A','280-A','500-A','1000-A','50-B','280-B','100-B','500-B','1000-B','50-C','280-C','100-C','500-C','1000-C')
 [IO.File]::WriteAllLines("$root/transport/playlist.txt",[string[]]$items)
 foreach($entry in (@('Init')+$items)){
    $count=if($entry -eq 'Init'){94}else{[int]$entry.Split('-')[0]}
    $lines=[Collections.Generic.List[string]]::new()
    $lines.Add("[ti:Transport $entry]")
    $lines.Add('[ar:Frozen Fixture]')
    $lines.Add('[al:QA Session]')
    for($k=0;$k -lt $count;$k++){
       $sec=3*$k
       $lines.Add(("[{0:d2}:{1:d2}.00]{2} · Today's train arrives in the morning · {3:d4}" -f [int][Math]::Floor($sec/60),($sec%60),$entry,$k))
    }
    [IO.File]::WriteAllLines("$root/songs/Transport $entry.lrc",$lines)
 }
 $s=@{
  Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;CaptureFiles=$false;CaptureImages=$false
  CloseBehavior=1;CloseExplanationShown=$true;EnableDeviceHandoff=$false;EnableCrossDeviceClipboard=$false;EnableNearbySharing=$false;EnableInternetSharing=$false
  AutoCheckForUpdates=$false;Lyrics=@{Enabled=$true;Mode=1;LocalLrcDirectory=("$root/songs");SearchRemainingProviders=$false;AiTranslationEnabled=$false}
  IslandAppearance=@{Resident=$false;MaterialStyle=0;CompactScale=1;ExpandedScale=1}
  IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
 }
 $s|ConvertTo-Json -Depth 6|Set-Content "$root/data/settings.json" -Encoding utf8NoBOM
 $exe=if($build -eq 'b4'){$previous}else{$Candidate}
 $publisher=Start-Process -PassThru -FilePath "$PWD/.local/player/HostedSession.exe" -ArgumentList @("$root/transport","stacks")
 $trace="$root/stacks.jsonl";$timer=[Diagnostics.Stopwatch]::StartNew();$app=$null;$window=[IntPtr]::Zero;$main=[IntPtr]::Zero
 $list=[Collections.Generic.List[object]]::new()
 $info=[ordered]@{stage="launch";progress=@();songs=@()}
 $report[$build]=$info
 try{
  while(!(Test-Path "$root/transport/ready.txt")){
   if($publisher.HasExited -or $timer.Elapsed.TotalSeconds -gt 45){throw 'Publisher start failed'}
   Start-Sleep -Milliseconds 80
  }
  $env:DROPSPACE_TEST_DATA_ROOT=$root
  if($UseTrace){$env:DROPSPACE_LYRICS_TRACE=$trace}else{$env:DROPSPACE_LYRICS_TRACE=$null}
  $app=Start-Process -PassThru -FilePath $exe -WorkingDirectory (Split-Path $exe) -ArgumentList @('--test-mode','--smoke-language','en-US')
  $info.stage='wait-for-frozen-lyric'
  $info.traced=[bool]$UseTrace
  while($UseTrace -and (!(Test-Path $trace) -or !(Select-String -LiteralPath $trace -SimpleMatch '"stage":"ui-source"' -Quiet))){
    if($app.HasExited -or $timer.Elapsed.TotalSeconds -gt 50){throw "Window not ready for $build, exited $($app.HasExited)"}
    Start-Sleep -Milliseconds 200
  }
  do{
    Start-Sleep -Milliseconds 250
    $window=[OwnScreen]::FindOwnedWindow($app.Id)
  }while($window -eq [IntPtr]::Zero -and !$app.HasExited -and $timer.Elapsed.TotalSeconds -lt 45)
  if($window -eq [IntPtr]::Zero){throw 'Missing music window'}
  $info.stage='measuring'
  $null=[OwnScreen]::ShowWindowAsync($window,3)
  $null=[OwnScreen]::SetForegroundWindow($window)
  Start-Sleep -Seconds 5
  $main=$window
  $info.independent=[bool]$MusicWindow
  if($MusicWindow){
    $handleFile="$root/second.txt"
    powershell.exe -NoLogo -NoProfile -STA -File ./scripts/Open-HostedMusicWindow.ps1 -Process $app.Id -Main $main.ToInt64() -Dest $handleFile
    if($LASTEXITCODE){throw 'Failed to reach window from the Music page'}
    $window=[IntPtr][long]([IO.File]::ReadAllText($handleFile))
    if([WakeCheck]::Sample($window,$app.Id) -lt 0){throw 'Window not responding'}
    $null=[OwnScreen]::ShowWindowAsync($main,6)
    $null=[OwnScreen]::ShowWindowAsync($window,3)
    $null=[OwnScreen]::SetForegroundWindow($window)
    Start-Sleep -Seconds 3
  }
  $next=0
  $target="$PWD/receipts/probes-$build"
  $null=New-Item -ItemType Directory -Path $target
  Set-Content "$root/transport/start.txt" "begin"
  $timer.Restart()
  while(!$publisher.HasExited -and !$app.HasExited -and $timer.Elapsed.TotalSeconds -lt 62){
    $before=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $wait=[WakeCheck]::Sample($window,$app.Id)
    $list.Add(@($before,[math]::Round($wait,3)))
    if(!$UseTrace -and $next -lt $items.Count -and $timer.ElapsedMilliseconds -ge (1870+2565*$next)){
      $area=[OwnScreen]::Read($window,$app.Id)
      if(!$area){Write-Host "Occluded fixture at index $next minimized $([OwnScreen]::IsIconic($window))"}
      if($area){
        $pic=[Drawing.Bitmap]::new($area[2],$area[3])
        $g=[Drawing.Graphics]::FromImage($pic)
        try {
          $stamp=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
          $g.CopyFromScreen($area[0],$area[1],0,0,$pic.Size)
          $pic.Save("$target/$build-$next-$stamp.png",[Drawing.Imaging.ImageFormat]::Png)
        } finally {$g.Dispose();$pic.Dispose()}
      }
      $next++
    }
    Start-Sleep -Milliseconds 13
  }
  if($app.HasExited -or !$publisher.HasExited -or $publisher.ExitCode -ne 0){throw 'Not all songs completed'}
  $app.Refresh()
  $info.peakWorking=$app.PeakWorkingSet64
  $info.cpu=$app.TotalProcessorTime.TotalMilliseconds
  $info.handles=$app.HandleCount
  $info.stage="completed"
 }finally{
  if($app -and !$app.HasExited){
    if($window -ne [IntPtr]::Zero){$null=[OwnScreen]::Post($window,16,0,0)}
    if($main -ne [IntPtr]::Zero -and $main -ne $window){$null=[OwnScreen]::Post($main,16,0,0)}
    if(!$app.WaitForExit(21000)){$app.Kill($true);$app.WaitForExit()}
    $info.exit=$app.ExitCode
  }
  if(!$publisher.HasExited){$publisher.Kill($true);$publisher.WaitForExit()}
  $env:DROPSPACE_LYRICS_TRACE=$null
  $env:DROPSPACE_TEST_DATA_ROOT=$null
  $info.samples=$list.ToArray()
  if(Test-Path "$root/transport/publisher.jsonl"){
  $info.songs=@(Get-Content "$root/transport/publisher.jsonl" |ForEach-Object {$rec=$_|ConvertFrom-Json -DateKind Offset;if($rec.data.metadata -and $rec.data.metadata -ne 'Init'){@{id=$rec.data.metadata;ms=$rec.time.ToUnixTimeMilliseconds()}}})
  }
  if(Test-Path $trace){
  $info.traceBytes=(Get-Item $trace).Length
  $info.progress=@(Get-Content $trace |ForEach-Object{$row=$_|ConvertFrom-Json -DateKind Offset
       if($row.stage -eq 'ui-source' -or ($row.request -eq 'playback' -and $row.data.frameMs -gt 80)){
        @{time=$row.time.ToUnixTimeMilliseconds();stage=$row.stage;lines=$row.data.lines;gap=$row.data.frameMs}
       }})
  }
  $report|ConvertTo-Json -Depth 8|Set-Content receipts/density.json
 }
 Start-Sleep -Seconds 2
}
