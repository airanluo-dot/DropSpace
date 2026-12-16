param([Parameter(Mandatory)][string]$Bundle)
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable Windows host required'}
$ErrorActionPreference='Stop'
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TestUpgrade {
  delegate bool Visit(IntPtr w,IntPtr p);
  [DllImport("user32")]static extern bool EnumWindows(Visit fn,IntPtr p);
  [DllImport("user32")]static extern int GetWindowThreadProcessId(IntPtr w,out int id);
  [DllImport("user32")]static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32",EntryPoint="GetWindowLongPtrW")]static extern IntPtr Style(IntPtr w,int index);
  [DllImport("user32",EntryPoint="PostMessageW")]public static extern bool Post(IntPtr w,uint msg,IntPtr arg,IntPtr data);
  public static IntPtr Window(int process){
    IntPtr result=IntPtr.Zero;
    EnumWindows((w,p)=>{
      int id;GetWindowThreadProcessId(w,out id);
      if(id==process&&IsWindowVisible(w)&&(Style(w,-20).ToInt64()&0x80)==0){
        result=w;return false;
      }
      return true;
    },IntPtr.Zero);
    return result;
  }
}
'@
$work=Join-Path $env:RUNNER_TEMP ("DropSpace-real-upgrade-"+[guid]::NewGuid().ToString("N"))
$dest=Join-Path $work 'installed'
$root=Join-Path $work 'profile'
$env:DROPSPACE_TEST_DATA_ROOT=$root
$null=New-Item -ItemType Directory "$root/data","$root/data/QqMusic","$work/reference"
$sentinel=Join-Path $work 'reference/do-not-remove.txt'
Set-Content $sentinel "External source sentinel"
$expected=(Get-FileHash $sentinel).Hash
$legacy="$root/data/QqMusic/session.bin"
[IO.File]::WriteAllBytes($legacy,[byte[]]@(8,6,2,3))
$legacyHash=(Get-FileHash $legacy).Hash
$settings=@{
 Version=15; PrivacyChoicesCompleted=$true; StartWithWindows=$false; LaunchPage='Space'; ClipboardPaused=$false
 CaptureFiles=$true;CaptureImages=$false;CloseBehavior=1;CloseExplanationShown=$true;EnableDeviceHandoff=$false
 EnableCrossDeviceClipboard=$false;EnableNearbySharing=$false;EnableInternetSharing=$false;AutoCheckForUpdates=$false
 LyricsTranslationTarget=1;LyricsTranslationTargetExplicit=$true
 Lyrics=@{Enabled=$false; Mode=0; Provider=1; BackupProvider=3;SearchRemainingProviders=$false;DelayMilliseconds=-379;SecondaryLyrics=$true
   AiModelId='hy-mt2-7b-q8-plain-beta';AiTranslationEnabled=$true;AiLyricsGpuAccelerationEnabled=$true;AiLyricsGpuBackend=2;CacheMaximumBytes=450000000;FontSize=21}
 IslandAppearance=@{Resident=$false;MaterialStyle=0; CompactScale=1;ExpandedScale=1}
 IslandActivity=@{EnableMediaActivity=$false;ShowSpectrum=$false;ShowProgress=$true;ShowLyricsInCompact=$true}
}
$settings | ConvertTo-Json -Depth 5 | Set-Content "$root/data/settings.json" -Encoding utf8NoBOM
$summary=[ordered]@{}
$silent=@('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
function Run-Installer($exe,$flags) {
 $p=Start-Process -PassThru -FilePath $exe -ArgumentList $flags
 if(!$p.WaitForExit(130000)) {throw 'Installer timeout'}
 if ($p.ExitCode -ne 0) { throw "Installer failed $($p.ExitCode)" }
}
function Read-Store(){
 $answer=@'
import ctypes, sqlite3, pathlib, sys, json
db = sqlite3.connect(pathlib.Path(sys.argv[1]).as_uri()+'?mode=ro', uri=True)
ordinal = ctypes.windll.kernel32.CompareStringOrdinal
ordinal.argtypes = [ctypes.c_wchar_p, ctypes.c_int, ctypes.c_wchar_p, ctypes.c_int, ctypes.c_int]
def compare(a,b):
    res = ordinal(a, -1, b, -1, 1)
    if res == 0: raise OSError('CompareStringOrdinal failed')
    return res-2
db.create_collation('DROPSPACE_PATH',compare)
print(json.dumps(dict(
    schema=db.execute('pragma user_version').fetchone()[0],
    check=db.execute('pragma integrity_check').fetchone()[0],
    orphans=len(db.execute('pragma foreign_key_check').fetchall()),
    ids=[v[0] for v in db.execute('select hex(id) from items where title like ? order by id',('dropspacefixture7%',))],
    files=[v[0] for v in db.execute('select hex(item_id) from file_references where original_path = ? collate DROPSPACE_PATH order by item_id',(sys.argv[2].upper(),))]
)))
db.close()
'@ | python - "$root/data/dropspace.db" "$sentinel"
 if ($LASTEXITCODE -ne 0){throw 'Isolated DB read failed'}
 return $answer|ConvertFrom-Json
}
function Exercise-Installed([string]$build,[string]$setup,[string]$sha){
 Run-Installer $setup ($silent+@(('/DIR="{0}"' -f $dest),'/TASKS='))
 $exe="$dest/DropSpace.exe"
 $hash=(Get-FileHash $exe).Hash
 if($hash -ne $sha){throw "Wrong payload after $build"}
 $p=Start-Process -PassThru -FilePath $exe -WorkingDirectory $dest -ArgumentList @('--test-mode','--smoke-language','en-US')
 try{
  $timer=[Diagnostics.Stopwatch]::StartNew()
  do{
   $w=[TestUpgrade]::Window($p.Id)
   if($p.HasExited -or $timer.Elapsed.TotalSeconds -gt 55){throw 'No normal main window'}
   Start-Sleep -Milliseconds 150
  }while($w -eq 0 -or !(Test-Path "$root/data/dropspace.db"))
  Start-Sleep -Seconds 5
  if($build -eq 'beta4'){
    Set-Clipboard -Value ('dropspacefixture7-'+[guid]::NewGuid().ToString("N"))
    Start-Sleep -Seconds 3
    $env:TEST_SENTINEL=$sentinel
    powershell.exe -NoLogo -NoProfile -Sta -Command 'Add-Type -AssemblyName System.Windows.Forms; $paths=[Collections.Specialized.StringCollection]::new(); $null=$paths.Add($env:TEST_SENTINEL); [Windows.Forms.Clipboard]::SetFileDropList($paths)'
    if ($LASTEXITCODE -ne 0) { throw 'File clipboard fixture failed' }
    Start-Sleep -Seconds 4
  }
  $w=[TestUpgrade]::Window($p.Id)
  if($w -eq 0 -or ![TestUpgrade]::Post($w,16,0,0)){throw "No active main"}
  if(!$p.WaitForExit(40000)){throw "Exit timeout"}
  if($p.ExitCode -ne 0){throw 'Exit failed'}
 }finally{if(!$p.HasExited){$p.Kill($true);$p.WaitForExit()}}
 $database=Read-Store
 $saved=Get-Content "$root/data/settings.json" -Raw|ConvertFrom-Json
 $ai=[ordered]@{model=$saved.Lyrics.AiModelId;enabled=$saved.Lyrics.AiTranslationEnabled;gpu=$saved.Lyrics.AiLyricsGpuAccelerationEnabled;backend=$saved.Lyrics.AiLyricsGpuBackend;cache=$saved.Lyrics.CacheMaximumBytes;font=$saved.Lyrics.FontSize;language=$saved.LyricsTranslationTarget}
 $summary[$build]=[ordered]@{ai=$ai;hash=$hash; exit=$p.ExitCode;schema=$database.schema;check=$database.check;captured=$database.ids.Count;files=$database.files.Count;orphans=$database.orphans;title=$saved.LaunchPage;provider=$saved.Lyrics.Provider;backup=$saved.Lyrics.BackupProvider;delay=$saved.Lyrics.DelayMilliseconds;secondary=$saved.Lyrics.SecondaryLyrics}
 if($database.orphans -ne 0 -or $database.check -ne 'ok' -or $database.schema -ne 7 -or $saved.Lyrics.DelayMilliseconds -ne -379 -or $saved.Lyrics.Provider -ne 1 -or $saved.Lyrics.BackupProvider -ne 3 -or !$saved.Lyrics.SecondaryLyrics){throw "Incompatible storage in $build"}
 $expectedModel=if ($build -eq 'beta4'){'hy-mt2-7b-q8-plain-beta'}else{'hy-mt3-7b-q8-plain-beta'}
 if ($ai.model -ne $expectedModel -or !$ai.enabled -or !$ai.gpu -or $ai.backend -ne 2 -or $ai.cache -ne 450000000 -or $ai.font -ne 21 -or $ai.language -ne 1){ throw 'AI preferences changed' }
 return $database
}
$old="$work/DropSpaceSetup.exe"
curl.exe --fail --silent --show-error --location --retry 2 -o $old https://github.com/airanluo-dot/DropSpace/releases/download/v1.4.0-beta.4/DropSpaceSetup.exe
if($LASTEXITCODE -or (Get-FileHash $old).Hash -ne '3ba2a53968f739094005388c9b60b7b0e0333ddd420727bfda2f3dfb9ac04204'){throw 'Wrong Beta4 installer'}
try{
 $a=Exercise-Installed beta4 $old '9f82fd2aa4c1236fe6928fe2f7a23ee6c38b76916d7f0e19b18d275151765965'
 $b=Exercise-Installed beta5 "$Bundle/DropSpaceSetup.exe" (Get-FileHash "$Bundle/DropSpace.exe").Hash
 $summary.sameItem=$a.ids.Count -eq 1 -and $b.ids.Count -eq 1 -and $a.ids[0] -ceq $b.ids[0]
 $summary.sameFile=$a.files.Count -eq 1 -and $b.files.Count -eq 1 -and $a.files[0] -ceq $b.files[0]
 $summary.legacyUnchanged=(Get-FileHash $legacy).Hash -eq $legacyHash
 $summary.externalUnchanged=(Get-FileHash $sentinel).Hash -eq $expected
 if(!$summary.sameFile -or !$summary.sameItem -or !$summary.legacyUnchanged -or !$summary.externalUnchanged){throw "Upgrade verification failed"}
}finally{
 try{
   $uninstall="$dest/uninstall/unins000.exe"
   if(!(Test-Path $uninstall)){ $uninstall="$dest/unins000.exe" }
   if(Test-Path $uninstall) { Run-Installer $uninstall $silent }
   $summary.uninstalled=!(Test-Path "$dest/DropSpace.exe")
   $summary.dataSurvivedUninstall=(Test-Path "$root/data/dropspace.db") -and ((Get-FileHash $sentinel).Hash -eq $expected)
 }finally{
  $summary|ConvertTo-Json -Depth 5|Set-Content "$PWD/receipts/upgrade.json"
 }
}
if(!$summary.uninstalled -or !$summary.dataSurvivedUninstall){throw 'Incomplete uninstall or unexpected profile mutation'}
