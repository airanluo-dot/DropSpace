param([int]$Owner,[long]$Main,[long]$Window,[string]$Folder)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true'-or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable desktop required'}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$nodes=@{}
$tracker=[Diagnostics.Stopwatch]::StartNew()
function Read-Slider([long]$Handle,[string]$Which) {
 if(!$nodes[$Which]){
   $root=[Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Handle)
   if(!$root -or $root.Current.ProcessId -ne $Owner){throw 'Unexpected owner'}
   $key=[Windows.Automation.AutomationElement]::NameProperty
   $value='Playback position'
   if($Which -eq 'window'){
     $key=[Windows.Automation.AutomationElement]::AutomationIdProperty
     $value='MusicWindowSeek'
   }
   $control=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,(New-Object Windows.Automation.PropertyCondition($key,$value)))
   if(!$control){return}
   $nodes[$Which]=$control.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
 }
 $before=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
 $p=$nodes[$Which].Current
 $position=$p.Value
 $duration=$p.Maximum
 $after=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
 [IO.File]::AppendAllText("$Folder/sliders.jsonl",((@{owner=$Which;before=$before;after=$after;position=$position;duration=$duration}|ConvertTo-Json -Compress)+[Environment]::NewLine))
}
$errors=0
while(!(Test-Path "$Folder/finish-monitor") -and $tracker.Elapsed.TotalMinutes -lt 14){
 foreach($which in @('main','window')){
    $h=if($which -eq 'main'){$Main}else{$Window}
    try{ Read-Slider $h $which }catch{
       if($errors -lt 5){Write-Host "Observer error $which $($_.Exception.GetType().Name)"}
       $errors++;$nodes[$which]=$null
    }
 }
 Start-Sleep -Milliseconds 215
}
Write-Host "Slider observation errors $errors"
