param([string]$App,[ValidateSet('QqMusic','NetEase','Combined')][string]$Source)
$ErrorActionPreference="Stop"
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows'){throw 'Use the hosted disposable desktop'}
$settings=@{
 Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;CaptureFiles=$false;CaptureImages=$false
 CloseBehavior=1;CloseExplanationShown=$true;EnableDeviceHandoff=$false;EnableCrossDeviceClipboard=$false;EnableNearbySharing=$false;EnableInternetSharing=$false
 AutoCheckForUpdates=$false;Lyrics=@{Enabled=$true;Mode=0;Provider=[int]($Source -eq 'QqMusic');SearchRemainingProviders=($Source -eq 'Combined');AiTranslationEnabled=$false}
 IslandAppearance=@{Resident=$false;MaterialStyle=0;CompactScale=1;ExpandedScale=1}
 IslandActivity=@{EnableMediaActivity=$true;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
}
$root=Join-Path ([IO.Path]::GetTempPath()) ('DropSpace-public-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory "$root/data","$root/input"
$settings | ConvertTo-Json -Depth 6 | Set-Content "$root/data/settings.json" -Encoding utf8NoBOM
$mode=if($Source -eq 'Combined'){'combined'}else{'public'}
# A disposable, invalid legacy file should have no effect and remain untouched.
$legacy="$root/data/QqMusic/session.bin"
$null=New-Item -ItemType Directory "$root/data/QqMusic"
[IO.File]::WriteAllBytes($legacy,[byte[]]@(31,9,73,0))
$old=(Get-FileHash -LiteralPath $legacy).Hash
$p=Start-Process -PassThru -FilePath "$PWD/.local/player/HostedSession.exe" -ArgumentList @("$root/input",$mode)
$appProcess=$null
$trace="$root/probe.jsonl"
try{
 $sw=[Diagnostics.Stopwatch]::StartNew()
 while(!(Test-Path "$root/input/ready.txt")){
   if($p.HasExited -or $sw.Elapsed.TotalSeconds -gt 24){throw "No independent manual publication"}
   Start-Sleep -Milliseconds 120
 }
 $env:DROPSPACE_TEST_DATA_ROOT=$root
 $env:DROPSPACE_LYRICS_TRACE=$trace
 $appProcess=Start-Process -PassThru -FilePath $App -WorkingDirectory (Split-Path $App) -ArgumentList @('--test-mode','--smoke-language','zh-CN')
 $sw.Restart()
 while(!(Test-Path $trace) -or !(Select-String -Path $trace -Pattern '"request":"playback"' -Quiet)) {
   if($appProcess.HasExited -or $sw.Elapsed.TotalSeconds -gt 50){ throw "No full host startup" }
   Start-Sleep -Milliseconds 130
 }
 Set-Content "$root/input/start.txt" 'Begin'
 if(!$p.WaitForExit(155000) -or $p.ExitCode -ne 0){throw 'Publisher failed'}
 Start-Sleep -Milliseconds 440
} finally {
 if($appProcess -and !$appProcess.HasExited){
    $h=[OwnScreen]::FindOwnedWindow($appProcess.Id)
    if($h -ne 0){$null=[OwnScreen]::Post($h,16,0,0)}
    if(!$appProcess.WaitForExit(25000)){$appProcess.Kill($true);$appProcess.WaitForExit()}
    Write-Host "$Source isolated host exit $($appProcess.ExitCode)"
 }
 if(!$p.HasExited){ $p.Kill($true);$p.WaitForExit() }
 $env:DROPSPACE_TEST_DATA_ROOT=$null;$env:DROPSPACE_LYRICS_TRACE=$null
 if(Test-Path $trace){
   $requestIds=@{}
   $summaries=foreach($row in Get-Content $trace){
    $entry=$row|ConvertFrom-Json -DateKind String
    if ($entry.stage -eq 'request') {
     $key = switch($entry.data.TrackTitle) {
       '又是艷陽天' {'C1'}
       'Rolling in the Deep' {'A'}
       '...Baby One More Time' {'B'}
       '晴天' {'Z1'}
       '불장난' {'H12'}
       'Hotel California (Live on MTV, 1994)' {'H11'}
       default { $null }
     }
     if($key){$requestIds[$entry.request]=$key}
    }
    $key=$requestIds[$entry.request]
    if(!$key){continue}
    $d=$entry.data
    switch($entry.stage){
     'request' {[ordered]@{case=$key;time=$entry.time;stage=$entry.stage;provider=$d.provider;duration=$d.duration}}
     'ui-source' {[ordered]@{case=$key;time=$entry.time;stage=$entry.stage;provider=$d.provider;lines=$d.lines;translated=$d.translated;quality=$d.bodyQuality;candidate=$d.candidateId}}
     'ui-preview' {[ordered]@{case=$key;time=$entry.time;stage=$entry.stage;provider=$d.provider;lines=$d.lines;candidate=$d.candidateId}}
     'source-result' {[ordered]@{case=$key;time=$entry.time;stage=$entry.stage;result=$d.status;candidate=$d.document.candidateId}}
     'http' {[ordered]@{case=$key;time=$entry.time;stage=$entry.stage;provider=$d.provider;status=$d.status;code=$d.code}}
     'http-failure' {[ordered]@{case=$key;time=$entry.time;stage=$entry.stage;provider=$d.provider;status=$d.status;failure=$d.category}}
     'search-filtered' {[ordered]@{case=$key;time=$entry.time;stage=$entry.stage;filter=$d.filter}}
    }
   }
   if((Get-FileHash -LiteralPath $legacy).Hash -ne $old){throw 'Legacy file changed'}
   Write-Host "Unmodified legacy sentinel $Source"
   $summaries|ConvertTo-Json -Depth 4|Set-Content "$PWD/receipts/$Source.json"
   if ($requestIds.Count -lt 6 -or $appProcess.ExitCode -ne 0) { throw "Missing $Source report" }
 }
}
