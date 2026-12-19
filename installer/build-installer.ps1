# Builds the iPrtSc installer end-to-end.
#   1. Publishes a self-contained win-x64 build (bundles the .NET 8 runtime).
#   2. Compiles installer\iPrtSc.iss with Inno Setup into a Setup .exe.
#   3. Makes the small patch from the previous release (make-patch.ps1): only the files that
#      changed. It needs installer\release-files\<previous>.json, which the previous build
#      wrote: commit that folder with each release.
#   4. Writes installer\Output\latest.json, signed with the update key: installed copies
#      read it to update themselves. Attach the Setup .exe, the Patch .exe (if made) and
#      latest.json to the GitHub release (tag v<version>).
#
# Usage (from repo root):  .\installer\build-installer.ps1 [-Notes path\to\notes.md]
# Requires: .NET 8 SDK, Inno Setup 6 (ISCC.exe on PATH or default install location), and
# the update signing key: %USERPROFILE%\.iprtsc\update-signing-key.pem, or the path in
# $env:IPRTSC_UPDATE_KEY. Without the key no latest.json is written (the installer still is).

param([string]$Notes = "")

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

# Single source of truth for the version: <Version> in the .csproj.
$csproj = "src\iPrtSc\iPrtSc.csproj"
$version = ([xml](Get-Content $csproj)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
if (-not $version) { throw "Could not read <Version> from $csproj." }
Write-Host "==> Building iPrtSc v$version" -ForegroundColor Cyan

Write-Host "==> Checking localization..." -ForegroundColor Cyan
powershell -NoProfile -ExecutionPolicy Bypass -File tools\check-locales.ps1
if ($LASTEXITCODE -ne 0) { throw "Localization check failed (see above)." }
powershell -NoProfile -ExecutionPolicy Bypass -File tools\check-no-literals.ps1
if ($LASTEXITCODE -ne 0) { throw "Hardcoded UI text found (see above)." }

Write-Host "==> Publishing self-contained win-x64 build..." -ForegroundColor Cyan
dotnet publish src/iPrtSc/iPrtSc.csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false -p:PublishReadyToRun=true `
    -o publish/win-x64
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

# Locate the Inno Setup compiler.
$iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    foreach ($p in @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe")) {
        if (Test-Path $p) { $iscc = $p; break }
    }
}
if (-not $iscc) {
    throw "ISCC.exe (Inno Setup) not found. Install it: winget install -e --id JRSoftware.InnoSetup"
}

Write-Host "==> Compiling installer with $iscc ..." -ForegroundColor Cyan
& $iscc "/DMyAppVersion=$version" "installer\iPrtSc.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compile failed." }

Write-Host "==> Making the patch from the previous release..." -ForegroundColor Cyan
$patch = & (Join-Path $PSScriptRoot "make-patch.ps1") -Publish publish\win-x64 -Version $version -Iscc $iscc

$setupName = "iPrtSc-Setup-$version.exe"
$key = if ($env:IPRTSC_UPDATE_KEY) { $env:IPRTSC_UPDATE_KEY } else { Join-Path $env:USERPROFILE ".iprtsc\update-signing-key.pem" }
if (Test-Path $key) {
    Write-Host "==> Writing signed latest.json..." -ForegroundColor Cyan
    $url = "https://github.com/1tsok/iPrtSc/releases/download/v$version/$setupName"
    $signArgs = @("manifest", "installer\Output\$setupName", $version, $url, $key, "installer\Output\latest.json")
    if ($Notes) { $signArgs += @("--notes", $Notes) }
    if ($patch) {
        $from, $patchPath = $patch -split '\|', 2
        $patchUrl = "https://github.com/1tsok/iPrtSc/releases/download/v$version/$(Split-Path $patchPath -Leaf)"
        $signArgs += @("--patch", $patchPath, $from, $patchUrl)
    }
    dotnet run --project tools\UpdateSigner -c Release -- @signArgs
    if ($LASTEXITCODE -ne 0) { throw "Signing latest.json failed." }
} else {
    Write-Warning "No update signing key at ${key}: latest.json not written, so installed copies won't see this release as an update."
}

$attach = @("installer\Output\$setupName", "installer\Output\latest.json")
if ($patch) { $attach += ($patch -split '\|', 2)[1] }
Write-Host "==> Done. Attach to the v$version release (and commit installer\release-files):" -ForegroundColor Green
Get-ChildItem $attach -ErrorAction SilentlyContinue |
    Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,1)}}
