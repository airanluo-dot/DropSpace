<#
.SYNOPSIS
Builds a disposable Inno harness from the production cleanup functions.
.DESCRIPTION
No repository files are changed. No real profile, credentials, registry or
directory tree is accessed by the extracted production functions: their OS
dependencies are replaced, in the generated harness only, by in-memory fakes.

The exact production functions are exercised, including ssPostInstall status,
and a completed Inno process must return 9 for a terminal cleanup failure and
0 for success. This is a control-flow regression, not an NTFS integration test.
Use Inno Setup 7.0.2 in an isolated Windows x64 VM. This script does not download
tools or dispatch CI. -GenerateOnly may run in PowerShell on another OS.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallerSource,
    [string]$CompilerPath,
    [string]$OutputDirectory,
    [switch]$GenerateOnly
)
$ErrorActionPreference = 'Stop'
$sourcePath = (Resolve-Path -LiteralPath $InstallerSource).Path
$source = [IO.File]::ReadAllText($sourcePath)
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path ([IO.Path]::GetTempPath()) ('dropspace-cleanup-regression-' + [guid]::NewGuid().ToString('N'))
}
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $outputPath) {
    if (@(Get-ChildItem -LiteralPath $outputPath -Force).Count) { throw 'OutputDirectory must be empty or new.' }
} else { $null = New-Item -ItemType Directory -Path $outputPath }

function Get-ProductionRoutine([string]$Name, [bool]$Optional = $false) {
    $pattern = '(?ms)^(?:function|procedure) ' + [regex]::Escape($Name) + '\b.*?^end;'
    $matches = [regex]::Matches($source, $pattern)
    if ($Optional -and $matches.Count -eq 0) { return '' }
    if ($matches.Count -ne 1) { throw "Expected exactly one production routine: $Name" }
    return $matches[0].Value
}
$names = @('HasParameter','IsUpdateMode','CanChooseCleanInstall','InitializeSetup','OwnedTarget','ClearTranslationKeys','ClearStartupEntry','ClearLocalData','CanRemoveDataTree','GetCustomSetupExitCode','ShouldOfferLaunch','CurStepChanged')
$originals = [ordered]@{}
foreach ($name in $names) { $originals[$name] = Get-ProductionRoutine $name ($name -eq 'ClearStartupEntry') }
$production = ($originals.Values | Where-Object { $_ }) -join "`r`n`r`n"
# Rename only dependencies/callback names in the generated copy. In particular,
# ClearLocalData, ClearTranslationKeys and CanRemoveDataTree remain production.
$bindings = [ordered]@{
    'GetCustomSetupExitCode'='ProductionExitCode'; 'ShouldOfferLaunch'='ProductionOfferLaunch'; 'CurStepChanged'='ProductionPostInstall'; 'InitializeSetup'='ProductionInitializeSetup'
    'SafeDataRoot'='FakeSafeDataRoot'; 'ExpandConstant'='FakeExpandConstant'; 'DirExists'='FakeDirExists'; 'DelTree'='FakeDelTree'
    'EnumerateTranslationTargets'='FakeEnumerateTargets'; 'FreeTranslationTargets'='FakeFreeTargets'; 'RemoveTranslationTarget'='FakeRemoveTarget'
    'ReadPointer'='FakeReadPointer'; 'CopyTargetName'='FakeCopyTargetName'; 'DLLGetLastError'='FakeLastError'
    'RegValueExists'='FakeRegValueExists'; 'RegDeleteValue'='FakeRegDeleteValue'; 'DeleteStartupKeyValue'='FakeDeleteStartupKeyValue'
    'OpenDataPath'='FakeOpenDataPath'; 'CloseKernelHandle'='FakeCloseHandle'; 'FindDataFirst'='FakeFindDataFirst'; 'FindDataNext'='FakeFindDataNext'; 'CloseDataSearch'='FakeCloseDataSearch'
    'FindFirst'='FakeFindFirst'; 'FindNext'='FakeFindNext'; 'FindClose'='FakeFindClose'
    'WizardSilent'='FakeWizardSilent'; 'ParamCount'='FakeParamCount'; 'ParamStr'='FakeParamStr'; 'RegQueryDWordValue'='FakeReadVersion'; 'WizardIsTaskSelected'='FakeTaskSelected'
    'WizardSelectedTasks'='FakeSelectedTasks'; 'Log'='FakeLog'; 'RegDeleteKeyIncludingSubkeys'='FakeDeleteKey'; 'DeleteFile'='FakeDeleteFile'
    'SaveStringToFile'='FakeSaveString'; 'CustomMessage'='FakeMessage'; 'MsgBox'='FakeMsgBox'
}
foreach ($entry in $bindings.GetEnumerator()) {
    $production = [regex]::Replace($production, '\b' + [regex]::Escape($entry.Key) + '\b', $entry.Value)
}
# Inno preprocessor placeholders occur in the production ssPostInstall callback.
# Their actual version value is irrelevant to the fake install.version writer.
$production = $production.Replace('{#AppVersion}', 'regression-fixture')
$production = $production.Replace('{#VersionCode}', '100')
$record = [regex]::Match($source, '(?ms)^  TDataFindRecord = record\r?\n.*?^  end;').Value
if (!$record) {
    # Needed by the fake Win32 enumeration API even when testing the old source.
    $record = @'
  TDataFindRecord = record
    Attributes: DWORD;
    CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh: DWORD;
    SizeHigh, SizeLow, Reserved0, Reserved1: DWORD;
    FileName: array[0..259] of Char;
    AlternateName: array[0..13] of Char;
  end;
'@
}
$template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'CleanInstallFailureHarness.iss.in'))
$harness = $template.Replace('@@DATA_FIND_RECORD@@', $record).Replace('@@PRODUCTION_ROUTINES@@', $production)
if ($harness.Contains('@@')) { throw 'Unresolved harness template token.' }
$harnessPath = Join-Path $outputPath 'CleanInstallFailureHarness.iss'
[IO.File]::WriteAllText($harnessPath, $harness, [Text.UTF8Encoding]::new($true))
[IO.File]::WriteAllText((Join-Path $outputPath 'production-routines.txt'), ($originals.Values -join "`r`n`r`n"), [Text.UTF8Encoding]::new($true))
$manifest = [ordered]@{
    source = $sourcePath
    source_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $sourcePath).Hash
    generated_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $harnessPath).Hash
    functions = @($originals.Keys)
    uses_native_enumerator_patch = $source.Contains('function FindDataFirst(')
    uses_startup_status_patch = !!$originals['ClearStartupEntry']
    validation = $(if ($GenerateOnly) { 'GENERATED_ONLY_NOT_COMPILED_OR_EXECUTED' } else { 'PENDING_WINDOWS_RUN' })
}
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $outputPath 'manifest.json') -Encoding utf8
if ($GenerateOnly) { Write-Output $harnessPath; return }
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Execution requires isolated Windows; use -GenerateOnly elsewhere.' }
if (!$CompilerPath -or !(Test-Path -LiteralPath $CompilerPath)) { throw 'Supply -CompilerPath pointing to the pinned Inno Setup 7.0.2 ISCC.exe.' }
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Resolve-Path -LiteralPath $CompilerPath).Path).ProductVersion
if ($version -notmatch '^7\.0\.2(?:\D|$)') { throw "Expected pinned Inno Setup 7.0.2; found $version" }
& $CompilerPath "/O$outputPath" '/Fcleanup-harness' $harnessPath
if ($LASTEXITCODE -ne 0) { throw "Inno compilation failed: $LASTEXITCODE" }
$exePath = Join-Path $outputPath 'cleanup-harness.exe'
$runResults = @()
foreach ($outcome in @('failure','success')) {
    $report = Join-Path $outputPath "$outcome-results.txt"
    $log = Join-Path $outputPath "$outcome-setup.log"
    $args = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/OUTCOME=$outcome",('/RESULTS="{0}"' -f $report),('/LOG="{0}"' -f $log))
    $process = Start-Process -FilePath $exePath -ArgumentList $args -PassThru
    if (!$process.WaitForExit(45000)) { $process.Kill(); throw "Harness timed out: $outcome" }
    $process.Refresh()
    if (!(Test-Path -LiteralPath $report)) { throw "Harness did not write a report: $outcome, exit $($process.ExitCode)" }
    $results = [IO.File]::ReadAllText($report)
    Write-Output $results
    $expected = if ($outcome -eq 'failure') { 9 } else { 0 }
    $passed = $results -notmatch '(?m)^FAIL ' -and $results -match '(?m)^OVERALL PASS\s*$' -and $process.ExitCode -eq $expected
    $runResults += [ordered]@{ outcome = $outcome; expected_exit = $expected; actual_exit = $process.ExitCode; passed = $passed; report = $report }
    $manifest['runs'] = $runResults
    $manifest.validation = if ($passed) { 'WINDOWS_REGRESSION_IN_PROGRESS' } else { 'WINDOWS_REGRESSION_FAILED' }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $outputPath 'manifest.json') -Encoding utf8
    if (!$passed) {
        throw "Regression failure for $outcome. Expected exit $expected, actual $($process.ExitCode). See $report"
    }
}
$manifest.validation = 'WINDOWS_REGRESSION_PASSED'
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $outputPath 'manifest.json') -Encoding utf8
Write-Output "PASS: production cleanup control flow, deterministic failure recovery, and Inno process exit 9/0. Evidence: $outputPath"
