param([Parameter(Mandatory)][string]$Candidate,[Parameter(Mandatory)][ValidateSet("cpu18","cpu7")][string]$Lane)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Isolated hosted runners only'}
$manifest='src/DropSpace.Infrastructure/Lyrics/Manifests/models-hy-mt2-q8-v1.json'
if ((Get-FileHash $manifest).Hash -ne '2da82e004022c52dc4315b8f6414273d13802c6c5202668e5be26a08ba6c0ef9'){throw 'Manifest mismatch'}
$desc=(Get-Content $manifest -Raw|ConvertFrom-Json).models[[int]($Lane -eq 'cpu7')]
$root=Join-Path $env:RUNNER_TEMP ('DropSpace-translation-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory "$root/data","$root/AiLyrics/Models","$root/songs"
$weights="$root/AiLyrics/Models/$($desc.fullsha).gguf"
$receipt=[ordered]@{model=$desc.modelId;size=$desc.fullsize;verified=$false;outcomes=@()}
function Record-Result { $receipt | ConvertTo-Json -Depth 10 | Set-Content "$PWD/receipts/translation.json" }
$assembly=[IO.FileStream]::new($weights,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
try {
 foreach($part in $desc.parts){
    if(!$part.url.StartsWith('https://github.com/airanluo-dot/DropSpace/releases/download/models-hy-mt2-q8-v1/')){throw 'Invalid part'}
    $temp=Join-Path $root ('component'+$part.order)
    curl.exe --silent --show-error --fail --location --proto '=https' --proto-redir '=https' --retry 2 --max-time 580 --max-filesize $part.bytes --output $temp $part.url
    if($LASTEXITCODE -or (Get-Item $temp).Length -ne $part.bytes -or (Get-FileHash $temp).Hash -ne $part.sha256){throw 'Invalid component'}
    $inputPart=[IO.File]::OpenRead($temp)
    try{$inputPart.CopyTo($assembly)}finally{$inputPart.Dispose()}
    [IO.File]::Delete($temp)
    Write-Host "Verified model part $($part.order) of $($desc.parts.Count)"
 }
}finally{$assembly.Dispose(); Record-Result}
if((Get-Item $weights).Length -ne $desc.fullsize -or (Get-FileHash $weights).Hash -ne $desc.fullsha){throw 'Unexpected model hash'}
$receipt.verified=$true
if($Lane -eq 'cpu7'){
    $small=(Get-Content $manifest -Raw|ConvertFrom-Json).models[0]
    $target="$root/AiLyrics/Models/$($small.fullsha).gguf"
    curl.exe --silent --show-error --fail --location --proto '=https' --proto-redir '=https' --retry 2 --max-time 580 --max-filesize $small.fullsize --output $target $small.parts[0].url
    if($LASTEXITCODE -or (Get-Item $target).Length -ne $small.fullsize -or (Get-FileHash $target).Hash -ne $small.fullsha){throw 'Small model identity'}
}
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class HostBudget {
    [StructLayout(LayoutKind.Sequential)]struct Budget {public int size,load; public ulong total,physical,page,commit,space,avail,ext;}
    [DllImport("kernel32.dll")]static extern bool GlobalMemoryStatusEx(ref Budget m);
    public static long[] Free(){
        var v=new Budget{size=Marshal.SizeOf(typeof(Budget))};
        if(!GlobalMemoryStatusEx(ref v))throw new Exception("No snapshot");
        return new[]{(long)v.total,(long)v.physical,(long)v.commit};
    }
}
'@
$receipt.memory=[HostBudget]::Free()
Record-Result
$settings=@{
 Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;CaptureFiles=$false;CaptureImages=$false
 CloseBehavior=1;CloseExplanationShown=$true;EnableDeviceHandoff=$false;EnableCrossDeviceClipboard=$false;EnableNearbySharing=$false;EnableInternetSharing=$false
 AutoCheckForUpdates=$false;LyricsTranslationTargetExplicit=$true;LyricsTranslationTarget=1
 Lyrics=@{Enabled=$true;Mode=1;LocalLrcDirectory=("$root/songs");SearchRemainingProviders=$false;AiTranslationEnabled=$true;AiLyricsGpuAccelerationEnabled=$false;AiModelId=$desc.modelId;SecondaryLyrics=$true;ShowAiLyricsLabel=$true}
 IslandAppearance=@{Resident=$false;MaterialStyle=0;CompactScale=1;ExpandedScale=1}
 IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
}
$songs=@{
  Blue=@("The station swallowed my last goodbye.","I never said she stole the ring.","You lent him my guitar without asking me.","Call it even, call it quits.","Leave the hall light off for once.","The station swallowed my last goodbye.")
  Red=@("Who closed the shop on Saturday?","The last cup stayed in the cupboard.","I can hear you in the empty kitchen.","She rang twice but nobody came.","All our coats came home together.","Who closed the shop on Saturday?")
  Lantern=@("我把晚霞缝进了袖口。","他并非没来，只是没敲门。","别替我原谅你自己。","欠你的那场雪，来年再还。","我倒着数，数到一就放手。","我把晚霞缝进了袖口。")
}
foreach($name in $songs.Keys){
  $lines=@("[ti:Transport $name]",'[ar:Frozen Fixture]','[al:QA Session]')
  for($i=0;$i -lt 6;$i++){
    $t=($i*40)
    $lines+=('[{0:d2}:{1:d2}.00]{2}' -f [int][math]::Floor($t/60),($t%60),$songs[$name][$i])
  }
  [IO.File]::WriteAllLines("$root/songs/Transport $name.lrc",[string[]]$lines)
}
. "$PSScriptRoot/HostedWindow.ps1"
function Measure-LocalTranslation([string]$cycle) {
 $folder="$root/$cycle"
 $null=New-Item -ItemType Directory $folder
 if($cycle -eq 'en') { $settings.LyricsTranslationTarget=0;Set-Content "$folder/lantern.txt" 'en' }
 $settings | ConvertTo-Json -Depth 6 | Set-Content "$root/data/settings.json" -Encoding utf8NoBOM
 $env:DROPSPACE_LYRICS_TRACE=$null
 $env:DROPSPACE_TEST_DATA_ROOT=$null
 $info=[ordered]@{cycle=$cycle;exit=$null;peakWorkerBytes=0;stale=0;changes=0;events=@();cacheHit=$false;success=$false}
 $p=Start-Process -PassThru -FilePath "$PWD/.local/player/HostedSession.exe" -ArgumentList @($folder,'translate')
 $app=$null
 $trace="$folder/trace.jsonl"
 $report=[Collections.Generic.List[object]]::new()
 $timer=[Diagnostics.Stopwatch]::StartNew()
 $handle=0
 $selected=$null
 try {
   while(!(Test-Path "$folder/ready.txt")){
     if($p.HasExited -or $timer.Elapsed.TotalSeconds -gt 40){ throw "Failed to create isolated session" }
     Start-Sleep -Milliseconds 150
   }
   $env:DROPSPACE_TEST_DATA_ROOT=$root
   $env:DROPSPACE_LYRICS_TRACE=$trace
   $app=Start-Process -PassThru -FilePath $Candidate -WorkingDirectory (Split-Path $Candidate) -ArgumentList @('--test-mode','--smoke-language','en-US')
   $timer.Restart()
   $info.denied=0
   $info.pressure=$false
   $choiceMade=$false
   $seen=0;$current=0;$requests=@{};$index=0;$latest=$null;$switched=$false;$returned=$false;$title=$null
   $expected=if($cycle -eq 'en'){'Transport Lantern'}else{'Transport Blue'}
   while(!$app.HasExited -and !$p.HasExited -and $timer.Elapsed.TotalSeconds -lt 660){
     Start-Sleep -Milliseconds 190
     if($handle -eq 0 -and $timer.Elapsed.TotalSeconds -ge 4){
       $handle=[OwnScreen]::Main($app.Id)
       if($handle -ne 0){$null=[OwnScreen]::ShowWindowAsync($handle,3);$null=[OwnScreen]::SetForegroundWindow($handle)}
     }
     foreach($w in Get-Process -Name 'plain-lyrics-worker*' -ErrorAction SilentlyContinue){
       $info.peakWorkerBytes=[Math]::Max([long]$info.peakWorkerBytes,[long]$w.PeakWorkingSet64)
     }
     if(!(Test-Path $trace)){continue}
     $frames=@(Get-Content $trace)
     for(;$seen -lt $frames.Count;$seen++){
       try{$e=$frames[$seen]|ConvertFrom-Json -DateKind String}catch{break}
       if($e.request -eq 'playback'){continue}
       if($e.stage -eq 'request'){
         $index++; $requests[$e.request]=$index
         $current=$index
         $title=$e.data.TrackTitle
       }
       if (!$requests.ContainsKey($e.request)){continue}
       $id=$requests[$e.request]
       if($e.stage -notin 'request','ui-source','ai-plan','ai-admission','ai-cache-result','ai-inference-start','ai-inference-finished','ai-line-failure','ui-ai-progress','ui-ai-final','ai-result-discarded'){continue}
       $d=$e.data
       $row=[ordered]@{timestamp=$e.time;request=$id;stage=$e.stage}
       foreach($k in 'eligible','Reason','hit','outcome','targetLanguage','translated','lines','origins'){
         if($null -ne $d.$k){$row[$k]=$d.$k}
       }
       if($d.rows){$row.reasons=@($d.rows.reason|Where-Object {$_}|Sort-Object -Unique)}
       if($e.stage -eq 'ai-inference-start'){$row.budget=[HostBudget]::Free()}
       $report.Add($row)
       if($id -ne $current -and $e.stage -like 'ui-ai-*'){$info.stale++}
       if($id -ne $current){continue}
       if($e.stage -eq 'ai-cache-result' -and $d.hit){$info.cacheHit=$true}
       if($cycle -eq 'pressure'){
         if($e.stage -ne 'ui-ai-final'){continue}
         $denied=($d.rows.TranslationReason -contains 'inference-resources-unavailable') -or
             ($d.rows.reason -contains 'inference-resources-unavailable') -or
             ($d.rows.reason -contains 'worker-InferenceResourcesUnavailableException') -or
             ($d.rows.reason -contains 'inference-circuit-paused')
         if(!$choiceMade -and $denied){
           $info.pressure=$true
           $info.denied++
           if($info.denied -lt 4){
              $next=if($title -eq 'Transport Blue'){'Red'}else{'Blue'}
              [IO.File]::WriteAllText("$folder/temp",$next);[IO.File]::Move("$folder/temp","$folder/command.txt")
              $info.changes++
              continue
           }
           Start-Sleep -Milliseconds 900
           if($handle -eq 0){$handle=[OwnScreen]::Main($app.Id)}
           if($handle -eq 0){throw 'No window for model selection'}
           powershell.exe -NoLogo -NoProfile -Sta -File ./scripts/Use-HostedModelCombo.ps1 -AppId $app.Id -MainWindow $handle.ToInt64() -Folder $folder
           if(Test-Path "$folder/choice.json"){$info.choice=Get-Content "$folder/choice.json" -Raw|ConvertFrom-Json}
           if($LASTEXITCODE){throw 'UI automation did not select the installed small model'}
           $choiceMade=$true
           $info.persisted=(Get-Content "$root/data/settings.json" -Raw | ConvertFrom-Json).Lyrics.AiModelId -eq $small.modelId
           [IO.File]::WriteAllText("$folder/temp","Blue");[IO.File]::Move("$folder/temp","$folder/command.txt")
           continue
         }
         if($choiceMade -and $title -ne $expected){continue}
       }
       if($cycle -eq 'switch'){
         if(!$switched -and $title -eq $expected -and ($e.stage -eq 'ui-ai-progress' -or $e.stage -eq 'ui-ai-final')){
           [IO.File]::WriteAllText("$folder/temp","Red");[IO.File]::Move("$folder/temp","$folder/command.txt")
           $switched=$true;$info.changes++
           continue
         }
         if($switched -and !$returned -and $title -eq 'Transport Red' -and $e.stage -eq 'ui-source'){
           Start-Sleep -Milliseconds 500
           [IO.File]::WriteAllText("$folder/temp","Blue");[IO.File]::Move("$folder/temp","$folder/command.txt")
           $returned=$true;$info.changes++
           continue
         }
         if(!$returned -or $title -ne $expected){continue}
       }
       if($e.stage -eq 'ui-ai-final' -and $title -eq $expected){
          $selected=$d
          break
       }
     }
     if($selected -or ($timer.Elapsed.TotalSeconds -gt 100 -and !($report.stage -contains 'ai-inference-start'))){break}
   }
   $info.elapsedMs=$timer.ElapsedMilliseconds
   $info.translated=$selected.translated
   if($selected){
      $info.refrain=([string]$selected.rows[0].secondary).Length -gt 0 -and $selected.rows[0].secondary -eq $selected.rows[5].secondary
      $info.success=$selected.lines -eq 6 -and $selected.translated -eq 6 -and $info.refrain -and $info.stale -eq 0 -and ($cycle -ne 'restart' -or $info.cacheHit)
      if($info.pressure){
        $info.resources=@($report|Where-Object { $_.stage -eq 'ai-inference-finished' -and $_.outcome -eq 'ResourcesUnavailable' }).Count
        $info.success=$info.success -and $info.resources -eq 4 -and $info.persisted -and $info.choice.resourceNotice -and !$info.choice.paused
      }
      if($handle -eq 0){$handle=[OwnScreen]::Main($app.Id)}
      if($handle -ne 0){
        $null=[OwnScreen]::ShowWindowAsync($handle,3);$null=[OwnScreen]::SetForegroundWindow($handle)
        Start-Sleep -Milliseconds 1300
        $area=[OwnScreen]::Read($handle,$app.Id)
        if($area) {
          $pic=[Drawing.Bitmap]::new($area[2],$area[3])
          $g=[Drawing.Graphics]::FromImage($pic)
          try{
            $g.CopyFromScreen($area[0],$area[1],0,0,$pic.Size)
            $pic.Save("$PWD/receipts/ai-$cycle.png",[Drawing.Imaging.ImageFormat]::Png)
          }finally{$g.Dispose();$pic.Dispose()}
        }
      }
   }
 }finally{
   $info.events=$report.ToArray()
   if($app -and !$app.HasExited){
     if($handle -eq 0){$handle=[OwnScreen]::Main($app.Id)}
     if($handle -ne 0){$null=[OwnScreen]::Post($handle,16,0,0)}
     if(!$app.WaitForExit(42000)){$app.Kill($true);$app.WaitForExit()}
   }
   Set-Content "$folder/done.txt" "done"
   if(!$p.WaitForExit(9000)){$p.Kill($true);$p.WaitForExit()}
   $info.exit=$app.ExitCode
   $info.workerLeft=@(Get-Process -Name 'plain-lyrics-worker*' -ErrorAction SilentlyContinue).Count
   $receipt.outcomes+=@($info)
   Record-Result
   Write-Host "$cycle translated $($info.translated), stale $($info.stale), cache $($info.cacheHit), changes $($info.changes), exit $($info.exit), workerLeft $($info.workerLeft)"
 }
}
$cases=if($Lane -eq 'cpu7'){@('pressure')}else{@('switch','restart','en')}
foreach($case in $cases){
   Measure-LocalTranslation $case
}
if(@($receipt.outcomes|Where-Object {!$_.success -or $_.workerLeft -or $_.exit -ne 0}).Count -gt 0){throw 'Inspect translation results and timing'}
