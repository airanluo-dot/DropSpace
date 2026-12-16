param([Parameter(Mandatory)][string]$Candidate)
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') { throw 'Hosted disposable machine required' }
$ErrorActionPreference='Stop'
$target="$PWD/receipts/smtc"
$null=New-Item -ItemType Directory $target
$profile=Join-Path ([IO.Path]::GetTempPath()) ('DropSpace-manual-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory "$profile/data","$profile/songs"
$settings=@{
  Version=15;PrivacyChoicesCompleted=$true;StartWithWindows=$false;LaunchPage='Music';ClipboardPaused=$true;CaptureFiles=$false;CaptureImages=$false
  CloseBehavior=1;CloseExplanationShown=$true;EnableDeviceHandoff=$false;EnableCrossDeviceClipboard=$false;EnableNearbySharing=$false;EnableInternetSharing=$false
  AutoCheckForUpdates=$false;Lyrics=@{Enabled=$true;Mode=1;LocalLrcDirectory=("$profile/songs");SearchRemainingProviders=$false;AiTranslationEnabled=$false}
  IslandAppearance=@{Resident=$true;MaterialStyle=0;CompactScale=1;ExpandedScale=1}
  IslandActivity=@{EnableMediaActivity=$true;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
}
$settings | ConvertTo-Json -Depth 6 | Set-Content "$profile/data/settings.json" -Encoding utf8NoBOM
foreach ($song in 'A','B') {
  $body=@("[ti:Transport $song]",'[ar:Frozen Fixture]','[al:QA Session]')
  foreach ($i in 0..281) {$body+=("[{0:d2}:{1:d2}.00]Fixture {2} cue {3:d3}" -f [int][math]::Floor($i/60),($i%60),$song,$i)}
  [IO.File]::WriteAllLines("$profile/songs/Transport $song.lrc",[string[]]$body)
}
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class OwnScreen {
  [StructLayout(LayoutKind.Sequential)]public struct Point {public int X,Y;}
  [StructLayout(LayoutKind.Sequential)]public struct Rect {public int L,T,R,B;}
  [DllImport("user32")]static extern bool GetClientRect(IntPtr h,out Rect r);
  [DllImport("user32")]static extern bool ClientToScreen(IntPtr h,ref Point p);
  [DllImport("user32")]static extern IntPtr WindowFromPoint(Point p);
  [DllImport("user32")]static extern int GetWindowThreadProcessId(IntPtr h,out int id);
  [DllImport("user32")]public static extern bool IsIconic(IntPtr h);
  [DllImport("user32")]public static extern bool ShowWindowAsync(IntPtr h,int mode);
  delegate bool Loop(IntPtr w,IntPtr p);
  [DllImport("user32")]static extern bool EnumWindows(Loop fn,IntPtr p);
  [DllImport("user32")]static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32")]static extern int GetWindowRgnBox(IntPtr w,out Rect area);
  [DllImport("user32",EntryPoint="GetWindowLongPtrW")]static extern IntPtr Style(IntPtr w,int index);
  [DllImport("user32")]public static extern bool SetForegroundWindow(IntPtr w);
  [DllImport("user32",EntryPoint="PostMessageW")]public static extern bool Post(IntPtr w,uint msg,IntPtr arg,IntPtr data);
  public static IntPtr Main(int pid) {
    IntPtr selected=IntPtr.Zero; long largest=0;
    EnumWindows((w,p)=>{
      int id;
      GetWindowThreadProcessId(w,out id); if(id!=pid||!IsWindowVisible(w))return true;
      Rect b,region; if(!GetClientRect(w,out b))return true;
      long style=Style(w,-20).ToInt64();
      int kind=GetWindowRgnBox(w,out region);
      Console.WriteLine("Test process window {0}x{1} style {2:x} region {3}",b.R,b.B,style,kind);
      long size=(long)b.R*b.B;
      if ((style&0x80)==0 && b.R>550 && b.B>400 && size>largest){largest=size;selected=w;}
      return true;
    },IntPtr.Zero);
    return selected;
  }
  public static int[] Read(IntPtr h,int pid){
    Point p=new Point();
    Rect rect;
    if(!ClientToScreen(h,ref p)||!GetClientRect(h,out rect))return null;
    int width=Math.Min(1024,p.X+rect.R)-Math.Max(p.X,0);
    int height=Math.Min(768,p.Y+rect.B)-Math.Max(p.Y,0);
    p.X=Math.Max(0,p.X);p.Y=Math.Max(0,p.Y);
    if(width<200||height<120)return null;
    int id;
    foreach(var x in new int[]{p.X+50,p.X+width/2,p.X+width-50})
    foreach(var y in new int[]{p.Y+80,p.Y+height/2,p.Y+height-88}){
      GetWindowThreadProcessId(WindowFromPoint(new Point{X=x,Y=y}),out id);if(pid!=id)return null;
    }
    return new int[]{p.X+40,p.Y+72,width-80,height-156};
  }
}
'@
$publisher=Start-Process -PassThru -FilePath "$PWD/.local/player/HostedSession.exe" -ArgumentList @($target)
$app=$null
$trace="$profile/session.jsonl"
try {
  $clock=[Diagnostics.Stopwatch]::StartNew()
  while(!(Test-Path "$target/ready.txt")){
    if($publisher.HasExited -or $clock.Elapsed.TotalSeconds -gt 25){ throw 'SMTC manual publication is not available' }
    Start-Sleep -Milliseconds 100
  }
  $env:DROPSPACE_TEST_DATA_ROOT=$profile
  $env:DROPSPACE_LYRICS_TRACE=$trace
  $app=Start-Process -PassThru -FilePath $Candidate -WorkingDirectory (Split-Path $Candidate) -ArgumentList @('--test-mode','--smoke-language','en-US')
  $clock.Restart()
  while(!(Test-Path $trace) -or !(Select-String -Path $trace -Pattern '"request":"playback"' -Quiet)){
    if($app.HasExited -or $clock.Elapsed.TotalSeconds -gt 35){throw 'No startup trace'}
    Start-Sleep -Milliseconds 200
  }
  Start-Sleep -Seconds 4
  $app.Refresh()
  $handle=[OwnScreen]::Main($app.Id)
  Write-Host "Visible main window $($handle -ne 0), matches Process $($handle -eq $app.MainWindowHandle)"
  if($handle){ $null=[OwnScreen]::ShowWindowAsync($handle,3);$null=[OwnScreen]::SetForegroundWindow($handle) }
  $actual=Get-Content "$profile/data/settings.json" -Raw | ConvertFrom-Json
  Write-Host "Startup page $($actual.LaunchPage) close $($actual.CloseBehavior) activity $($actual.IslandActivity.EnableMediaActivity)"
  Start-Sleep -Milliseconds 500
  Set-Content "$target/start.txt" 'Begin'
  $clock.Restart()
  $minimized=$false; $restored=$false;$sampleIndex=0;$dragged=$false
  $times=@(1800,4700,7650,8450,9610,10400,11600,13900,19900,21400,22400,23300)
  while(!$publisher.HasExited -and !$app.HasExited -and $clock.Elapsed.TotalSeconds -lt 40) {
    if (!$minimized -and (Test-Path "$target/minimize.txt")){
      $minimized=$true
      if($handle){$null=[OwnScreen]::ShowWindowAsync($handle,6)}
    }
    if (!$restored -and (Test-Path "$target/restore.txt")){
      $restored=$true
      $wasIconic=[OwnScreen]::IsIconic($handle)
      Write-Host "Observed minimized before restore: $wasIconic"
      if($handle){
        $null=[OwnScreen]::ShowWindowAsync($handle,3)
        $null=[OwnScreen]::SetForegroundWindow($handle)
      }
    }
    if (!$dragged -and (Test-Path "$target/seek.txt")){
      $dragged=$true
      powershell.exe -NoProfile -File ./scripts/Use-HostedSlider.ps1 -AppId $app.Id -MainWindow $handle.ToInt64() -Folder $target
      if($LASTEXITCODE) { throw 'Interactive fixture slider operation' }
    }
    if($sampleIndex -lt $times.Count -and $clock.ElapsedMilliseconds -ge $times[$sampleIndex]){
      $sampleIndex++
      $area=[OwnScreen]::Read($handle,$app.Id)
      if(!$area){Write-Host "Occluded fixture at index $sampleIndex minimized $([OwnScreen]::IsIconic($handle))"}
      if($area){
        $pic=[Drawing.Bitmap]::new($area[2],$area[3])
        $g=[Drawing.Graphics]::FromImage($pic)
        try {
          $stamp=[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
          $g.CopyFromScreen($area[0],$area[1],0,0,$pic.Size)
          $pic.Save("$target/cue-$stamp.png",[Drawing.Imaging.ImageFormat]::Png)
        } finally {$g.Dispose();$pic.Dispose()}
      }
    }
    Start-Sleep -Milliseconds 33
  }
  if($app.HasExited -or !$publisher.HasExited -or $publisher.ExitCode -ne 0){throw 'The publisher or player exited early'}
  Start-Sleep -Milliseconds 400
} finally {
  if ($app -and !$app.HasExited) {
    if($handle){$null=[OwnScreen]::Post($handle,16,0,0)}else{$null=$app.CloseMainWindow()}
    if(!$app.WaitForExit(26000)) {Write-Warning "Closing disposable test process"; $app.Kill($true);$app.WaitForExit()}
    Write-Host "Closed test-mode app $($app.ExitCode)"
  }
  if(!$publisher.HasExited){$publisher.Kill($true); $publisher.WaitForExit()}
  if(Test-Path $trace){
    $rows=Get-Content $trace | Where-Object {$_ -like '*"request":"playback"*'}
    $rows | Set-Content "$target/playback.jsonl"
    if ($rows.Count -gt 0) { ./scripts/Measure-LyricsTrace.ps1 -Path $trace | Set-Content "$target/timing.json" }
  }
}
