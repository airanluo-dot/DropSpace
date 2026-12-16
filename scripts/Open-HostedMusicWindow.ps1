param([int]$Process,[long]$Main,[string]$Dest)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Isolated hosted desktop only'}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root=[Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Main)
if(!$root -or $root.Current.ProcessId -ne $Process){throw 'Fixture owner missing'}
$find=[Windows.Automation.TreeScope]::Descendants
$id=[Windows.Automation.AutomationElement]::AutomationIdProperty
$open=$root.FindFirst($find,(New-Object Windows.Automation.PropertyCondition($id,'MusicWindowOpen')))
if(!$open -or !$open.Current.IsEnabled){throw 'Music page action unavailable'}
$open.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
$clock=[Diagnostics.Stopwatch]::StartNew()
$mine=New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ProcessIdProperty,$Process)
do{
 Start-Sleep -Milliseconds 240
 $windows=[Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,$mine)
 foreach($w in $windows){
   $handle=$w.Current.NativeWindowHandle
   if($handle -eq $Main -or !$handle){continue}
   $lyrics=$w.FindFirst($find,(New-Object Windows.Automation.PropertyCondition($id,'MusicWindowLyricsContent')))
   if($lyrics -and !$lyrics.Current.IsOffscreen){
     [IO.File]::WriteAllText($Dest,$handle.ToString())
     exit 0
   }
 }
}while($clock.Elapsed.TotalSeconds -lt 22)
throw 'The independent music window did not display the lyrics viewport'
