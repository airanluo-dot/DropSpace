$ErrorActionPreference='Stop'
if ($env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') {throw 'Disposable Windows VM only'}
$baseline='fb39d5cdd84e5ad43c816af272260a5f91b49f55'
git fetch --no-tags --depth=1 origin $baseline
if($LASTEXITCODE){throw 'Missing baseline'}
git -c core.autocrlf=false -c core.eol=lf archive --format=zip '--output=.local/beta7.zip' $baseline -- installer/DropSpace.iss
if($LASTEXITCODE){throw 'Baseline archive failed'}
Expand-Archive .local/beta7.zip .local/beta7
$previous="$PWD/.local/beta7/installer/DropSpace.iss"
if ((Get-FileHash $previous -Algorithm SHA256).Hash.ToLowerInvariant() -cne '8d937d964f18b257e76827bff7cc3f97af3e471b7009eefc35117c2362871f33'){ throw 'Unexpected Beta 7 hash'}
$compiler="$PWD/artifacts/tools/inno-7.0.2/ISCC.exe"
$current="$PWD/installer/DropSpace.iss"
$tests="$PWD/tests/DropSpace.Installer"
$failed=0
foreach($build in 'previous','current'){
  $source=if($build -eq 'previous'){$previous}else{$current}
  foreach($kind in 'failure','path'){
    $out="$PWD/receipts/$build-$kind"
    Write-Host "::group::$build $kind"
    try {
      if($kind -eq 'failure'){
        & "$tests/Invoke-CleanInstallFailureRegression.ps1" -InstallerSource $source -CompilerPath $compiler -OutputDirectory $out
      }else{
        & "$tests/Invoke-CleanInstallPathRegression.ps1" -InstallerSource $source -InnoCompiler $compiler -OutputDirectory $out
      }
      if ($build -eq 'previous') {throw "Did not reproduce the old behavior"}
      Write-Host "Passed $kind on the actual checkout"
    } catch {
      Write-Host "Driver result: $($_.Exception.Message)"
      if(Test-Path "$out/compile.log"){Get-Content "$out/compile.log" -Tail 15}
      $verified=$false
      if($build -eq 'previous' -and $kind -eq 'failure' -and (Test-Path "$out/failure-results.txt")){
         $report=Get-Content "$out/failure-results.txt" -Raw
         $verified=$report.Contains('FAIL partial tree failure: surviving') -and $report.Contains('FAIL FindNext access denied') -and $report.Contains('FAIL startup access denied: failure flag')
      }
      if($build -eq 'previous' -and $kind -eq 'path' -and (Test-Path "$out/path-results.tsv")){
         $report=Import-Csv "$out/path-results.tsv" -Delimiter ([char]9)
         $bad=@($report|Where-Object result -eq 'FAIL')
         $verified=$bad.Count -eq 3 -and $bad.case -contains 'missing-linked-app-under-data' -and $bad.case -contains 'multiple-missing-components-under-linked-data' -and $bad.case -contains 'missing-data-and-linked-planned-app'
      }
      if($verified){Write-Host "Reproduced expected Beta 7 issues for $kind"}else{$failed++}
    } finally {Write-Host '::endgroup::'}
  }
}
if($failed){throw "$failed unexpected test results"}
exit 0
