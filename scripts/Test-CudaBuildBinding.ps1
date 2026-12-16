param([Parameter(Mandatory = $true)][string]$MetadataDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Compilers can be invoked outside CI. Reject even a self-consistent pair of
# local files unless both match the exact independently reviewed resources.
$review = Join-Path $PSScriptRoot 'ai-model-qa/evidence/cuda13-v2'
function Confirm-ReviewedMetadata([string]$Name, [string]$ReviewedName) {
    $item = Get-Item -LiteralPath (Join-Path $MetadataDirectory $Name)
    if ($item.Length -le 0 -or $item.Length -gt 16384 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -cne
        (Get-FileHash -LiteralPath (Join-Path $review $ReviewedName) -Algorithm SHA256).Hash) {
        throw "Unreviewed CUDA metadata: $Name"
    }
    return (Get-Content -LiteralPath $item.FullName -Raw -Encoding UTF8 | ConvertFrom-Json)
}
$descriptor = Confirm-ReviewedMetadata 'cuda-runtime-download.json' 'cuda-runtime-component.json'
$inner = Confirm-ReviewedMetadata 'cuda-runtime-manifest.json' 'cuda-runtime-manifest.json'
if ($descriptor.schemaVersion -ne 3 -or $inner.schemaVersion -ne 1 -or
    $descriptor.repository -cne 'airanluo-dot/DropSpace' -or $descriptor.platform -cne 'win-x64' -or
    $descriptor.componentRelease.tag -cne ('cuda-' + $inner.runtimeId) -or
    $descriptor.runtimeId -cne $inner.runtimeId -or $descriptor.backend -cne 'cuda' -or $inner.backend -cne 'cuda' -or
    $descriptor.protocol -ne 1 -or $inner.protocol -ne 1 -or $descriptor.profile -cne 'hy-q8-plain-resident-v1' -or
    $inner.profile -cne $descriptor.profile -or $descriptor.workerSourceSha256 -cne $inner.workerSourceSha256 -or
    $descriptor.files.Count -ne 3 -or $descriptor.notices.Count -ne 2) {
    throw 'Unsupported CUDA component identity or protocol.'
}
Write-Host "Verified CUDA worker $($descriptor.worker.name) and libraries $($descriptor.libraries.name)."
