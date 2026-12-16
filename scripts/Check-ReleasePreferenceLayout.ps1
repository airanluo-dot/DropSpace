param([Parameter(Mandatory)][string]$Candidate)
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Isolated hosted desktop only'}
. "$PSScriptRoot/HostedWindow.ps1"
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class OwnViewport{
 [StructLayout(LayoutKind.Sequential)]struct Point{public int X,Y;}
 [StructLayout(LayoutKind.Sequential)]struct Rect{public int L,T,R,B;}
 [DllImport("user32")]static extern IntPtr WindowFromPoint(Point p);
 [DllImport("user32")]static extern bool ClientToScreen(IntPtr h,ref Point pt);
 [DllImport("user32")]static extern bool GetClientRect(IntPtr h,out Rect r);
 [DllImport("user32")]static extern int GetWindowThreadProcessId(IntPtr h,out int id);
 [DllImport("user32")]public static extern IntPtr GetForegroundWindow();
 public static int[] Read(IntPtr h,int pid){
   Point p=new Point(); Rect r;
   if(!ClientToScreen(h,ref p)||!GetClientRect(h,out r))return null;
   int x=Math.Max(p.X,0), y=Math.Max(p.Y,0), w=Math.Min(p.X+r.R,1024)-x, b=Math.Min(p.Y+r.B,768)-y;
   if(w<300||b<160)return null;
   for(int i=x+25;i<x+w;i+=65)for(int j=y+60;j<y+b;j+=80){
     int owner; GetWindowThreadProcessId(WindowFromPoint(new Point{X=i,Y=j}),out owner);
     if(owner!=pid)return null;
   }
   return new[]{x+16,y+10,w-32,b-24};
 }
}
'@
$all=[Windows.Automation.TreeScope]::Descendants
$id=[Windows.Automation.AutomationElement]::AutomationIdProperty
$byName=[Windows.Automation.AutomationElement]::NameProperty
$expand=[Windows.Automation.ExpandCollapsePattern]::Pattern
$invoke=[Windows.Automation.InvokePattern]::Pattern
$details=@()
$dest="$PWD/receipts/layout"
$null=New-Item -ItemType Directory -Path $dest
function Find-Control($name){
    $root.FindFirst($all,(New-Object Windows.Automation.PropertyCondition($id,$name)))
}
function Wait-Control($name){
    $sw=[Diagnostics.Stopwatch]::StartNew()
    do{
       $element=Find-Control $name
       if($element -and $element.Current.ProcessId -eq $app.Id){return $element}
       Start-Sleep -Milliseconds 110
    }while($sw.Elapsed.TotalMilliseconds -lt 3800)
    throw "Missing $name"
}
function Expand-Section($name){
    $timer=[Diagnostics.Stopwatch]::StartNew()
    do{
      foreach($node in $root.FindAll($all,(New-Object Windows.Automation.PropertyCondition($byName,$name)))){
        $pattern=$null
        if($node.Current.ProcessId -eq $app.Id -and $node.TryGetCurrentPattern($expand,[ref]$pattern)){
          if($pattern.Current.ExpandCollapseState -ne 'Expanded'){$pattern.Expand()}
          return
        }
      }
      Start-Sleep -Milliseconds 110
    }while($timer.Elapsed.TotalMilliseconds -lt 4500)
    throw "Unavailable expander $name"
}
function Capture-View([string]$suffix){
    Start-Sleep -Milliseconds 580
    $area=[OwnViewport]::Read($window,$app.Id)
    if(!$area){throw 'Unverified window area'}
    $img=New-Object Drawing.Bitmap($area[2],$area[3])
    $g=[Drawing.Graphics]::FromImage($img)
    try{
        $g.CopyFromScreen($area[0],$area[1],0,0,$img.Size)
        $img.Save("$dest/$language-$suffix.png",[Drawing.Imaging.ImageFormat]::Png)
    }finally{$g.Dispose();$img.Dispose()}
}
function Scroll-End($element){
  $walker=[Windows.Automation.TreeWalker]::ControlViewWalker
  $item=$element
  for($n=0;$n -lt 22 -and $item;$n++){
     $s=$null
     if($item.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern,[ref]$s) -and $s.Current.VerticallyScrollable){
        $s.SetScrollPercent(-1,100)
        Start-Sleep -Milliseconds 230
        return
     }
     $item=$walker.GetParent($item)
  }
}
$i=0
foreach($language in 'en-US','zh-CN','zh-TW','ja-JP','ko-KR','de-DE','fr-FR','es-ES','pt-BR','ru-RU'){
  $i++
  $directory=Join-Path $env:RUNNER_TEMP ('settings-'+[guid]::NewGuid().ToString('N'))
  $null=New-Item -Type Directory -Path "$directory/data"
  $texts=@{}
  $res=[xml]([IO.File]::ReadAllText("$PWD/src/DropSpace.App/Strings/$language/Resources.resw"))
  foreach($field in $res.root.data){$texts[$field.name]=[string]$field.value}
  $source=1+($i%2)
  $theme=1+([Math]::Floor($i/2)%2)
  $settings=@{
    Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';Theme=[int]$theme;ClipboardPaused=$true
    CloseBehavior=1;CloseExplanationShown=$true;AutoCheckForUpdates=$false;EnableNearbySharing=$false;EnableDeviceHandoff=$false
    Lyrics=@{Enabled=$false;Mode=1;AiTranslationEnabled=$false;TranslationSource=$source;AiLyricsGpuAccelerationEnabled=$true}
    IslandAppearance=@{Resident=$false;MaterialStyle=0;CompactScale=1;ExpandedScale=1}
    IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
  }
  [IO.File]::WriteAllText("$directory/data/settings.json",($settings|ConvertTo-Json -Depth 7))
  $env:DROPSPACE_TEST_DATA_ROOT=$directory
  $app=Start-Process -PassThru -FilePath $Candidate -WorkingDirectory (Split-Path $Candidate) -ArgumentList @('--test-mode','--smoke-language',$language)
  $window=[IntPtr]::Zero
  $obs=[ordered]@{language=$language;source=$source;theme=$theme;pass=$false}
  try {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do{
       Start-Sleep -Milliseconds 300
       $window=[OwnScreen]::FindOwnedWindow($app.Id)
    }while ($window -eq [IntPtr]::Zero -and !$app.HasExited -and $clock.Elapsed.TotalSeconds -lt 35)
    if($window -eq [IntPtr]::Zero){throw 'No own window'}
    $null=[OwnScreen]::ShowWindowAsync($window,3)
    $null=[OwnScreen]::SetForegroundWindow($window)
    Start-Sleep -Milliseconds 950
    $root=[Windows.Automation.AutomationElement]::FromHandle($window)
    Expand-Section $texts.AiLyricsTitle
    $choice=Wait-Control 'TranslationSource'
    $add=Wait-Control 'TranslationAdd'
    Start-Sleep -Milliseconds 460
    Scroll-End $add
    $add.SetFocus()
    Start-Sleep -Milliseconds 280
    if($choice.Current.Name -ne $texts.TranslationSource -or $add.Current.Name -ne $texts.TranslationAdd){throw 'Label mismatch'}
    if($language -in 'zh-CN','en-US','de-DE','ru-RU'){Capture-View 'card'}
    $add.GetCurrentPattern($invoke).Invoke()
    $passId=if($source -eq 1){'TranslationOptionalKey'}else{'TranslationApiKey'}
    $key=Wait-Control $passId
    $obs.masked=$key.Current.IsPassword
    if(!$obs.masked){throw 'Unexpected password exposure'}
    foreach($name in 'TranslationService','TranslationAddress','TranslationProfileName','TranslationModelId','TranslationCheck','TranslationTest'){
       $element=Wait-Control $name
       if($element.Current.Name -ne $texts[$name] -or !$element.Current.IsEnabled){throw "Missing translated action $name"}
    }
    Capture-View 'draft'
    Expand-Section $texts.TranslationAdvanced
    Start-Sleep -Milliseconds 380
    $last=Wait-Control 'TranslationMaxTokens'
    $obs.containerFocusable=$last.Current.IsKeyboardFocusable
    $child=$last.FindFirst($all,(New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::ControlTypeProperty,[Windows.Automation.ControlType]::Edit)))
    $obs.textChild=!!$child
    Scroll-End $last
    if($child -and $child.Current.IsKeyboardFocusable){
       $child.SetFocus()
    }else{
       (Wait-Control 'TranslationTest').SetFocus()
       if([OwnViewport]::GetForegroundWindow() -ne $window){throw 'Cannot own keys'}
       for($k=0;$k -lt 15;$k++){
          [Windows.Forms.SendKeys]::SendWait('{TAB}')
          Start-Sleep -Milliseconds 75
          $focused=[Windows.Automation.AutomationElement]::FocusedElement
          if($focused.Current.ProcessId -ne $app.Id){throw 'Focus left fixture'}
          $parent=[Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($focused)
          if($focused.Current.AutomationId -eq 'TranslationMaxTokens' -or $parent.Current.AutomationId -eq 'TranslationMaxTokens'){break}
       }
    }
    Capture-View 'options'
    $obs.advancedVisible=!$last.Current.IsOffscreen
    $focused=[Windows.Automation.AutomationElement]::FocusedElement
    $obs.focusedControl=$focused.Current.AutomationId
    $obs.focusedParent=[Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($focused).Current.AutomationId
    $obs.lastBox=$last.Current.BoundingRectangle.ToString()
    $obs.lastFocused=$obs.focusedParent -eq 'TranslationMaxTokens' -or $obs.focusedControl -eq 'TranslationMaxTokens' -or ($child -and $child.Current.HasKeyboardFocus)
    if(!$obs.advancedVisible -or !$obs.lastFocused){throw 'Last numeric field not reachable by keyboard'}
    if([OwnViewport]::GetForegroundWindow() -eq $window){[Windows.Forms.SendKeys]::SendWait('{ESC}')}
    Start-Sleep -Milliseconds 540
    $obs.pass=$true
  }catch{
    $obs.line=$_.InvocationInfo.ScriptLineNumber
    $obs.error=$_.Exception.Message
    Write-Warning "$language $($obs.error)"
  }finally{
    if(!$app.HasExited){
      if($window -ne [IntPtr]::Zero){$null=[OwnScreen]::Post($window,16,0,0)}
      if(!$app.WaitForExit(10000)){$app.Kill();$app.WaitForExit()}
    }
    $obs.exit=$app.ExitCode
    $details+=@($obs)
    [IO.File]::WriteAllText("$PWD/receipts/preferences.json",($details|ConvertTo-Json -Depth 4))
    Write-Host "$language complete $($obs.pass), exit $($obs.exit)"
  }
}
if(@($details|Where-Object {!$_.pass -or $_.exit -ne 0}).Count){throw 'Inspect the release preference UI results'}
