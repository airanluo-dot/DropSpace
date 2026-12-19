# The pinned x64 ISCC launcher has ProductVersion 0.0.0.0. Check the
# compiler engine actually used, before running any generated executable.
function Build-CleanInstallHarness {
    param([string]$Compiler, [string]$Source, [string]$Output)
    $log = Join-Path $Output 'compile.log'
    $messages = & $Compiler "/O$Output" $Source 2>&1
    $exitCode = $LASTEXITCODE
    $messages | Set-Content -LiteralPath $log -Encoding utf8
    if ($exitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 12 | Write-Host
        throw "Inno compilation failed ($exitCode). See $log"
    }
    if (($messages -join "`n") -notmatch '(?m)^Compiler engine version:\s+Inno Setup (7\.0\.2)\s*$') {
        throw "Expected Inno Setup 7.0.2. See $log"
    }
    return $Matches[1]
}
