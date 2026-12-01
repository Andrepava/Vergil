<#
.SYNOPSIS
    Safely uninstalls VERGIL 0.1.0-alpha from the fixed trusted Program Files\VERGIL directory.
.DESCRIPTION
    - Resolves Program Files and ProgramData strictly via Win32 SHGetKnownFolderPath (no configurable install root).
    - Restricts removal exclusively to the verified <Program Files>\VERGIL directory.
    - Refuses removal if reparse points, junctions, symbolic links, unexpected hard links, untrusted ownership,
      or unsafe unprivileged write/delete/ACL permissions are detected.
    - Removes VERGIL's Start Menu shortcut and HKCU\Run entry ONLY when they point to <Program Files>\VERGIL\Vergil.Desktop.exe.
    - Refuses to interrupt active Windows servicing (sfc.exe / dism.exe) or running VERGIL processes.
    - NEVER deletes user-writable %LOCALAPPDATA%\VERGIL data from an elevated process.
      Prints separate standard-user instructions for optional local data cleanup.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# C# 5-compatible Win32 helper (compatible with both Windows PowerShell 5.1 and PowerShell 7+).
if (-not ('VergilUninstallNative' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class VergilUninstallNative
{
    public static readonly Guid FolderIdProgramFiles = new Guid("905E63B6-C1BF-494E-B29C-65B732D3D21A");
    public static readonly Guid FolderIdProgramData  = new Guid("62AB5D82-FDC1-4DC3-A9DD-070D1D495D97");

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);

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

    public static string GetKnownFolderPath(Guid folderId)
    {
        IntPtr ptr = IntPtr.Zero;
        int hr = SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out ptr);
        if (hr != 0 || ptr == IntPtr.Zero)
        {
            throw new Win32Exception(hr, "SHGetKnownFolderPath failed.");
        }
        try
        {
            string path = Marshal.PtrToStringUni(ptr);
            if (string.IsNullOrEmpty(path))
            {
                throw new InvalidOperationException("SHGetKnownFolderPath returned an empty path.");
            }
            return Path.GetFullPath(path);
        }
        finally
        {
            CoTaskMemFree(ptr);
        }
    }

    public static void AssertSafeFilesystemObject(string path, bool expectDirectory)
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
        }
    }
}
"@
}

function Test-VergilUninstallIsAdministrator {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-VergilUninstallFixedPaths {
    $programFiles = [VergilUninstallNative]::GetKnownFolderPath([VergilUninstallNative]::FolderIdProgramFiles).TrimEnd('\')
    $programData  = [VergilUninstallNative]::GetKnownFolderPath([VergilUninstallNative]::FolderIdProgramData).TrimEnd('\')

    if ($programFiles -notmatch '^[A-Za-z]:\\') {
        throw "Resolved Program Files path is not a local drive path: '$programFiles'."
    }
    if ($programData -notmatch '^[A-Za-z]:\\') {
        throw "Resolved ProgramData path is not a local drive path: '$programData'."
    }

    $installDir = Join-Path $programFiles 'VERGIL'
    $startMenuPrograms = Join-Path (Join-Path (Join-Path $programData 'Microsoft') 'Windows') 'Start Menu'
    $startMenuPrograms = Join-Path $startMenuPrograms 'Programs'

    return New-Object PSObject -Property @{
        ProgramFiles      = $programFiles
        ProgramData       = $programData
        InstallDir        = $installDir
        StartMenuPrograms = $startMenuPrograms
        ShortcutPath      = (Join-Path $startMenuPrograms 'VERGIL.lnk')
    }
}

function Assert-VergilUninstallNoReparseInChain {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][bool]$ExpectLeafDirectory
    )

    $full = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $root = [System.IO.Path]::GetPathRoot($full)
    if ([string]::IsNullOrEmpty($root) -or $root.StartsWith('\\')) {
        throw "UNC or non-local path rejected: '$Path'."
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
            [VergilUninstallNative]::AssertSafeFilesystemObject($current, $expectDir)
        }
    }
}

function Test-VergilUninstallStrictAclAndOwnership {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][bool]$IsDirectory
    )

    [VergilUninstallNative]::AssertSafeFilesystemObject($Path, $IsDirectory)

    $acl = Get-Acl -LiteralPath $Path
    $ownerSid = $acl.GetOwner([System.Security.Principal.SecurityIdentifier])
    if ($null -eq $ownerSid) {
        throw "Unable to determine owner SID for '$Path'."
    }

    $trustedSids = @(
        'S-1-5-32-544', # BUILTIN\Administrators
        'S-1-5-18',     # NT AUTHORITY\SYSTEM
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' # NT SERVICE\TrustedInstaller
    )

    if ($trustedSids -notcontains $ownerSid.Value) {
        throw "Refusing removal: untrusted owner SID '$($ownerSid.Value)' on '$Path'."
    }

    $dangerousMask = [int64]0x500D0156
    $rules = $acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])
    foreach ($rule in $rules) {
        if ($rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) {
            continue
        }
        $sidVal = $rule.IdentityReference.Value
        if ($trustedSids -contains $sidVal) {
            continue
        }
        $rightsInt = [int64]([uint32]$rule.FileSystemRights)
        if (($rightsInt -band $dangerousMask) -ne 0) {
            throw "Refusing removal: unsafe unprivileged write/delete/ACL permission on '$Path' for SID '$sidVal' (rights=0x$($rightsInt.ToString('X8')))."
        }
    }
}

function Assert-VergilUninstallSafeSubtree {
    param(
        [Parameter(Mandatory = $true)][string]$RootDir,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    Assert-VergilUninstallNoReparseInChain -Path $RootDir -ExpectLeafDirectory $true
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilUninstallStrictAclAndOwnership -Path $RootDir -IsDirectory $true
    }

    $stack = New-Object System.Collections.Stack
    $stack.Push([System.IO.Path]::GetFullPath($RootDir))

    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing removal: reparse point, junction, or symbolic link detected at '$entry'."
            }
            $isDir = ($attrs -band [System.IO.FileAttributes]::Directory) -ne 0
            if ($SkipAclCheckForUnprivilegedTest) {
                [VergilUninstallNative]::AssertSafeFilesystemObject($entry, $isDir)
            } else {
                Test-VergilUninstallStrictAclAndOwnership -Path $entry -IsDirectory $isDir
            }
            if ($isDir) {
                $stack.Push($entry)
            }
        }
    }
}

function Remove-VergilVerifiedStartMenuShortcut {
    param(
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [Parameter(Mandatory = $true)][string]$ExpectedDesktopExe
    )

    $shortcutPath = Join-Path $StartMenuProgramsDir 'VERGIL.lnk'
    if (-not (Test-Path -LiteralPath $shortcutPath)) {
        return $false
    }

    Assert-VergilUninstallNoReparseInChain -Path $shortcutPath -ExpectLeafDirectory $false

    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($shortcutPath)
    $targetPath = [string]$sc.TargetPath
    $expectedFull = [System.IO.Path]::GetFullPath($ExpectedDesktopExe)

    if ([string]::IsNullOrWhiteSpace($targetPath)) {
        throw "Refusing to remove Start Menu shortcut '$shortcutPath': shortcut target is empty."
    }

    $resolvedTarget = [System.IO.Path]::GetFullPath($targetPath)
    if (-not [string]::Equals($resolvedTarget, $expectedFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove Start Menu shortcut '$shortcutPath': points to unrelated target '$resolvedTarget'."
    }

    [System.IO.File]::Delete($shortcutPath)
    return $true
}

function Remove-VergilVerifiedStartupEntry {
    param(
        [Parameter(Mandatory = $true)][string]$RunRegistryPath,
        [Parameter(Mandatory = $true)][string]$ExpectedDesktopExe
    )

    $props = Get-ItemProperty -Path $RunRegistryPath -Name 'VERGIL' -ErrorAction SilentlyContinue
    if ($null -eq $props) {
        return $false
    }

    $rawValue = [string]$props.VERGIL
    $expectedFull = [System.IO.Path]::GetFullPath($ExpectedDesktopExe)
    $trimmed = $rawValue.Trim()

    # Extract executable path from either `"C:\Program Files\VERGIL\Vergil.Desktop.exe" ...` or unquoted path.
    $exePart = $trimmed
    if ($trimmed.StartsWith('"')) {
        $endQuote = $trimmed.IndexOf('"', 1)
        if ($endQuote -gt 1) {
            $exePart = $trimmed.Substring(1, $endQuote - 1)
        }
    } else {
        $firstSpace = $trimmed.IndexOf(' ')
        if ($firstSpace -gt 0) {
            $exePart = $trimmed.Substring(0, $firstSpace)
        }
    }

    if ([string]::IsNullOrWhiteSpace($exePart) -or (-not [string]::Equals([System.IO.Path]::GetFullPath($exePart), $expectedFull, [System.StringComparison]::OrdinalIgnoreCase))) {
        return $false
    }

    Remove-ItemProperty -Path $RunRegistryPath -Name 'VERGIL' -ErrorAction Stop
    return $true
}

function Invoke-VergilSafeUninstall {
    param(
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [string]$RunRegistryPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run',
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $targetDir = Join-Path $pfFull 'VERGIL'
    $expectedDesktopExe = Join-Path $targetDir 'Vergil.Desktop.exe'

    Assert-VergilUninstallNoReparseInChain -Path $pfFull -ExpectLeafDirectory $true

    $removedDir = $false
    if (Test-Path -LiteralPath $targetDir) {
        # Verify the exact VERGIL directory and entire subtree are free of unsafe links, untrusted ownership, or unsafe ACLs.
        Assert-VergilUninstallSafeSubtree -RootDir $targetDir -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

        # Verify VERGIL application marker exists so an unrelated folder named VERGIL is never blindly purged.
        $hasDesktopExe  = Test-Path -LiteralPath $expectedDesktopExe -PathType Leaf
        $hasLauncherExe = Test-Path -LiteralPath (Join-Path (Join-Path $targetDir 'Elevated') 'Vergil.Launcher.exe') -PathType Leaf
        if (-not ($hasDesktopExe -or $hasLauncherExe)) {
            throw "Refusing removal: '$targetDir' does not contain expected VERGIL binaries."
        }

        # Ensure current working directory is outside targetDir before removing it.
        $cwd = [System.IO.Path]::GetFullPath((Get-Location).Path).TrimEnd('\')
        if ([string]::Equals($cwd, $targetDir, [System.StringComparison]::OrdinalIgnoreCase) `
            -or $cwd.StartsWith($targetDir + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
            Set-Location -LiteralPath $pfFull
        }

        # Re-verify root right before deletion to reduce TOCTOU window, then delete files/dirs strictly within $targetDir.
        [VergilUninstallNative]::AssertSafeFilesystemObject($targetDir, $true)
        Remove-Item -LiteralPath $targetDir -Recurse -Force
        $removedDir = $true
    }

    $removedShortcut = Remove-VergilVerifiedStartMenuShortcut `
        -StartMenuProgramsDir $StartMenuProgramsDir `
        -ExpectedDesktopExe $expectedDesktopExe

    $removedStartup = $false
    if (-not [string]::IsNullOrWhiteSpace($RunRegistryPath) -and (Test-Path -Path $RunRegistryPath)) {
        $removedStartup = Remove-VergilVerifiedStartupEntry `
            -RunRegistryPath $RunRegistryPath `
            -ExpectedDesktopExe $expectedDesktopExe
    }

    return New-Object PSObject -Property @{
        TargetDir       = $targetDir
        RemovedDir      = $removedDir
        RemovedShortcut = $removedShortcut
        RemovedStartup  = $removedStartup
    }
}

# Main execution entry point (skipped when dot-sourced for isolated verification tests).
if ($MyInvocation.InvocationName -ne '.') {
    if (-not (Test-VergilUninstallIsAdministrator)) {
        throw 'Uninstall-Vergil.ps1 must be run from an elevated PowerShell prompt to remove Program Files\VERGIL.'
    }

    $activeServicing = Get-Process -Name 'sfc', 'dism' -ErrorAction SilentlyContinue
    if ($activeServicing) {
        throw 'Active Windows servicing process (sfc.exe or dism.exe) detected. Wait for servicing to finish before uninstalling VERGIL.'
    }

    $runningVergil = Get-Process -Name 'Vergil.Desktop', 'Vergil.Launcher', 'Vergil.Elevated' -ErrorAction SilentlyContinue
    if ($runningVergil) {
        throw 'VERGIL is currently running. Exit VERGIL cleanly first and re-run Uninstall-Vergil.ps1.'
    }

    $paths = Get-VergilUninstallFixedPaths
    $result = Invoke-VergilSafeUninstall `
        -ProgramFilesDir $paths.ProgramFiles `
        -StartMenuProgramsDir $paths.StartMenuPrograms

    Write-Host ''
    Write-Host 'VERGIL program files uninstallation complete.' -ForegroundColor Green
    if ($result.RemovedDir) {
        Write-Host "  Removed directory : $($result.TargetDir)"
    } else {
        Write-Host "  Directory absent  : $($result.TargetDir)"
    }
    if ($result.RemovedShortcut) {
        Write-Host "  Removed shortcut  : $($paths.ShortcutPath)"
    }
    if ($result.RemovedStartup) {
        Write-Host '  Removed startup   : HKCU\Software\Microsoft\Windows\CurrentVersion\Run\VERGIL (current account)'
    }
    Write-Host ''
    Write-Host 'Local user data (%LOCALAPPDATA%\VERGIL) was intentionally preserved and is NEVER deleted from an elevated process.' -ForegroundColor Yellow
    Write-Host 'To optionally delete your local VERGIL settings, SQLite history, and WebView2 cache, open a STANDARD (non-elevated) Windows PowerShell prompt and run:'
    Write-Host '  Remove-Item -LiteralPath (Join-Path $env:LOCALAPPDATA ''VERGIL'') -Recurse -Force'
    Write-Host 'If you enabled "Start VERGIL with Windows" under a different standard user account, also run from that standard user prompt:'
    Write-Host '  Remove-ItemProperty -Path ''HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'' -Name ''VERGIL'' -ErrorAction SilentlyContinue'
}
