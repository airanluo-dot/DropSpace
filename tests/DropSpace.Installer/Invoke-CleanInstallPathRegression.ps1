param(
    [Parameter(Mandatory = $true)][string]$InstallerSource,
    [Parameter(Mandatory = $true)][string]$InnoCompiler,
    [string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('DropSpace-PathReview-' + [Guid]::NewGuid().ToString('N')))
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This regression suite requires PowerShell 7 on Windows.' }

$sourcePath = [IO.Path]::GetFullPath($InstallerSource)
$compilerPath = [IO.Path]::GetFullPath($InnoCompiler)
$compilerVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($compilerPath).ProductVersion
if ($compilerVersion -notmatch '^7\.0\.2(?:\D|$)') {
    throw "Expected pinned Inno Setup 7.0.2; found $compilerVersion"
}
$workPath = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $workPath) { throw 'Choose a new, empty output directory.' }
New-Item -ItemType Directory -Path $workPath | Out-Null
$sourceText = [IO.File]::ReadAllText($sourcePath)

function Get-ProductionFunction([string]$Name, [bool]$Optional = $false) {
    $pattern = '(?ms)^function ' + [Regex]::Escape($Name) + '\b.*?^end;'
    $found = [Regex]::Matches($sourceText, $pattern)
    if ($found.Count -eq 0 -and $Optional) { return '' }
    if ($found.Count -ne 1) { throw "Expected exactly one production function: $Name" }
    return $found[0].Value
}

function Quote-InnoString([string]$Text) { return "'" + $Text.Replace("'", "''") + "'" }

$extracted = @(
    (Get-ProductionFunction 'ResolveDirectory')
    (Get-ProductionFunction 'ResolvePlannedDirectory' $true)
    (Get-ProductionFunction 'WithinData')
    (Get-ProductionFunction 'SafeDataRoot')
) -join "`r`n`r`n"
# Isolate the path policy from process state and deletion-access probing. All
# path attributes and final-path resolution below still call native Windows.
$extracted = $extracted -replace '\bCheckForMutexes\b', 'TestCheckForMutexes'
$extracted = $extracted -replace '\bCanRemoveDataTree\b', 'TestCanRemoveDataTree'
$extracted = $extracted -replace '\bExpandConstant\b', 'TestExpandConstant'

$data = Join-Path $workPath 'profile-data'
$outside = Join-Path $workPath 'outside'
$parent = Join-Path $workPath 'empty-profile'
$separateApp = Join-Path $workPath 'ordinary-app'
@($data, $outside, $parent, $separateApp, (Join-Path $data 'existing-app')) |
    ForEach-Object { New-Item -ItemType Directory -Path $_ | Out-Null }
$sentinel = Join-Path $outside 'keep.txt'
[IO.File]::WriteAllText($sentinel, 'external bytes must survive every case')
$sentinelHash = (Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash
$dataFile = Join-Path $workPath 'data-is-file'
[IO.File]::WriteAllText($dataFile, 'not a directory')

$dataAlias = Join-Path $workPath 'data-alias'
$outsideAlias = Join-Path $workPath 'outside-alias'
$parentAlias = Join-Path $workPath 'parent-alias'
$links = @($dataAlias, $outsideAlias, $parentAlias)
New-Item -ItemType Junction -Path $dataAlias -Target $data | Out-Null
New-Item -ItemType Junction -Path $outsideAlias -Target $outside | Out-Null
New-Item -ItemType Junction -Path $parentAlias -Target $parent | Out-Null

$cases = @(
    @{ Name = 'ordinary-separate-existing-app'; Data = $data; App = $separateApp; Expected = $true }
    @{ Name = 'ordinary-separate-missing-app'; Data = $data; App = (Join-Path $outside 'new-app'); Expected = $true }
    @{ Name = 'existing-app-under-data'; Data = $data; App = (Join-Path $data 'existing-app'); Expected = $false }
    @{ Name = 'existing-linked-app-under-data'; Data = $data; App = (Join-Path $dataAlias 'existing-app'); Expected = $false }
    @{ Name = 'missing-linked-app-under-data'; Data = $data; App = (Join-Path $dataAlias 'new-app'); Expected = $false }
    @{ Name = 'multiple-missing-components-under-linked-data'; Data = $data; App = (Join-Path $dataAlias 'one/two/app'); Expected = $false }
    @{ Name = 'safe-link-to-outside-missing-app'; Data = $data; App = (Join-Path $outsideAlias 'new-app'); Expected = $true }
    @{ Name = 'root-junction-is-rejected'; Data = $dataAlias; App = $separateApp; Expected = $false }
    @{ Name = 'missing-data-and-linked-planned-app'; Data = (Join-Path $parent 'DropSpace'); App = (Join-Path $parentAlias 'DropSpace/programs'); Expected = $false }
    @{ Name = 'missing-data-separate-app'; Data = (Join-Path $parent 'DropSpace'); App = $separateApp; Expected = $true }
    @{ Name = 'prefix-sibling-is-not-descendant'; Data = $data; App = ($data + '-backup/new-app'); Expected = $true }
    @{ Name = 'data-root-is-file'; Data = $dataFile; App = $separateApp; Expected = $false }
)
$invocations = foreach ($case in $cases) {
    '  RunCase({0}, {1}, {2}, {3});' -f (Quote-InnoString $case.Name),
        (Quote-InnoString ([IO.Path]::GetFullPath($case.Data))),
        (Quote-InnoString ([IO.Path]::GetFullPath($case.App))),
        $case.Expected.ToString()
}
$resultPath = Join-Path $workPath 'path-results.tsv'
$harnessPath = Join-Path $workPath 'PathPolicyHarness.iss'
$harness = @'
[Setup]
AppName=DropSpace path policy regression
AppVersion=0.0
DefaultDirName={tmp}\DropSpace-unused
CreateAppDir=no
CreateUninstallRegKey=no
Uninstallable=no
PrivilegesRequired=lowest
SetupArchitecture=x64
ArchitecturesAllowed=x64compatible
OutputBaseFilename=PathPolicyHarness
OutputDir=.

[Code]
const
  DirectoryAndReparse = $410;
var
  TestApp, TestResults: String;
  TestFailures: Integer;

function OpenDataPath(Name: String; Access, Share: DWORD; Security: NativeUInt;
  Disposition, Flags: DWORD; Template: HANDLE): HANDLE;
external 'CreateFileW@kernel32.dll stdcall';

function FinalPath(FileHandle: HANDLE; Path: String; Count, Flags: DWORD): DWORD;
external 'GetFinalPathNameByHandleW@kernel32.dll stdcall';

function PathAttributes(Name: String): DWORD;
external 'GetFileAttributesW@kernel32.dll stdcall';

function CloseKernelHandle(Handle: HANDLE): BOOL;
external 'CloseHandle@kernel32.dll stdcall';

procedure ExitNativeProcess(Code: Cardinal);
external 'ExitProcess@kernel32.dll stdcall';

function TestCheckForMutexes(const Name: String): Boolean;
begin
  Result := False;
end;

function TestCanRemoveDataTree(const Directory: String): Boolean;
begin
  Result := True;
end;

function TestExpandConstant(const Value: String): String;
begin
  if Value <> '{app}' then RaiseException('Unexpected production path expansion.');
  Result := TestApp;
end;

@@FUNCTIONS@@

procedure RunCase(const Name, Data, App: String; Expected: Boolean);
var
  Actual: Boolean;
  Status: String;
begin
  TestApp := App;
  Actual := SafeDataRoot(Data);
  if Actual = Expected then Status := 'PASS'
  else
  begin
    Status := 'FAIL';
    TestFailures := TestFailures + 1;
  end;
  TestResults := TestResults + Name + #9 + Status + #13#10;
end;

function InitializeSetup: Boolean;
begin
  TestFailures := 0;
  TestResults := 'case' + #9 + 'result' + #13#10;
@@CASES@@
  if not SaveStringToFile(@@RESULT_PATH@@, TestResults, False) then
    ExitNativeProcess(2);
  if TestFailures = 0 then ExitNativeProcess(0)
  else ExitNativeProcess(1);
  Result := False;
end;
'@
$harness = $harness.Replace('@@FUNCTIONS@@', $extracted).
    Replace('@@CASES@@', ($invocations -join "`r`n")).
    Replace('@@RESULT_PATH@@', (Quote-InnoString $resultPath))
[IO.File]::WriteAllText($harnessPath, $harness, [Text.UTF8Encoding]::new($true))

try {
    $compileOutput = & $compilerPath "/O$workPath" $harnessPath 2>&1
    $compileExit = $LASTEXITCODE
    $compileOutput | Set-Content -LiteralPath (Join-Path $workPath 'compile.log') -Encoding utf8
    if ($compileExit -ne 0) { throw "Inno compilation failed: $compileExit" }
    $exe = Join-Path $workPath 'PathPolicyHarness.exe'
    $process = Start-Process -FilePath $exe -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -PassThru
    if (-not $process.WaitForExit(60000)) {
        $process.Kill()
        throw 'The isolated harness exceeded its 60-second limit.'
    }
    $process.Refresh()
    $nativeExit = $process.ExitCode
    if (-not (Test-Path -LiteralPath $resultPath -PathType Leaf)) { throw 'No native path results were written.' }
    Get-Content -LiteralPath $resultPath
    if ((Get-FileHash -LiteralPath $sentinel -Algorithm SHA256).Hash -cne $sentinelHash) {
        throw 'External sentinel changed.'
    }
    if (Test-Path -LiteralPath (Join-Path $parent 'DropSpace')) { throw 'Read-only path checks created a data root.' }
    $manifest = [ordered]@{
        source = $sourcePath
        sourceSha256 = (Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToLowerInvariant()
        compiler = $compilerPath
        compilerVersion = (Get-Item -LiteralPath $compilerPath).VersionInfo.FileVersion
        cases = $cases.Count
        exitCode = $nativeExit
        externalSentinelPreserved = $true
        executionScope = 'Windows native path policy only; process mutex and delete-access probes are controlled; no product install or deletion'
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $workPath 'path-run.json') -Encoding utf8
    if ($nativeExit -ne 0) { throw "Path regression failed with exit code $nativeExit. See $resultPath" }
}
finally {
    # Unlink only our own junction names. Never recursively remove a junction target.
    foreach ($link in $links) {
        if (Test-Path -LiteralPath $link) { [IO.Directory]::Delete($link) }
    }
}
