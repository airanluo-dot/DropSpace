# Build a new resident worker set. Reuse only the three independently
# inventoried, model-independent tools from the pinned engine revision.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true') { throw 'A Windows producer is required' }
$root = Resolve-Path "$PSScriptRoot/.."
$dir = New-Item -Type Directory "$root/artifacts/build-inventory"
$old = New-Item -Type Directory "$root/artifacts/legacy-engine"
$pin = Get-Content "$PSScriptRoot/reviewed-windows-runtime.json" -Raw | ConvertFrom-Json
$archive = "$root/artifacts/legacy.msix"
curl.exe --fail --silent --show-error --location --proto '=https' --proto-redir '=https' --retry 2 -o $archive "https://github.com/airanluo-dot/DropSpace/releases/download/$($pin.release)/$($pin.asset)"
if ($LASTEXITCODE -or (Get-FileHash $archive).Hash -ine $pin.sha256) { throw 'Engine source payload mismatch' }
& "$PSScriptRoot/Inspect-AiRuntimePayload.ps1" -MsixPath $archive -ExtractDirectory $old.FullName -OutputPath "$dir/previous.json"
& "$PSScriptRoot/Prepare-VulkanBuildDependencies.ps1" -BuildConcurrency 4
& "$PSScriptRoot/Build-AiLyricsRuntime.ps1" -VerifiedLegacyRuntimeDirectory $old.FullName
$runtime = "$root/artifacts/ai-runtime/win-x64"
$path = "$runtime/runtime-manifest.json"
$manifest = Get-Content $path -Raw | ConvertFrom-Json
$checkout = (git rev-parse HEAD).Trim()
if ($LASTEXITCODE -or $checkout -cne $env:GITHUB_SHA) { throw 'Producer revision changed' }
$producer = [ordered]@{
    repository = $env:GITHUB_REPOSITORY
    workflowPath = '.github/workflows/release.yml'
    runId = [long]$env:GITHUB_RUN_ID
    runAttempt = [int]$env:GITHUB_RUN_ATTEMPT
    headCommit = $env:GITHUB_SHA
    checkoutCommit = $checkout
}
$manifest | Add-Member -NotePropertyName producer -NotePropertyValue $producer
$json = ($manifest | ConvertTo-Json -Depth 8) -replace "`r`n", "`n"
[IO.File]::WriteAllText($path, $json + "`n")
Copy-Item $path "$dir/runtime-manifest.json"
Copy-Item "$env:VULKAN_SDK/build-dependencies.json" $dir
$files = foreach($file in Get-ChildItem $runtime -File | Sort-Object Name){
    [ordered]@{path=$file.Name;bytes=$file.Length;sha256=(Get-FileHash $file.FullName).Hash.ToLowerInvariant()}
}
$files | ConvertTo-Json -Depth 4 | Set-Content "$dir/files.json" -Encoding utf8NoBOM
