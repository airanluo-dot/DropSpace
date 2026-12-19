param([int]$Process,[long]$Handle,[string]$Fixture)
$ErrorActionPreference='Stop'
if($env:RUNNER_OS -ne 'Windows'-or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Hosted desktop required'}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class OwnClick {
 [StructLayout(LayoutKind.Sequential)]public struct Point {public int X,Y;}
 [DllImport("user32")]static extern bool SetCursorPos(int x,int y);
 [DllImport("user32")]static extern IntPtr WindowFromPoint(Point p);
 [DllImport("user32")]static extern int GetWindowThreadProcessId(IntPtr h,out int id);
 [DllImport("user32")]static extern void mouse_event(int flags,int dx,int dy,int data,IntPtr info);
 public static void Click(int pid,int x,int y,bool drag){
   int id;
   GetWindowThreadProcessId(WindowFromPoint(new Point{X=x,Y=y}),out id);
   if(pid!=id)throw new Exception("Foreign window");
   SetCursorPos(x,y);
   System.Threading.Thread.Sleep(70);
   mouse_event(2,0,0,0,IntPtr.Zero);
   try {
     System.Threading.Thread.Sleep(90);
     if(drag){SetCursorPos(x+18,y); System.Threading.Thread.Sleep(120);}
   }finally{mouse_event(4,0,0,0,IntPtr.Zero);}
 }
}
'@
$root=[Windows.Automation.AutomationElement]::FromHandle([IntPtr]$Handle)
if(!$root -or $root.Current.ProcessId -ne $Process){throw 'Missing requested window'}
$find=[Windows.Automation.TreeScope]::Descendants
function Get-Rows {
 $all=$root.FindAll($find,[Windows.Automation.Condition]::TrueCondition)
 foreach($el in $all){
    $info=$el.Current
    if($info.Name -and $info.Name -match '^(Jump to|Before the storm|We saw a bird|At the end of the road)'){
       [pscustomobject]@{key=$info.Name;box=$info.BoundingRectangle;off=$info.IsOffscreen;type=$info.ControlType.ProgrammaticName;ref=$el}
    }
 }
}
$evidence=[ordered]@{}
try{
 $items=@(Get-Rows)
 $evidence.before=$items|Select-Object key,off,type,@{N='pos';E={$_.box.ToString()}}
 if(!$items.Count){
    $evidence.info=$root.FindAll($find,[Windows.Automation.Condition]::TrueCondition)|ForEach-Object{($_.Current.AutomationId+' '+$_.Current.Name).Trim()}|Where-Object {$_}|Select-Object -First 36
 }
 $row=$items|Where-Object {$_.key -match 'Late night' -and !$_.off}|Select-Object -First 1
 if(!$row){throw 'Could not find a visible timed row'}
 $x=[int]($row.box.X+$row.box.Width/2)
 $y=[int]($row.box.Y+$row.box.Height/2)
 [OwnClick]::Click($Process,$x,$y,$true)
 Start-Sleep -Milliseconds 560
 if((Get-Content "$Fixture/transport/publisher.jsonl" -Raw) -match 'seekTo'){throw 'Drag sought the session'}
 [OwnClick]::Click($Process,$x,$y,$false)
 Start-Sleep -Milliseconds 1400
 $row=Get-Rows|Where-Object {$_.key -match 'Blue moon' -and !$_.off}|Select-Object -First 1
 $row.ref.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
 Start-Sleep -Milliseconds 1200
 $criterion=New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty,'MusicWindowTranslation')
 $toggle=$root.FindFirst($find,$criterion)
 if(!$toggle){throw 'Missing window translation action'}
 $switch=$toggle.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
 foreach($value in @($false,$true)){
   $switch.Toggle()
   Start-Sleep -Milliseconds 850
   $saved=(Get-Content "$Fixture/data/settings.json" -Raw|ConvertFrom-Json).Lyrics
   if($saved.ShowMusicWindowTranslation -ne $value -or $saved.SecondaryLyrics -ne $false -or $saved.AiTranslationEnabled -ne $false){throw 'Translation display state changed other preferences'}
 }
 $evidence.isolatedSwitches=$true
 $null=New-Item -Type File "$Fixture/transport/untimed"
 Start-Sleep -Seconds 3
 $items=@(Get-Rows)
 $evidence.after=$items|Select-Object key,off,type
 if(!@($items|Where-Object {$_.key -match 'Before the storm' -and $_.type -match 'Text'}).Count){throw 'Untimed lyrics were missing'}
 if(@($items|Where-Object {$_.key -match 'Jump to'}).Count){throw 'Untimed track retained seek actions'}
}finally{
 $json=$evidence|ConvertTo-Json -Depth 6
 $json|Out-File -Encoding utf8 "receipts/taps.json"
 $json
}
