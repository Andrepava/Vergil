<#
.SYNOPSIS
    Builds and stages the reproducible VERGIL 0.1.0-alpha Windows 11 x64 distribution package
    under release\VERGIL-0.1.0-alpha-win-x64\ and release\VERGIL-0.1.0-alpha-win-x64.zip
    with a complete SHA-256 manifest covering EVERY distributed payload file, without installing anything.
#>
[CmdletBinding()]
param(
    [string]$Version = '0.1.0-alpha'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot    = Split-Path -Parent $PSScriptRoot
$releaseBase = Join-Path $repoRoot 'release'
$distName    = "VERGIL-$Version-win-x64"
$distDir     = Join-Path $releaseBase $distName
$desktopOut  = Join-Path $distDir 'Desktop'
$elevatedOut = Join-Path $distDir 'Elevated'
$zipPath     = Join-Path $releaseBase "$distName.zip"

$launcherExe = Join-Path (Join-Path (Join-Path (Join-Path (Join-Path $repoRoot 'src') 'Vergil.Launcher') 'bin') 'Release') 'x64\Vergil.Launcher.exe'
if (-not (Test-Path -LiteralPath $launcherExe -PathType Leaf)) {
    throw "Native Vergil.Launcher.exe not found at '$launcherExe'. Build Vergil.Launcher (Release|x64) first."
}

Write-Host "Packaging $distName (unsigned educational alpha)..." -ForegroundColor Cyan

if (Test-Path -LiteralPath $distDir) {
    Remove-Item -LiteralPath $distDir -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

New-Item -ItemType Directory -Path $desktopOut -Force | Out-Null
New-Item -ItemType Directory -Path $elevatedOut -Force | Out-Null

# 1. Build frontend production bundle once.
Write-Host '[1/4] Building React/TypeScript frontend...'
Push-Location (Join-Path (Join-Path $repoRoot 'src') 'vergil-ui')
try {
    npm run build
    if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed.' }
} finally {
    Pop-Location
}

# 2. Publish self-contained win-x64 Vergil.Desktop (includes wwwroot/ and Assets/vergil.ico).
Write-Host '[2/4] Publishing self-contained Vergil.Desktop (win-x64)...'
dotnet publish (Join-Path (Join-Path (Join-Path $repoRoot 'src') 'Vergil.Desktop') 'Vergil.Desktop.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -p:SkipFrontendBuild=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -o $desktopOut
if ($LASTEXITCODE -ne 0) { throw 'Vergil.Desktop publish failed.' }

# 3. Publish self-contained win-x64 Vergil.Elevated + copy native Vergil.Launcher.exe.
Write-Host '[3/4] Publishing self-contained Vergil.Elevated (win-x64) and staging Vergil.Launcher.exe...'
dotnet publish (Join-Path (Join-Path (Join-Path $repoRoot 'src') 'Vergil.Elevated') 'Vergil.Elevated.csproj') `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false `
    -p:DebugType=none -p:DebugSymbols=false `
    -o $elevatedOut
if ($LASTEXITCODE -ne 0) { throw 'Vergil.Elevated publish failed.' }

Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $elevatedOut 'Vergil.Launcher.exe') -Force

# 4. Stage documentation, notices, hardened install/uninstall scripts, and complete SHA-256 manifest.
Write-Host '[4/4] Staging notices, hardened scripts, complete SHA-256 manifest, and ZIP archive...'
Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD_PARTY_NOTICES.md') -Destination (Join-Path $distDir 'THIRD_PARTY_NOTICES.md') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-Vergil.ps1') -Destination (Join-Path $distDir 'Install-Vergil.ps1') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Uninstall-Vergil.ps1') -Destination (Join-Path $distDir 'Uninstall-Vergil.ps1') -Force

$releaseNotes = @"
# VERGIL $Version — Windows 11 x64 Distribution (UNSIGNED)

> **UNSIGNED EDUCATIONAL ALPHA RELEASE**
> No Authenticode code-signing certificate is applied to these binaries or scripts.
> Windows SmartScreen or third-party antivirus suites (such as Avast Behavior Shield)
> may flag or prompt on unsigned local executables. Do NOT disable antivirus protections,
> add blanket exclusions, or change system-wide PowerShell execution policies.
>
> **Integrity vs. Authenticity Notice:** ``SHA256SUMS.txt`` covers every distributed file
> and allows ``Install-Vergil.ps1`` to verify package integrity against corruption or
> accidental/unauthorized file modifications inside the extracted directory. However,
> checksums alone do **not** establish cryptographic publisher authenticity for an unsigned release.

## Contents
- ``Desktop\`` — Self-contained .NET 10 WPF host (``Vergil.Desktop.exe``), WebView2 frontend bundle (``wwwroot\``), and native ``Assets\vergil.ico``.
- ``Elevated\`` — Native x64 C++ UAC launcher (``Vergil.Launcher.exe``) and self-contained isolated worker (``Vergil.Elevated.exe``).
- ``Install-Vergil.ps1`` — Fixed-boundary installer/upgrader targeting only trusted ``Program Files\VERGIL`` with full SHA-256 verification, protected Administrator-owned staging, restrictive NTFS ACL enforcement, and automatic rollback.
- ``Uninstall-Vergil.ps1`` — Fixed-boundary uninstaller removing only verified ``Program Files\VERGIL`` binaries and VERGIL-owned shortcut/startup entries while preserving ``%LOCALAPPDATA%\VERGIL`` user data.
- ``THIRD_PARTY_NOTICES.md`` — Required open-source and Microsoft component notices.
- ``SHA256SUMS.txt`` — Complete SHA-256 integrity manifest covering every distributed payload file.

## Prerequisites
- Windows 11 (x64)
- Evergreen Microsoft Edge WebView2 Runtime (pre-installed on Windows 11)
- No separate .NET 10 runtime installation required (self-contained distribution)

## Manual Installation / Upgrade (Windows PowerShell 5.1 Compatible)
Do not change system-wide PowerShell execution policy. Run per-invocation from an **Administrator** Windows PowerShell 5.1 prompt inside the extracted package folder:

````powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Vergil.ps1
````

Close the elevated prompt and launch **VERGIL** from the Start Menu as a standard user.
Existing ``%LOCALAPPDATA%\VERGIL`` data is preserved across upgrades.

## Manual Uninstallation (Windows PowerShell 5.1 Compatible)
From an **Administrator** Windows PowerShell 5.1 prompt:

````powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\VERGIL\Uninstall-Vergil.ps1"
````

## Optional Standard-User Local Data Removal
``Uninstall-Vergil.ps1`` never deletes user-writable ``%LOCALAPPDATA%\VERGIL`` directories from an elevated process.
To optionally delete local settings, SQLite history, and WebView2 cache, open a **standard (non-elevated)** Windows PowerShell 5.1 prompt and run:

````powershell
Remove-Item -LiteralPath (Join-Path `$env:LOCALAPPDATA 'VERGIL') -Recurse -Force
````
"@
Set-Content -LiteralPath (Join-Path $distDir 'RELEASE_NOTES.md') -Value $releaseNotes -Encoding UTF8

# Generate complete SHA256SUMS.txt covering EVERY distributed file in $distDir (excluding SHA256SUMS.txt itself).
$distFull = [System.IO.Path]::GetFullPath($distDir).TrimEnd('\')
$prefixLen = $distFull.Length + 1

$allFiles = New-Object 'System.Collections.Generic.List[string]'
$stack = New-Object System.Collections.Stack
$stack.Push($distFull)
while ($stack.Count -gt 0) {
    $dir = [string]$stack.Pop()
    foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
        $attrs = [System.IO.File]::GetAttributes($entry)
        if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to package reparse point/symlink: '$entry'."
        }
        if (($attrs -band [System.IO.FileAttributes]::Directory) -ne 0) {
            $stack.Push($entry)
        } else {
            $rel = $entry.Substring($prefixLen)
            if (-not [string]::Equals($rel, 'SHA256SUMS.txt', [System.StringComparison]::OrdinalIgnoreCase)) {
                $allFiles.Add($rel)
            }
        }
    }
}

$sortedRelPaths = $allFiles | Sort-Object { $_.ToLowerInvariant() }
$sumLines = New-Object 'System.Collections.Generic.List[string]'
foreach ($rel in $sortedRelPaths) {
    $full = Join-Path $distFull $rel
    $hash = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumLines.Add("$hash  $rel")
}

$manifestPath = Join-Path $distFull 'SHA256SUMS.txt'
Set-Content -LiteralPath $manifestPath -Value $sumLines -Encoding UTF8

# Self-verify generated package manifest using Install-Vergil.ps1's verifier before zipping.
. (Join-Path $PSScriptRoot 'Install-Vergil.ps1')
$verified = Test-VergilReleasePackageIntegrity -PackageRoot $distFull
Write-Host "  Manifest verified: $($verified.Count) / $($sortedRelPaths.Count) distributed payload files hashed & checked." -ForegroundColor Green

Compress-Archive -Path (Join-Path $distFull '*') -DestinationPath $zipPath -CompressionLevel Optimal

$zipSizeMiB = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1MB, 2)
Write-Host ''
Write-Host 'Release package created cleanly (NOT installed):' -ForegroundColor Green
Write-Host "  Folder  : $distFull"
Write-Host "  Archive : $zipPath ($zipSizeMiB MiB)"
Write-Host "  Manifest: $manifestPath ($($verified.Count) files; verifies integrity only, not authenticity)"
