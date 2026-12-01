param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "2.0.0",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $publishDir = Join-Path $repoRoot "v2\artifacts\StitchInkV2"
    $normalizedVer = if ($Version -match '^\d+\.\d+\.\d+$') { "$Version.0" } else { $Version }
    $shortVer = ($normalizedVer -split '\.')[0..2] -join '.'
    $msiOut = Join-Path $repoRoot "v2\artifacts\StitchInk-$shortVer-$Runtime.msi"

    if (-not $SkipBuild) {
        Write-Host "[1/2] Building & testing self-contained StitchInk v2 ($Configuration)..."
        powershell -ExecutionPolicy Bypass -File (Join-Path $repoRoot "v2\build-v2.ps1") -Configuration $Configuration
        if ($LASTEXITCODE -ne 0) { throw "v2/build-v2.ps1 failed." }
    }

    if (-not (Test-Path (Join-Path $publishDir "StitchInkV2.exe"))) {
        throw "Publish output not found at $publishDir\StitchInkV2.exe. Run without -SkipBuild first."
    }

    Write-Host "[2/2] Building WiX MSI installer -> $msiOut"
    dotnet tool restore | Out-Null
    dotnet wix extension add WixToolset.UI.wixext 2>$null | Out-Null
    dotnet wix build "installer\StitchInk.wxs" `
        -ext WixToolset.UI.wixext `
        -arch x64 `
        -d "PublishDir=$publishDir" `
        -d "ProductVersion=$normalizedVer" `
        -o $msiOut
    if ($LASTEXITCODE -ne 0) { throw "WiX build failed." }

    $info = Get-Item $msiOut
    Write-Host ("SUCCESS: Built {0} ({1:N2} MB)" -f $info.FullName, ($info.Length / 1MB))
}
finally {
    Pop-Location
}
