# Unprivileged, build-only CUDA toolkit extracted into a fresh Actions workspace.
# No machine-wide installation, driver setup, model download or inference.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true') { throw 'A Windows producer is required' }
$homeDir = (Resolve-Path "$PSScriptRoot/..").Path
$toolkit = (New-Item -Type Directory "$homeDir/artifacts/cuda-toolkit").FullName
$inventory = (New-Item -Type Directory "$homeDir/artifacts/build-inventory").FullName
$lock = Get-Content "$PSScriptRoot/build-dependencies/cuda/windows-13.4.1.json" -Raw | ConvertFrom-Json
$licenses = @()
foreach ($part in $lock.components) {
    if ($part.path -cnotmatch '^[a-z0-9_]+/windows-x86_64/[a-z0-9_.-]+-archive\.zip$') { throw 'Unrecognized toolkit path' }
    $archive = "$toolkit/$($part.name).zip"
    curl.exe --fail --silent --show-error --location --proto '=https' --proto-redir '=https' --retry 3 --max-filesize $part.bytes -o $archive "https://developer.download.nvidia.com/compute/cuda/redist/$($part.path)"
    if ($LASTEXITCODE -or (Get-Item $archive).Length -ne $part.bytes -or (Get-FileHash $archive).Hash -ine $part.sha256) { throw "Invalid toolkit component $($part.name)" }
    $container = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($entry in $container.Entries) {
            if (!$entry.Name) { continue }
            $relative = ($entry.FullName -split '/',2)[1]
            if ($relative -ceq 'LICENSE') { $relative = "notices/$($part.name).txt" }
            $path = [IO.Path]::GetFullPath((Join-Path $toolkit $relative))
            if (!$path.StartsWith($toolkit+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Entry outside temporary toolkit' }
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $false)
        }
    } finally { $container.Dispose() }
    if ($part.name -in 'cuda_cudart','libcublas','cccl') {
        $licenses += "===== NVIDIA $($part.name) =====`n" + [IO.File]::ReadAllText("$toolkit/notices/$($part.name).txt")
    }
    Write-Host "Prepared $($part.name) from the pinned NVIDIA redistributable"
}
$licenses -join "`n`n" | Set-Content "$toolkit/EULA.txt" -Encoding utf8NoBOM
foreach ($dll in 'cublas64_13.dll','cublasLt64_13.dll') { Copy-Item "$toolkit/bin/x64/$dll" "$toolkit/bin/$dll" }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = (& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath).Trim()
if ($LASTEXITCODE -or !$vs) { throw 'Missing the MSVC x64 tools' }
Import-Module (Join-Path $vs 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
$env:CUDA_PATH = $toolkit
$env:PATH = "$toolkit/bin;$toolkit/bin/x64;$toolkit/nvvm/bin;$toolkit/nvvm/bin/x64;$env:PATH"
$env:INCLUDE = "$toolkit/include;$toolkit/include/cccl;$env:INCLUDE"
$env:LIB = "$toolkit/lib/x64;$env:LIB"
$commit = '7fe450e19305b828c199d602c23a8337aaa1f03b'
$source = "$homeDir/artifacts/cuda-engine"
git init $source
if ($LASTEXITCODE) { throw 'Could not initialize pinned engine source' }
git -C $source remote add origin https://github.com/ggml-org/llama.cpp.git
if ($LASTEXITCODE) { throw 'Could not configure pinned engine origin' }
git -C $source -c fetch.fsckObjects=true fetch --depth=1 origin $commit
if ($LASTEXITCODE) { throw 'Could not fetch pinned engine source' }
git -C $source checkout --detach FETCH_HEAD
if ($LASTEXITCODE) { throw 'Could not check out pinned engine' }
& "$PSScriptRoot/Build-CudaLyricsExperiment.ps1" -VerifiedSourceDirectory $source -CudaToolkitDirectory $toolkit -CudaArchitectures '75;86;120'
$build = @(Get-ChildItem "$homeDir/artifacts" -Directory -Filter 'cuda-experiment-build-*')
if ($build.Count -ne 1) { throw 'Expected a single isolated CUDA build' }
Copy-Item "$($build[0].FullName)/*-imports.txt" $inventory
& python "$PSScriptRoot/record-cuda-distribution.py" $build[0].FullName
if ($LASTEXITCODE) { throw 'CUDA distribution staging failed' }
