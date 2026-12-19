param([string]$Candidate)
$ErrorActionPreference='Stop'
if($env:RUNNER_OS -ne 'Windows'-or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Hosted desktop required'}
. "$PSScriptRoot/HostedWindow.ps1"
$root=Join-Path $env:RUNNER_TEMP ('DropSpace-tap-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -Type Directory "$root/songs","$root/data","$root/transport"
$lines=@('[ti:Transport Blue]','[ar:Frozen Fixture]','[al:QA Session]','[offset:250]','[00:00.00]Beginning','[00:05.00]Over the sea','[00:10.00]Blue moon','[00:13.54]Late night','[00:20.00]Silver sky','[00:25.00]Lights','[00:30.00]Sunset','[00:35.00]Soft rain')
[IO.File]::WriteAllLines("$root/songs/Transport Blue.lrc",$lines)
[IO.File]::WriteAllLines("$root/songs/Transport Plain.lrc",@('[ti:Transport Plain]','[ar:Frozen Fixture]','[al:QA Session]','Before the storm','We saw a bird','At the end of the road'))
$s=@{
 Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;CaptureFiles=$false;CaptureImages=$false
 CloseBehavior=1;CloseExplanationShown=$true;EnableDeviceHandoff=$false;EnableCrossDeviceClipboard=$false;EnableNearbySharing=$false;EnableInternetSharing=$false
 AutoCheckForUpdates=$false;Lyrics=@{Enabled=$true;Mode=1;LocalLrcDirectory=("$root/songs");SearchRemainingProviders=$false;AiTranslationEnabled=$false;SecondaryLyrics=$false;ShowMusicWindowTranslation=$true;DelayMilliseconds=500}
 IslandAppearance=@{Resident=$false;MaterialStyle=0;CompactScale=1;ExpandedScale=1}
 IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
}
$s|ConvertTo-Json -Depth 6|Set-Content "$root/data/settings.json" -Encoding utf8NoBOM
$publisher=Start-Process -PassThru -FilePath "$PWD/.local/player/HostedSession.exe" -ArgumentList @("$root/transport")
$timer=[Diagnostics.Stopwatch]::StartNew();$app=$null
try{
 while(!(Test-Path "$root/transport/ready.txt")){
  if($publisher.HasExited -or $timer.Elapsed.TotalSeconds -gt 24){throw 'Publisher not ready'}
  Start-Sleep -Milliseconds 150
 }
 $env:DROPSPACE_TEST_DATA_ROOT=$root
 $env:DROPSPACE_LYRICS_TRACE="$root/playback.jsonl"
 $app=Start-Process -PassThru -FilePath $Candidate -WorkingDirectory (Split-Path $Candidate) -ArgumentList @('--test-mode','--smoke-language','en-US')
 do{
  if($app.HasExited -or $timer.Elapsed.TotalSeconds -gt 35){throw 'App not ready'}
  Start-Sleep -Milliseconds 420
  $main=[OwnScreen]::FindOwnedWindow($app.Id)
 }while($main -eq [IntPtr]::Zero)
 $null=[OwnScreen]::ShowWindowAsync($main,3)
 $null=[OwnScreen]::SetForegroundWindow($main)
 Start-Sleep -Seconds 4
 powershell.exe -NoProfile -STA -File ./scripts/Open-HostedMusicWindow.ps1 -Process $app.Id -Main $main.ToInt64() -Dest "$root/second.txt"
 if($LASTEXITCODE){throw 'Failed to open music window'}
 $window=[IntPtr][long]([IO.File]::ReadAllText("$root/second.txt"))
 $null=[OwnScreen]::ShowWindowAsync($main,6)
 $null=[OwnScreen]::ShowWindowAsync($window,3)
 $null=[OwnScreen]::SetForegroundWindow($window)
 Start-Sleep -Seconds 3
 powershell.exe -NoProfile -STA -File ./scripts/Use-LyricTap.ps1 -Process $app.Id -Handle $window.ToInt64() -Fixture $root
 if($LASTEXITCODE){throw 'Lyric interactions did not pass'}
}finally{
 $null=New-Item -Type File "$root/transport/finish"
 if(!$publisher.WaitForExit(5200)){$publisher.Kill($true)}
 if($app -and !$app.HasExited){$app.Kill($true);$null=$app.WaitForExit(4000)}
 if(Test-Path "$root/transport/publisher.jsonl"){
   $events=(Get-Content "$root/transport/publisher.jsonl"|ConvertFrom-Json).data
   $events|ConvertTo-Json|Set-Content "receipts/publisher.json"
   $events | Format-Table
   if (Test-Path "$root/playback.jsonl") {
     Get-Content "$root/playback.jsonl" | Where-Object {$_ -like '*"request":"playback"*'} | Set-Content "receipts/tap-frames.jsonl"
   }
 }
}
$seeks=@($events|Where-Object {$null -ne $_.ticks}|ForEach-Object {$_.ticks})
if(($seeks -join ',') -ne '177900000,142500000' -or @($events|Where-Object {$_.button}).Count){throw "Wrong seek or pause state $seeks"}

$shown=@((Get-Content "receipts/tap-frames.jsonl"|ConvertFrom-Json).data|Where-Object {$_.seek})
$shown|Select-Object state,positionMs,line,delayMs,estimated | Format-Table
if ($shown.Count -ne 2 -or ($shown.line -join ',') -ne '3,2' -or ($shown.positionMs -join ',') -ne '12790,9250'){
   throw 'The paused target was not displayed on exactly the requested timed line'
}
