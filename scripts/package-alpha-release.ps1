<#
.SYNOPSIS
    Builds and stages a verifiable VERGIL Windows 11 x64 distribution package
    under release\VERGIL-<Version>-win-x64\ and release\VERGIL-<Version>-win-x64.zip
    with clean-revision provenance, complete SHA-256 manifest, archive integrity verification,
    and separate final archive SHA-256 recording, without installing anything.
.DESCRIPTION
    Security & provenance guarantees (V-01, V-16):
    - Requires a clean, identified Git revision (rejects dirty working trees or untracked inputs).
    - Validates the release version against strict SemVer grammar and authoritative repository metadata.
    - Validates canonical output containment and rejects reparse-point ancestors before any cleanup or write.
    - Restricts cleanup strictly to verified VERGIL-generated packaging artifacts; preserves unrelated content.
    - Rebuilds frontend, native C++ launcher, and self-contained managed components cleanly from the
      same recorded revision (never accepts a stale pre-existing launcher or stale build outputs).
    - Embeds and verifies managed InformationalVersion (+<commit>) across distributed VERGIL assemblies.
    - Emits RELEASE_PROVENANCE.json with commit, version, toolchain versions, and dependency versions.
    - Generates SHA256SUMS.txt covering every distributed file, verifies the staged directory and the
      final ZIP archive against SHA256SUMS.txt, and records the final ZIP SHA-256 separately.
#>
[CmdletBinding()]
param(
    [string]$Version = '0.1.1-alpha'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

# C# 5-compatible Win32 helper for reparse-point and disk-object checks (PS 5.1 & PS 7+).
if (-not ('VergilPackageNative' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class VergilPackageNative
{
    private const uint FILE_READ_ATTRIBUTES         = 0x00000080;
    private const uint FILE_SHARE_ALL               = 0x00000007;
    private const uint OPEN_EXISTING                = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS   = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private const uint FILE_ATTRIBUTE_DIRECTORY     = 0x00000010;
    private const uint FILE_TYPE_DISK               = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle hFile);

    public static void AssertSafeDiskObject(string path, bool expectDirectory)
    {
        InspectSafeDiskObject(path, expectDirectory);
    }

    public static string GetDirectoryIdentity(string path)
    {
        BY_HANDLE_FILE_INFORMATION info = InspectSafeDiskObject(path, true);
        if (info.FileIndexHigh == 0 && info.FileIndexLow == 0)
            throw new InvalidOperationException("Directory has no usable filesystem identifier.");
        return String.Format("{0:X8}{1:X8}{2:X8}{3:X8}{4:X8}", info.VolumeSerialNumber, info.FileIndexHigh,
            info.FileIndexLow, info.CreationTime.dwHighDateTime, info.CreationTime.dwLowDateTime);
    }

    private static BY_HANDLE_FILE_INFORMATION InspectSafeDiskObject(string path, bool expectDirectory)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Filesystem path cannot be empty.");
        }

        SafeFileHandle handle = CreateFileW(
            path,
            FILE_READ_ATTRIBUTES,
            FILE_SHARE_ALL,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (handle == null || handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, "Unable to inspect filesystem object '" + path + "' (Win32 error " + err + ").");
        }

        using (handle)
        {
            if (GetFileType(handle) != FILE_TYPE_DISK)
            {
                throw new InvalidOperationException("Unsafe non-disk filesystem object rejected: '" + path + "'.");
            }

            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(handle, out info))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "GetFileInformationByHandle failed for '" + path + "' (Win32 error " + err + ").");
            }

            if ((info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                throw new InvalidOperationException("Reparse point, junction, or symbolic link rejected: '" + path + "'.");
            }

            bool isDir = (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (expectDirectory && !isDir)
            {
                throw new InvalidOperationException("Expected directory but found non-directory: '" + path + "'.");
            }
            if (!expectDirectory && isDir)
            {
                throw new InvalidOperationException("Expected regular file but found directory: '" + path + "'.");
            }
            if (!isDir && info.NumberOfLinks > 1)
            {
                throw new InvalidOperationException("Unexpected hard-linked file rejected (links=" + info.NumberOfLinks + "): '" + path + "'.");
            }
            return info;
        }
    }
}
"@
}

function Assert-VergilReleaseVersion {
    param(
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Version
    )

    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw 'Release version cannot be empty or whitespace.'
    }
    if ($Version.Length -gt 64) {
        throw "Release version exceeds maximum length (64): '$Version'."
    }
    if ($Version -match '[\s\\/:*?"<>|]') {
        throw "Release version contains forbidden path or whitespace characters: '$Version'."
    }
    # Strict SemVer 2.0 core + optional prerelease grammar compatible with 0.1.0-alpha.
    if ($Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*)?$') {
        throw "Release version '$Version' does not match required SemVer grammar (e.g. '0.1.0-alpha')."
    }

    return $Version
}

function Assert-VergilPackageNoReparseInChain {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][bool]$ExpectLeafDirectory
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw 'Path cannot be empty.'
    }
    if ($Path.StartsWith('\\')) {
        throw "UNC or device path rejected: '$Path'."
    }

    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $root = [System.IO.Path]::GetPathRoot($full)
    if ([string]::IsNullOrEmpty($root) -or $root.StartsWith('\\') -or ($root -notmatch '^[A-Za-z]:\\$')) {
        throw "Non-local drive path rejected: '$Path'."
    }

    $relative = $full.Substring($root.Length)
    if ([string]::IsNullOrEmpty($relative)) {
        return
    }

    $segments = $relative.Split('\')
    $current = $root.TrimEnd('\')
    for ($i = 0; $i -lt $segments.Length; $i++) {
        $current = $current + '\' + $segments[$i]
        $isLeaf = ($i -eq ($segments.Length - 1))
        if (Test-Path -LiteralPath $current) {
            $expectDir = if ($isLeaf) { $ExpectLeafDirectory } else { $true }
            [VergilPackageNative]::AssertSafeDiskObject($current, $expectDir)
        }
    }
}

function Assert-VergilPackageSafeSubtree {
    param(
        [Parameter(Mandatory = $true)][string]$RootDir
    )

    Assert-VergilPackageNoReparseInChain -Path $RootDir -ExpectLeafDirectory $true
    $stack = New-Object System.Collections.Stack
    $stack.Push([System.IO.Path]::GetFullPath($RootDir))
    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Reparse point, junction, or symbolic link rejected inside '$RootDir': '$entry'."
            }
            $isDir = ($attrs -band [System.IO.FileAttributes]::Directory) -ne 0
            [VergilPackageNative]::AssertSafeDiskObject($entry, $isDir)
            if ($isDir) {
                $stack.Push($entry)
            }
        }
    }
}

function Resolve-VergilSafePackagingDestination {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Version,
        [string]$ReleaseBase
    )

    $validatedVersion = Assert-VergilReleaseVersion -Version $Version

    if ([string]::IsNullOrWhiteSpace($RepoRoot) -or (-not (Test-Path -LiteralPath $RepoRoot -PathType Container))) {
        throw "Repository root does not exist or is not a directory: '$RepoRoot'."
    }
    $repoFull = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\')
    Assert-VergilPackageNoReparseInChain -Path $repoFull -ExpectLeafDirectory $true

    $expectedReleaseBase = Join-Path $repoFull 'release'
    if ([string]::IsNullOrWhiteSpace($ReleaseBase)) {
        $releaseBaseFull = $expectedReleaseBase
    } else {
        if ($ReleaseBase.StartsWith('\\')) {
            throw "UNC output root rejected: '$ReleaseBase'."
        }
        $releaseBaseFull = [System.IO.Path]::GetFullPath($ReleaseBase).TrimEnd('\')
    }

    # Strict canonical containment: output root MUST be exactly <RepoRoot>\release (no external or parent escape).
    if (-not [string]::Equals($releaseBaseFull, $expectedReleaseBase, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Unexpected packaging output root rejected: '$releaseBaseFull'. Output must remain strictly within '$expectedReleaseBase'."
    }

    Assert-VergilPackageNoReparseInChain -Path $releaseBaseFull -ExpectLeafDirectory $true

    $distName = "VERGIL-$validatedVersion-win-x64"
    $distDir  = [System.IO.Path]::GetFullPath((Join-Path $releaseBaseFull $distName)).TrimEnd('\')
    $zipPath  = [System.IO.Path]::GetFullPath((Join-Path $releaseBaseFull "$distName.zip"))
    $zipShaPath = [System.IO.Path]::GetFullPath((Join-Path $releaseBaseFull "$distName.zip.sha256"))
    $candidateMetaPath = [System.IO.Path]::GetFullPath((Join-Path $releaseBaseFull "$distName.provenance.json"))

    $boundaryPrefix = $releaseBaseFull + '\'
    foreach ($candidate in @($distDir, $zipPath, $zipShaPath, $candidateMetaPath)) {
        if (-not $candidate.StartsWith($boundaryPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Canonical containment check failed: '$candidate' escapes '$releaseBaseFull'."
        }
        $parent = [System.IO.Path]::GetDirectoryName($candidate).TrimEnd('\')
        if (-not [string]::Equals($parent, $releaseBaseFull, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Canonical containment check failed: '$candidate' is not a direct child of '$releaseBaseFull'."
        }
    }

    if (Test-Path -LiteralPath $distDir) {
        Assert-VergilPackageNoReparseInChain -Path $distDir -ExpectLeafDirectory $true
    }
    if (Test-Path -LiteralPath $zipPath) {
        Assert-VergilPackageNoReparseInChain -Path $zipPath -ExpectLeafDirectory $false
    }
    if (Test-Path -LiteralPath $zipShaPath) {
        Assert-VergilPackageNoReparseInChain -Path $zipShaPath -ExpectLeafDirectory $false
    }
    if (Test-Path -LiteralPath $candidateMetaPath) {
        Assert-VergilPackageNoReparseInChain -Path $candidateMetaPath -ExpectLeafDirectory $false
    }

    return New-Object PSObject -Property @{
        RepoRoot          = $repoFull
        ReleaseBase       = $releaseBaseFull
        Version           = $validatedVersion
        DistName          = $distName
        DistDir           = $distDir
        DesktopOut        = (Join-Path $distDir 'Desktop')
        ElevatedOut       = (Join-Path $distDir 'Elevated')
        ZipPath           = $zipPath
        ZipSha256Path     = $zipShaPath
        CandidateMetaPath = $candidateMetaPath
    }
}

function Read-VergilPackageManifestFile {
    param([Parameter(Mandatory = $true)][string]$ManifestPath)

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "Manifest not found: '$ManifestPath'."
    }
    [VergilPackageNative]::AssertSafeDiskObject($ManifestPath, $false)

    $lines = Get-Content -LiteralPath $ManifestPath -Encoding UTF8
    return ConvertFrom-VergilManifestLines $lines $ManifestPath
}

function ConvertFrom-VergilManifestLines {
    param($Lines, [string]$ManifestPath)
    if ($null -eq $lines -or @($lines).Count -eq 0) {
        throw "Manifest '$ManifestPath' is empty."
    }

    $entries = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rawLine in $lines) {
        $line = [string]$rawLine
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $trimmed = $line.Trim()
        if ($trimmed.StartsWith('#')) { continue }
        if ($trimmed -notmatch '^([0-9a-fA-F]{64})\s{2}(.+)$') {
            throw "Malformed manifest line in '$ManifestPath': '$trimmed'."
        }
        $hash = $Matches[1].ToLowerInvariant()
        $rel = $Matches[2].Replace('/', '\').Trim()
        if ([string]::IsNullOrWhiteSpace($rel) `
            -or [System.IO.Path]::IsPathRooted($rel) `
            -or $rel.StartsWith('\') `
            -or $rel.Contains(':') `
            -or ($rel.Split('\') -contains '..') `
            -or ($rel.Split('\') -contains '.') `
            -or [string]::Equals($rel, 'SHA256SUMS.txt', [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Unsafe relative path in manifest rejected: '$rel'."
        }
        if ($entries.ContainsKey($rel)) {
            throw "Duplicate manifest entry rejected: '$rel'."
        }
        $entries.Add($rel, $hash)
    }

    if ($entries.Count -eq 0) {
        throw "Manifest '$ManifestPath' contains no entries."
    }
    return $entries
}

function Assert-VergilArtifactProvenance {
    param($Document, $Manifest, [string]$Version)
    if ($Document.schemaVersion -ne 1 -or $Document.product -cne 'VERGIL' -or
        $Document.version -cne $Version -or $Document.gitCommit -notmatch '^[a-f0-9]{40}$' -or
        [string]::IsNullOrWhiteSpace($Document.gitBranch) -or $Document.targetRuntime -cne 'win-x64' -or
        $Document.gitTreeClean -isnot [bool] -or !$Document.gitTreeClean -or $Document.signed -isnot [bool] -or $Document.signed) {
        throw 'Invalid previous candidate provenance.'
    }
    foreach ($rel in @('Desktop\Vergil.Desktop.exe','Desktop\Vergil.Desktop.dll','Desktop\wwwroot\index.html',
                        'Elevated\Vergil.Launcher.exe','Elevated\Vergil.Elevated.exe','Elevated\Vergil.Elevated.dll')) {
        if (!$Document.components.PSObject.Properties[$rel]) { throw "Missing previous candidate component $rel." }
    }
    foreach ($field in $Document.components.PSObject.Properties) {
        if (!$Manifest.ContainsKey($field.Name) -or $Manifest[$field.Name] -ne $field.Value) {
            throw "Previous candidate provenance disagrees with manifest for $($field.Name)."
        }
    }
}

function Get-VergilManifestDirectories {
    param($Manifest)
    $dirs = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($rel in $Manifest.Keys) {
        $parent = [IO.Path]::GetDirectoryName($rel)
        while ($parent -and $dirs.Add($parent)) { $parent = [IO.Path]::GetDirectoryName($parent) }
    }
    return ,$dirs
}

function Test-VergilVerifiedPackagingDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$DistDir,
        [Parameter(Mandatory = $true)][string]$ReleaseBase
    )

    $releaseBaseFull = [System.IO.Path]::GetFullPath($ReleaseBase).TrimEnd('\')
    $distFull = [System.IO.Path]::GetFullPath($DistDir).TrimEnd('\')
    if (-not [string]::Equals([System.IO.Path]::GetDirectoryName($distFull).TrimEnd('\'), $releaseBaseFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing cleanup outside release directory '$releaseBaseFull': '$distFull'."
    }

    Assert-VergilPackageSafeSubtree -RootDir $distFull

    $manifestPath = Join-Path $distFull 'SHA256SUMS.txt'
    $provenancePath = Join-Path $distFull 'RELEASE_PROVENANCE.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "Refusing to remove '$distFull': missing VERGIL package manifest 'SHA256SUMS.txt'. Existing directory may contain unrelated content."
    }
    if (-not (Test-Path -LiteralPath $provenancePath -PathType Leaf)) {
        throw "Refusing to remove '$distFull': missing VERGIL provenance marker 'RELEASE_PROVENANCE.json'. Remove legacy or unrelated directory manually after inspection."
    }

    $prov = Get-Content -LiteralPath $provenancePath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($null -eq $prov -or $prov.product -ne 'VERGIL' -or $prov.schemaVersion -ne 1) {
        throw "Refusing to remove '$distFull': invalid VERGIL provenance marker in 'RELEASE_PROVENANCE.json'."
    }

    $manifest = Read-VergilPackageManifestFile -ManifestPath $manifestPath
    if (-not $manifest.ContainsKey('RELEASE_PROVENANCE.json') -or -not $manifest.ContainsKey('Desktop\Vergil.Desktop.exe')) {
        throw "Refusing to remove '$distFull': manifest does not identify a verified VERGIL package."
    }

    if ([IO.Path]::GetFileName($distFull) -cne "VERGIL-$($prov.version)-win-x64") { throw 'Previous distribution name and provenance disagree.' }
    Assert-VergilArtifactProvenance $prov $manifest (Assert-VergilReleaseVersion $prov.version)
    $directories = Get-VergilManifestDirectories $manifest
    # Verify EVERY file currently inside $distFull is owned by the verified manifest (no unrelated files).
    $prefixLen = $distFull.Length + 1
    $stack = New-Object System.Collections.Stack
    $stack.Push($distFull)
    $unexpected = New-Object 'System.Collections.Generic.List[string]'
    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            if (($attrs -band [System.IO.FileAttributes]::Directory) -ne 0) {
                if (!$directories.Contains($entry.Substring($prefixLen))) { throw "Unexpected directory in previous candidate: $entry." }
                $stack.Push($entry)
            } else {
                $rel = $entry.Substring($prefixLen)
                if ([string]::Equals($rel, 'SHA256SUMS.txt', [System.StringComparison]::OrdinalIgnoreCase)) {
                    continue
                }
                if (-not $manifest.ContainsKey($rel)) {
                    $unexpected.Add($rel)
                } elseif ((Get-FileHash -LiteralPath $entry).Hash -ne $manifest[$rel]) {
                    throw "Modified manifest-listed file in previous candidate: $rel."
                }
            }
        }
    }

    if ($unexpected.Count -gt 0) {
        throw "Refusing to remove '$distFull': unrelated or unexpected files detected ($(($unexpected -join ', ')))."
    }

    return $true
}

function Read-VergilCleanupEvidence {
    param($Record, $Dest)
    if ($Record.schemaVersion -ne 1 -or $Record.distName -cne $Dest.DistName -or
        $Record.directoryId -cnotmatch '^[A-F0-9]{40}$' -or $Record.companions -isnot [PSCustomObject]) {
        throw 'Invalid previous cleanup receipt.'
    }
    $companionNames = @($Dest.ZipPath,$Dest.ZipSha256Path,$Dest.CandidateMetaPath) | ForEach-Object { [IO.Path]::GetFileName($_) }
    foreach ($field in $Record.companions.PSObject.Properties) {
        if ($field.Name -cnotin $companionNames -or $field.Value -notmatch '^[a-f0-9]{64}$') { throw 'Invalid cleanup companion.' }
    }
    $manifestBytes = [Convert]::FromBase64String($Record.manifest)
    $provenanceBytes = [Convert]::FromBase64String($Record.provenance)
    $sha256 = [Security.Cryptography.SHA256]::Create()
    try {
        $manifestHash = [BitConverter]::ToString($sha256.ComputeHash($manifestBytes)).Replace('-','')
        $provenanceHash = [BitConverter]::ToString($sha256.ComputeHash($provenanceBytes)).Replace('-','')
    } finally { $sha256.Dispose() }
    $manifestText = [Text.Encoding]::UTF8.GetString($manifestBytes).TrimStart([char]0xFEFF)
    $entries = ConvertFrom-VergilManifestLines ($manifestText -split '\r?\n') 'cleanup receipt'
    $provenance = [Text.Encoding]::UTF8.GetString($provenanceBytes).TrimStart([char]0xFEFF) | ConvertFrom-Json
    Assert-VergilArtifactProvenance $provenance $entries $Dest.Version
    if (!$entries.ContainsKey('RELEASE_PROVENANCE.json') -or $entries['RELEASE_PROVENANCE.json'] -ne $provenanceHash) {
        throw 'Previous cleanup provenance and manifest disagree.'
    }
    return @{manifestHash=$manifestHash; provenanceHash=$provenanceHash}
}

function Assert-VergilCleanupReceiptHash {
    param([string]$Path, [string]$Expected)
    Assert-VergilPackageNoReparseInChain $Path $false
    if ((Get-FileHash -LiteralPath $Path -ErrorAction Stop).Hash -ne $Expected) {
        throw 'Previous cleanup receipt changed.'
    }
}

function Assert-VergilCleanupRemainder {
    param($Dest, $Record, $Evidence)
    Assert-VergilPackageNoReparseInChain $Dest.DistDir $true
    if ([VergilPackageNative]::GetDirectoryIdentity($Dest.DistDir) -cne $Record.directoryId) {
        throw 'Previous cleanup directory identity changed.'
    }
    foreach ($entry in [IO.Directory]::GetFileSystemEntries($Dest.DistDir)) {
        Assert-VergilPackageNoReparseInChain $entry $false
        $expected = switch -CaseSensitive ([IO.Path]::GetFileName($entry)) {
            'SHA256SUMS.txt' { $Evidence.manifestHash }
            'RELEASE_PROVENANCE.json' { $Evidence.provenanceHash }
            default { throw 'Unexpected content in previous cleanup directory.' }
        }
        if ((Get-FileHash -LiteralPath $entry).Hash -ne $expected) { throw 'Previous cleanup metadata changed.' }
    }
}

function Remove-VergilVerifiedPackagingArtifacts {
    param(
        [Parameter(Mandatory = $true)]$Destination,
        [scriptblock]$AfterRemoval
    )

    $dest = Resolve-VergilSafePackagingDestination -RepoRoot $Destination.RepoRoot -Version $Destination.Version
    $hasDir = Test-Path -LiteralPath $dest.DistDir
    $manifestPath = $null
    $manifest = $null
    $prov = $null
    $manifestHash = $null
    $sha = $null
    $sidecars = [ordered]@{}
    # This receipt covers only the final two metadata files and their original directory.
    $receiptPath = $dest.DistDir + '.cleanup.json'
    Assert-VergilPackageNoReparseInChain $receiptPath $false
    $record = $null
    if (Test-Path -LiteralPath $receiptPath) {
        $receiptHash = (Get-FileHash -LiteralPath $receiptPath).Hash
        $record = Get-Content -LiteralPath $receiptPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $evidence = Read-VergilCleanupEvidence $record $dest
        if ($hasDir) { Assert-VergilCleanupRemainder $dest $record $evidence }
    }
    if ($hasDir -and !$record) {
        $directoryId = [VergilPackageNative]::GetDirectoryIdentity($dest.DistDir)
        [void](Test-VergilVerifiedPackagingDirectory $dest.DistDir $dest.ReleaseBase)
        $manifestPath = Join-Path $dest.DistDir 'SHA256SUMS.txt'
        $manifestHash = (Get-FileHash -LiteralPath $manifestPath).Hash
        $manifest = Read-VergilPackageManifestFile $manifestPath
        $prov = Get-Content -LiteralPath (Join-Path $dest.DistDir 'RELEASE_PROVENANCE.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    $zipName = [IO.Path]::GetFileName($dest.ZipPath)
    if (Test-Path -LiteralPath $dest.ZipSha256Path) {
        $sidecars[$dest.ZipSha256Path] = (Get-FileHash -LiteralPath $dest.ZipSha256Path).Hash
        $line = (Get-Content -LiteralPath $dest.ZipSha256Path -Raw -Encoding UTF8).TrimEnd([char[]]"`r`n")
        if ($line -cnotmatch ('^([a-fA-F0-9]{64})  ' + [regex]::Escape($zipName) + '$')) { throw 'Previous checksum sidecar filename or format mismatch.' }
        $sha = $Matches[1]
    }
    if (Test-Path -LiteralPath $dest.ZipPath) {
        if (!$sha) { throw 'Previous archive missing matching sidecar.' }
        $sidecars[$dest.ZipPath] = $sha
        if ((Get-FileHash -LiteralPath $dest.ZipPath).Hash -ne $sha) { throw 'Previous archive hash mismatch.' }
        $tmpManifest = $null
        try {
            if (!$hasDir -or $record) {
                # Read only the two fixed metadata entries. All archive paths are checked by the ZIP verifier.
                $zip = [IO.Compression.ZipFile]::OpenRead($dest.ZipPath)
                try {
                    $tmpManifest = [IO.Path]::GetTempFileName()
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('SHA256SUMS.txt'),$tmpManifest,$true)
                    $manifestPath = $tmpManifest
                    $manifest = Read-VergilPackageManifestFile $tmpManifest
                    $reader = New-Object IO.StreamReader($zip.GetEntry('RELEASE_PROVENANCE.json').Open())
                    try { $prov = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
                    Assert-VergilArtifactProvenance $prov $manifest $dest.Version
                } finally { $zip.Dispose() }
            }
            $verified = Test-VergilZipArchiveAgainstManifest $dest.ZipPath $manifestPath
            if ($verified.ArchiveSha256 -ne $sha) { throw 'Previous archive changed during verification.' }
            $manifestHash = $verified.ManifestSha256
        } finally { if ($tmpManifest) { [IO.File]::Delete($tmpManifest) } }
    }
    if (Test-Path -LiteralPath $dest.CandidateMetaPath) {
        $sidecars[$dest.CandidateMetaPath] = (Get-FileHash -LiteralPath $dest.CandidateMetaPath).Hash
        $meta = Get-Content -LiteralPath $dest.CandidateMetaPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($meta.schemaVersion -ne 1 -or $meta.product -cne 'VERGIL' -or $meta.version -cne $dest.Version -or
            $meta.archiveFileName -cne $zipName -or $meta.gitCommit -notmatch '^[a-f0-9]{40}$' -or
            [string]::IsNullOrWhiteSpace($meta.gitBranch) -or $meta.signed -isnot [bool] -or $meta.signed -or
            $meta.archiveSha256 -notmatch '^[a-f0-9]{64}$' -or $meta.manifestSha256 -notmatch '^[a-f0-9]{64}$' -or
            $meta.verifiedFiles -le 0 -or ($sha -and $meta.archiveSha256 -ne $sha) -or
            ($manifestHash -and ($meta.manifestSha256 -ne $manifestHash -or $meta.verifiedFiles -ne $manifest.Count)) -or
            ($prov -and ($meta.gitCommit -ne $prov.gitCommit -or $meta.gitBranch -cne $prov.gitBranch))) {
            throw 'Contradictory previous archive provenance sidecar.'
        }
    }
    if ($record) {
        # A retry may see fewer companions, but never a new or changed one.
        foreach ($file in $sidecars.Keys) {
            $saved = $record.companions.PSObject.Properties[[IO.Path]::GetFileName($file)]
            if (!$saved -or $saved.Value -ne $sidecars[$file]) { throw 'Previous cleanup companion changed.' }
        }
        if ($manifest -and $manifestHash -ne $evidence.manifestHash) {
            throw 'Previous archive disagrees with cleanup receipt.'
        }
    }
    # Preflight is complete. Delete only the individually verified objects. A newly arrived child prevents directory removal.
    if ($hasDir -and !$record) {
        if ((Get-FileHash -LiteralPath $manifestPath).Hash -ne $manifestHash) { throw 'Previous manifest changed.' }
        [void](Test-VergilVerifiedPackagingDirectory $dest.DistDir $dest.ReleaseBase)
        $entries = @(Get-ChildItem -LiteralPath $dest.DistDir -Recurse -Force)
        $provenancePath = Join-Path $dest.DistDir 'RELEASE_PROVENANCE.json'
        $payload = @($entries | Where-Object { !$_.PSIsContainer -and $_.FullName -notin @($manifestPath,$provenancePath) })
        foreach ($entry in $payload) {
            $file = $entry.FullName
            Assert-VergilPackageNoReparseInChain $file $false
            $rel = $file.Substring($dest.DistDir.Length + 1)
            $expected = $manifest[$rel]
            if ((Get-FileHash -LiteralPath $file).Hash -ne $expected) { throw "Previous candidate changed: $rel." }
            [IO.File]::Delete($file)
            if ($AfterRemoval) { & $AfterRemoval $file }
        }
        $authorizedDirectories = Get-VergilManifestDirectories $manifest
        foreach ($entry in ($entries | Where-Object PSIsContainer | Sort-Object { $_.FullName.Length } -Descending)) {
            $dir = $entry.FullName
            Assert-VergilPackageNoReparseInChain $dir $true
            if (!$authorizedDirectories.Contains($dir.Substring($dest.DistDir.Length + 1))) { throw "Unexpected directory: $dir." }
            [IO.Directory]::Delete($dir)
        }
        $companions = [ordered]@{}
        foreach ($file in $sidecars.Keys) { $companions[[IO.Path]::GetFileName($file)] = $sidecars[$file] }
        $record = [ordered]@{
            schemaVersion=1; distName=$dest.DistName; directoryId=$directoryId
            manifest=[Convert]::ToBase64String([IO.File]::ReadAllBytes($manifestPath))
            provenance=[Convert]::ToBase64String([IO.File]::ReadAllBytes($provenancePath))
            companions=$companions
        }
        $receiptText = $record | ConvertTo-Json -Depth 4 -Compress
        $evidence = Read-VergilCleanupEvidence ($receiptText | ConvertFrom-Json) $dest
        if ($evidence.manifestHash -ne $manifestHash) { throw 'Previous manifest changed before cleanup receipt publication.' }
        Assert-VergilCleanupRemainder $dest $record $evidence
        # Publish on the same volume before removing either source of identity.
        $tempPath = Join-Path $dest.ReleaseBase ([IO.Path]::GetRandomFileName())
        $stream = [IO.File]::Open($tempPath,'CreateNew','Write','None')
        try {
            try {
                $bytes = [Text.Encoding]::UTF8.GetBytes($receiptText)
                $stream.Write($bytes,0,$bytes.Length)
                $stream.Flush($true)
            } finally { $stream.Dispose() }
            $receiptHash = (Get-FileHash -LiteralPath $tempPath).Hash
            [IO.File]::Move($tempPath,$receiptPath)
            $tempPath = $null
        } finally { if ($tempPath) { [IO.File]::Delete($tempPath) } }
    }
    if ($hasDir) {
        foreach ($name in @('RELEASE_PROVENANCE.json','SHA256SUMS.txt')) {
            Assert-VergilCleanupReceiptHash $receiptPath $receiptHash
            Assert-VergilCleanupRemainder $dest $record $evidence
            $file = Join-Path $dest.DistDir $name
            if ([IO.File]::Exists($file)) {
                [IO.File]::Delete($file)
                if ($AfterRemoval) { & $AfterRemoval $file }
            }
        }
        Assert-VergilCleanupReceiptHash $receiptPath $receiptHash
        Assert-VergilCleanupRemainder $dest $record $evidence
        [IO.Directory]::Delete($dest.DistDir)
    }
    foreach ($file in @($dest.ZipPath,$dest.CandidateMetaPath,$dest.ZipSha256Path)) {
        if (!$sidecars.Contains($file)) { continue }
        Assert-VergilPackageNoReparseInChain $file $false
        if ((Get-FileHash -LiteralPath $file).Hash -ne $sidecars[$file]) { throw "Previous artifact changed: $file." }
        [IO.File]::Delete($file)
    }
    if ($record) {
        Assert-VergilCleanupReceiptHash $receiptPath $receiptHash
        [IO.File]::Delete($receiptPath)
    }
}

function Assert-VergilCleanGitRevision {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot
    )

    if (-not (Test-Path -LiteralPath $RepoRoot -PathType Container)) {
        throw "Repository root not found: '$RepoRoot'."
    }
    $gitCmd = Get-Command git -ErrorAction SilentlyContinue
    if ($null -eq $gitCmd) {
        throw 'Git executable not found in PATH. Release packaging requires verifiable Git provenance.'
    }

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $inTree = (& git -C $RepoRoot rev-parse --is-inside-work-tree 2>$null)
        $inTreeExit = $LASTEXITCODE
        if ($inTreeExit -ne 0 -or ([string]$inTree).Trim() -ne 'true') {
            throw "Packaging rejected: '$RepoRoot' is not a verifiable Git work tree."
        }

        $commit = (& git -C $RepoRoot rev-parse --verify HEAD 2>$null)
        $commitExit = $LASTEXITCODE
        if ($commitExit -ne 0 -or [string]::IsNullOrWhiteSpace($commit) -or ([string]$commit).Trim() -notmatch '^[0-9a-f]{40}$') {
            throw "Packaging rejected: unable to resolve a valid 40-character HEAD commit SHA in '$RepoRoot'."
        }
        $commitSha = ([string]$commit).Trim()

        $branch = (& git -C $RepoRoot rev-parse --abbrev-ref HEAD 2>$null)
        if ($LASTEXITCODE -ne 0) { $branch = 'DETACHED' }
        $branchName = ([string]$branch).Trim()

        $statusLines = @(& git -C $RepoRoot status --porcelain=v1 --untracked-files=all 2>$null)
        $statusExit = $LASTEXITCODE
        if ($statusExit -ne 0) {
            throw "Packaging rejected: 'git status' failed for '$RepoRoot'."
        }
    } finally {
        $ErrorActionPreference = $prevEap
    }
    $dirtyLines = @($statusLines | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($dirtyLines.Count -gt 0) {
        $preview = ($dirtyLines | Select-Object -First 8) -join '; '
        throw "Packaging rejected: Git working tree is dirty ($($dirtyLines.Count) modified/untracked path(s): $preview). Commit or clean all changes before packaging a release."
    }

    return New-Object PSObject -Property @{
        CommitSha = $commitSha
        ShortSha  = $commitSha.Substring(0, 7)
        Branch    = $branchName
        IsClean   = $true
    }
}

function Assert-VergilRepositoryVersionConsistency {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$ExpectedVersion
    )

    $validated = Assert-VergilReleaseVersion -Version $ExpectedVersion
    $mismatches = New-Object 'System.Collections.Generic.List[string]'

    $csprojRelPaths = @(
        'src\Vergil.Core\Vergil.Core.csproj',
        'src\Vergil.Infrastructure\Vergil.Infrastructure.csproj',
        'src\Vergil.Elevated\Vergil.Elevated.csproj',
        'src\Vergil.Desktop\Vergil.Desktop.csproj'
    )
    foreach ($rel in $csprojRelPaths) {
        $full = Join-Path $RepoRoot $rel
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
            $mismatches.Add("Missing project file: $rel")
            continue
        }
        [xml]$xml = Get-Content -LiteralPath $full -Raw -Encoding UTF8
        $verNode = $xml.SelectSingleNode('/Project/PropertyGroup/Version')
        $actualVer = if ($null -ne $verNode) { $verNode.InnerText.Trim() } else { '' }
        if ($actualVer -ne $validated) {
            $mismatches.Add("$rel <Version>='$actualVer' (expected '$validated')")
        }
    }

    $pkgJsonPath = Join-Path $RepoRoot 'src\vergil-ui\package.json'
    if (Test-Path -LiteralPath $pkgJsonPath -PathType Leaf) {
        $pkg = Get-Content -LiteralPath $pkgJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($pkg.version -ne $validated) {
            $mismatches.Add("src\vergil-ui\package.json version='$($pkg.version)' (expected '$validated')")
        }
    } else {
        $mismatches.Add('Missing src\vergil-ui\package.json')
    }

    $lockJsonPath = Join-Path $RepoRoot 'src\vergil-ui\package-lock.json'
    if (Test-Path -LiteralPath $lockJsonPath -PathType Leaf) {
        $lockRaw = Get-Content -LiteralPath $lockJsonPath -Raw -Encoding UTF8
        $lockDict = $null
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            $lockDict = $lockRaw | ConvertFrom-Json -AsHashtable
        } else {
            Add-Type -AssemblyName System.Web.Extensions
            $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
            $ser.MaxJsonLength = [int]::MaxValue
            $lockDict = $ser.DeserializeObject($lockRaw)
        }
        $topVer = if ($lockDict.ContainsKey('version')) { [string]$lockDict['version'] } else { '' }
        if ($topVer -ne $validated) {
            $mismatches.Add("src\vergil-ui\package-lock.json version='$topVer' (expected '$validated')")
        }
        if ($lockDict.ContainsKey('packages') -and $null -ne $lockDict['packages'] -and $lockDict['packages'].ContainsKey('')) {
            $rootPkg = $lockDict['packages']['']
            $rootPkgVer = if ($null -ne $rootPkg -and $rootPkg.ContainsKey('version')) { [string]$rootPkg['version'] } else { '' }
            if ($rootPkgVer -ne $validated) {
                $mismatches.Add("src\vergil-ui\package-lock.json packages[''].version='$rootPkgVer' (expected '$validated')")
            }
        }
    } else {
        $mismatches.Add('Missing src\vergil-ui\package-lock.json')
    }

    if ($mismatches.Count -gt 0) {
        throw "Version metadata consistency check failed: $($mismatches -join '; ')."
    }

    return $true
}

function Assert-VergilFreshBuildArtifact {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][DateTime]$BuildStartedUtc,
        [string]$Label = 'build artifact'
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Required $Label not found after build: '$Path'."
    }
    [VergilPackageNative]::AssertSafeDiskObject($Path, $false)

    $item = Get-Item -LiteralPath $Path
    # Allow a 2-second filesystem timestamp granularity slack before BuildStartedUtc.
    if ($item.LastWriteTimeUtc -lt $BuildStartedUtc.AddSeconds(-2)) {
        throw "Stale $Label rejected: '$Path' (LastWriteTimeUtc=$($item.LastWriteTimeUtc.ToString('o')), BuildStartedUtc=$($BuildStartedUtc.ToString('o'))). All release binaries must be freshly built from the current clean revision."
    }

    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-VergilManagedAssemblyProvenance {
    param(
        [Parameter(Mandatory = $true)][string]$AssemblyPath,
        [Parameter(Mandatory = $true)][string]$ExpectedVersion,
        [Parameter(Mandatory = $true)][string]$ExpectedCommitSha
    )

    if (-not (Test-Path -LiteralPath $AssemblyPath -PathType Leaf)) {
        throw "Managed assembly missing for provenance verification: '$AssemblyPath'."
    }
    [VergilPackageNative]::AssertSafeDiskObject($AssemblyPath, $false)

    $fvi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($AssemblyPath)
    $expectedProductVersion = "$ExpectedVersion+$ExpectedCommitSha"
    $actualProductVersion = [string]$fvi.ProductVersion

    if (-not [string]::Equals($actualProductVersion, $expectedProductVersion, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Managed assembly provenance mismatch for '$AssemblyPath': ProductVersion='$actualProductVersion', expected '$expectedProductVersion'."
    }

    return $actualProductVersion
}

function Find-VergilMsBuildPath {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not [string]::IsNullOrWhiteSpace($vswhere) -and (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        $found = @(& $vswhere -all -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null)
        foreach ($candidate in $found) {
            if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path -LiteralPath $candidate.Trim() -PathType Leaf)) {
                return $candidate.Trim()
            }
        }
    }

    $cmd = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }

    throw 'Visual Studio MSBuild.exe not found. Native Vergil.Launcher.exe must be freshly compiled from the clean source revision (pre-existing binaries are rejected).'
}

function Get-VergilToolchainAndDependencyInventory {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [string]$MsBuildPath
    )

    $dotnetVer = try { (& dotnet --version 2>$null | Select-Object -First 1).Trim() } catch { 'unavailable' }
    $nodeVer   = try { (& node --version 2>$null | Select-Object -First 1).Trim() } catch { 'unavailable' }
    $npmVer    = try { (& npm --version 2>$null | Select-Object -First 1).Trim() } catch { 'unavailable' }
    $gitVer    = try { (& git --version 2>$null | Select-Object -First 1).Trim() } catch { 'unavailable' }
    $msbuildVer = 'unavailable'
    if (-not [string]::IsNullOrWhiteSpace($MsBuildPath) -and (Test-Path -LiteralPath $MsBuildPath -PathType Leaf)) {
        $msbuildVer = try { (& $MsBuildPath -version -nologo 2>$null | Select-Object -Last 1).Trim() } catch { 'unavailable' }
    }

    $nugetPackages = New-Object 'System.Collections.Generic.SortedDictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($projRel in @(
        'src\Vergil.Core\Vergil.Core.csproj',
        'src\Vergil.Infrastructure\Vergil.Infrastructure.csproj',
        'src\Vergil.Elevated\Vergil.Elevated.csproj',
        'src\Vergil.Desktop\Vergil.Desktop.csproj'
    )) {
        $projFull = Join-Path $RepoRoot $projRel
        if (Test-Path -LiteralPath $projFull -PathType Leaf) {
            [xml]$xml = Get-Content -LiteralPath $projFull -Raw -Encoding UTF8
            foreach ($node in $xml.SelectNodes('//PackageReference')) {
                $id = $node.GetAttribute('Include')
                $ver = $node.GetAttribute('Version')
                if (-not [string]::IsNullOrWhiteSpace($id) -and -not [string]::IsNullOrWhiteSpace($ver)) {
                    $nugetPackages[$id] = $ver
                }
            }
        }
    }

    $npmProdPackages = New-Object 'System.Collections.Generic.SortedDictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $lockPath = Join-Path $RepoRoot 'src\vergil-ui\package-lock.json'
    if (Test-Path -LiteralPath $lockPath -PathType Leaf) {
        $lockRaw = Get-Content -LiteralPath $lockPath -Raw -Encoding UTF8
        $lockDict = $null
        if ($PSVersionTable.PSVersion.Major -ge 7) {
            $lockDict = $lockRaw | ConvertFrom-Json -AsHashtable
        } else {
            Add-Type -AssemblyName System.Web.Extensions
            $ser = New-Object System.Web.Script.Serialization.JavaScriptSerializer
            $ser.MaxJsonLength = [int]::MaxValue
            $lockDict = $ser.DeserializeObject($lockRaw)
        }
        if ($null -ne $lockDict -and $lockDict.ContainsKey('packages') -and $null -ne $lockDict['packages']) {
            foreach ($key in $lockDict['packages'].Keys) {
                if ([string]::IsNullOrEmpty($key)) { continue }
                $val = $lockDict['packages'][$key]
                $isDev = $false
                if ($null -ne $val -and $val.ContainsKey('dev') -and [bool]$val['dev']) { $isDev = $true }
                if (-not $isDev -and $null -ne $val -and $val.ContainsKey('version')) {
                    $pkgName = $key -replace '^node_modules/', ''
                    $npmProdPackages[$pkgName] = [string]$val['version']
                }
            }
        }
    }

    $nugetHash = [ordered]@{}
    foreach ($kv in $nugetPackages.GetEnumerator()) { $nugetHash[$kv.Key] = $kv.Value }
    $npmHash = [ordered]@{}
    foreach ($kv in $npmProdPackages.GetEnumerator()) { $npmHash[$kv.Key] = $kv.Value }

    return [ordered]@{
        toolchains = [ordered]@{
            dotnetSdk  = $dotnetVer
            node       = $nodeVer
            npm        = $npmVer
            msbuild    = $msbuildVer
            git        = $gitVer
            powershell = $PSVersionTable.PSVersion.ToString()
            os         = [System.Environment]::OSVersion.VersionString
        }
        dependencies = [ordered]@{
            nugetDirect        = $nugetHash
            frontendProduction = $npmHash
        }
    }
}

function New-VergilPackageSha256Manifest {
    param(
        [Parameter(Mandatory = $true)][string]$DistDir
    )

    $distFull = [System.IO.Path]::GetFullPath($DistDir).TrimEnd('\')
    Assert-VergilPackageSafeSubtree -RootDir $distFull
    $prefixLen = $distFull.Length + 1

    $allFiles = New-Object 'System.Collections.Generic.List[string]'
    $stack = New-Object System.Collections.Stack
    $stack.Push($distFull)
    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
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

    $sortedRelPaths = @($allFiles | Sort-Object { $_.ToLowerInvariant() })
    $sumLines = New-Object 'System.Collections.Generic.List[string]'
    foreach ($rel in $sortedRelPaths) {
        $full = Join-Path $distFull $rel
        $hash = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
        $sumLines.Add("$hash  $rel")
    }

    $manifestPath = Join-Path $distFull 'SHA256SUMS.txt'
    Set-Content -LiteralPath $manifestPath -Value $sumLines -Encoding UTF8
    return New-Object PSObject -Property @{
        ManifestPath = $manifestPath
        FileCount    = $sortedRelPaths.Count
        ManifestHash = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

function Test-VergilZipArchiveAgainstManifest {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string]$ManifestPath
    )

    if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
        throw "Archive not found: '$ZipPath'."
    }
    Assert-VergilPackageNoReparseInChain -Path $ZipPath -ExpectLeafDirectory $false
    $expectedManifest = Read-VergilPackageManifestFile -ManifestPath $ManifestPath
    $expectedManifestHash = (Get-FileHash -LiteralPath $ManifestPath -Algorithm SHA256).Hash.ToLowerInvariant()

    $directories = Get-VergilManifestDirectories $expectedManifest
    $seenFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $manifestSeenInZip = $false

    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $zip.Entries) {
            $rawName = $entry.FullName
            # Skip directory entries (ending in / or \)
            if ([string]::IsNullOrEmpty($entry.Name) -and ($rawName.EndsWith('/') -or $rawName.EndsWith('\'))) {
                if (!$directories.Contains($rawName.Replace('/','\').TrimEnd('\'))) { throw "Unexpected directory in release archive: $rawName." }
                continue
            }

            $normalized = $rawName.Replace('/', '\').TrimStart()
            if ([string]::IsNullOrWhiteSpace($normalized) `
                -or [System.IO.Path]::IsPathRooted($normalized) `
                -or $normalized.StartsWith('\') `
                -or $normalized.Contains(':') `
                -or ($normalized.Split('\') -contains '..') `
                -or ($normalized.Split('\') -contains '.')) {
                throw "Unsafe ZIP entry path rejected: '$rawName'."
            }

            if ([string]::Equals($normalized, 'SHA256SUMS.txt', [System.StringComparison]::OrdinalIgnoreCase)) {
                if ($manifestSeenInZip) {
                    throw "Duplicate SHA256SUMS.txt entry in archive '$ZipPath'."
                }
                $manifestSeenInZip = $true
                $sha = [System.Security.Cryptography.SHA256]::Create()
                try {
                    $stream = $entry.Open()
                    try {
                        $hashBytes = $sha.ComputeHash($stream)
                    } finally {
                        $stream.Dispose()
                    }
                    $actualManifestHash = ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').ToLowerInvariant()
                    if (-not [string]::Equals($actualManifestHash, $expectedManifestHash, [System.StringComparison]::Ordinal)) {
                        throw "Archive SHA256SUMS.txt hash mismatch (expected $expectedManifestHash, got $actualManifestHash)."
                    }
                } finally {
                    $sha.Dispose()
                }
                continue
            }

            if (-not $seenFiles.Add($normalized)) {
                throw "Duplicate archive entry rejected: '$normalized'."
            }

            if (-not $expectedManifest.ContainsKey($normalized)) {
                throw "Unexpected file in release archive not listed in SHA256SUMS.txt: '$normalized'."
            }

            $expectedHash = $expectedManifest[$normalized]
            $sha = [System.Security.Cryptography.SHA256]::Create()
            try {
                $stream = $entry.Open()
                try {
                    $hashBytes = $sha.ComputeHash($stream)
                } finally {
                    $stream.Dispose()
                }
                $actualHash = ([System.BitConverter]::ToString($hashBytes)).Replace('-', '').ToLowerInvariant()
                if (-not [string]::Equals($actualHash, $expectedHash, [System.StringComparison]::Ordinal)) {
                    throw "Archive entry SHA-256 mismatch for '$normalized' (expected $expectedHash, got $actualHash)."
                }
            } finally {
                $sha.Dispose()
            }
        }
    } finally {
        $zip.Dispose()
    }

    if (-not $manifestSeenInZip) {
        throw "Archive '$ZipPath' is missing SHA256SUMS.txt."
    }

    foreach ($expectedRel in $expectedManifest.Keys) {
        if (-not $seenFiles.Contains($expectedRel)) {
            throw "Archive '$ZipPath' is missing expected file declared in SHA256SUMS.txt: '$expectedRel'."
        }
    }

    $zipSha256 = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    return New-Object PSObject -Property @{
        VerifiedFileCount = $seenFiles.Count
        ArchiveSha256     = $zipSha256
        ManifestSha256    = $expectedManifestHash
    }
}

function Write-VergilArchiveSidecarAndProvenance {
    param(
        [Parameter(Mandatory = $true)]$Destination,
        [Parameter(Mandatory = $true)][string]$CommitSha,
        [Parameter(Mandatory = $true)][string]$Branch,
        [Parameter(Mandatory = $true)]$ArchiveVerification
    )

    $zipFileName = [System.IO.Path]::GetFileName($Destination.ZipPath)
    Set-Content -LiteralPath $Destination.ZipSha256Path -Value ("$($ArchiveVerification.ArchiveSha256)  $zipFileName") -Encoding UTF8

    $candidateRecord = [ordered]@{
        schemaVersion    = 1
        product          = 'VERGIL'
        version          = $Destination.Version
        gitCommit        = $CommitSha
        gitBranch        = $Branch
        archiveFileName  = $zipFileName
        archiveSha256    = $ArchiveVerification.ArchiveSha256
        manifestSha256   = $ArchiveVerification.ManifestSha256
        verifiedFiles    = $ArchiveVerification.VerifiedFileCount
        signed           = $false
        recordedUtc      = [DateTime]::UtcNow.ToString('o')
    }
    Set-Content -LiteralPath $Destination.CandidateMetaPath -Value ($candidateRecord | ConvertTo-Json -Depth 6) -Encoding UTF8
}

function Invoke-VergilNativeCommand {
    param(
        [Parameter(Mandatory = $true)][string]$Command,
        [string[]]$Arguments = @(),
        [Parameter(Mandatory = $true)][string]$WorkingDirectory
    )

    if ([string]::IsNullOrWhiteSpace($WorkingDirectory) -or (-not (Test-Path -LiteralPath $WorkingDirectory -PathType Container))) {
        throw "Working directory not found for native command '$Command': '$WorkingDirectory'."
    }

    $resolvedCmd = $null
    try {
        $cmdInfo = Get-Command -Name $Command -ErrorAction Stop | Select-Object -First 1
        if ($null -eq $cmdInfo) {
            throw "Command '$Command' could not be resolved."
        }
        $resolvedCmd = if (-not [string]::IsNullOrWhiteSpace($cmdInfo.Source)) { $cmdInfo.Source } else { $Command }
    } catch {
        throw "Failed to launch native command '$Command': $($_.Exception.Message)"
    }

    Push-Location -LiteralPath $WorkingDirectory
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $global:LASTEXITCODE = $null
        try {
            & $resolvedCmd @Arguments 2>&1 | ForEach-Object {
                Write-Host ([string]$_)
            }
            $rawExit = $LASTEXITCODE
        } catch {
            throw "Failed to launch native command '$Command': $($_.Exception.Message)"
        }
        if ($null -eq $rawExit) {
            throw "Native command '$Command' did not report a numeric exit code."
        }
        return [int]$rawExit
    } finally {
        $ErrorActionPreference = $prevEap
        Pop-Location
    }
}

function Invoke-VergilFrontendReleaseBuild {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][DateTime]$BuildStartedUtc,
        [string]$NpmCommand = 'npm',
        [scriptblock]$NpmCommandRunner
    )

    $repoFull = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\')
    $frontendDir = Join-Path $repoFull 'src\vergil-ui'
    $pkgJsonPath = Join-Path $frontendDir 'package.json'
    $lockJsonPath = Join-Path $frontendDir 'package-lock.json'
    $wwwrootDir = Join-Path $repoFull 'src\Vergil.Desktop\wwwroot'

    if (-not (Test-Path -LiteralPath $pkgJsonPath -PathType Leaf)) {
        throw "Frontend package.json not found: '$pkgJsonPath'."
    }
    if (-not (Test-Path -LiteralPath $lockJsonPath -PathType Leaf)) {
        throw "Frontend lockfile package-lock.json not found: '$lockJsonPath'. Release builds require lockfile-based dependency restoration via 'npm ci'."
    }
    Assert-VergilPackageNoReparseInChain -Path $frontendDir -ExpectLeafDirectory $true
    [VergilPackageNative]::AssertSafeDiskObject($pkgJsonPath, $false)
    [VergilPackageNative]::AssertSafeDiskObject($lockJsonPath, $false)
    $lockSha256 = (Get-FileHash -LiteralPath $lockJsonPath -Algorithm SHA256).Hash.ToLowerInvariant()

    if (Test-Path -LiteralPath $wwwrootDir) {
        Assert-VergilPackageSafeSubtree -RootDir $wwwrootDir
        Remove-Item -LiteralPath $wwwrootDir -Recurse -Force
    }

    $invokeNpm = {
        param([string[]]$NpmArgs, [string]$WorkingDir)
        if ($null -ne $NpmCommandRunner) {
            $rawResult = @(& $NpmCommandRunner $NpmArgs $WorkingDir)
            if ($rawResult.Count -ne 1 -or ($rawResult[0] -isnot [int] -and $rawResult[0] -isnot [long])) {
                throw "Custom npm runner must return a single numeric exit code."
            }
            return [int]$rawResult[0]
        }
        return (Invoke-VergilNativeCommand -Command $NpmCommand -Arguments $NpmArgs -WorkingDirectory $WorkingDir)
    }

    # 1. Restore frontend dependencies strictly from the committed package-lock.json (never trust stale node_modules).
    $ciExit = & $invokeNpm @('ci') $frontendDir
    if ($ciExit -isnot [int] -or $ciExit -ne 0) {
        throw "Frontend dependency restoration ('npm ci') failed with exit code $ciExit. Release packaging cannot proceed with unverified or stale node_modules."
    }

    # 2. Build production frontend bundle after clean lockfile restoration.
    $buildExit = & $invokeNpm @('run', 'build') $frontendDir
    if ($buildExit -isnot [int] -or $buildExit -ne 0) {
        throw "Frontend production build ('npm run build') failed with exit code $buildExit."
    }

    $frontendIndexPath = Join-Path $wwwrootDir 'index.html'
    $indexSha = Assert-VergilFreshBuildArtifact -Path $frontendIndexPath -BuildStartedUtc $BuildStartedUtc -Label 'frontend wwwroot\index.html'

    return New-Object PSObject -Property @{
        DependenciesRestoredFromLockfile = $true
        LockfileSha256                   = $lockSha256
        IndexHtmlSha256                  = $indexSha
    }
}

function Assert-VergilReleaseRevisionUnchanged {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$ExpectedCommitSha,
        [Parameter(Mandatory = $true)][string]$ExpectedVersion
    )

    $currentGit = Assert-VergilCleanGitRevision -RepoRoot $RepoRoot
    if (-not [string]::Equals($currentGit.CommitSha, $ExpectedCommitSha, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Packaging rejected: source revision changed during packaging (initial commit '$ExpectedCommitSha', current HEAD '$($currentGit.CommitSha)')."
    }
    [void](Assert-VergilRepositoryVersionConsistency -RepoRoot $RepoRoot -ExpectedVersion $ExpectedVersion)
    return $currentGit
}

function Publish-VergilManagedHost {
    param(
        [string]$RepoRoot,
        [ValidateSet('Desktop', 'Elevated')][string]$HostName,
        [string]$Destination,
        [string]$ReleaseVersion,
        [string]$CommitSha
    )
    $project = Join-Path $RepoRoot "src\Vergil.$HostName\Vergil.$HostName.csproj"
    $common = @($project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishSingleFile=false', '-p:DebugType=none', '-p:DebugSymbols=false',
        "-p:Version=$ReleaseVersion", "-p:InformationalVersion=$ReleaseVersion+$CommitSha",
        "-p:SourceRevisionId=$CommitSha", '-p:IncludeSourceRevisionInInformationalVersion=false')
    if ($HostName -eq 'Desktop') { $common += '-p:SkipFrontendBuild=true' }
    $code = Invoke-VergilNativeCommand -Command dotnet -Arguments (@('build', '--no-incremental') + $common) -WorkingDirectory $RepoRoot
    if ($code -ne 0) { throw "Vergil.$HostName build failed with exit code $code." }
    $code = Invoke-VergilNativeCommand -Command dotnet -Arguments (@('publish', '--no-build') + $common + @('-o', $Destination)) -WorkingDirectory $RepoRoot
    if ($code -ne 0) { throw "Vergil.$HostName publish failed with exit code $code." }
}

function Copy-VergilPackageSupportFiles {
    param([string]$RepoRoot, [string]$Destination)
    foreach ($relative in @('THIRD_PARTY_NOTICES.md', 'scripts\Install-Vergil.ps1', 'scripts\Uninstall-Vergil.ps1')) {
        Copy-Item -LiteralPath (Join-Path $RepoRoot $relative) -Destination $Destination -Force
    }
}

function Invoke-VergilReleasePackaging {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$Version
    )

    # 1. Validate version grammar, canonical destination containment, clean Git revision, and version alignment.
    $dest = Resolve-VergilSafePackagingDestination -RepoRoot $RepoRoot -Version $Version
    $gitInfo = Assert-VergilCleanGitRevision -RepoRoot $dest.RepoRoot
    [void](Assert-VergilRepositoryVersionConsistency -RepoRoot $dest.RepoRoot -ExpectedVersion $dest.Version)
    $msbuildPath = Find-VergilMsBuildPath

    Write-Host "Packaging $($dest.DistName) from clean commit $($gitInfo.ShortSha) ($($gitInfo.Branch))..." -ForegroundColor Cyan

    # 2. Remove ONLY verified previous VERGIL artifacts (preserves unrelated content).
    if (-not (Test-Path -LiteralPath $dest.ReleaseBase)) {
        [void][System.IO.Directory]::CreateDirectory($dest.ReleaseBase)
    }
    Remove-VergilVerifiedPackagingArtifacts -Destination $dest

    $buildStartedUtc = [DateTime]::UtcNow
    [void][System.IO.Directory]::CreateDirectory($dest.DesktopOut)
    [void][System.IO.Directory]::CreateDirectory($dest.ElevatedOut)

    # 3. Clean & build native C++ launcher from the exact clean revision (never reuse stale launcher binary).
    Write-Host '[1/5] Rebuilding native C++ Vergil.Launcher (Release|x64)...'
    $launcherDir = Join-Path $dest.RepoRoot 'src\Vergil.Launcher'
    $launcherVcxproj = Join-Path $launcherDir 'Vergil.Launcher.vcxproj'
    $launcherBinDir = Join-Path $launcherDir 'bin\Release\x64'
    $launcherObjDir = Join-Path $launcherDir 'obj\Release\x64'
    $launcherExe = Join-Path $launcherBinDir 'Vergil.Launcher.exe'

    if (Test-Path -LiteralPath $launcherBinDir) {
        Assert-VergilPackageSafeSubtree -RootDir $launcherBinDir
        Remove-Item -LiteralPath $launcherBinDir -Recurse -Force
    }
    if (Test-Path -LiteralPath $launcherObjDir) {
        Assert-VergilPackageSafeSubtree -RootDir $launcherObjDir
        Remove-Item -LiteralPath $launcherObjDir -Recurse -Force
    }

    $msbuildExit = Invoke-VergilNativeCommand `
        -Command $msbuildPath `
        -Arguments @($launcherVcxproj, '/t:Rebuild', '/p:Configuration=Release', '/p:Platform=x64', '/nologo', '/v:minimal') `
        -WorkingDirectory $dest.RepoRoot
    if ($msbuildExit -ne 0) { throw "Native Vergil.Launcher rebuild failed with exit code $msbuildExit." }
    $launcherSha = Assert-VergilFreshBuildArtifact -Path $launcherExe -BuildStartedUtc $buildStartedUtc -Label 'native Vergil.Launcher.exe'

    # 4. Restore frontend dependencies from committed package-lock.json (npm ci), clean wwwroot, and build bundle.
    Write-Host '[2/5] Restoring frontend dependencies (npm ci) and building React/TypeScript frontend (clean wwwroot)...'
    $frontendResult = Invoke-VergilFrontendReleaseBuild -RepoRoot $dest.RepoRoot -BuildStartedUtc $buildStartedUtc

    # 5. Clean-publish self-contained win-x64 Vergil.Desktop and Vergil.Elevated with embedded commit SHA.
    foreach ($component in @('Desktop', 'Elevated')) {
        Write-Host "Publishing self-contained Vergil.$component (win-x64)..."
        Publish-VergilManagedHost -RepoRoot $dest.RepoRoot -HostName $component -Destination (Join-Path $dest.DistDir $component) -ReleaseVersion $dest.Version -CommitSha $gitInfo.CommitSha
    }

    Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $dest.ElevatedOut 'Vergil.Launcher.exe') -Force

    # Verify freshness and embedded commit provenance of every compiled VERGIL component.
    $desktopExeSha  = Assert-VergilFreshBuildArtifact -Path (Join-Path $dest.DesktopOut 'Vergil.Desktop.exe') -BuildStartedUtc $buildStartedUtc -Label 'Desktop\Vergil.Desktop.exe'
    $desktopDllSha  = Assert-VergilFreshBuildArtifact -Path (Join-Path $dest.DesktopOut 'Vergil.Desktop.dll') -BuildStartedUtc $buildStartedUtc -Label 'Desktop\Vergil.Desktop.dll'
    $elevatedExeSha = Assert-VergilFreshBuildArtifact -Path (Join-Path $dest.ElevatedOut 'Vergil.Elevated.exe') -BuildStartedUtc $buildStartedUtc -Label 'Elevated\Vergil.Elevated.exe'
    $elevatedDllSha = Assert-VergilFreshBuildArtifact -Path (Join-Path $dest.ElevatedOut 'Vergil.Elevated.dll') -BuildStartedUtc $buildStartedUtc -Label 'Elevated\Vergil.Elevated.dll'
    $stagedIndexSha = Assert-VergilFreshBuildArtifact -Path (Join-Path $dest.DesktopOut 'wwwroot\index.html') -BuildStartedUtc $buildStartedUtc -Label 'Desktop\wwwroot\index.html'

    foreach ($asmPath in @(
        (Join-Path $dest.DesktopOut 'Vergil.Desktop.dll'),
        (Join-Path $dest.DesktopOut 'Vergil.Core.dll'),
        (Join-Path $dest.DesktopOut 'Vergil.Infrastructure.dll'),
        (Join-Path $dest.ElevatedOut 'Vergil.Elevated.dll'),
        (Join-Path $dest.ElevatedOut 'Vergil.Core.dll')
    )) {
        [void](Assert-VergilManagedAssemblyProvenance -AssemblyPath $asmPath -ExpectedVersion $dest.Version -ExpectedCommitSha $gitInfo.CommitSha)
    }

    # 6. Revalidate source revision and clean working tree BEFORE finalizing release candidate artifacts!
    [void](Assert-VergilReleaseRevisionUnchanged -RepoRoot $dest.RepoRoot -ExpectedCommitSha $gitInfo.CommitSha -ExpectedVersion $dest.Version)

    # 7. Stage notices, hardened scripts, provenance metadata, release notes, complete SHA-256 manifest, and verified ZIP archive.
    Write-Host '[5/5] Staging notices, scripts, provenance metadata, SHA256SUMS.txt, and verified ZIP archive...'
    Copy-VergilPackageSupportFiles -RepoRoot $dest.RepoRoot -Destination $dest.DistDir

    $inv = Get-VergilToolchainAndDependencyInventory -RepoRoot $dest.RepoRoot -MsBuildPath $msbuildPath
    $provenanceDoc = [ordered]@{
        schemaVersion                   = 1
        product                         = 'VERGIL'
        version                         = $dest.Version
        gitCommit                       = $gitInfo.CommitSha
        gitBranch                       = $gitInfo.Branch
        gitTreeClean                    = $true
        builtUtc                        = $buildStartedUtc.ToString('o')
        targetRuntime                   = 'win-x64'
        signed                          = $false
        frontendDependencyRestoration   = 'npm ci'
        frontendLockfileSha256          = $frontendResult.LockfileSha256
        toolchains                      = $inv.toolchains
        dependencies                    = $inv.dependencies
        components                      = [ordered]@{
            'Desktop\Vergil.Desktop.exe'   = $desktopExeSha
            'Desktop\Vergil.Desktop.dll'   = $desktopDllSha
            'Desktop\wwwroot\index.html'   = $stagedIndexSha
            'Elevated\Vergil.Launcher.exe' = $launcherSha
            'Elevated\Vergil.Elevated.exe' = $elevatedExeSha
            'Elevated\Vergil.Elevated.dll' = $elevatedDllSha
        }
    }
    Set-Content -LiteralPath (Join-Path $dest.DistDir 'RELEASE_PROVENANCE.json') -Value ($provenanceDoc | ConvertTo-Json -Depth 8) -Encoding UTF8

    $releaseNotes = @"
# VERGIL $($dest.Version) — Windows 11 x64 Distribution (UNSIGNED)

> **UNSIGNED EDUCATIONAL ALPHA RELEASE**
> - **Source Commit:** ``$($gitInfo.CommitSha)``
> - **Signing Status:** No Authenticode code-signing certificate is applied to these binaries or scripts.
> - Windows SmartScreen or third-party antivirus suites may prompt on unsigned local executables.
>   Do NOT disable antivirus protections, add blanket exclusions, or change system-wide PowerShell execution policies.
> - **Integrity vs. Authenticity Notice:** ``SHA256SUMS.txt`` and the separate ``.zip.sha256`` file
>   verify package integrity against corruption or accidental/unauthorized modification, but do **not**
>   establish cryptographic publisher authenticity for an unsigned release.

## Contents
- ``Desktop\`` — Self-contained .NET 10 WPF host (``Vergil.Desktop.exe``), WebView2 frontend bundle (``wwwroot\``), and ``Assets\vergil.ico``.
- ``Elevated\`` — Native x64 C++ UAC launcher (``Vergil.Launcher.exe``) and self-contained isolated worker (``Vergil.Elevated.exe``).
- ``Install-Vergil.ps1`` — Fixed-boundary installer/upgrader targeting ``C:\Program Files\VERGIL`` (flattening ``Desktop\`` into ``C:\Program Files\VERGIL\`` and placing elevated components under ``C:\Program Files\VERGIL\Elevated\``) with SHA-256 verification, persistent installation inventory, shared transaction locking, restrictive NTFS ACL enforcement, and recoverable rollback.
- ``Uninstall-Vergil.ps1`` — Fixed-boundary uninstaller removing only verified VERGIL-owned content under ``C:\Program Files\VERGIL`` and verified VERGIL-owned shortcut/startup entries while preserving ``%LOCALAPPDATA%\VERGIL`` user data.
- ``RELEASE_PROVENANCE.json`` — Build revision, toolchain, dependency, and component SHA-256 metadata.
- ``THIRD_PARTY_NOTICES.md`` — VERGIL MIT license and third-party component notices.
- ``SHA256SUMS.txt`` — Complete SHA-256 integrity manifest covering every distributed payload file.

## Prerequisites
- Windows 11 (x64)
- Evergreen Microsoft Edge WebView2 Runtime (pre-installed on Windows 11)
- No separate .NET 10 runtime installation required (self-contained distribution)

## Manual Installation / Upgrade (Windows PowerShell 5.1 Compatible)
Close any running VERGIL instance first (the installer refuses to interrupt running VERGIL or Windows servicing processes).
Do not change system-wide PowerShell execution policy. Run per-invocation from an **Administrator** Windows PowerShell prompt inside the extracted package folder:

``````powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Vergil.ps1
``````

Close the elevated prompt and launch **VERGIL** from the Start Menu as a standard user.
Existing ``%LOCALAPPDATA%\VERGIL`` user data is preserved across upgrades.

## Manual Uninstallation (Windows PowerShell 5.1 Compatible)
Close any running VERGIL instance first. From an **Administrator** Windows PowerShell prompt:

``````powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Program Files\VERGIL\Uninstall-Vergil.ps1"
``````

## Optional Standard-User Local Data Removal
``Uninstall-Vergil.ps1`` never deletes user-writable ``%LOCALAPPDATA%\VERGIL`` directories from an elevated process.
To optionally delete local settings, SQLite history, and WebView2 cache, open a **standard (non-elevated)** Windows PowerShell prompt and run:

``````powershell
Remove-Item -LiteralPath (Join-Path `$env:LOCALAPPDATA 'VERGIL') -Recurse -Force
``````

If "Start VERGIL with Windows" was enabled under another standard user account, disable it inside VERGIL Settings -> General before uninstalling, or verify that ``HKCU:\Software\Microsoft\Windows\CurrentVersion\Run\VERGIL`` points to ``C:\Program Files\VERGIL\Vergil.Desktop.exe`` before removing it.
"@
    Set-Content -LiteralPath (Join-Path $dest.DistDir 'RELEASE_NOTES.md') -Value $releaseNotes -Encoding UTF8

    $manifestInfo = New-VergilPackageSha256Manifest -DistDir $dest.DistDir

    # Self-verify generated package manifest using Install-Vergil.ps1's verifier before zipping.
    . (Join-Path $PSScriptRoot 'Install-Vergil.ps1')
    $verified = Test-VergilReleasePackageIntegrity -PackageRoot $dest.DistDir
    Write-Host "  Manifest verified: $($verified.Count) / $($manifestInfo.FileCount) distributed payload files hashed & checked." -ForegroundColor Green

    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $dest.DistDir,
        $dest.ZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )

    $archiveVerify = Test-VergilZipArchiveAgainstManifest -ZipPath $dest.ZipPath -ManifestPath $manifestInfo.ManifestPath
    Write-VergilArchiveSidecarAndProvenance -Destination $dest -CommitSha $gitInfo.CommitSha -Branch $gitInfo.Branch -ArchiveVerification $archiveVerify

    $zipSizeMiB = [Math]::Round((Get-Item -LiteralPath $dest.ZipPath).Length / 1MB, 2)
    Write-Host ''
    Write-Host 'Release package created and verified cleanly (NOT installed):' -ForegroundColor Green
    Write-Host "  Version : $($dest.Version)"
    Write-Host "  Commit  : $($gitInfo.CommitSha)"
    Write-Host "  Folder  : $($dest.DistDir)"
    Write-Host "  Archive : $($dest.ZipPath) ($zipSizeMiB MiB)"
    Write-Host "  SHA-256 : $($archiveVerify.ArchiveSha256) (recorded in $($dest.ZipSha256Path))"
    Write-Host "  Manifest: $($manifestInfo.ManifestPath) ($($archiveVerify.VerifiedFileCount) verified archive files; integrity only, not authenticity)"

    return New-Object PSObject -Property @{
        Version           = $dest.Version
        CommitSha         = $gitInfo.CommitSha
        DistDir           = $dest.DistDir
        ZipPath           = $dest.ZipPath
        ZipSha256Path     = $dest.ZipSha256Path
        CandidateMetaPath = $dest.CandidateMetaPath
        ArchiveSha256     = $archiveVerify.ArchiveSha256
        VerifiedFiles     = $archiveVerify.VerifiedFileCount
    }
}

# Main execution entry point (skipped when dot-sourced for isolated verification tests).
if ($MyInvocation.InvocationName -ne '.') {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    [void](Invoke-VergilReleasePackaging -RepoRoot $repoRoot -Version $Version)
}
