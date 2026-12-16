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
foreach($case in @('small','large','large-only','small-only','both','missing','added-late')){
 $homeDir=Join-Path $env:RUNNER_TEMP ('verify-model-'+[guid]::NewGuid().ToString('N'))
 $modelsPath="$homeDir/AiLyrics/Models"
 $null=New-Item -Type Directory "$homeDir/data",$modelsPath
 function Add-OwnedModel([int]$n){
    $dst=Join-Path $modelsPath ($assets[$n].fullsha+'.gguf')
    $null=New-Item -ItemType HardLink -Path $dst -Target "$env:RUNNER_TEMP/ds-official-$n.gguf"
 }
 if($case -in 'small','small-only','both'){Add-OwnedModel 0}
 if($case -in 'large','large-only','both'){Add-OwnedModel 1}
 $slot=[int]($case -in 'large','small-only','both')
 $expected=[int]($case -in 'large','large-only','both')
 $settings=@{
   Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;
   CloseBehavior=1;CloseExplanationShown=$true;AutoCheckForUpdates=$false;EnableDeviceHandoff=$false;EnableNearbySharing=$false;
   IslandAppearance=@{Resident=$false};IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false}
   Lyrics=@{Enabled=$true;Mode=1;AiTranslationEnabled=$false;AiModelId=$assets[$slot].modelId;AiLyricsGpuAccelerationEnabled=$false;TranslationSource=0}
 }
 $settingsPath="$homeDir/data/settings.json"
 [IO.File]::WriteAllText($settingsPath,($settings|ConvertTo-Json -Depth 5))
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
  $btn=Get-Action 'AiLyricsEnabled';$btn.SetFocus()
  $before=Read-Toggle
  if($case -eq 'added-late'){Add-OwnedModel 0}
  if($btn.Current.ProcessId -ne $app.Id){throw 'Not the fixture'}
  $btn.GetCurrentPattern($toggle).Toggle()
  Start-Sleep -Milliseconds 1400
  $after=Read-Toggle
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
 [IO.File]::WriteAllText("$PWD/receipts/toggle.json",($out|ConvertTo-Json -Depth 5))
}
if($Expect -eq 'fixed' -and @($out|Where-Object{!$_.pass -or $_.exit -ne 0}).Count){throw 'Inspect focused model status'}
