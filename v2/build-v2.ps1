param(
    [string]$Configuration = "Release",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$v2Root = $PSScriptRoot
$repoRoot = Split-Path -Parent $v2Root
$env:PATH = "$env:USERPROFILE\.cargo\bin;$env:PATH"
$env:RUSTFLAGS = "-D warnings"

Push-Location $v2Root
try {
    Write-Host "[1/5] Running Rust ink_engine unit tests (-D warnings)..."
    cargo test --manifest-path "rust\ink_engine\Cargo.toml"
    if ($LASTEXITCODE -ne 0) { throw "Rust tests failed." }

    Write-Host "[2/5] Building Rust ink_engine.dll ($Configuration)..."
    cargo build --release --manifest-path "rust\ink_engine\Cargo.toml"
    if ($LASTEXITCODE -ne 0) { throw "Rust release build failed." }

    Write-Host "[3/5] Building C# StitchInkV2.sln (TreatWarningsAsErrors=true)..."
    dotnet build "StitchInkV2.sln" -c $Configuration -p:Platform=x64 -p:TreatWarningsAsErrors=true
    if ($LASTEXITCODE -ne 0) { throw "C# build failed." }

    Write-Host "[4/5] Running C# unit tests (v2 + Core + Storage)..."
    dotnet test "tests\StitchInk.V2.Tests\StitchInk.V2.Tests.csproj" -c $Configuration -p:Platform=x64
    if ($LASTEXITCODE -ne 0) { throw "StitchInk.V2.Tests failed." }
    dotnet test (Join-Path $repoRoot "tests\InkFlow.Core.Tests\InkFlow.Core.Tests.csproj") -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "InkFlow.Core.Tests failed." }
    dotnet test (Join-Path $repoRoot "tests\InkFlow.Storage.Tests\InkFlow.Storage.Tests.csproj") -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "InkFlow.Storage.Tests failed." }

    $outDir = Join-Path $v2Root "artifacts\StitchInkV2"
    if (Test-Path $outDir) { Remove-Item -Recurse -Force $outDir }

    $scFlag = if ($FrameworkDependent) { "false" } else { "true" }
    Write-Host "[5/5] Publishing clean StitchInkV2 (SelfContained=$scFlag) -> $outDir"
    dotnet publish "src\StitchInk.V2.App\StitchInk.V2.App.csproj" -c $Configuration -r win-x64 --self-contained $scFlag -p:Platform=x64 -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    # Ensure no PDB leftovers remain in Release publish directory
    Get-ChildItem -Path $outDir -Recurse -Filter "*.pdb" | Remove-Item -Force -ErrorAction SilentlyContinue

    $files = Get-ChildItem -Path $outDir -Recurse -File
    $mb = [math]::Round(($files | Measure-Object Length -Sum).Sum / 1MB, 2)
    Write-Host ("SUCCESS: {0}\StitchInkV2.exe ({1} files, {2} MB)" -f $outDir, $files.Count, $mb)
}
finally {
    Pop-Location
}
