#Requires -Version 7.0
<#
.SYNOPSIS
Exercise the x64 directory enumerator and the native startup deletion contract
in an isolated Windows test account. All test objects have fresh names.
The test never addresses the real Run key or the DropSpace data folder.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerSource,
    [Parameter(Mandatory)][string]$InnoCompiler,
    [string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('DropSpace-Native-' + [guid]::NewGuid().ToString('N')))
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or ![Environment]::Is64BitProcess) { throw 'Use PowerShell 7 x64 on Windows.' }
. (Join-Path $PSScriptRoot 'Compile-Harness.ps1')

$source = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $InstallerSource).Path)
function Read-SetupBlock([string]$Pattern) {
    $found = [regex]::Matches($source, '(?ms)' + $Pattern)
    if ($found.Count -ne 1) { throw "Missing or ambiguous Setup block: $Pattern" }
    return $found[0].Value
}
$declarations = foreach ($constant in 'ProbePathFlags','DeleteAccess','DirectoryAndReparse','ErrorNoMoreFiles') {
    Read-SetupBlock "^  $constant = [^;]+;"
}
$bindings = foreach ($api in 'OpenDataPath','CloseKernelHandle','FindDataFirst','FindDataNext','CloseDataSearch','DeleteStartupKeyValue') {
    Read-SetupBlock "^function $api\(.*?^external [^;]+;"
}

$work = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $work) { throw 'Choose a new output directory.' }
$null = New-Item -ItemType Directory -Path $work
$subkey = 'Software\DropSpaceSetupTest_' + [guid]::NewGuid().ToString('N')
$harness = @'
[Setup]
AppName=DropSpace native cleanup test
AppVersion=1.0
DefaultDirName={tmp}\NoInstall
CreateAppDir=no
CreateUninstallRegKey=no
Uninstallable=no
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
OutputBaseFilename=native-check

[Code]
const
  StartupKey = '@@KEY@@';
@@CONSTANTS@@
type
@@RECORD@@
@@IMPORTS@@
@@PROBE@@
@@STARTUP@@

function InitializeSetup: Boolean;
var
  Item: TDataFindRecord;
  Key: HKEY;
  Search: HANDLE;
  Base: String;
  Denied: Boolean;
begin
  Base := AddBackslash(ExtractFilePath(ExpandConstant('{srcexe}')));
  Denied := ExpandConstant('{param:TEST|}') = 'deny';
  if (SizeOf(Item) <> 592) or (SizeOf(Key) <> 8) then RaiseException('Unexpected x64 layout');
  if not CanRemoveDataTree(Base + 'empty') then RaiseException('Empty directory rejected');
  if CanRemoveDataTree(Base + 'tree') = Denied then RaiseException('Unexpected file-lock result');
  Search := FindDataFirst(Base + 'restricted\*', Item);
  if Search = HANDLE(-1) then
  begin
    if (DLLGetLastError <> 5) or not Denied then RaiseException('Unexpected enumeration error');
  end
  else
  begin
    CloseDataSearch(Search);
    if Denied then RaiseException('Directory denial did not take effect');
  end;
  if CanRemoveDataTree(Base + 'restricted') = Denied then RaiseException('Unexpected enumeration result');
  if ClearStartupEntry = Denied then RaiseException('Unexpected registry result');
  if not Denied then
    if not ClearStartupEntry then RaiseException('Missing value was not idempotent');
  Result := True;
end;
'@
$harness = $harness.Replace('@@CONSTANTS@@', ($declarations -join "`r`n")).
    Replace('@@RECORD@@', (Read-SetupBlock '^  TDataFindRecord = record\r?\n.*?^  end;')).
    Replace('@@IMPORTS@@', ($bindings -join "`r`n")).
    Replace('@@PROBE@@', (Read-SetupBlock '^function CanRemoveDataTree\(.*?^end;')).
    Replace('@@STARTUP@@', (Read-SetupBlock '^function ClearStartupEntry:.*?^end;')).
    Replace('@@KEY@@', $subkey)
$entry = Join-Path $work 'NativeTest.iss'
[IO.File]::WriteAllText($entry, $harness, [Text.UTF8Encoding]::new($true))
$compiler = Build-CleanInstallHarness -Compiler $InnoCompiler -Source $entry -Output $work

$null = New-Item -ItemType Directory -Path "$work/tree/inside","$work/outside","$work/empty","$work/restricted"
$lockedFile = "$work/tree/inside/曲目 á 例子.txt"
[IO.File]::WriteAllText($lockedFile, 'owned')
$sentinel = "$work/outside/keep.txt"
[IO.File]::WriteAllText($sentinel, 'outside')
$hash = (Get-FileHash -LiteralPath $sentinel).Hash
$alias = "$work/tree/link"
$caller = [Security.Principal.WindowsIdentity]::GetCurrent().User
$registry = [Microsoft.Win32.Registry]::CurrentUser
$lock = $outside = $key = $originalDir = $null
try {
    $null = New-Item -ItemType Junction -Path $alias -Target "$work/outside"
    $outside = [IO.File]::Open($sentinel, 'Open', 'ReadWrite', 'None')
    $lock = [IO.File]::Open($lockedFile, 'Open', 'ReadWrite', 'None')
    $registry.CreateSubKey($subkey).Dispose()
    $key = $registry.OpenSubKey($subkey, [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree,
        [Security.AccessControl.RegistryRights]::FullControl)
    $key.SetValue('DropSpace', 'fixture')
    $key.SetValue('Keep', 'unchanged')
    $protectedKey = $key.GetAccessControl()
    $denySet = [Security.AccessControl.RegistryAccessRule]::new($caller, 'SetValue', 'Deny')
    $protectedKey.AddAccessRule($denySet)
    $key.SetAccessControl($protectedKey)
    $originalDir = Get-Acl -LiteralPath "$work/restricted"
    $protectedDir = Get-Acl -LiteralPath "$work/restricted"
    $protectedDir.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($caller, 'ListDirectory', 'Deny'))
    Set-Acl -LiteralPath "$work/restricted" -AclObject $protectedDir

    foreach ($mode in 'deny','allow') {
        if ($mode -eq 'allow') {
            $lock.Dispose()
            $protectedKey.RemoveAccessRuleSpecific($denySet)
            $key.SetAccessControl($protectedKey)
            Set-Acl -LiteralPath "$work/restricted" -AclObject $originalDir
        }
        $arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/TEST=$mode",('/LOG="{0}"' -f "$work/$mode.log"))
        $p = Start-Process -FilePath "$work/native-check.exe" -ArgumentList $arguments -PassThru
        if (!$p.WaitForExit(45000)) { $p.Kill(); throw "Native check timed out: $mode" }
        if ($p.ExitCode) { throw "Native check exited $($p.ExitCode). See $work/$mode.log" }
        if (($null -ne $key.GetValue('DropSpace')) -ne ($mode -eq 'deny') -or $key.GetValue('Keep') -cne 'unchanged') {
            throw "Wrong registry values after $mode"
        }
    }
}
finally {
    if ($lock) { $lock.Dispose() }
    if ($outside) { $outside.Dispose() }
    if ([IO.Directory]::Exists($alias)) { [IO.Directory]::Delete($alias) }
    if ($key) {
        $key.Dispose()
        $registry.DeleteSubKey($subkey)
    }
    if ($originalDir) { Set-Acl -LiteralPath "$work/restricted" -AclObject $originalDir }
}
if ((Get-FileHash -LiteralPath $sentinel).Hash -cne $hash) { throw 'External file changed.' }
[ordered]@{
    sourceSha256 = (Get-FileHash -LiteralPath $InstallerSource).Hash
    compilerVersion = $compiler
    tests = @('x64 layout', 'empty directory', 'Unicode file lock and retry', 'locked junction target skipped',
        'directory listing denied and restored', 'registry write denied and restored', 'unrelated value retained', 'idempotent retry')
    externalSentinelPreserved = $true
} | ConvertTo-Json | Set-Content -LiteralPath "$work/native-results.json" -Encoding utf8
