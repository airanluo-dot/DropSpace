param([int]$AppId,[long]$MainWindow,[string]$Folder)
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows'){ throw 'Private fixture only' }
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
$root=[Windows.Automation.AutomationElement]::FromHandle([IntPtr]$MainWindow)
if(!$root -or $root.Current.ProcessId -ne $AppId){throw 'No fixture window'}
$all=[Windows.Automation.TreeScope]::Descendants
$expand=[Windows.Automation.ExpandCollapsePattern]::Pattern
$byName=[Windows.Automation.AutomationElement]::NameProperty
$id=[Windows.Automation.AutomationElement]::AutomationIdProperty
$header=$root.FindAll($all,(New-Object Windows.Automation.PropertyCondition($byName,'AI lyrics')))
$opened=$false
foreach($h in $header) {
    $p=$null
    if($h.Current.ProcessId -eq $AppId -and $h.TryGetCurrentPattern($expand,[ref]$p)){
        $p.Expand()
        $opened=$true
        break
    }
}
Start-Sleep -Milliseconds 650
$ctrl=$root.FindFirst($all,(New-Object Windows.Automation.PropertyCondition($id,'AiLyricsModel')))
if(!$ctrl -or $ctrl.Current.ProcessId -ne $AppId -or !$ctrl.Current.IsEnabled){throw "No selectable model control (expander $opened)"}
$ctrl.SetFocus()
Start-Sleep -Milliseconds 500
$details=@{expanded=$opened;resourceNotice=$false;admission=$false;paused=$false;small=$false}
foreach($label in $root.FindAll($all,(New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Text)))){
    if($label.Current.ProcessId -ne $AppId){continue}
    $text=$label.Current.Name
    if($text -like '*confirm enough available memory*'){$details.resourceNotice=$true}
    if($text -like '*13 GiB*'){$details.admission=$true}
    if($text -like '*three consecutive failures*'){$details.paused=$true}
}
$items=[Windows.Automation.SelectionPattern]::Pattern
$option=[Windows.Automation.SelectionItemPattern]::Pattern
$combo=$ctrl.GetCurrentPattern($expand)
$details | ConvertTo-Json | Set-Content "$Folder/choice.json" -Encoding UTF8
$label='Hy-MT2 1.8B Q8_0'
# ComboBoxItem automation may be virtualized while the flyout is being
# measured. Exercise the accessible keyboard path on this exact selector.
if($combo.Current.ExpandCollapseState -eq 'Expanded'){ $combo.Collapse() }
$focusDeadline=[Diagnostics.Stopwatch]::StartNew()
do{
    $ctrl.SetFocus()
    Start-Sleep -Milliseconds 200
    $focused=[Windows.Automation.AutomationElement]::FocusedElement
    $owned=$focused -and $focused.Current.ProcessId -eq $AppId -and $focused.Current.AutomationId -eq 'AiLyricsModel'
}while(!$owned -and $focusDeadline.Elapsed.TotalSeconds -lt 4)
if(!$owned){throw 'The verified fixture model selector did not own keyboard focus'}
[Windows.Forms.SendKeys]::SendWait('{HOME}')
Start-Sleep -Milliseconds 2400
$selected=$ctrl.GetCurrentPattern($items).Current.GetSelection()
$details.selected=($selected.Count -eq 1 -and $selected[0].Current.Name -eq $label)
$details.small=$details.selected
$details | ConvertTo-Json | Set-Content "$Folder/choice.json" -Encoding UTF8
if(!$details.selected){throw 'Selection did not advance'}
