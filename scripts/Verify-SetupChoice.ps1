param([string]$File)
$ErrorActionPreference='Stop'
if($env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable Windows VM only'}
$dest="$env:RUNNER_TEMP/DropSpace-Setup-$([guid]::NewGuid().ToString('N'))"
$root=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'DropSpace'
if(Test-Path $root){throw 'Unexpected profile'}
$null=New-Item -ItemType Directory "$root/data"
[IO.File]::WriteAllText("$root/data/marker.txt","keep")
function Install-Silent([string[]]$Params){
 $job=Start-Process -FilePath $File -PassThru -ArgumentList (@('/LANG=english','/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="{0}"' -f $dest))+$Params)
 if(!$job.WaitForExit(70000)-or $job.ExitCode){throw "Install failed $($job.ExitCode)"}
 if(!(Test-Path "$dest/DropSpace.exe") -or !(Test-Path "$root/data/marker.txt")){throw 'Missing payload or user data'}
}
$deep=$env:DROPSPACE_QA_DEEP -eq 'yes'
if($deep) {
    $oldInstaller="$PWD/.local/previous/DropSpaceSetup.exe"
    $currentInstaller=$File
    $File=$oldInstaller
    Install-Silent @('/TASKS=')
    if ((Get-ItemProperty 'HKCU:\Software\DropSpace\Install').VersionCode -ne 104000007) {throw 'Old Setup did not install'}
    $File=$currentInstaller
    [IO.File]::WriteAllText("$root/data/from-public-beta7.txt","keep")
    $null=New-Item -ItemType Directory "$root/future"
    [IO.File]::WriteAllText("$root/future/data.bin","unknown")
}
Install-Silent @('/TASKS=cleaninstall')
Install-Silent @('/TASKS=cleaninstall','/UPDATE')
@{safe=$true}|ConvertTo-Json|Set-Content receipts/silent.json
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;
public static class UserWizard {
  delegate bool Visit(IntPtr w,IntPtr p);
  [DllImport("user32")]static extern bool EnumWindows(Visit fn,IntPtr p);
  [DllImport("user32")]static extern bool EnumChildWindows(IntPtr parent,Visit fn,IntPtr p);
  [DllImport("user32")]static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32")]static extern int GetWindowThreadProcessId(IntPtr w,out int id);
  [DllImport("user32",CharSet=CharSet.Unicode)]static extern int GetClassName(IntPtr w,StringBuilder name,int n);
  [DllImport("user32",CharSet=CharSet.Unicode)]static extern int GetWindowText(IntPtr w,StringBuilder text,int n);
  [DllImport("user32",EntryPoint="PostMessageW")]public static extern bool Post(IntPtr w,uint msg,int a,int b);
  [DllImport("user32",EntryPoint="SendMessageW")]public static extern int Send(IntPtr w,uint msg,int a,int b);
  [DllImport("user32")]public static extern int GetDlgCtrlID(IntPtr w);
  [DllImport("user32")]public static extern bool SetForegroundWindow(IntPtr w);
  [DllImport("user32")]static extern IntPtr GetForegroundWindow();
  [DllImport("user32")]static extern bool GetWindowRect(IntPtr w,out Box b);
  [StructLayout(LayoutKind.Sequential)]struct Box{public int l,t,r,b;}
  public static int[] Rect(IntPtr w){
    Box b;
    if (GetForegroundWindow()!=w || !GetWindowRect(w,out b)||b.l<0||b.t<0||b.r>1024||b.b>768)return null;
    return new[]{b.l,b.t,b.r-b.l,b.b-b.t};
  }
  public static string Kind(IntPtr w){var b=new StringBuilder(80);GetClassName(w,b,80);return b.ToString();}
  public static string Caption(IntPtr w){var b=new StringBuilder(512);GetWindowText(w,b,512);return b.ToString().Replace("&","");}
  public static int Pid(IntPtr w){int id;GetWindowThreadProcessId(w,out id);return id;}
  public static IntPtr[] Visible(IntPtr owner,int pid){
    var r=new List<IntPtr>();
    Visit f=(w,a)=>{ if(IsWindowVisible(w)&&(pid==0||Pid(w)==pid))r.Add(w);return true;};
    if(owner==IntPtr.Zero)EnumWindows(f,IntPtr.Zero);else EnumChildWindows(owner,f,IntPtr.Zero);
    return r.ToArray();
  }
}
'@
function Wiz-Children([IntPtr]$Parent){ [UserWizard]::Visible($Parent,$script:owner) }
function Wiz-Button([IntPtr]$Form,[string]$regex){
 foreach($element in (Wiz-Children $Form)){
   if([UserWizard]::Kind($element) -match 'Button$' -and [UserWizard]::Caption($element) -match $regex){return $element}
 }
 return [IntPtr]::Zero
}
function Wiz-Image([IntPtr]$Form,[string]$Tag){
 $null=[UserWizard]::SetForegroundWindow($Form)
 Start-Sleep -Milliseconds 260
 $area=[UserWizard]::Rect($Form)
 if(!$area){return}
 $pic=[Drawing.Bitmap]::new($area[2],$area[3])
 $g=[Drawing.Graphics]::FromImage($pic)
 try{
  $g.CopyFromScreen($area[0],$area[1],0,0,$pic.Size)
  $pic.Save("$PWD/receipts/$Tag.png",[Drawing.Imaging.ImageFormat]::Png)
 }finally{$g.Dispose();$pic.Dispose()}
}
function Wiz-Click([IntPtr]$Element){
 if($Element -eq [IntPtr]::Zero -or [UserWizard]::Pid($Element) -ne $script:owner){throw 'Unexpected test control'}
 $null=[UserWizard]::Post($Element,245,0,0)
 Start-Sleep -Milliseconds 300
}
function Wiz-Start([string]$Tag,[string[]]$Params){
 $script:job=Start-Process -FilePath $File -PassThru -ArgumentList (@('/LANG=english','/NORESTART',('/DIR="{0}"' -f $dest),("/LOG=`"$work/$Tag.log`""))+$Params)
 $script:owner=0
 $script:form=[IntPtr]::Zero
 for($n=0;$n -lt 110;$n++){
   Start-Sleep -Milliseconds 100
   foreach($w in [UserWizard]::Visible([IntPtr]::Zero,0)){
     if([UserWizard]::Kind($w) -eq 'TWizardForm' -and [UserWizard]::Caption($w) -match 'DropSpace'){
        $id=[UserWizard]::Pid($w)
        $child=Get-CimInstance Win32_Process -Filter "ProcessId=$id"
        if($child.ParentProcessId -ne $job.Id -and $id -ne $job.Id){throw 'Unexpected wizard host'}
        $script:owner=$id
        $script:form=$w
        return
     }
   }
   if($script:job.HasExited){throw "Wizard exited $($job.ExitCode)"}
 }
 throw 'Cannot locate wizard'
}
function Wiz-Ready([string]$Tag,[bool]$Toggle){
 $script:sawList=$false
 for($n=0;$n -lt 6;$n++){
   foreach($c in (Wiz-Children $script:form)){
    if([UserWizard]::Kind($c) -eq 'TNewCheckListBox' -and !$script:sawList){
      $script:sawList=$true
      $count=[UserWizard]::Send($c,395,0,0)
      Write-Host "$Tag tasks $count"
      if($count -lt 4){throw 'Missing tasks'}
      if($Toggle){
        $null=[UserWizard]::Send($c,390,($count-1),0)
        $null=[UserWizard]::Post($c,256,32,1)
        $null=[UserWizard]::Post($c,257,32,1)
      }
      Wiz-Image $form "$Tag-choice"
    }
   }
   $button=Wiz-Button $form '^Next'
   if($button -eq [IntPtr]::Zero){break}
   Wiz-Click $button
 }
 if(!$script:sawList){throw 'Installer choices unavailable'}
 Wiz-Image $form "$Tag-ready"
 $button=Wiz-Button $form '^Install$'
 Wiz-Click $button
}
function Wiz-Dialog([string]$Tag,[int]$Answer){
 for($n=0;$n -lt 40;$n++){
  foreach($w in [UserWizard]::Visible([IntPtr]::Zero,$owner)){
    if([UserWizard]::Kind($w) -ne '#32770'){continue}
    $btn=Wiz-Button $w '^(Delete and install|Yes)$'
    if($btn -eq [IntPtr]::Zero){continue}
    Wiz-Image $w "$Tag-confirm"
    if(([UserWizard]::Send($w,1024,0,0) -band 65535) -ne 7){throw 'Destructive default'}
    if($Answer -eq 7){$btn=Wiz-Button $w '^(Cancel|No)$'}
    Wiz-Click $btn
    return
  }
  Start-Sleep -Milliseconds 120
 }
 throw 'Cannot locate confirmation'
}
function Wiz-Finish([string]$Tag){
 for($n=0;$n -lt 140;$n++){
   $done=Wiz-Button $form '^Finish$'
   if($done -ne [IntPtr]::Zero){
     Wiz-Click $done
     if(!$job.WaitForExit(20000) -or $job.ExitCode){throw "Nonzero setup $($job.ExitCode)"}
     return
   }
   Start-Sleep -Milliseconds 125
 }
 throw 'No finish action'
}
$work=Join-Path $env:RUNNER_TEMP ('setup-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -ItemType Directory $work
$checks=[Collections.Generic.List[string]]::new()
function Verify([bool]$Actual,[string]$Meaning){
 if(!$Actual){throw $Meaning}
 $checks.Add($Meaning)
 Write-Host "OK $Meaning"
 $checks|ConvertTo-Json -AsArray|Set-Content receipts/clean.json
}
$profileId=[guid]::NewGuid().ToString('N')
$name="DropSpace/Translation/$profileId"
$orphan='DropSpace/Translation/'+[guid]::NewGuid().ToString('N')
$other="DropSpace/Translation/qa-$profileId"
$startup='HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$keepName="Keep-$profileId"
if(Test-Path $startup){if((Get-ItemProperty $startup).DropSpace){throw 'Unexpected startup setting'}}else{$null=New-Item -Path $startup -Force}
Set-ItemProperty $startup -Name DropSpace -Value 'TestOnly'
Set-ItemProperty $startup -Name $keepName -Value 'Keep'
function Has-QAEntry([string]$Name){
 $s=& "$env:WINDIR\System32\cmdkey.exe" "/list:$Name"
 return !!($s | Where-Object { $_.Trim() -like 'Target:*' -and $_.EndsWith($Name) })
}
foreach($id in $name,$orphan,$other){
 & "$env:WINDIR\System32\cmdkey.exe" "/generic:$id" '/user:isolated-profile' '/pass:disposable-fixture'|Out-Null
 if($LASTEXITCODE -or !(Has-QAEntry $id)){throw 'Unable to stage synthetic Windows test credential'}
}
foreach($s in 'AiLyrics/Connections','AiLyrics/Models','AiLyrics/Runtime','Agent','cache/lyrics','payloads','Modules','Downloads','Updates','backups','exports','quarantine','data/QqMusic'){
 $null=New-Item -Type Directory -Path "$root/$s" -Force
 [IO.File]::WriteAllText("$root/$s/marker.txt",'owned')
}
[IO.File]::WriteAllText("$root/AiLyrics/Connections/$profileId.bin",'synthetic profile')
[IO.File]::WriteAllText("$root/data/dropspace.db",'fixture')
$outside="$work/Original"
$null=New-Item -Type Directory $outside
[IO.File]::WriteAllText("$outside/keep.txt",'external')
$null=New-Item -ItemType Junction -Path "$root/data/link" -Target $outside
[IO.File]::WriteAllText("$root/data/settings.json",(@{lyrics=@{localLrcDirectory=$outside}}|ConvertTo-Json))
try{
# Only runs inside Verify-SetupChoice.ps1 on a disposable hosted desktop.
if ($deep) {
 $installKey='HKCU:\Software\DropSpace\Install'
 $originalFile=$File
 $originalDest=$dest
 $before=(Get-ItemProperty $installKey)
 Verify ($before.VersionCode -eq 104000008) 'Installed version is the Beta 8 candidate after upgrading the public Beta 7 installer'
 $fromBeta7=Test-Path "$root/data/from-public-beta7.txt"
 Verify ($fromBeta7 -and (Test-Path "$root/future/data.bin")) 'Actual upgrade preserves existing and unknown data'

 # A normal downgrade is refused even before the wizard is constructed.
 $downgrade=Start-Process -FilePath $oldInstaller -PassThru -ArgumentList @('/LANG=english',('/DIR="{0}"' -f $dest),'/NORESTART')
 $rejected=$false
 for($n=0;$n -lt 160 -and !$downgrade.HasExited;$n++){
   foreach($d in [UserWizard]::Visible([IntPtr]::Zero,0)){
      if([UserWizard]::Kind($d) -ne '#32770'){continue}
      $owner=[UserWizard]::Pid($d)
      $child=Get-CimInstance Win32_Process -Filter "ProcessId=$owner"
      if($owner -ne $downgrade.Id -and $child.ParentProcessId -ne $downgrade.Id){continue}
      $labels=@(Wiz-Children $d|ForEach-Object{[UserWizard]::Caption($_)})
      if(($labels -join '|') -notmatch 'blocked this downgrade'){continue}
      Wiz-Image $d 'downgrade'
      Wiz-Click (Wiz-Button $d '^OK$')
      $rejected=$true
      break
   }
   if($rejected){break}
   Start-Sleep -Milliseconds 120
 }
 Verify ($rejected -and $downgrade.WaitForExit(10000) -and $downgrade.ExitCode -ne 0) 'Older installer blocks the downgrade'
 Verify ((Get-ItemProperty $installKey).VersionCode -eq 104000008 -and (Has-QAEntry $name) -and (Test-Path "$root/data/marker.txt")) 'Blocked downgrade preserves version, credential and data'
 $File=$oldInstaller
 Install-Silent @('/ALLOWDOWNGRADE=1','/TASKS=cleaninstall')
 Verify ((Get-ItemProperty $installKey).VersionCode -eq 104000007 -and (Has-QAEntry $name) -and (Test-Path "$root/future/data.bin")) 'Explicit downgrade does not choose clean install'
 $File=$originalFile
 Install-Silent @('/TASKS=cleaninstall','/UPDATE')
 Verify ((Get-ItemProperty $installKey).VersionCode -eq 104000008 -and (Has-QAEntry $name) -and (Test-Path "$root/future/data.bin")) 'Updating Beta 7 to Beta 8 keeps settings and credentials'

 # The missing app location resolves under the data root through a junction.
 $aliasPath=Join-Path $work 'alias'
 $null=New-Item -ItemType Junction -Path $aliasPath -Target $root
 $dest=Join-Path $aliasPath 'new-dir\nested-app'
 try{
   Wiz-Start 'linked' @()
   Wiz-Ready 'linked' $true
   Wiz-Dialog 'linked' 6
   Start-Sleep -Milliseconds 500
   Wiz-Image $form 'linked-blocked'
   $labels=@(Wiz-Children $form|ForEach-Object{[UserWizard]::Caption($_)})
   Verify ((($labels -join '|') -match 'cannot safely clear') -and !(Test-Path "$root/new-dir") -and (Test-Path "$root/data/marker.txt") -and (Has-QAEntry $name)) 'Planned directory under linked root blocked before writing files'
   $after=(Get-ItemProperty $installKey)
   Verify ($after.InstallPath -eq $before.InstallPath -and $after.VersionCode -eq $before.VersionCode) 'Failed preflight does not replace the registered install path or version'
   Wiz-Click (Wiz-Button $form '^Cancel$')
   for($n=0;$n -lt 25 -and !$job.HasExited;$n++){
     foreach($d in [UserWizard]::Visible([IntPtr]::Zero,$owner)){
       if([UserWizard]::Kind($d) -ne '#32770'){continue}
       $yes=Wiz-Button $d '^Yes$'
       if($yes -ne [IntPtr]::Zero){Wiz-Click $yes;break}
     }
     Start-Sleep -Milliseconds 120
   }
   Verify ($job.WaitForExit(5000) -and $job.ExitCode -ne 0) 'Preflight refusal cannot return a successful install'
 }finally{
   $dest=$originalDest
   [IO.Directory]::Delete($aliasPath)
 }

 # A test-only wrapper acquires an exclusive handle on the synthetic profile
 # between the real preflight and the real Inno DelTree. No extra Setup flags.
 $production=[IO.File]::ReadAllText("$PWD/installer/DropSpace.iss")
 $hook=@'
function RemoveWithHeldProfile(const Data: String): Boolean;
var
  Lock: HANDLE;
begin
  Result := False;
  Lock := OpenDataPath(AddBackslash(Data) + 'AiLyrics\Connections\@@ID@@.bin',
    $80000000, 0, 0, 3, 0, 0);
  if Lock = HANDLE(-1) then RaiseException('The fixture could not acquire its lock');
  try
    Log('Private QA profile locked during actual DelTree');
    Result := DelTree(Data, True, True, True);
  finally
    CloseKernelHandle(Lock);
  end;
end;

'@
 $hook=$hook.Replace('@@ID@@',$profileId)
 $changed=$production.Replace('if not DelTree(Data, True, True, True) then Exit;', 'if not RemoveWithHeldProfile(Data) then Exit;')
 if ($changed -eq $production) {throw 'Missing production delete call'}
 $changed=$changed.Replace('function ClearLocalData: Boolean;', $hook+'function ClearLocalData: Boolean;')
 [IO.File]::WriteAllText("$PWD/installer/QAFailure.iss",$changed,[Text.UTF8Encoding]::new($true))
 . ./scripts/ReleaseVersion.ps1
 $release=Get-DropSpaceReleaseInfo (Get-Content RELEASE_VERSION -Raw).Trim()
 $cmd=@("/DAppVersion=$($release.SemanticVersion)","/DVersionInfoVersion=$($release.FileVersion)","/DVersionCode=$($release.VersionCode)","/DSourceExe=$PWD/.local/Payload.exe","/DOutputDir=$PWD/.local",'/DOutputBaseFilename=HeldProfile',"$PWD/installer/QAFailure.iss")
 & "$PWD/artifacts/tools/inno-7.0.2/ISCC.exe" @cmd
 if($LASTEXITCODE){throw 'Failed to bind temporary lock to test copy'}
 $File="$PWD/.local/HeldProfile.exe"
 $launches=@(Get-Content $env:DROPSPACE_QA_LAUNCHES).Count
 Wiz-Start 'partial' @()
 Wiz-Ready 'partial' $true
 Wiz-Dialog 'partial' 6
 $seen=$false
 for($n=0;$n -lt 90 -and !$job.HasExited;$n++){
   foreach($d in [UserWizard]::Visible([IntPtr]::Zero,$owner)){
     if([UserWizard]::Kind($d) -ne '#32770'){continue}
     $labels=@(Wiz-Children $d|ForEach-Object{[UserWizard]::Caption($_)})
     if(($labels -join '|') -notmatch 'Could not clear all DropSpace data'){continue}
     Wiz-Image $d 'partial-alert'
     Wiz-Click (Wiz-Button $d '^OK$')
     $seen=$true;break
   }
   if($seen){break}
   Start-Sleep -Milliseconds 150
 }
 Verify $seen 'Partial removal visibly reports failure'
 if(!$job.HasExited){
   Wiz-Image $form 'partial-finish'
   $finishLabels=@(Wiz-Children $form | ForEach-Object{ [UserWizard]::Caption($_) }) -join '|'
   Verify (($finishLabels -match 'Could not clear all') -and ($finishLabels -notmatch 'Setup has finished installing')) 'Failure remains visible on the final page'
   $done=Wiz-Button $form '^Finish$'
   if($done -ne [IntPtr]::Zero){Wiz-Click $done}
 }
 Verify ($job.WaitForExit(10000) -and $job.ExitCode -eq 9) 'Interactive incomplete cleanup exits 9'
 Verify ((Get-Content "$work/partial.log" -Raw).Contains('Private QA profile locked during actual DelTree')) 'The real post-install removal met the file lock'
 Verify ((Test-Path "$root/AiLyrics/Connections/$profileId.bin") -and !(Test-Path "$root/future/data.bin")) 'The held profile survived a real partial tree deletion'
 Verify ((Has-QAEntry $name) -and (Has-QAEntry $orphan) -and (Get-ItemProperty $startup).DropSpace -eq 'TestOnly') 'Partial deletion leaves both test keys and startup intact'
 Verify ([IO.File]::ReadAllText("$outside/keep.txt") -eq 'external') 'Partial deletion kept the junction target'
 Verify (@(Get-Content $env:DROPSPACE_QA_LAUNCHES).Count -eq $launches) 'No real application launch was requested after the error'
 $File=$originalFile
 $null=New-Item -ItemType Directory "$root/data" -Force
 [IO.File]::WriteAllText("$root/data/marker.txt","keep")
 if(!(Test-Path "$root/data/link")){ $null=New-Item -ItemType Junction -Path "$root/data/link" -Target $outside }
}
 Wiz-Start 'interactive' @()
 Wiz-Ready 'interactive' $true
 Wiz-Dialog 'decline' 7
 Verify (Test-Path "$root/data/marker.txt") 'Declining does not reset a profile'
 Verify ((Has-QAEntry $name) -and (Has-QAEntry $orphan) -and (Get-ItemProperty $startup).DropSpace -eq 'TestOnly') 'Decline preserves the credentials and startup value'
 Wiz-Click (Wiz-Button $form '^Install$')
 Wiz-Dialog 'accept' 6
 Wiz-Finish 'accept'
 Verify (!(Test-Path $root)) 'The confirmed interactive reset clears the data root'
 Write-Host "Target presence normal $(Has-QAEntry $name) orphan $(Has-QAEntry $orphan) unrelated $(Has-QAEntry $other)"
 Verify (!(Has-QAEntry $name) -and !(Has-QAEntry $orphan) -and (Has-QAEntry $other)) 'Only the exact app translation target format is cleared, including an orphan'
 Verify ((Get-ItemProperty $startup).$keepName -eq 'Keep' -and ((Get-Item $startup).GetValueNames() -notcontains 'DropSpace')) 'Only DropSpace startup state was cleared'
 Verify ([IO.File]::ReadAllText("$outside/keep.txt") -eq 'external') 'External originals survive a nested directory junction and a custom path'
 Verify (Test-Path "$dest/DropSpace.exe") 'New application payload remains installed'
 if($deep){
   for ($attempt=0;$attempt -lt 30 -and @(Get-Content $env:DROPSPACE_QA_LAUNCHES).Count -eq $launches;$attempt++){Start-Sleep -Milliseconds 100}
   Verify (@(Get-Content $env:DROPSPACE_QA_LAUNCHES).Count -eq ($launches+1) -and (Get-Content $env:DROPSPACE_QA_LAUNCHES -Tail 1) -eq 'interactive') 'Successful retry launches the receipt fixture once'
 }
 $null=New-Item -ItemType Directory "$root/data"
 [IO.File]::WriteAllText("$root/data/marker.txt","keep")
 Wiz-Start 'again' @()
 Wiz-Ready 'again' $false
 Wiz-Finish 'again'
 Verify (Test-Path "$root/data/marker.txt") 'Clean is not inherited on another interactive install'
 $lock=[IO.File]::Open("$root/data/marker.txt",[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
 [IO.File]::WriteAllText("$root/data/check.txt",'still here')
 try{
   Wiz-Start 'in-use' @()
   Wiz-Ready 'in-use' $true
   Wiz-Dialog 'in-use' 6
   Start-Sleep -Milliseconds 700
   Wiz-Image $form 'blocked'
   Verify ((Test-Path "$root/data/check.txt") -and !(Wiz-Button $form '^Finish$').ToInt64() -and (Wiz-Button $form 'Back').ToInt64() -gt 0) 'The file lock blocks the operation before deleting data'
 }finally{$lock.Dispose()}
 Wiz-Click (Wiz-Button $form 'Back')
 Wiz-Click (Wiz-Button $form '^Install$')
 Wiz-Dialog 'retry' 6
 Wiz-Finish 'retry'
 Verify (!(Test-Path $root)) 'Retry requires confirmation and completes after unlock'
 Wiz-Start 'empty' @()
 Wiz-Ready 'empty' $true
 Wiz-Dialog 'empty' 6
 Wiz-Finish 'empty'
 Verify (!(Test-Path $root)) 'Fresh clean install is idempotent'
 $null=New-Item -ItemType Directory "$root/data"
 [IO.File]::WriteAllText("$root/data/mustremain.txt","test")
 $remover=(Get-ChildItem "$dest/uninstall" -Filter 'unins*.exe'|Select-Object -First 1).FullName
 $r=Start-Process -PassThru $remover -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
 Verify ($r.WaitForExit(45000) -and !$r.ExitCode -and (Test-Path "$root/data/mustremain.txt")) 'Normal uninstall still preserves the data folder'
 for($j=0;$j -lt 100 -and ((Test-Path $remover) -or (Test-Path "$dest/DropSpace.exe"));$j++){Start-Sleep -Milliseconds 100}
 Verify (!(Test-Path "$dest/DropSpace.exe") -and !(Test-Path $remover)) 'Normal uninstall and its helper completed'
 [IO.File]::WriteAllText("$root/data/marker.txt","keep")
 Install-Silent @('/TASKS=')
 $remover=(Get-ChildItem "$dest/uninstall" -Filter 'unins*.exe'|Select-Object -First 1).FullName
 Get-ChildItem "$dest/uninstall" | ForEach-Object { Write-Host "Uninstall files $($_.Name): $($_.Length)" }
 $uninstallLog = Join-Path $work 'fully.log'
 $r=Start-Process -PassThru $remover -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/PURGEDATA=1',('/LOG="{0}"' -f $uninstallLog))
 if(!$r.WaitForExit(45000)){throw 'Uninstall timeout'}
 for($j=0;$j -lt 15 -and (Test-Path $root);$j++){Start-Sleep -Milliseconds 200}
 Write-Host "Purge process $($r.ExitCode) app $(Test-Path "$dest/DropSpace.exe") data $(Test-Path $root) marker $(Test-Path "$root/data/marker.txt") external $(Test-Path "$outside/keep.txt")"
 if(Test-Path $uninstallLog){ Get-Content $uninstallLog | Select-String 'message|requ|error|exit|purge|code|data |script|deleting|uninstall'|ForEach-Object {$_.Line -replace '(?i)[a-z]:\\[^ ]+','PATH'} | Select-Object -Last 21 }
 else { Write-Host 'No uninstaller log was created' }
 Verify (!$r.ExitCode -and !(Test-Path $root) -and (Test-Path "$outside/keep.txt")) 'Full uninstall uses the same boundary'
} catch {
 foreach($w in [UserWizard]::Visible([IntPtr]::Zero,$script:owner)){
   if($script:owner -eq 0){break}
   Write-Host "Fixture surface $([UserWizard]::Kind($w))"
   Wiz-Image $w ('failure-'+[UserWizard]::Kind($w))
   foreach($c in (Wiz-Children $w)){
     $name=[UserWizard]::Caption($c)
     if([UserWizard]::Kind($c) -match 'Button|ListBox'){Write-Host "Control $([UserWizard]::Kind($c)) $([UserWizard]::GetDlgCtrlID($c)) $name"}
   }
 }
 foreach($f in Get-ChildItem $work -Filter '*.log'){ Get-Content $f.FullName|Select-String -Pattern 'Error |failed|Exception|select|confirm|Clean|Script error|MsgBox' |ForEach-Object { $_.Line -replace '(?i)[a-z]:\\[^ ]+','PATH' }|Select-Object -Last 9 }
 throw
}
