param([string] $Candidate, [string] $Baseline, [int] $Cycles = 10, [switch] $Reverse)
$ErrorActionPreference = 'Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows') {throw 'Use only on an isolated Windows runner.'}
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class MotionProbe {
  [StructLayout(LayoutKind.Sequential)]public struct Point { public int X,Y; }
  [StructLayout(LayoutKind.Sequential)]public struct Rectangle { public int Left,Top,Right,Bottom; }
  delegate bool Visit(IntPtr h,IntPtr p);
  [DllImport("user32")] static extern bool EnumWindows(Visit callback,IntPtr p);
  [DllImport("user32")] static extern int GetWindowThreadProcessId(IntPtr w,out uint id);
  [DllImport("user32")] static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32")] static extern IntPtr WindowFromPoint(Point p);
  [DllImport("user32")] static extern bool ClientToScreen(IntPtr w,ref Point p);
  [DllImport("user32")] static extern int GetWindowRgnBox(IntPtr w,out Rectangle r);
  [DllImport("dwmapi")] public static extern int DwmFlush();
  [DllImport("user32",EntryPoint="SystemParametersInfoW")] static extern bool SpiGet(int key,int unused,out int value,int flags);
  [DllImport("user32",EntryPoint="SystemParametersInfoW")] static extern bool SpiSet(int key,int unused,IntPtr value,int flags);
  public static int Effects(){
    int value;
    return SpiGet(0x1042,0,out value,0) ? value : -1;
  }
  public static bool Animations(bool value){return SpiSet(0x1043,0,(IntPtr)(value?1:0),2);}
  public static IntPtr Overlay(int id) {
    var result=IntPtr.Zero;
    EnumWindows((h,p)=> {
      uint process;
      GetWindowThreadProcessId(h,out process);
      if(process==id&&IsWindowVisible(h)){
        Rectangle r; int kind=GetWindowRgnBox(h,out r);
        if(kind>=2 && r.Right-r.Left==560 && r.Bottom-r.Top==340) {result=h;return false;}
      } return true;
    },IntPtr.Zero);
    return result;
  }
  [DllImport("user32",EntryPoint="GetWindowRgnBox",SetLastError=true)]
  static extern int ReadRegion(IntPtr window,out Rectangle rect);
  public static int[] Report(IntPtr window) {
    Rectangle r; int kind=ReadRegion(window,out r);
    int error=kind == 0 ? Marshal.GetLastWin32Error() : 0;
    int width=kind>=2 ? r.Right-r.Left : -1;
    int height=kind>=2 ? r.Bottom-r.Top : -1;
    int visible=IsWindowVisible(window)?1:0;
    Rectangle second; int kind2=ReadRegion(window,out second);
    int retry=kind2>=2 ? second.Right-second.Left : -1;
    return new int[]{kind,error,width,height,visible,kind2,retry};
  }
  // In the detached test harness only. Pixel readback can take several frames.
  public sealed class RegionSeries {
    readonly IntPtr window;
    readonly System.Diagnostics.Stopwatch elapsed=new System.Diagnostics.Stopwatch();
    readonly System.Collections.Generic.List<long[]> points=new System.Collections.Generic.List<long[]>();
    readonly System.Threading.Thread sampler;
    volatile bool stopped;
    public RegionSeries(IntPtr window){
        this.window=window;
        sampler=new System.Threading.Thread(Collect);
        sampler.IsBackground=true;
    }
    public void Begin(){elapsed.Start();sampler.Start();}
    public long[][] Finish(){
        stopped=true;
        if(!sampler.Join(2000))throw new Exception("Geometry sampler did not retire");
        return points.ToArray();
    }
    void Collect(){
        int previous=-2,previousHeight=-2;
        long last=-50000;
        while(!stopped&&elapsed.ElapsedMilliseconds<8000){
            long t=(long)(elapsed.Elapsed.TotalMilliseconds*1000);
            int[] r=MotionProbe.Report(window);
            if(r[2]!=previous||r[3]!=previousHeight||r[2]!=r[6]||t-last>=50000){
                points.Add(new long[]{t,r[2],r[3],r[0],r[1],r[4],r[6]});
                previous=r[2];previousHeight=r[3];last=t;
            }
            System.Threading.Thread.Sleep(2);
        }
    }
  }
  public static int[] Bounds(IntPtr w) {
    Rectangle r; if(GetWindowRgnBox(w,out r)<2)throw new Exception("Not visible");
    Point p=new Point{X=r.Left,Y=r.Top};
    if(!ClientToScreen(w,ref p))throw new Exception("No origin");
    return new int[]{p.X,p.Y,r.Right-r.Left,r.Bottom-r.Top};
  }
  public static bool Owns(int id,int x,int y){
    uint owner; GetWindowThreadProcessId(WindowFromPoint(new Point{X=x,Y=y}),out owner);return owner==id;
  }
  public static int[] Width(byte[] b) {
    int n=b.Length/4, left=n, right=0;
    for(int i=0;i<n;i++){
      int p=i*4;
      if(Math.Abs(b[p]-b[0])+Math.Abs(b[p+1]-b[1])+Math.Abs(b[p+2]-b[2])<55) continue;
      if(i<left)left=i;
      right=i;
    }
    return new int[]{left,right,right-left+1,b[2],b[1],b[0]};
  }
}
'@
function Wait-Receipt([string]$path, $process, [int]$seconds=50) {
 $sw=[Diagnostics.Stopwatch]::StartNew()
 while ($true) {
  if (Test-Path $path) {
   try {
    $reader=[IO.File]::Open($path,'Open','Read','None')
    try { if($reader.Length -gt 0) {break} } finally {$reader.Dispose()}
   } catch [IO.IOException] { }
  }
  if($process.HasExited -or $sw.Elapsed.TotalSeconds -gt $seconds) { throw "Missing $([IO.Path]::GetFileName($path)) after $($sw.Elapsed.TotalSeconds)" }
  [System.Windows.Forms.Application]::DoEvents()
  Start-Sleep -Milliseconds 40
 }
}
function Send-InputCommand($run,$command,$result) {
 $deadline=[Diagnostics.Stopwatch]::StartNew()
 while ($true) {
   try { [IO.File]::Delete($result); break }
   catch [IO.IOException] {
     if ($deadline.Elapsed.TotalSeconds -gt 3) { throw }
     Start-Sleep -Milliseconds 16
   }
 }
 [IO.File]::WriteAllText("$run/control.tmp",(@{name=$command}|ConvertTo-Json -Compress))
 [IO.File]::Move("$run/control.tmp","$run/control.json")
}
function Close-LocalCheck($p,$run) {
 if(Test-Path $run){Set-Content "$run/finish.txt" 'verified'}
 if(!$p.WaitForExit(21000)){ $p.Kill($true); $p.WaitForExit() }
 Write-Host "Exit $($p.ExitCode)"
}
function Measure-Acrylic($exe,$name) {
 $run="$PWD/.local/acrylic-$name"
 $receipt="$run/state.json"
 $dest="$PWD/receipts/$name"
 $null= New-Item -Type Directory $dest
 $seed="$PWD/.local/$name.json"
 @{ IslandAppearance = @{ MaterialStyle=0; Resident=$true; CompactScale=1;ExpandedScale=1;IdleDisplay=1 } } | ConvertTo-Json -Depth 6 | Set-Content $seed -Encoding utf8NoBOM
 $p=Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -ArgumentList @('--liquid-glass-check',$run,'--liquid-glass-settings',$seed) -PassThru
 $form=$null; $bitmap=$null; $g=$null
 try{
  Wait-Receipt "$run/ready.txt" $p
  Copy-Item $receipt "$dest/initial.json"
  $w=[MotionProbe]::Overlay($p.Id)
  if(!$w){throw "No 560x340 fixture window"}
  $initial=[MotionProbe]::Bounds($w)
  $form=[System.Windows.Forms.Form]::new()
  $form.FormBorderStyle='None'; $form.StartPosition='Manual';$form.Bounds=[System.Drawing.Rectangle]::new($initial[0]-32,$initial[1],624,360)
  $form.BackColor=[System.Drawing.Color]::FromArgb(53,201,153)
  $form.ShowInTaskbar=$false; $form.Show(); [System.Windows.Forms.Application]::DoEvents()
  Send-InputCommand $run compact $receipt
  Wait-Receipt $receipt $p
  Copy-Item $receipt "$dest/compact.json"
  $small=[MotionProbe]::Bounds($w)
  $x=$initial[0]-24; $y=$small[1]+[int]($small[3]/2)
  $bitmap=[Drawing.Bitmap]::new(608,1,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $g=[Drawing.Graphics]::FromImage($bitmap)
  $rect=[Drawing.Rectangle]::new(0,0,608,1)
  $buf=[byte[]]::new(608*4)
  $samples=[Collections.Generic.List[object]]::new()
  $regions=[Collections.Generic.List[object]]::new()
  for($cycle=0; $cycle -lt $Cycles; $cycle++){
    Send-InputCommand $run expand $receipt
    Wait-Receipt $receipt $p
    if(![MotionProbe]::Owns($p.Id,($x+304),$y)){throw "Backdrop obscures overlay"}
    $series=[MotionProbe+RegionSeries]::new($w)
    $series.Begin()
    try {
    Send-InputCommand $run compact $receipt
    $sw=[Diagnostics.Stopwatch]::StartNew()
    do{
      [System.Windows.Forms.Application]::DoEvents()
      $null=[MotionProbe]::DwmFlush()
      $prior=[MotionProbe]::Report($w)
      $g.CopyFromScreen($x,$y,0,0,$bitmap.Size)
      $b=$bitmap.LockBits($rect,'ReadOnly',$bitmap.PixelFormat)
      try{[Runtime.InteropServices.Marshal]::Copy($b.Scan0,$buf,0,$buf.Length)}finally{$bitmap.UnlockBits($b)}
      $line=[MotionProbe]::Width($buf)
      $native=[MotionProbe]::Report($w)
      $samples.Add(@($cycle,[math]::Round($sw.Elapsed.TotalMilliseconds,2),$native[2],$line[2],$line[0],$line[1],$line[3],$line[4],$line[5],$native[0],$native[1],$native[3],$native[4],$native[5],$native[6],$prior[0],$prior[1],$prior[2],$prior[6]))
      if($sw.Elapsed.TotalSeconds -gt 7) {throw 'No contraction acknowledgement'}
    }while(!(Test-Path $receipt))
    # File creation precedes the completion of the app's write.
    Wait-Receipt $receipt $p
    }finally{
      $regions.Add(@{cycle=$cycle;points=$series.Finish()})
    }
  }
  @{columns='us width height kind error visible retryWidth';series=$regions}|ConvertTo-Json -Depth 8 -Compress|Set-Content "$dest/region-samples.json"
  $report=@{ wide=$initial;small=$small;columns='cycle ms regionWidth observedWidth left right r g b kind error height visible retryKind retryWidth priorKind priorError priorWidth priorRetryWidth';samples=$samples }
  $report | ConvertTo-Json -Depth 6 -Compress | Set-Content "$dest/widths.json"
  Write-Host "$name $($samples.Count) samples"
 }finally{
   if($g){$g.Dispose()};if($bitmap){$bitmap.Dispose()};if($form){$form.Dispose()}
   Close-LocalCheck $p $run
   if(Test-Path "$run/phases.txt"){Copy-Item "$run/phases.txt" "$dest/phases.txt"}
 }
}
function Measure-Search($exe,$name) {
 $run="$PWD/.local/search-$name"
 $dest="$PWD/receipts/$name"
 $null=New-Item -Type Directory -Force $dest
 $p=Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -ArgumentList @('--music-window-check',$run,'--music-check-focus','beta2-ui') -PassThru
 try {
  Wait-Receipt "$run/ready.txt" $p
  $result="$run/command-result.json"
  Send-InputCommand $run island-music $result
  Wait-Receipt $result $p
  $w=[MotionProbe]::Overlay($p.Id)
  if(!$w){throw 'No visible search test overlay'}
  $initial=[MotionProbe]::Bounds($w)
  $x=$initial[0]+10; $y=$initial[1]+6
  foreach ($mode in 'cold','warm') {
  if ($mode -eq 'warm') {
    Send-InputCommand $run island-hide $result
    Wait-Receipt $result $p
    Send-InputCommand $run island-music $result
    Wait-Receipt $result $p
  }
  $frames=[Collections.Generic.List[object]]::new()
  Send-InputCommand $run retrieval $result
  $sw=[Diagnostics.Stopwatch]::StartNew()
  do{
   $null=[MotionProbe]::DwmFlush()
   if(![MotionProbe]::Owns($p.Id,($x+250),($y+170))){throw "Search screen not owned by diagnostic"}
   $image=[Drawing.Bitmap]::new(540,328)
   $g=[Drawing.Graphics]::FromImage($image)
   try{$g.CopyFromScreen($x,$y,0,0,$image.Size)}finally{$g.Dispose()}
   $frames.Add(@($sw.ElapsedMilliseconds,$image))
   if($frames.Count -gt 85){break}
  }while($sw.ElapsedMilliseconds -lt 970)
  foreach($f in $frames){$f[1].Save(("$dest/$mode-{0:d4}.png" -f $f[0]),[Drawing.Imaging.ImageFormat]::Png); $f[1].Dispose()}
  Wait-Receipt $result $p
  Copy-Item $result "$dest/$mode.json"
  }
  Send-InputCommand $run beta2-performance $result
  Wait-Receipt $result $p 55
  Copy-Item "$run/beta2-performance/receipt.json" "$dest/perf.json"
 } finally { Close-LocalCheck $p $run }
}
$original=[MotionProbe]::Effects()
try {
if($original -eq 0) { [MotionProbe]::Animations($true) }
Write-Host "Transient runner animation setting $original -> $([MotionProbe]::Effects())"
$order=@(@('b4',$Baseline),@('b5',$Candidate))
if($Reverse){[array]::Reverse($order)}
foreach ($item in $order) {
 foreach ($probe in 'Measure-Acrylic','Measure-Search') {
   try { & $probe $item[1] $item[0] } catch {Write-Warning "$($item[0]) $probe $_ at $($_.InvocationInfo.ScriptLineNumber)"}
 }
}
 } finally {
 if($original -eq 0){[MotionProbe]::Animations($false)}
 }
