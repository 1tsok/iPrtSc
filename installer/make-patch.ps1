# Makes the small update patch for a release (called by build-installer.ps1).
#
# 1. Records the release's files (relative path -> SHA-256) in <FileLists>\<Version>.json.
#    Keep that folder in git: the next release compares against it.
# 2. Takes the newest recorded version older than this one and builds
#    <OutputDir>\iPrtSc-Patch-<from>-to-<Version>.exe: an Inno setup holding only the files
#    that changed or are new, which deletes the files that are gone. It installs over <from>
#    only (iPrtSc.iss, PatchFrom), so a copy on <from> downloads a few MB instead of ~80.
#
# Prints nothing on its own output but the result: "<from>|<patch path>", or "" when there is
# no earlier release to compare with.

param(
    [Parameter(Mandatory)] [string]$Publish,     # the publish folder of this release
    [Parameter(Mandatory)] [string]$Version,
    [Parameter(Mandatory)] [string]$Iscc,
    [string]$FileLists = (Join-Path $PSScriptRoot "release-files"),
    [string]$OutputDir = (Join-Path $PSScriptRoot "Output"),
    [int]$Keep = 5                               # how many file lists to keep
)

$ErrorActionPreference = 'Stop'
$Publish = (Resolve-Path $Publish).Path.TrimEnd('\')

# ---- This release's files ----
$files = [ordered]@{}
Get-ChildItem $Publish -Recurse -File | Sort-Object FullName | ForEach-Object {
    $rel = $_.FullName.Substring($Publish.Length + 1)
    $files[$rel] = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
}
New-Item -ItemType Directory -Force $FileLists | Out-Null
[ordered]@{ version = $Version; files = $files } | ConvertTo-Json -Depth 3 |
    Set-Content (Join-Path $FileLists "$Version.json") -Encoding utf8
Write-Host "    recorded $($files.Count) files of $Version" -ForegroundColor DarkGray

# ---- The release to patch from: newest recorded version older than this one ----
$current = [version]$Version
$lists = Get-ChildItem $FileLists -Filter *.json | ForEach-Object {
    $v = $null
    if ([version]::TryParse($_.BaseName, [ref]$v)) { [pscustomobject]@{ Version = $v; Path = $_.FullName } }
} | Sort-Object Version
$lists | Select-Object -SkipLast $Keep | ForEach-Object { Remove-Item $_.Path }   # prune old lists
$prev = $lists | Where-Object { $_.Version -lt $current } | Select-Object -Last 1
if (-not $prev) {
    Write-Host "    no earlier release recorded: no patch this time" -ForegroundColor DarkGray
    return ""
}
$from = $prev.Version.ToString()
$old = (Get-Content $prev.Path -Raw | ConvertFrom-Json).files
$oldFiles = @{}
$old.PSObject.Properties | ForEach-Object { $oldFiles[$_.Name] = $_.Value }

# ---- Changed / new files into a staging folder, removed ones into the delete list ----
$stage = Join-Path $env:TEMP "iPrtSc-patch-$Version"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory $stage | Out-Null
$changed = 0; $bytes = 0
foreach ($rel in $files.Keys) {
    if ($oldFiles[$rel] -eq $files[$rel]) { continue }
    $dest = Join-Path $stage $rel
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Copy-Item (Join-Path $Publish $rel) $dest
    $changed++; $bytes += (Get-Item $dest).Length
}
$deletes = Join-Path $stage "..\iPrtSc-patch-$Version-deletes.iss"
$removed = @($oldFiles.Keys | Where-Object { -not $files.Contains($_) })
($removed | ForEach-Object { 'Type: files; Name: "{app}\' + $_.Replace('{', '{{') + '"' }) -join "`r`n" |
    Set-Content $deletes -Encoding utf8
Write-Host ("    patch {0} -> {1}: {2} changed files ({3:N1} MB), {4} removed" -f $from, $Version, $changed, ($bytes / 1MB), $removed.Count) -ForegroundColor DarkGray

if ($changed -eq 0) {
    # Inno needs at least one file; the exe is tiny.
    Copy-Item (Join-Path $Publish "iPrtSc.exe") $stage
}

& $Iscc /Q "/DMyAppVersion=$Version" "/DMyAppSource=$stage" "/DPatchFrom=$from" "/DPatchDeletes=$((Resolve-Path $deletes).Path)" "/O$OutputDir" (Join-Path $PSScriptRoot "iPrtSc.iss") | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compile of the patch failed." }
Remove-Item $stage -Recurse -Force
Remove-Item $deletes -Force

return "$from|$(Join-Path $OutputDir "iPrtSc-Patch-$from-to-$Version.exe")"
