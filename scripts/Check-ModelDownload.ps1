param([string]$Exe,[string]$Expect)
$ErrorActionPreference="Stop"
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows'){throw "Hosted windows only"}
. "$PSScriptRoot/HostedWindow.ps1"
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$all=[Windows.Automation.TreeScope]::Descendants
$byId=[Windows.Automation.AutomationElement]::AutomationIdProperty
$byName=[Windows.Automation.AutomationElement]::NameProperty
$expand=[Windows.Automation.ExpandCollapsePattern]::Pattern
$read=[Windows.Automation.SelectionPattern]::Pattern
$toggle=[Windows.Automation.TogglePattern]::Pattern
$assets=(Get-Content 'src/DropSpace.Infrastructure/Lyrics/Manifests/models-hy-mt3-q8-v1.json' -Raw|ConvertFrom-Json).models
function Get-Action($id){$win.FindFirst($all,(New-Object Windows.Automation.PropertyCondition($byId,$id)))}
function Wait-AI{
 $timer=[Diagnostics.Stopwatch]::StartNew()
 do{
  foreach($e in $win.FindAll($all,(New-Object Windows.Automation.PropertyCondition($byName,'AI lyrics')))){
    $p=$null
    if($e.Current.ProcessId -eq $app.Id -and $e.TryGetCurrentPattern($expand,[ref]$p)){
      if($p.Current.ExpandCollapseState -ne 'Expanded'){ $p.Expand() }
      break
    }
  }
  $btn=Get-Action 'AiLyricsEnabled'
  $list=Get-Action 'AiLyricsModel'
  if($btn -and $list -and $btn.Current.IsEnabled -and $list.Current.IsEnabled){return}
  Start-Sleep -Milliseconds 200
 }while($timer.Elapsed.TotalSeconds -lt 28)
 throw 'Could not activate the native lyrics control'
}
function Read-Toggle{
 $btn=Get-Action 'AiLyricsEnabled'
 if(!$btn){return @{page=$false}}
 $list=Get-Action 'AiLyricsModel'
 $current=$list.GetCurrentPattern($read).Current.GetSelection()
 $status=@()
 foreach($e in $win.FindAll($all,(New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text)))){
   $text=$e.Current.Name
   if($text -like 'Download this model*' -or $text -like 'Downloaded*ready*' -or $text -like '*installed model*' -or $text -like '*model is*'){ $status+=$text }
 }
 return @{ page=$true; offscreen=$btn.Current.IsOffscreen;enabled=$btn.Current.IsEnabled;selected=$current[0].Current.Name;status=$status;on=$btn.GetCurrentPattern($toggle).Current.ToggleState.ToString() }
}
$out=@()
foreach($case in @('from-dlc','reopen','upgrade-small','reopen')){
 if($case -ne 'reopen'){
 $homeDir=Join-Path $env:RUNNER_TEMP ('verify-model-'+[guid]::NewGuid().ToString('N'))
 $modelsPath="$homeDir/AiLyrics/Models"
 $null=New-Item -Type Directory "$homeDir/data",$modelsPath
 function Add-OwnedModel([int]$n){
    $dst=Join-Path $modelsPath ($assets[$n].fullsha+'.gguf')
    $null=New-Item -ItemType HardLink -Path $dst -Target "$env:RUNNER_TEMP/ds-official-$n.gguf"
 }
 if($case -in 'small','small-only','both'){Add-OwnedModel 0}
 if($case -in 'large','large-only','both'){Add-OwnedModel 1}
 $slot=[int]($case -eq 'upgrade-small')
 $expected=[int]($case -in 'large','large-only','both')
 $settings=@{
   Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;
   CloseBehavior=1;CloseExplanationShown=$true;AutoCheckForUpdates=$false;EnableDeviceHandoff=$false;EnableNearbySharing=$false;
   IslandAppearance=@{Resident=$false};IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false}
   Lyrics=@{Enabled=$true;Mode=1;AiTranslationEnabled=$false;AiModelId=$assets[$slot].modelId;AiLyricsGpuAccelerationEnabled=$false;TranslationSource=0}
 }
 if($case -eq 'upgrade-small'){$settings.Lyrics.AiModelId='hy-mt2-7b-q8-plain-beta'}
 $settingsPath="$homeDir/data/settings.json"
 [IO.File]::WriteAllText($settingsPath,($settings|ConvertTo-Json -Depth 5))
 }
 $env:DROPSPACE_TEST_DATA_ROOT=$homeDir
 $app=Start-Process $Exe -WorkingDirectory (Split-Path $Exe) -ArgumentList '--test-mode','--smoke-language','en-US' -PassThru
 $handle=[IntPtr]::Zero
 try{
  $sw=[Diagnostics.Stopwatch]::StartNew()
  do{$handle=[OwnScreen]::FindOwnedWindow($app.Id);Start-Sleep -Milliseconds 220}while(!$app.HasExited -and $handle -eq [IntPtr]::Zero -and $sw.Elapsed.TotalSeconds -lt 35)
  if($handle -eq [IntPtr]::Zero){throw 'No own window'}
  $null=[OwnScreen]::ShowWindowAsync($handle,3)
  $null=[OwnScreen]::SetForegroundWindow($handle)
  $win=[Windows.Automation.AutomationElement]::FromHandle($handle)
  Wait-AI
  Start-Sleep -Milliseconds 1000
  if($case -in 'from-dlc','upgrade-small'){
    function Wait-Control([string]$Id){
      $t=[Diagnostics.Stopwatch]::StartNew()
      do {
        $x=Get-Action $Id
        if($x -and $x.Current.IsEnabled -and $x.Current.ProcessId -eq $app.Id){return $x}
        Start-Sleep -Milliseconds 200
      }while($t.Elapsed.TotalSeconds -lt 18)
      throw "Missing control $Id"
    }
    function Run-Action($button){
      if(!$button -or $button.Current.ProcessId -ne $app.Id){throw 'Unexpected test button'}
      $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    Write-Host 'Opening DLC from the AI card'
    Run-Action (Wait-Control 'AiLyricsDownload')
    Run-Action (Wait-Control ('DlcDownload-'+$assets[0].modelId))
    Start-Sleep -Milliseconds 650
    $submit=$false
    foreach($w in $win.FindAll($all,(New-Object Windows.Automation.PropertyCondition($byName,'Download')))){
      if($w.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and $w.Current.IsEnabled){Run-Action $w;$submit=$true;break}
    }
    if(!$submit){throw 'No download consent control'}
    $itemFile="$modelsPath/$($assets[0].fullsha).gguf"
    $elapsed=[Diagnostics.Stopwatch]::StartNew()
    while(!(Test-Path $itemFile)){
       if($app.HasExited -or $elapsed.Elapsed.TotalSeconds -gt 280 -or (Get-Action ('DlcRetry-'+$assets[0].modelId))){
        throw 'Official download did not complete'
       }
       Start-Sleep -Milliseconds 300
    }
    $ready=Wait-Control ('DlcDelete-'+$assets[0].modelId)
    Write-Host "Small model ready after $($elapsed.ElapsedMilliseconds) ms, $((Get-Item $itemFile).Length) bytes"
    $navigated=$false
    foreach($w in $win.FindAll($all,(New-Object Windows.Automation.PropertyCondition($byName,'Music')))){
      $ip=$null
      if($w.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern,[ref]$ip)){$ip.Select();$navigated=$true;break}
      if($w.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern,[ref]$ip)){$ip.Invoke();$navigated=$true;break}
    }
    if(!$navigated){throw 'Missing music navigation'}
    Wait-AI
  }
  $btn=Get-Action 'AiLyricsEnabled';$btn.SetFocus()
  $before=Read-Toggle
  if($case -eq 'added-late'){Add-OwnedModel 0}
  if($btn.Current.ProcessId -ne $app.Id){throw 'Not the fixture'}
  if($before.on -eq 'On'){
    $btn.GetCurrentPattern($toggle).Toggle()
    Start-Sleep -Milliseconds 400
  }
  $btn.GetCurrentPattern($toggle).Toggle()
  Start-Sleep -Milliseconds 1400
  $after=Read-Toggle
  if($case -ne 'reopen' -and (Get-FileHash $itemFile).Hash -ne $assets[0].fullsha){throw 'Downloaded model mismatch'}
 }finally{
  if($handle -ne [IntPtr]::Zero){$null=[OwnScreen]::Post($handle,16,0,0)}
  if(!$app.WaitForExit(13000)){$app.Kill();$app.WaitForExit()}
  $env:DROPSPACE_TEST_DATA_ROOT=$null
 }
 $saved=(Get-Content $settingsPath -Raw|ConvertFrom-Json).Lyrics
 $success=($after.on -eq 'On' -and $saved.AiTranslationEnabled -and $saved.AiModelId -eq $assets[$expected].modelId)
 if($case -eq 'missing'){$success=!$saved.AiTranslationEnabled -and !$after.page}
 $row=[ordered]@{scenario=$case;before=$before;after=$after;saved=$saved.AiModelId;enabled=$saved.AiTranslationEnabled;pass=$success;exit=$app.ExitCode}
 Write-Host ($row|ConvertTo-Json -Depth 5 -Compress)
 $out+=$row
 [IO.File]::WriteAllText("$PWD/receipts/download.json",($out|ConvertTo-Json -Depth 5))
}
if($Expect -eq 'fixed' -and @($out|Where-Object{!$_.pass -or $_.exit -ne 0}).Count){throw 'Inspect focused model status'}
