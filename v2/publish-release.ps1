param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,

    [string]$Notes = "Cập nhật StitchInk v2 mới nhất.",
    [switch]$SkipPush
)

$ErrorActionPreference = "Stop"
$v2Root = $PSScriptRoot
$repoRoot = Split-Path -Parent $v2Root
$csproj = Join-Path $v2Root "src\StitchInk.V2.App\StitchInk.V2.App.csproj"
$tag = "v$Version"

Write-Host "[1/5] Updating version in StitchInk.V2.App.csproj -> $Version.0..."
$xml = Get-Content $csproj -Raw
$xml = $xml -replace '<Version>[^<]+</Version>', "<Version>$Version.0</Version>"
[System.IO.File]::WriteAllText($csproj, $xml, [System.Text.UTF8Encoding]::new($false))

Write-Host "[2/5] Running full build & unit tests..."
Get-Process StitchInkV2 -ErrorAction SilentlyContinue | Stop-Process -Force
powershell -ExecutionPolicy Bypass -File (Join-Path $v2Root "build-v2.ps1")
if ($LASTEXITCODE -ne 0) { throw "build-v2.ps1 failed." }

Write-Host "[3/5] Packaging StitchInkV2-win-x64.zip & SHA256SUMS.txt..."
$releaseDir = Join-Path $v2Root "artifacts\release-$tag"
if (Test-Path $releaseDir) { Remove-Item -Recurse -Force $releaseDir }
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

$zipPath = Join-Path $releaseDir "StitchInkV2-win-x64.zip"
Compress-Archive -Path (Join-Path $v2Root "artifacts\StitchInkV2\*") -DestinationPath $zipPath -Force
$sha = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$shaPath = Join-Path $releaseDir "SHA256SUMS.txt"
"$sha  StitchInkV2-win-x64.zip" | Set-Content -Path $shaPath -Encoding ASCII

Write-Host "Packaged: $zipPath (SHA256: $sha)"

if (-not $SkipPush) {
    Push-Location $repoRoot
    try {
        Write-Host "[4/5] Committing & tagging $tag..."
        git add $csproj
        if ((git status --porcelain)) {
            git commit -m "chore(release): bump version to $tag"
        }
        git tag -f $tag
        git push origin main
        git push origin $tag --force

        Write-Host "[5/5] Publishing GitHub Release $tag..."
        gh release create $tag $zipPath $shaPath --title "StitchInk $tag" --notes $Notes
        if ($LASTEXITCODE -ne 0) { throw "gh release create failed." }
    }
    finally {
        Pop-Location
    }
}

Write-Host "DONE: Release $tag ready for Auto-Update!"
