# Run with Windows PowerShell on the disposable hosted runner.
param([int]$AppId,[long]$MainWindow,[string]$Folder)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {throw 'Use only on an isolated Windows runner.'}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class PointerFixture {
  [StructLayout(LayoutKind.Sequential)]public struct P {public int x,y;}
  [DllImport("user32")]static extern IntPtr WindowFromPoint(P pt);
  [DllImport("user32")]static extern int GetWindowThreadProcessId(IntPtr w,out int id);
  [DllImport("user32")]public static extern void mouse_event(uint flags,uint x,uint y,uint data,UIntPtr extra);
  [DllImport("user32")]public static extern bool SetProcessDPIAware();
  public static bool Owned(int pid,int px,int py) {
    int id;
    GetWindowThreadProcessId(WindowFromPoint(new P{x=px,y=py}),out id);
    return pid==id;
  }
}
'@
$null=[PointerFixture]::SetProcessDPIAware()
$window=[System.Windows.Automation.AutomationElement]::FromHandle([IntPtr]$MainWindow)
if (!$window -or $window.Current.ProcessId -ne $AppId) { throw "Real main window not foreground" }
$condition=New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, 'Playback position')
$slider=$window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
if (!$slider -or !$slider.Current.IsEnabled) { throw "Synthetic timeline unavailable" }
$area=$slider.Current.BoundingRectangle
$player=$slider.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
$state=$player.Current
if ($state.Minimum -ne 0 -or $state.Maximum -ne 282 -or $area.Width -lt 200 -or $area.Height -lt 10) {throw 'Unexpected transport'}
$y=[int]($area.Top+$area.Height/2)
function Move-Fixture([int]$x){
  if(![PointerFixture]::Owned($AppId,$x,$y)){ throw "Unexpected surface occluding fixture" }
  $screen=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  [PointerFixture]::mouse_event(0x8001, [uint32](65535*$x/($screen.Width-1)), [uint32](65535*$y/($screen.Height-1)), 0,[UIntPtr]::Zero)
}
$start=[int]($area.Left+11+($area.Width-22)*$player.Current.Value/282)
$end=[int]($area.Left+11+($area.Width-22)*120/282)
$before=$player.Current.Value
Write-Host "Fixture slider $area, position $before, x from $start to $end at y $y"
Move-Fixture $start
Start-Sleep -Milliseconds 120
$records=@()
$time=[DateTimeOffset]::UtcNow
try{
  [PointerFixture]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
  Start-Sleep -Milliseconds 120
  foreach ($i in 1..12){
    Move-Fixture ([int]($start+($end-$start)*$i/12))
    Start-Sleep -Milliseconds 55
    $x=[System.Windows.Forms.Cursor]::Position.X
    $records+=@([ordered]@{x=$x;buttons=[int][System.Windows.Forms.Control]::MouseButtons;value=$player.Current.Value})
    Write-Host "Move $i to $x yields $($player.Current.Value)"
    if($i -in 3,9) {
      $frame=[System.Drawing.Bitmap]::new(([int]$area.Width),([int]$area.Height))
      $g=[System.Drawing.Graphics]::FromImage($frame)
      try {
        $g.CopyFromScreen(([int]$area.Left),([int]$area.Top),0,0,$frame.Size)
        $frame.Save("$Folder/slider-$i.png",[System.Drawing.Imaging.ImageFormat]::Png)
      } finally {$g.Dispose();$frame.Dispose()}
    }
  }
} finally { [PointerFixture]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
$up=[DateTimeOffset]::UtcNow
Start-Sleep -Milliseconds 600
$first=$player.Current.Value
$seek=[DateTimeOffset]::UtcNow
Write-Host "First reported value $first"
$player.SetValue(45)
Start-Sleep -Milliseconds 660
$second=$player.Current.Value
@{ begin=$time.ToString('o');release=$up.ToString('o'); second=$seek.ToString('o'); before=$before; afterDrag=$first; afterSecond=$second; width=$area.Width; movements=$records }|ConvertTo-Json -Depth 5|Set-Content "$Folder/controls.json" -Encoding UTF8
