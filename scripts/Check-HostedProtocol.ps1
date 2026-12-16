$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Requires isolated hosted desktop'}
$source="$PWD/.local/archive/tests"
$project="$PWD/scripts/ComponentRegression"
$fixture="$PWD/scripts/DropSpace.ResidentWorkerFixture"
# Archive assertions remain fixed. Update the moved command-quoting owner
# and the worker fixture's CUDA 12 experiment ID to today's CUDA 13 ID.
foreach($item in (Get-Content "$project/inputs.txt")){
 if($item -notmatch '^[a-zA-Z0-9]+$'){throw 'Invalid selection'}
 Copy-Item "$source/DropSpace.Infrastructure.Tests/$item.cs" "$project/"
}
Copy-Item "$source/DropSpace.Infrastructure.Tests/DropSpace.Infrastructure.Tests.csproj" "$project/"
Copy-Item "$source/DropSpace.ResidentWorkerFixture/DropSpace.ResidentWorkerFixture.csproj" "$fixture/"
Copy-Item "$source/DropSpace.ResidentWorkerFixture/Program.cs" "$fixture/"
foreach($file in "$fixture/Program.cs","$project/PersistentPlainLyricsRunnerTests.cs","$project/WindowsInferenceProcessTests.cs"){
 $txt=[IO.File]::ReadAllText($file)
 $txt=$txt.Replace("llama-cpp-v0.5.0-cuda12-win-x64-experiment-v1","llama-cpp-v0.5.0-cuda13-win-x64-v1")
 $txt=$txt.Replace("WindowsInferenceProcess.QuoteArgument","DropSpace.Infrastructure.Processes.WindowsJobProcess.QuoteArgument")
 [IO.File]::WriteAllText($file,$txt)
}
dotnet restore $project --locked-mode
if($LASTEXITCODE){throw 'Tests restore'}
dotnet build $project -c Release --no-restore
if($LASTEXITCODE){throw 'Fixture build'}
$baseline="$PWD/.local/previous.msix"
curl.exe --fail --location --silent --show-error --retry 2 -o $baseline 'https://github.com/airanluo-dot/DropSpace/releases/download/v1.4.0-beta.4/DropSpace-x64.msix'
if($LASTEXITCODE -or (Get-FileHash $baseline).Hash -ne '51207ffdaf6ccd99357c4206f2d4553e5cee4baac2a0c31382daa9908553fb16'){throw 'Wrong baseline'}
$report=[ordered]@{}
foreach($name in 'beta4','beta5'){
 $msix=if($name -eq 'beta4'){$baseline}else{"$PWD/.local/app/DropSpace-x64.msix"}
 $dest="$PWD/.local/$name-tests"
 Copy-Item "$project/bin/Release/net10.0" $dest -Recurse
 $archive=[IO.Compression.ZipFile]::OpenRead($msix)
 $assembly=@{}
 try{
   foreach($file in 'DropSpace.Core.dll','DropSpace.Infrastructure.dll'){
      $entry=$archive.GetEntry($file)
      [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,"$dest/$file",$true)
      $assembly[$file]=(Get-FileHash "$dest/$file").Hash
   }
 }finally{$archive.Dispose()}
 $trx="$PWD/.local/$name.trx"
 dotnet vstest "$dest/DropSpace.Infrastructure.Tests.dll" "--Logger:trx;LogFileName=$name.trx" "--ResultsDirectory:$PWD/.local" > "$PWD/.local/$name.log" 2>&1
 if(!(Test-Path $trx)){throw 'Missing results'}
 $results=([xml](Get-Content $trx -Raw)).TestRun.Results.UnitTestResult
 $names=@($results|Where-Object outcome -eq Failed|ForEach-Object {$_.testName}|Sort-Object)
 $report[$name]=[ordered]@{assembly=$assembly;count=$results.Count;passed=@($results|Where-Object outcome -eq Passed).Count;failed=$names;skipped=@($results|Where-Object outcome -eq NotExecuted).Count;cases=@($results|Select-Object testName,outcome|Sort-Object testName)}
 $report|ConvertTo-Json -Depth 8 | Set-Content receipts/protocol.json
 Write-Host "$name $($results.Count) total, $($report[$name].passed) passed, $($names.Count) failures"
 $global:LASTEXITCODE=0
}
$report.newFailures=@($report.beta5.failed|Where-Object {$_ -notin $report.beta4.failed})
$report|ConvertTo-Json -Depth 8 | Set-Content receipts/protocol.json
if ($report.newFailures.Count -gt 0 -or $report.beta4.count -lt 155 -or $report.beta5.count -ne $report.beta4.count -or $report.beta5.passed -lt $report.beta4.passed){throw 'Review the two Windows fixtures'}
