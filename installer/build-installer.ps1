param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Version = "1.0.0.0",
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    $publishDir = Join-Path $repoRoot "artifacts\StitchInk"
    $msiOut = Join-Path $repoRoot "artifacts\StitchInk-$Version-$Runtime.msi"

    if (Test-Path $publishDir) {
        Remove-Item -Recurse -Force $publishDir
    }

    Write-Host "[1/3] Running unit tests..."
    dotnet test "tests\InkFlow.Core.Tests\InkFlow.Core.Tests.csproj" -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Core tests failed." }
    dotnet test "tests\InkFlow.Storage.Tests\InkFlow.Storage.Tests.csproj" -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "Storage tests failed." }

    Write-Host "[2/3] Publishing clean self-contained StitchInk ($Runtime) -> $publishDir"
    dotnet publish "src\InkFlow.App\InkFlow.App.csproj" -c $Configuration -r $Runtime -p:Platform=x64 -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    if ($SkipInstaller) {
        Write-Host "[3/3] Skipped MSI installer (-SkipInstaller). App ready at $publishDir\StitchInk.exe"
        return
    }

    Write-Host "[3/3] Building WiX MSI installer -> $msiOut"
    dotnet tool restore | Out-Null
    dotnet wix build "installer\StitchInk.wxs" -ext WixToolset.UI.wixext -arch x64 -d "PublishDir=$publishDir" -o $msiOut
    if ($LASTEXITCODE -ne 0) { throw "WiX build failed." }

    $info = Get-Item $msiOut
    Write-Host ("Built {0} ({1:N2} MB)" -f $info.FullName, ($info.Length / 1MB))
}
finally {
    Pop-Location
}
