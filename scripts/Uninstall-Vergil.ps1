<#
.SYNOPSIS
    Safely uninstalls VERGIL 0.1.1-alpha from the fixed trusted Program Files\VERGIL directory
    with persistent ownership verification, shared deployment transaction locking, and durable recovery.
.DESCRIPTION
    - Resolves Program Files and ProgramData strictly via Win32 SHGetKnownFolderPath (no configurable install root).
    - Acquires the shared deployment lock (<ProgramData>\VERGIL\deployment\deployment.lock) and reconciles
      any prior interrupted deployment transaction before modifying Program Files\VERGIL.
    - Verifies persistent installation identity & inventory (vergil-install-inventory.json) bound to
      <Program Files>\VERGIL plus 011A trusted-owner and ACL policy across the entire tree.
    - Refuses removal if reparse points, junctions, symbolic links, unexpected hard links, untrusted ownership,
      unsafe unprivileged permissions, missing/invalid inventory, unexpected files, or an unrelated same-name
      Start Menu shortcut are detected.
    - Supports explicit -AllowLegacyUninstall ONLY for pre-011E installations whose contents match SHA256SUMS.txt
      with zero unexpected files.
    - Moves the verified installation to a transactional backup before shortcut/startup cleanup and commits
      before removing the backup, separating committed removal from backup-cleanup failures.
    - NEVER deletes user-writable %LOCALAPPDATA%\VERGIL data from an elevated process.
#>
[CmdletBinding()]
param(
    [switch]$AllowLegacyUninstall,
    [switch]$RecoverOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# C# 5-compatible Win32 helper enforcing the exact 011A trusted-owner and ACL policy (PS 5.1 & PS 7+).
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
    private const uint READ_CONTROL                 = 0x00020000;
    private const uint FILE_SHARE_ALL               = 0x00000007;
    private const uint OPEN_EXISTING                = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS   = 0x02000000;
    private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private const uint FILE_ATTRIBUTE_DIRECTORY     = 0x00000010;
    private const uint FILE_TYPE_DISK               = 0x0001;

    private const uint SE_FILE_OBJECT               = 1;
    private const uint OWNER_SECURITY_INFORMATION   = 0x00000001;
    private const uint DACL_SECURITY_INFORMATION    = 0x00000004;
    private const int  AclSizeInformationClass      = 2;

    private const byte ACCESS_ALLOWED_ACE_TYPE      = 0x00;
    private const byte ACCESS_DENIED_ACE_TYPE       = 0x01;
    private const byte SYSTEM_AUDIT_ACE_TYPE        = 0x02;
    private const byte SYSTEM_ALARM_ACE_TYPE        = 0x03;
    private const byte INHERIT_ONLY_ACE             = 0x08;

    private const string BuiltinAdministratorsSid   = "S-1-5-32-544";
    private const string LocalSystemSid             = "S-1-5-18";
    private const string TrustedInstallerSid        = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string CreatorOwnerSid            = "S-1-3-0";
    private const string BuiltinUsersSid            = "S-1-5-32-545";
    private const string AuthenticatedUsersSid      = "S-1-5-11";

    private const uint ForbiddenUnprivilegedWriteMask =
        0x00000002u | 0x00000004u | 0x00000010u | 0x00000040u | 0x00000100u |
        0x00010000u | 0x00040000u | 0x00080000u | 0x40000000u | 0x10000000u;

    private const uint ProgramDataForbiddenMask =
        0x00000040u | 0x00010000u | 0x00040000u | 0x00080000u | 0x40000000u | 0x10000000u;

    private const uint WindowsProgramDataUsersCreateMask = 0x00000116u;

    private const uint DriveRootForbiddenMask =
        0x00000040u | 0x00010000u | 0x00040000u | 0x00080000u | 0x40000000u | 0x10000000u;

    private const uint WindowsDriveRootAuthenticatedUsersAppendBit = 0x00000004u;

    [StructLayout(LayoutKind.Sequential)]
    private struct ACL_SIZE_INFORMATION
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACE_HEADER
    {
        public byte AceType;
        public byte AceFlags;
        public ushort AceSize;
    }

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool MoveFileExW(string source, string destination, uint flags);

    public static void PublishShortcut(string scratch, string path, bool replace)
    {
        // Both names are in the same directory. Rename the secured file itself.
        // ReplaceFile would merge metadata (including the old DACL) into it.
        const uint MOVEFILE_REPLACE_EXISTING = 1;
        const uint MOVEFILE_WRITE_THROUGH = 8;
        uint flags = MOVEFILE_WRITE_THROUGH | (replace ? MOVEFILE_REPLACE_EXISTING : 0u);
        if (!MoveFileExW(scratch, path, flags))
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, "Shortcut rename failed (Win32 error " + error + ").");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(
        SafeFileHandle handle,
        uint objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAclInformation(
        IntPtr pAcl,
        ref ACL_SIZE_INFORMATION pAclInformation,
        uint nAclInformationLength,
        int dwAclInformationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(IntPtr pAcl, uint dwAceIndex, out IntPtr pAce);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsValidSid(IntPtr pSid);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr pSid, out IntPtr stringSid);

    private static bool IsTrustedPrincipalSid(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid)) return false;
        return string.Equals(sid, BuiltinAdministratorsSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, LocalSystemSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, TrustedInstallerSid, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrySidPointerToString(IntPtr sidPtr)
    {
        if (sidPtr == IntPtr.Zero || !IsValidSid(sidPtr)) return null;
        IntPtr strPtr = IntPtr.Zero;
        if (!ConvertSidToStringSidW(sidPtr, out strPtr) || strPtr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(strPtr); }
        finally { LocalFree(strPtr); }
    }

    private static bool IsPermittedWindowsAncestorAce(string scope, string sid, uint mask, bool isInheritOnly)
    {
        if (string.Equals(scope, "ApplicationOwned", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(scope, "WindowsProgramFilesRoot", StringComparison.OrdinalIgnoreCase))
            return isInheritOnly && string.Equals(sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase);
        if (string.Equals(scope, "WindowsProgramDataRoot", StringComparison.OrdinalIgnoreCase))
        {
            if (isInheritOnly && string.Equals(sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(sid, BuiltinUsersSid, StringComparison.OrdinalIgnoreCase)
                && (mask & ProgramDataForbiddenMask) == 0
                && ((mask & ForbiddenUnprivilegedWriteMask) & ~WindowsProgramDataUsersCreateMask) == 0) return true;
            return false;
        }
        if (string.Equals(scope, "WindowsDriveRoot", StringComparison.OrdinalIgnoreCase))
        {
            if (isInheritOnly) return true;
            if (string.Equals(sid, AuthenticatedUsersSid, StringComparison.OrdinalIgnoreCase)
                && (mask & DriveRootForbiddenMask) == 0
                && ((mask & ForbiddenUnprivilegedWriteMask) & ~WindowsDriveRootAuthenticatedUsersAppendBit) == 0) return true;
            return false;
        }
        return false;
    }

    public static void AssertStrictAclAndOwnership(string path, bool expectDirectory, string scope)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("Filesystem path cannot be empty.");

        SafeFileHandle handle = CreateFileW(
            path,
            FILE_READ_ATTRIBUTES | READ_CONTROL,
            FILE_SHARE_ALL,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            IntPtr.Zero);

        if (handle == null || handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, "Unable to open filesystem object '" + path + "' for ACL verification (Win32 error " + err + ").");
        }

        using (handle)
        {
            if (GetFileType(handle) != FILE_TYPE_DISK)
                throw new InvalidOperationException("Unsafe non-disk filesystem object rejected: '" + path + "'.");

            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(handle, out info))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "GetFileInformationByHandle failed for '" + path + "' (Win32 error " + err + ").");
            }
            if ((info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new InvalidOperationException("Reparse point, junction, or symbolic link rejected: '" + path + "'.");

            bool isDir = (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (expectDirectory && !isDir) throw new InvalidOperationException("Expected directory but found non-directory: '" + path + "'.");
            if (!expectDirectory && isDir) throw new InvalidOperationException("Expected regular file but found directory: '" + path + "'.");
            if (!isDir && info.NumberOfLinks > 1)
                throw new InvalidOperationException("Unexpected hard-linked file rejected (links=" + info.NumberOfLinks + "): '" + path + "'.");

            IntPtr ownerSidPtr, groupSidPtr, daclPtr, saclPtr;
            IntPtr sd = IntPtr.Zero;
            uint status = GetSecurityInfo(handle, SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                out ownerSidPtr, out groupSidPtr, out daclPtr, out saclPtr, out sd);
            if (status != 0 || sd == IntPtr.Zero)
            {
                if (sd != IntPtr.Zero) LocalFree(sd);
                throw new Win32Exception((int)status, "GetSecurityInfo failed for '" + path + "' (Win32 error " + status + ").");
            }

            try
            {
                string ownerSid = TrySidPointerToString(ownerSidPtr);
                if (string.IsNullOrWhiteSpace(ownerSid) || !IsTrustedPrincipalSid(ownerSid))
                    throw new InvalidOperationException("Refusing removal: untrusted owner SID '" + ownerSid + "' on '" + path + "'.");
                if (daclPtr == IntPtr.Zero)
                    throw new InvalidOperationException("Refusing removal: missing DACL on '" + path + "'.");

                ACL_SIZE_INFORMATION aclInfo = new ACL_SIZE_INFORMATION();
                if (!GetAclInformation(daclPtr, ref aclInfo, (uint)Marshal.SizeOf(typeof(ACL_SIZE_INFORMATION)), AclSizeInformationClass))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetAclInformation failed for '" + path + "'.");
                if (aclInfo.AceCount == 0)
                    throw new InvalidOperationException("Refusing removal: empty DACL on '" + path + "'.");

                for (uint i = 0; i < aclInfo.AceCount; i++)
                {
                    IntPtr acePtr;
                    if (!GetAce(daclPtr, i, out acePtr) || acePtr == IntPtr.Zero)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "GetAce failed for '" + path + "'.");

                    ACE_HEADER header = (ACE_HEADER)Marshal.PtrToStructure(acePtr, typeof(ACE_HEADER));
                    if (header.AceType == ACCESS_DENIED_ACE_TYPE || header.AceType == SYSTEM_AUDIT_ACE_TYPE || header.AceType == SYSTEM_ALARM_ACE_TYPE)
                        continue;
                    if (header.AceType != ACCESS_ALLOWED_ACE_TYPE)
                        throw new InvalidOperationException("Refusing removal: unsupported allow ACE type on '" + path + "'.");

                    uint mask = unchecked((uint)Marshal.ReadInt32(acePtr, 4));
                    string aceSid = TrySidPointerToString(new IntPtr(acePtr.ToInt64() + 8));
                    if (string.IsNullOrWhiteSpace(aceSid))
                        throw new InvalidOperationException("Refusing removal: unresolvable principal SID on '" + path + "'.");
                    if (IsTrustedPrincipalSid(aceSid)) continue;
                    if ((mask & ForbiddenUnprivilegedWriteMask) == 0) continue;

                    bool isInheritOnly = (header.AceFlags & INHERIT_ONLY_ACE) != 0;
                    if (IsPermittedWindowsAncestorAce(scope, aceSid, mask, isInheritOnly)) continue;

                    throw new InvalidOperationException("Refusing removal: untrusted principal '" + aceSid + "' has forbidden rights 0x" + mask.ToString("X8") + " on '" + path + "'.");
                }
            }
            finally
            {
                LocalFree(sd);
            }
        }
    }

    public static string GetKnownFolderPath(Guid folderId)
    {
        IntPtr ptr = IntPtr.Zero;
        int hr = SHGetKnownFolderPath(folderId, 0, IntPtr.Zero, out ptr);
        if (hr != 0 || ptr == IntPtr.Zero) throw new Win32Exception(hr, "SHGetKnownFolderPath failed.");
        try
        {
            string path = Marshal.PtrToStringUni(ptr);
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("SHGetKnownFolderPath returned an empty path.");
            return Path.GetFullPath(path);
        }
        finally { CoTaskMemFree(ptr); }
    }

    public static void AssertSafeFilesystemObject(string path, bool expectDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("Filesystem path cannot be empty.");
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
                throw new InvalidOperationException("Unsafe non-disk filesystem object rejected: '" + path + "'.");
            BY_HANDLE_FILE_INFORMATION info;
            if (!GetFileInformationByHandle(handle, out info))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, "GetFileInformationByHandle failed for '" + path + "' (Win32 error " + err + ").");
            }
            if ((info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new InvalidOperationException("Reparse point, junction, or symbolic link rejected: '" + path + "'.");
            bool isDir = (info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (expectDirectory && !isDir) throw new InvalidOperationException("Expected directory but found non-directory: '" + path + "'.");
            if (!expectDirectory && isDir) throw new InvalidOperationException("Expected regular file but found directory: '" + path + "'.");
            if (!isDir && info.NumberOfLinks > 1)
                throw new InvalidOperationException("Unexpected hard-linked file rejected (links=" + info.NumberOfLinks + "): '" + path + "'.");
        }
    }
}
"@
}

$script:VergilUninstallInventoryFileName   = 'vergil-install-inventory.json'
$script:VergilUninstallProductId           = 'VERGIL-WIN-X64'
$script:VergilUninstallTransactionFileName = 'transaction.json'
$script:VergilUninstallLockFileName        = 'deployment.lock'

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
    $deploymentStateDir = Join-Path (Join-Path $programData 'VERGIL') 'deployment'

    return New-Object PSObject -Property @{
        ProgramFiles       = $programFiles
        ProgramData        = $programData
        InstallDir         = $installDir
        StartMenuPrograms  = $startMenuPrograms
        ShortcutPath       = (Join-Path $startMenuPrograms 'VERGIL.lnk')
        DeploymentStateDir = $deploymentStateDir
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
        [Parameter(Mandatory = $true)][bool]$IsDirectory,
        [ValidateSet('ApplicationOwned', 'WindowsProgramFilesRoot', 'WindowsProgramDataRoot', 'WindowsDriveRoot')]
        [string]$Scope = 'ApplicationOwned'
    )

    [VergilUninstallNative]::AssertStrictAclAndOwnership($Path, $IsDirectory, $Scope)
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

function Set-VergilUninstallAdminOnlyDirectoryAcl {
    param([Parameter(Mandatory = $true)][string]$DirPath)

    [VergilUninstallNative]::AssertSafeFilesystemObject($DirPath, $true)
    $adminSid  = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
    $systemSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)

    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetOwner($adminSid)
    $acl.SetAccessRuleProtection($true, $false)

    $inherit = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $prop    = [System.Security.AccessControl.PropagationFlags]::None
    $allow   = [System.Security.AccessControl.AccessControlType]::Allow

    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid,  [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($systemSid, [System.Security.AccessControl.FileSystemRights]::FullControl, $inherit, $prop, $allow)))

    Set-Acl -LiteralPath $DirPath -AclObject $acl
}

function Write-VergilUninstallAtomicJsonFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$Object
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $parentDir = [System.IO.Path]::GetDirectoryName($fullPath)
    if (-not (Test-Path -LiteralPath $parentDir)) {
        [void][System.IO.Directory]::CreateDirectory($parentDir)
    }
    Assert-VergilUninstallNoReparseInChain -Path $parentDir -ExpectLeafDirectory $true
    if (Test-Path -LiteralPath $fullPath) {
        [VergilUninstallNative]::AssertSafeFilesystemObject($fullPath, $false)
    }

    $json = $Object | ConvertTo-Json -Depth 10
    $tmpPath = "$fullPath.tmp.$([Guid]::NewGuid().ToString('N'))"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $bytes = $utf8NoBom.GetBytes($json)
    $fs = New-Object System.IO.FileStream($tmpPath, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    try {
        $fs.Write($bytes, 0, $bytes.Length)
        $fs.Flush($true)
    } finally {
        $fs.Dispose()
    }

    if (Test-Path -LiteralPath $fullPath) {
        # Win32 1175 leaves both original names intact. Retry only that outcome under the deployment lock.
        for ($attempt = 0; ; $attempt++) {
            try {
                [VergilUninstallNative]::AssertSafeFilesystemObject($tmpPath, $false)
                [VergilUninstallNative]::AssertSafeFilesystemObject($fullPath, $false)
                [IO.File]::Replace($tmpPath, $fullPath, [NullString]::Value, $true)
                break
            } catch {
                if (($_.Exception.GetBaseException().HResult -band 0xffff) -ne 1175 -or $attempt -ge 3) { throw }
                Start-Sleep -Milliseconds 100
            }
        }
    } else {
        [System.IO.File]::Move($tmpPath, $fullPath)
    }
}

function Read-VergilUninstallLegacyManifest {
    param([Parameter(Mandatory = $true)][string]$ManifestPath)

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "Legacy SHA256SUMS.txt not found: '$ManifestPath'."
    }
    [VergilUninstallNative]::AssertSafeFilesystemObject($ManifestPath, $false)

    $lines = Get-Content -LiteralPath $ManifestPath -Encoding UTF8
    if ($null -eq $lines -or @($lines).Count -eq 0) {
        throw "Legacy SHA256SUMS.txt is empty."
    }

    $entries = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rawLine in $lines) {
        $line = [string]$rawLine
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $trimmed = $line.Trim()
        if ($trimmed.StartsWith('#')) { continue }
        if ($trimmed -notmatch '^([0-9a-fA-F]{64})\s{2}(.+)$') {
            throw "Malformed line in legacy SHA256SUMS.txt: '$trimmed'."
        }
        $hash = $Matches[1].ToLowerInvariant()
        $rel = $Matches[2].Replace('/', '\').Trim()
        if ([string]::IsNullOrWhiteSpace($rel) -or [System.IO.Path]::IsPathRooted($rel) -or $rel.StartsWith('\') -or $rel.Contains(':') -or ($rel.Split('\') -contains '..') -or ($rel.Split('\') -contains '.')) {
            throw "Unsafe relative path in legacy SHA256SUMS.txt: '$rel'."
        }
        if ($entries.ContainsKey($rel)) {
            throw "Duplicate path in legacy SHA256SUMS.txt: '$rel'."
        }
        $entries.Add($rel, $hash)
    }
    return $entries
}

function Test-VergilUninstallContentOwnership {
    param(
        [Parameter(Mandatory = $true)][string]$TargetDir,
        [Parameter(Mandatory = $true)][string]$ExpectedInstallRoot,
        [ValidateSet('CompleteIntegrity', 'OwnershipOnly')]
        [string]$Mode = 'CompleteIntegrity',
        [string]$ExternalInventoryPath,
        [switch]$RequireExternalInventory,
        [switch]$AllowLegacy,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    $targetFull = [System.IO.Path]::GetFullPath($TargetDir).TrimEnd('\')
    $boundFull  = [System.IO.Path]::GetFullPath($ExpectedInstallRoot).TrimEnd('\')

    Assert-VergilUninstallSafeSubtree -RootDir $targetFull -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    $invPath = Join-Path $targetFull $script:VergilUninstallInventoryFileName
    $expectedFiles = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $isLegacy = $false
    $detectedVersion = $null
    $resolvedInvSource = $null

    if ($RequireExternalInventory) {
        if ([string]::IsNullOrWhiteSpace($ExternalInventoryPath) -or (-not (Test-Path -LiteralPath $ExternalInventoryPath -PathType Leaf))) {
            throw "Refusing removal of '$targetFull': required transaction inventory '$ExternalInventoryPath' is missing."
        }
        Assert-VergilUninstallNoReparseInChain -Path $ExternalInventoryPath -ExpectLeafDirectory $false
        if (-not $SkipAclCheckForUnprivilegedTest) {
            Test-VergilUninstallStrictAclAndOwnership -Path $ExternalInventoryPath -IsDirectory $false -Scope 'ApplicationOwned'
        }
        $resolvedInvSource = $ExternalInventoryPath
    } elseif (Test-Path -LiteralPath $invPath -PathType Leaf) {
        $resolvedInvSource = $invPath
    } elseif ($Mode -eq 'OwnershipOnly' -and (-not [string]::IsNullOrWhiteSpace($ExternalInventoryPath)) -and (Test-Path -LiteralPath $ExternalInventoryPath -PathType Leaf)) {
        Assert-VergilUninstallNoReparseInChain -Path $ExternalInventoryPath -ExpectLeafDirectory $false
        if (-not $SkipAclCheckForUnprivilegedTest) {
            Test-VergilUninstallStrictAclAndOwnership -Path $ExternalInventoryPath -IsDirectory $false -Scope 'ApplicationOwned'
        }
        $resolvedInvSource = $ExternalInventoryPath
    }

    if ($null -ne $resolvedInvSource) {
        [VergilUninstallNative]::AssertSafeFilesystemObject($resolvedInvSource, $false)
        try {
            $inv = Get-Content -LiteralPath $resolvedInvSource -Raw -Encoding UTF8 | ConvertFrom-Json
        } catch {
            throw "Refusing removal of '$targetFull': installation inventory '$resolvedInvSource' is malformed JSON ($($_.Exception.Message))."
        }

        if ($null -eq $inv) {
            throw "Refusing removal of '$targetFull': installation inventory is empty."
        }
        $schemaProp  = $inv.PSObject.Properties['schemaVersion']
        $productProp = $inv.PSObject.Properties['productId']
        $rootProp    = $inv.PSObject.Properties['installRoot']
        $filesProp   = $inv.PSObject.Properties['files']
        $verProp     = $inv.PSObject.Properties['version']

        if ($null -eq $schemaProp -or [int]$schemaProp.Value -ne 1) {
            throw "Refusing removal of '$targetFull': unsupported installation inventory schemaVersion."
        }
        if ($null -eq $productProp -or ([string]$productProp.Value) -ne $script:VergilUninstallProductId) {
            throw "Refusing removal of '$targetFull': installation inventory productId mismatch."
        }
        if ($null -eq $rootProp -or [string]::IsNullOrWhiteSpace([string]$rootProp.Value)) {
            throw "Refusing removal of '$targetFull': installation inventory is missing installRoot binding."
        }
        $recordedRoot = [System.IO.Path]::GetFullPath([string]$rootProp.Value).TrimEnd('\')
        if (-not [string]::Equals($recordedRoot, $boundFull, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing removal of '$targetFull': installation inventory installRoot '$recordedRoot' does not match expected '$boundFull'."
        }
        if ($null -eq $filesProp -or $null -eq $filesProp.Value) {
            throw "Refusing removal of '$targetFull': installation inventory has no files map."
        }

        $detectedVersion = if ($null -ne $verProp) { [string]$verProp.Value } else { 'unknown' }

        foreach ($fp in $filesProp.Value.PSObject.Properties) {
            $rel = ([string]$fp.Name).Replace('/', '\').Trim()
            $hash = ([string]$fp.Value).Trim().ToLowerInvariant()
            $parts = $rel.Split('\')
            if ([string]::IsNullOrWhiteSpace($rel) -or [System.IO.Path]::IsPathRooted($rel) -or $rel.StartsWith('\') -or $rel.Contains(':') -or ($parts -contains '..') -or ($parts -contains '.') -or ($parts -contains '') -or [string]::Equals($rel, $script:VergilUninstallInventoryFileName, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing removal of '$targetFull': invalid relative path '$rel' in installation inventory."
            }
            if ($hash -notmatch '^[0-9a-f]{64}$') {
                throw "Refusing removal of '$targetFull': invalid SHA-256 hash for '$rel' in installation inventory."
            }
            if ($expectedFiles.ContainsKey($rel)) {
                throw "Refusing removal of '$targetFull': duplicate file entry '$rel' in installation inventory."
            }
            $expectedFiles.Add($rel, $hash)
        }
        if ($expectedFiles.Count -eq 0) {
            throw "Refusing removal of '$targetFull': installation inventory declares zero files."
        }
    } else {
        $legacyManifestPath = Join-Path $targetFull 'SHA256SUMS.txt'
        $hasLegacyMarker = (Test-Path -LiteralPath $legacyManifestPath -PathType Leaf) `
            -and (Test-Path -LiteralPath (Join-Path $targetFull 'Vergil.Desktop.exe') -PathType Leaf) `
            -and (Test-Path -LiteralPath (Join-Path $targetFull 'Elevated\Vergil.Launcher.exe') -PathType Leaf)

        if (-not $AllowLegacy) {
            if ($hasLegacyMarker) {
                throw "Refusing removal of '$targetFull': installation inventory '$script:VergilUninstallInventoryFileName' is missing. A legacy pre-011E VERGIL layout with SHA256SUMS.txt was detected; inspect the directory and re-run with -AllowLegacyUninstall only if all files are verified VERGIL files."
            }
            throw "Refusing removal of '$targetFull': installation inventory '$script:VergilUninstallInventoryFileName' is missing. Ownership by VERGIL is not established."
        }
        if (-not $hasLegacyMarker) {
            throw "Refusing legacy removal of '$targetFull': directory lacks verifiable legacy VERGIL markers."
        }

        $legacyManifest = Read-VergilUninstallLegacyManifest -ManifestPath $legacyManifestPath
        foreach ($kv in $legacyManifest.GetEnumerator()) {
            $rel = $kv.Key
            $hash = $kv.Value
            if ($rel.StartsWith('Desktop\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $expectedFiles[$rel.Substring('Desktop\'.Length)] = $hash
            } elseif ($rel.StartsWith('Elevated\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $expectedFiles[$rel] = $hash
            } elseif (@('THIRD_PARTY_NOTICES.md', 'RELEASE_NOTES.md', 'RELEASE_PROVENANCE.json', 'Uninstall-Vergil.ps1') -contains $rel) {
                $expectedFiles[$rel] = $hash
            }
        }
        $expectedFiles['SHA256SUMS.txt'] = (Get-FileHash -LiteralPath $legacyManifestPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $isLegacy = $true
        $detectedVersion = 'legacy-pre-011E'
    }

    foreach ($core in @('Vergil.Desktop.exe', 'Elevated\Vergil.Launcher.exe', 'Elevated\Vergil.Elevated.exe')) {
        if (-not $expectedFiles.ContainsKey($core)) {
            throw "Refusing removal of '$targetFull': installation inventory does not declare core VERGIL binary '$core'."
        }
    }

    $allowedDirs = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rel in $expectedFiles.Keys) {
        $dirPart = [System.IO.Path]::GetDirectoryName($rel)
        while (-not [string]::IsNullOrWhiteSpace($dirPart)) {
            [void]$allowedDirs.Add($dirPart)
            $dirPart = [System.IO.Path]::GetDirectoryName($dirPart)
        }
    }

    $prefixLen = $targetFull.Length + 1
    $unexpectedFiles = New-Object 'System.Collections.Generic.List[string]'
    $unexpectedDirs  = New-Object 'System.Collections.Generic.List[string]'
    $actualOwnedFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    $stack = New-Object System.Collections.Stack
    $stack.Push($targetFull)
    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            $rel = $entry.Substring($prefixLen)
            if (($attrs -band [System.IO.FileAttributes]::Directory) -ne 0) {
                if (-not $allowedDirs.Contains($rel)) { $unexpectedDirs.Add($rel) }
                $stack.Push($entry)
            } else {
                if ([string]::Equals($rel, $script:VergilUninstallInventoryFileName, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                if (-not $expectedFiles.ContainsKey($rel)) { $unexpectedFiles.Add($rel) }
                else { [void]$actualOwnedFiles.Add($rel) }
            }
        }
    }

    if ($unexpectedFiles.Count -gt 0) {
        $sample = ($unexpectedFiles | Select-Object -First 8) -join ', '
        throw "Refusing removal of '$targetFull': unexpected non-VERGIL file(s) detected ($sample). Move unrelated content manually before uninstalling."
    }
    if ($unexpectedDirs.Count -gt 0) {
        $sample = ($unexpectedDirs | Select-Object -First 8) -join ', '
        throw "Refusing removal of '$targetFull': unexpected non-VERGIL directory(ies) detected ($sample). Move unrelated content manually before uninstalling."
    }

    $missingFiles = New-Object 'System.Collections.Generic.List[string]'
    foreach ($declaredRel in $expectedFiles.Keys) {
        if (-not $actualOwnedFiles.Contains($declaredRel)) {
            $missingFiles.Add($declaredRel)
        }
    }
    if ($Mode -eq 'CompleteIntegrity' -and $missingFiles.Count -gt 0) {
        $sample = ($missingFiles | Select-Object -First 8) -join ', '
        throw "Refusing operation on '$targetFull': incomplete VERGIL installation — missing $($missingFiles.Count) declared file(s) ($sample)."
    }

    $actualFileHashes = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rel in $actualOwnedFiles) {
        $fullFile = Join-Path $targetFull $rel
        $actualHash = (Get-FileHash -LiteralPath $fullFile -Algorithm SHA256).Hash.ToLowerInvariant()
        if (-not [string]::Equals($actualHash, $expectedFiles[$rel], [System.StringComparison]::Ordinal)) {
            throw "Refusing removal of '$targetFull': file '$rel' hash does not match installation inventory (expected $($expectedFiles[$rel]), got $actualHash)."
        }
        $actualFileHashes[$rel] = $actualHash
    }

    return New-Object PSObject -Property @{
        Verified         = $true
        Mode             = $Mode
        IsComplete       = ($missingFiles.Count -eq 0)
        MissingCount     = $missingFiles.Count
        IsLegacy         = $isLegacy
        Version          = $detectedVersion
        OwnedCount       = $actualOwnedFiles.Count
        DeclaredCount    = $expectedFiles.Count
        ExpectedFiles    = $expectedFiles
        ActualFileHashes = $actualFileHashes
    }
}

function Get-VergilShellAccount {
    return [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
}

function Get-VergilRunValue {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
    if (!$key) { return }
    try {
        if ('VERGIL' -in $key.GetValueNames()) {
            return @{ kind=$key.GetValueKind('VERGIL').ToString(); value=$key.GetValue('VERGIL', $null, 'DoNotExpandEnvironmentNames') }
        }
    } finally { $key.Dispose() }
}

function Set-VergilRunValue {
    param($Value)
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $true)
    if (!$key) { throw 'Original startup registry key unavailable.' }
    try {
        if ($null -eq $Value) { $key.DeleteValue('VERGIL') }
        else { $key.SetValue('VERGIL', $Value.value, [Microsoft.Win32.RegistryValueKind]$Value.kind) }
        $key.Flush()
    } finally { $key.Dispose() }
}

function Test-VergilOwnedRunValue {
    param($Entry, [string]$ExpectedExe)
    if ($null -eq $Entry -or $Entry.kind -notin @('String','ExpandString')) { return $false }
    $command = $Entry.value.Trim()
    return $command -ieq $ExpectedExe -or $command -match ('^"' + [regex]::Escape($ExpectedExe) + '"(?:\s|$)') -or
        $command -match ('^' + [regex]::Escape($ExpectedExe) + '(?:\s|$)')
}

function New-VergilUninstallShortcutStream {
    param([string]$Path, [bool]$Fixture)
    if ($Fixture) { return [IO.File]::Open($Path, 'CreateNew', 'Write', 'None') }

    # Pass owner and protected DACL to CREATE_NEW. Even an empty interrupted
    # write must pass the same strict ownership check as a complete shortcut.
    $acl = [Security.AccessControl.FileSecurity]::new()
    $acl.SetSecurityDescriptorSddlForm('O:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)')
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        return [IO.FileStream]::new($Path, 'CreateNew', [Security.AccessControl.FileSystemRights]::Write,
            'None', 4096, 'None', $acl)
    }
    return [IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($Path), 'CreateNew',
        [Security.AccessControl.FileSystemRights]::Write, 'None', 4096, 'None', $acl)
}

function Assert-VergilUninstallProvisionedShortcut {
    param([string]$Path)
    Test-VergilUninstallStrictAclAndOwnership -Path $Path -IsDirectory $false -Scope 'ApplicationOwned'
    if (!(Get-Acl -LiteralPath $Path).AreAccessRulesProtected) {
        throw "Unprotected transaction shortcut DACL on '$Path'."
    }
}

function Sync-VergilUninstallTransactionShell {
    param($Transaction, [bool]$Forward, [bool]$Fixture, [string]$InterruptAfterPhase, [switch]$VerifyOnly)
    $plan = $Transaction.shell
    $menu = $Transaction.startMenuProgramsDir
    $exe = Join-Path $Transaction.targetDir 'Vergil.Desktop.exe'
    if (!$Fixture -and $menu -ine (Get-VergilUninstallFixedPaths).StartMenuPrograms) { throw 'Invalid transaction Start Menu location.' }
    if ($plan.shortcut) {
        $prior = $plan.before
        $next = $plan.after
        $desired = if ($Forward) { $next } else { $prior }
        $check = Test-VergilUninstallStartMenuShortcutOwnership -StartMenuProgramsDir $menu -ExpectedDesktopExe $exe -SkipAclCheckForUnprivilegedTest:$Fixture
        $path = $check.ShortcutPath
        $current = if ($check.Exists) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) }
        if ($VerifyOnly -and !$Fixture -and $check.Exists -and $null -ne $desired -and $prior -cne $next) {
            # Ownership above verifies the strict ACL. A file published by this
            # transaction must also retain its protected DACL through commit.
            if (!(Get-Acl -LiteralPath $path).AreAccessRulesProtected) { throw 'Published shortcut lost DACL protection.' }
        }
        $scratch = Join-Path $menu ("VERGIL." + $Transaction.transactionId + '.lnk')
        Assert-VergilUninstallNoReparseInChain -Path $scratch -ExpectLeafDirectory $false
        if (Test-Path -LiteralPath $scratch) {
            # Atomic publication leaves the canonical bytes at the source state until the move succeeds.
            $intended = if ($current -ceq $prior) { $next } elseif ($current -ceq $next) { $prior }
            if ($Forward -or $VerifyOnly -or $prior -ceq $next -or [string]::IsNullOrEmpty($intended)) {
                throw 'Unconfirmed transaction shortcut scratch ownership.'
            }
            if (!$Fixture) { Test-VergilUninstallStrictAclAndOwnership -Path $scratch -IsDirectory $false -Scope 'ApplicationOwned' }
            $bytes = [Convert]::FromBase64String($intended)
            if ((Get-Item -LiteralPath $scratch -Force).Length -gt $bytes.Length) { throw 'Unexpected transaction shortcut scratch length.' }
            $partial = [IO.File]::ReadAllBytes($scratch)
            if ($partial.Length -gt $bytes.Length -or
                [Convert]::ToBase64String($partial) -cne [Convert]::ToBase64String($bytes,0,$partial.Length)) {
                throw 'Unexpected transaction shortcut scratch content.'
            }
            [IO.File]::Delete($scratch)
        }
        if ($current -cne $desired) {
            if ($VerifyOnly) { throw 'Transaction shortcut state is unconfirmed.' }
            if ($current -cne $prior -and $current -cne $next) { throw 'Start Menu shortcut changed since transaction began.' }
            if ($null -eq $desired) { [IO.File]::Delete($path) }
            else {
                $bytes = [Convert]::FromBase64String($desired)
                $stream = New-VergilUninstallShortcutStream $scratch $Fixture
                try {
                    if ($InterruptAfterPhase -eq 'ShortcutCreated') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:ShortcutCreated' }
                    $stream.Write($bytes, 0, $bytes.Length)
                    $stream.Flush($true)
                } finally { $stream.Dispose() }
                if (!$Fixture) { Assert-VergilUninstallProvisionedShortcut $scratch }
                if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($scratch)) -cne $desired) { throw 'Unexpected transaction shortcut scratch content.' }
                $wsh = New-Object -ComObject WScript.Shell
                if ($wsh.CreateShortcut($scratch).TargetPath -ine $exe) { throw 'Unowned transaction shortcut target.' }
                if ($InterruptAfterPhase -eq 'ShortcutPrepared') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:ShortcutPrepared' }
                if ($check.Exists) {
                    $existing = Test-VergilUninstallStartMenuShortcutOwnership -StartMenuProgramsDir $menu -ExpectedDesktopExe $exe -SkipAclCheckForUnprivilegedTest:$Fixture
                    if (!$existing.Exists -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -cne $current) {
                        throw 'Start Menu shortcut changed before replacement.'
                    }
                }
                [VergilUninstallNative]::PublishShortcut($scratch, $path, $check.Exists)
                if (!$Fixture) { Assert-VergilUninstallProvisionedShortcut $path }
                if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -cne $desired) {
                    throw 'Published shortcut differs from transaction.'
                }
            }
            if ($InterruptAfterPhase -eq 'ShortcutChanged') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:ShortcutChanged' }
        }
    }
    if ($null -ne $plan.startup) {
        if ($plan.account -cne (Get-VergilShellAccount)) { throw 'Startup recovery requires the originating account.' }
        if (!(Test-VergilOwnedRunValue $plan.startup $exe)) { throw 'Invalid transaction startup ownership.' }
        $current = Get-VergilRunValue
        if ($null -ne $current -and ($current.kind -cne $plan.startup.kind -or $current.value -cne $plan.startup.value)) {
            throw 'Startup registration changed since transaction began.'
        }
        if ($VerifyOnly -and ($Forward -eq ($null -ne $current))) { throw 'Transaction startup state is unconfirmed.' }
        if ($Forward -and $null -ne $current) { Set-VergilRunValue $null }
        if (!$Forward -and $null -eq $current) { Set-VergilRunValue $plan.startup }
        if ($InterruptAfterPhase -eq 'StartupChanged') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:StartupChanged' }
    }
}

function Test-VergilUninstallStartMenuShortcutOwnership {
    param(
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [Parameter(Mandatory = $true)][string]$ExpectedDesktopExe,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    Assert-VergilUninstallNoReparseInChain -Path $StartMenuProgramsDir -ExpectLeafDirectory $true
    $shortcutPath = Join-Path $StartMenuProgramsDir 'VERGIL.lnk'
    if (-not (Test-Path -LiteralPath $shortcutPath)) {
        return New-Object PSObject -Property @{ Exists = $false; OwnedByVergil = $false; ShortcutPath = $shortcutPath }
    }

    Assert-VergilUninstallNoReparseInChain -Path $shortcutPath -ExpectLeafDirectory $false
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilUninstallStrictAclAndOwnership -Path $shortcutPath -IsDirectory $false -Scope 'ApplicationOwned'
    }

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

    return New-Object PSObject -Property @{ Exists = $true; OwnedByVergil = $true; ShortcutPath = $shortcutPath }
}

function Remove-VergilVerifiedStartMenuShortcut {
    param(
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [Parameter(Mandatory = $true)][string]$ExpectedDesktopExe,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    $check = Test-VergilUninstallStartMenuShortcutOwnership `
        -StartMenuProgramsDir $StartMenuProgramsDir `
        -ExpectedDesktopExe $ExpectedDesktopExe `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    if (-not $check.Exists) {
        return $false
    }

    [System.IO.File]::Delete($check.ShortcutPath)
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

function Enter-VergilUninstallDeploymentLock {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [Parameter(Mandatory = $true)][string]$Operation,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    $stateFull = [System.IO.Path]::GetFullPath($DeploymentStateDir).TrimEnd('\')
    Assert-VergilUninstallNoReparseInChain -Path $stateFull -ExpectLeafDirectory $true
    $parentDir = [System.IO.Path]::GetDirectoryName($stateFull).TrimEnd('\')
    if (-not (Test-Path -LiteralPath $parentDir)) {
        [void][System.IO.Directory]::CreateDirectory($parentDir)
        if (-not $SkipAclCheckForUnprivilegedTest) {
            Set-VergilUninstallAdminOnlyDirectoryAcl -DirPath $parentDir
        }
    }
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilUninstallStrictAclAndOwnership -Path $parentDir -IsDirectory $true -Scope 'ApplicationOwned'
    }
    if (-not (Test-Path -LiteralPath $stateFull)) {
        [void][System.IO.Directory]::CreateDirectory($stateFull)
        if (-not $SkipAclCheckForUnprivilegedTest) {
            Set-VergilUninstallAdminOnlyDirectoryAcl -DirPath $stateFull
        }
    }
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilUninstallStrictAclAndOwnership -Path $stateFull -IsDirectory $true -Scope 'ApplicationOwned'
    }

    $lockPath = Join-Path $stateFull $script:VergilUninstallLockFileName
    if (Test-Path -LiteralPath $lockPath) {
        [VergilUninstallNative]::AssertSafeFilesystemObject($lockPath, $false)
        if (-not $SkipAclCheckForUnprivilegedTest) {
            Test-VergilUninstallStrictAclAndOwnership -Path $lockPath -IsDirectory $false -Scope 'ApplicationOwned'
        }
    }

    try {
        $stream = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    } catch [System.IO.IOException] {
        throw "Concurrent VERGIL deployment operation rejected: another installation, upgrade, recovery, or uninstallation currently holds '$lockPath'."
    }

    try {
        $stream.SetLength(0)
        $bytes = [System.Text.Encoding]::UTF8.GetBytes("pid=$PID;operation=$Operation;startedUtc=$([DateTime]::UtcNow.ToString('o'))")
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush($true)
    } catch {
        $stream.Dispose()
        throw
    }

    return New-Object PSObject -Property @{
        Stream   = $stream
        LockPath = $lockPath
        StateDir = $stateFull
    }
}

function Remove-VergilUninstallTransactionRecord {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [string]$TransactionId
    )

    $txPath = Join-Path $DeploymentStateDir $script:VergilUninstallTransactionFileName
    if (Test-Path -LiteralPath $txPath) {
        [VergilUninstallNative]::AssertSafeFilesystemObject($txPath, $false)
        [System.IO.File]::Delete($txPath)
    }
    if (-not [string]::IsNullOrWhiteSpace($TransactionId) -and ($TransactionId -match '^[0-9a-fA-F]{32}$')) {
        foreach ($sidecarName in @("stage-inventory.$TransactionId.json", "backup-inventory.$TransactionId.json")) {
            $sidecarPath = Join-Path $DeploymentStateDir $sidecarName
            if (Test-Path -LiteralPath $sidecarPath) {
                [VergilUninstallNative]::AssertSafeFilesystemObject($sidecarPath, $false)
                [System.IO.File]::Delete($sidecarPath)
            }
        }
    }
}

function Write-VergilUninstallInventorySidecar {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [Parameter(Mandatory = $true)][string]$FileName,
        [Parameter(Mandatory = $true)][string]$BoundInstallRoot,
        [Parameter(Mandatory = $true)][string]$Version,
        [Parameter(Mandatory = $true)]$RelativeFileHashes,
        $PresentFileHashes
    )

    $sortedFiles = [ordered]@{}
    foreach ($rel in ($RelativeFileHashes.Keys | Sort-Object { $_.ToLowerInvariant() })) {
        $sortedFiles[$rel] = [string]$RelativeFileHashes[$rel]
    }
    $effectivePresent = if ($null -ne $PresentFileHashes) { $PresentFileHashes } else { $RelativeFileHashes }
    $sortedPresent = [ordered]@{}
    foreach ($rel in ($effectivePresent.Keys | Sort-Object { $_.ToLowerInvariant() })) {
        $sortedPresent[$rel] = [string]$effectivePresent[$rel]
    }
    $inventory = [ordered]@{
        schemaVersion = 1
        productId     = $script:VergilUninstallProductId
        version       = $Version
        installRoot   = [System.IO.Path]::GetFullPath($BoundInstallRoot).TrimEnd('\')
        recordedUtc   = [DateTime]::UtcNow.ToString('o')
        files         = $sortedFiles
        presentFiles  = $sortedPresent
    }
    $path = Join-Path $DeploymentStateDir $FileName
    Write-VergilUninstallAtomicJsonFile -Path $path -Object $inventory
    return $path
}

function Read-VergilUninstallTransactionInventorySidecar {
    param(
        [Parameter(Mandatory = $true)][string]$SidecarPath,
        [Parameter(Mandatory = $true)][string]$ExpectedInstallRoot,
        [string]$Role = 'Transaction',
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    if ([string]::IsNullOrWhiteSpace($SidecarPath) -or (-not (Test-Path -LiteralPath $SidecarPath -PathType Leaf))) {
        throw "Refusing recovery: required $Role transaction inventory '$SidecarPath' is missing. Preserving transaction journal and recoverable content."
    }

    Assert-VergilUninstallNoReparseInChain -Path $SidecarPath -ExpectLeafDirectory $false
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilUninstallStrictAclAndOwnership -Path $SidecarPath -IsDirectory $false -Scope 'ApplicationOwned'
    }

    try {
        $inv = Get-Content -LiteralPath $SidecarPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        throw "Refusing recovery: $Role transaction inventory '$SidecarPath' is malformed JSON ($($_.Exception.Message))."
    }

    if ($null -eq $inv) {
        throw "Refusing recovery: $Role transaction inventory '$SidecarPath' is empty."
    }
    $schemaProp  = $inv.PSObject.Properties['schemaVersion']
    $productProp = $inv.PSObject.Properties['productId']
    $rootProp    = $inv.PSObject.Properties['installRoot']
    $filesProp   = $inv.PSObject.Properties['files']
    $presentProp = $inv.PSObject.Properties['presentFiles']

    if ($null -eq $schemaProp -or [int]$schemaProp.Value -ne 1) {
        throw "Refusing recovery: unsupported schemaVersion in $Role transaction inventory '$SidecarPath'."
    }
    if ($null -eq $productProp -or ([string]$productProp.Value) -ne $script:VergilUninstallProductId) {
        throw "Refusing recovery: productId mismatch in $Role transaction inventory '$SidecarPath'."
    }
    $boundFull = [System.IO.Path]::GetFullPath($ExpectedInstallRoot).TrimEnd('\')
    if ($null -eq $rootProp -or [string]::IsNullOrWhiteSpace([string]$rootProp.Value) `
        -or (-not [string]::Equals([System.IO.Path]::GetFullPath([string]$rootProp.Value).TrimEnd('\'), $boundFull, [System.StringComparison]::OrdinalIgnoreCase))) {
        throw "Refusing recovery: installRoot binding mismatch in $Role transaction inventory '$SidecarPath'."
    }
    if ($null -eq $filesProp -or $null -eq $filesProp.Value) {
        throw "Refusing recovery: missing files map in $Role transaction inventory '$SidecarPath'."
    }

    $declared = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($fp in $filesProp.Value.PSObject.Properties) {
        $rel = ([string]$fp.Name).Replace('/', '\').Trim()
        $hash = ([string]$fp.Value).Trim().ToLowerInvariant()
        $parts = $rel.Split('\')
        if ([string]::IsNullOrWhiteSpace($rel) -or [System.IO.Path]::IsPathRooted($rel) -or $rel.StartsWith('\') -or $rel.Contains(':') -or ($parts -contains '..') -or ($parts -contains '.') -or ($parts -contains '') -or [string]::Equals($rel, $script:VergilUninstallInventoryFileName, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing recovery: invalid relative path '$rel' in $Role transaction inventory '$SidecarPath'."
        }
        if ($hash -notmatch '^[0-9a-f]{64}$') {
            throw "Refusing recovery: invalid SHA-256 hash for '$rel' in $Role transaction inventory '$SidecarPath'."
        }
        if ($declared.ContainsKey($rel)) {
            throw "Refusing recovery: duplicate path '$rel' in $Role transaction inventory '$SidecarPath'."
        }
        $declared.Add($rel, $hash)
    }
    if ($declared.Count -eq 0) {
        throw "Refusing recovery: $Role transaction inventory '$SidecarPath' declares zero files."
    }
    foreach ($core in @('Vergil.Desktop.exe', 'Elevated\Vergil.Launcher.exe', 'Elevated\Vergil.Elevated.exe')) {
        if (-not $declared.ContainsKey($core)) {
            throw "Refusing recovery: $Role transaction inventory '$SidecarPath' does not declare core binary '$core'."
        }
    }

    $present = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($null -ne $presentProp -and $null -ne $presentProp.Value) {
        foreach ($pp in $presentProp.Value.PSObject.Properties) {
            $rel = ([string]$pp.Name).Replace('/', '\').Trim()
            $hash = ([string]$pp.Value).Trim().ToLowerInvariant()
            if (-not $declared.ContainsKey($rel) -or (-not [string]::Equals($declared[$rel], $hash, [System.StringComparison]::Ordinal))) {
                throw "Refusing recovery: contradictory presentFiles entry '$rel' in $Role transaction inventory '$SidecarPath'."
            }
            if ($present.ContainsKey($rel)) {
                throw "Refusing recovery: duplicate presentFiles entry '$rel' in $Role transaction inventory '$SidecarPath'."
            }
            $present.Add($rel, $hash)
        }
    } else {
        foreach ($kv in $declared.GetEnumerator()) { $present.Add($kv.Key, $kv.Value) }
    }

    return New-Object PSObject -Property @{
        DeclaredFiles = $declared
        PresentFiles  = $present
    }
}

function Compare-VergilUninstallFileHashDictionaries {
    param(
        [Parameter(Mandatory = $true)]$ActualMap,
        [Parameter(Mandatory = $true)]$ExpectedMap,
        [Parameter(Mandatory = $true)][string]$ContextLabel
    )

    foreach ($kv in $ExpectedMap.GetEnumerator()) {
        $rel = $kv.Key
        $expHash = $kv.Value
        if (-not $ActualMap.ContainsKey($rel)) {
            throw "$ContextLabel identity mismatch: missing expected file '$rel'."
        }
        if (-not [string]::Equals($ActualMap[$rel], $expHash, [System.StringComparison]::Ordinal)) {
            throw "$ContextLabel identity mismatch: file '$rel' hash '$($ActualMap[$rel])' does not match transaction-recorded hash '$expHash'."
        }
    }
    foreach ($kv in $ActualMap.GetEnumerator()) {
        if (-not $ExpectedMap.ContainsKey($kv.Key)) {
            throw "$ContextLabel identity mismatch: unexpected file '$($kv.Key)' not present in transaction-recorded identity."
        }
    }
}

function Assert-VergilUninstallDirectoryMatchesTransactionInventory {
    param(
        [Parameter(Mandatory = $true)][string]$DirPath,
        [Parameter(Mandatory = $true)][string]$ExpectedInstallRoot,
        [Parameter(Mandatory = $true)][string]$TransactionInventoryPath,
        [Parameter(Mandatory = $true)][ValidateSet('PreviousInstallation', 'ReplacementInstallation')][string]$Role,
        [ValidateSet('CompleteIntegrity', 'OwnershipOnly')]
        [string]$Mode = 'CompleteIntegrity',
        [switch]$AllowLegacy,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    $ref = Read-VergilUninstallTransactionInventorySidecar `
        -SidecarPath $TransactionInventoryPath `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Role $Role `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    $dirCheck = Test-VergilUninstallContentOwnership `
        -TargetDir $DirPath `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Mode $Mode `
        -AllowLegacy:$AllowLegacy `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    Compare-VergilUninstallFileHashDictionaries `
        -ActualMap $dirCheck.ExpectedFiles `
        -ExpectedMap $ref.DeclaredFiles `
        -ContextLabel "Refusing recovery on '$DirPath' ($Role declared inventory)"

    $expectedPresent = if ($Mode -eq 'CompleteIntegrity') { $ref.DeclaredFiles } else { $ref.PresentFiles }
    Compare-VergilUninstallFileHashDictionaries `
        -ActualMap $dirCheck.ActualFileHashes `
        -ExpectedMap $expectedPresent `
        -ContextLabel "Refusing recovery on '$DirPath' ($Role content)"

    return $dirCheck
}

function Remove-VergilUninstallVerifiedTransientDir {
    param(
        [Parameter(Mandatory = $true)][string]$DirPath,
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$AllowedName,
        [Parameter(Mandatory = $true)][string]$ExpectedInstallRoot,
        [Parameter(Mandatory = $true)][string]$ExternalInventoryPath,
        [switch]$AllowLegacy,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    if (-not (Test-Path -LiteralPath $DirPath)) {
        return
    }
    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $dirFull = [System.IO.Path]::GetFullPath($DirPath).TrimEnd('\')
    $parent = [System.IO.Path]::GetDirectoryName($dirFull).TrimEnd('\')
    $leaf = [System.IO.Path]::GetFileName($dirFull)

    if (-not [string]::Equals($parent, $pfFull, [System.StringComparison]::OrdinalIgnoreCase) `
        -or (-not [string]::Equals($leaf, $AllowedName, [System.StringComparison]::OrdinalIgnoreCase))) {
        throw "Refusing transient directory cleanup outside expected boundary: '$dirFull' (expected '$AllowedName' under '$pfFull')."
    }

    $ref = Read-VergilUninstallTransactionInventorySidecar `
        -SidecarPath $ExternalInventoryPath `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Role 'TransientCleanup' `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    [void](Test-VergilUninstallContentOwnership `
        -TargetDir $dirFull `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Mode 'OwnershipOnly' `
        -ExternalInventoryPath $ExternalInventoryPath `
        -RequireExternalInventory `
        -AllowLegacy:$AllowLegacy `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)

    $internalInvPath = Join-Path $dirFull $script:VergilUninstallInventoryFileName
    if (Test-Path -LiteralPath $internalInvPath -PathType Leaf) {
        $internalRef = Read-VergilUninstallTransactionInventorySidecar `
            -SidecarPath $internalInvPath `
            -ExpectedInstallRoot $ExpectedInstallRoot `
            -Role 'TransientInternalInventory' `
            -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
        Compare-VergilUninstallFileHashDictionaries `
            -ActualMap $internalRef.DeclaredFiles `
            -ExpectedMap $ref.DeclaredFiles `
            -ContextLabel "Refusing transient cleanup of '$dirFull' (contradictory internal inventory)"
    }

    Remove-Item -LiteralPath $dirFull -Recurse -Force
}

function Invoke-VergilUninstallRecoveryCore {
    param(
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [switch]$SkipAclCheckForUnprivilegedTest,
        [scriptblock]$BeforeRestoreHook
    )

    $txPath = Join-Path $DeploymentStateDir $script:VergilUninstallTransactionFileName
    if (-not (Test-Path -LiteralPath $txPath)) {
        return New-Object PSObject -Property @{ RecoveryNeeded = $false; Recovered = $false; Action = 'None'; PreviousPhase = $null }
    }

    Assert-VergilUninstallNoReparseInChain -Path $txPath -ExpectLeafDirectory $false
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilUninstallStrictAclAndOwnership -Path $txPath -IsDirectory $false -Scope 'ApplicationOwned'
    }

    try {
        $tx = Get-Content -LiteralPath $txPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        throw "Refusing recovery: transaction journal '$txPath' is corrupted JSON ($($_.Exception.Message))."
    }

    if ($null -eq $tx -or [int]$tx.schemaVersion -ne 1 -or ([string]$tx.transactionId -notmatch '^[0-9a-fA-F]{32}$')) {
        throw "Refusing recovery: invalid transaction journal '$txPath'."
    }

    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $txId = [string]$tx.transactionId
    $op = [string]$tx.operation
    $phase = [string]$tx.phase
    if (@('Install', 'Upgrade', 'Uninstall') -notcontains $op) {
        throw "Refusing recovery: invalid operation '$op' in '$txPath'."
    }
    $validPhases = @('Staging', 'Staged', 'MovingTargetToBackup', 'TargetMovedToBackup', 'MovingStageToTarget', 'StageMovedToTarget', 'Committed', 'CleaningBackup', 'CommittedCleanupPending')
    if ($validPhases -notcontains $phase) {
        throw "Refusing recovery: unrecognized transaction phase '$phase' in '$txPath'."
    }
    if ($op -eq 'Uninstall' -and $phase -in @('Staging', 'Staged', 'MovingStageToTarget', 'StageMovedToTarget')) {
        throw "Refusing recovery: invalid phase '$phase' for Uninstall transaction in '$txPath'."
    }

    $expectedTarget = Join-Path $pfFull 'VERGIL'
    $expectedBackup = Join-Path $pfFull ("VERGIL.backup.$txId")
    $expectedStage  = Join-Path $pfFull ("VERGIL.stage.$txId")
    $failedDir      = Join-Path $pfFull ("VERGIL.failed.$txId")

    if (-not [string]::Equals([System.IO.Path]::GetFullPath([string]$tx.programFilesDir).TrimEnd('\'), $pfFull, [System.StringComparison]::OrdinalIgnoreCase) `
        -or -not [string]::Equals([System.IO.Path]::GetFullPath([string]$tx.targetDir).TrimEnd('\'), $expectedTarget, [System.StringComparison]::OrdinalIgnoreCase) `
        -or -not [string]::Equals([System.IO.Path]::GetFullPath([string]$tx.backupDir).TrimEnd('\'), $expectedBackup, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing recovery: transaction journal paths in '$txPath' fail canonical containment validation."
    }
    if ($op -ne 'Uninstall') {
        if ($null -eq $tx.PSObject.Properties['stageDir'] -or [string]::IsNullOrWhiteSpace([string]$tx.stageDir)) {
            throw "Refusing recovery: transaction journal is missing stageDir in '$txPath'."
        }
        $recStage = [System.IO.Path]::GetFullPath([string]$tx.stageDir).TrimEnd('\')
        if (-not [string]::Equals($recStage, $expectedStage, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing recovery: transaction journal stageDir '$recStage' does not match expected '$expectedStage'."
        }
    } elseif ($null -ne $tx.PSObject.Properties['stageDir'] -and (-not [string]::IsNullOrWhiteSpace([string]$tx.stageDir))) {
        throw "Refusing recovery: Uninstall transaction journal unexpectedly declares stageDir in '$txPath'."
    }

    $hadPrevious = [bool]$tx.hadPrevious
    $hadLegacy = if ($null -ne $tx.PSObject.Properties['hadLegacyPrevious']) { [bool]$tx.hadLegacyPrevious } else { $false }
    $previousWasComplete = if ($null -ne $tx.PSObject.Properties['previousWasComplete']) { [bool]$tx.previousWasComplete } else { $true }
    $committed = [bool]$tx.committed

    $stageInvPath  = Join-Path $DeploymentStateDir ("stage-inventory.$txId.json")
    $backupInvPath = Join-Path $DeploymentStateDir ("backup-inventory.$txId.json")

    $targetExists = Test-Path -LiteralPath $expectedTarget
    $backupExists = Test-Path -LiteralPath $expectedBackup
    $stageExists  = ($op -ne 'Uninstall') -and (Test-Path -LiteralPath $expectedStage)
    $failedExists = Test-Path -LiteralPath $failedDir

    if ($committed -ne ($phase -in @('Committed','CleaningBackup','CommittedCleanupPending'))) { throw 'Indeterminate commit record.' }
    $previousVerifyMode = if ($op -eq 'Uninstall' -and !$previousWasComplete) { 'OwnershipOnly' } else { 'CompleteIntegrity' }
    $finishRecovery = {
        if ($committed -and $op -ne 'Uninstall') {
            [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                -DirPath $expectedTarget `
                -ExpectedInstallRoot $expectedTarget `
                -TransactionInventoryPath $stageInvPath `
                -Role ReplacementInstallation `
                -Mode CompleteIntegrity `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
        } elseif (!$committed -and $hadPrevious) {
            [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                -DirPath $expectedTarget `
                -ExpectedInstallRoot $expectedTarget `
                -TransactionInventoryPath $backupInvPath `
                -Role PreviousInstallation `
                -Mode $previousVerifyMode `
                -AllowLegacy:$hadLegacy `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
        } elseif (Test-Path -LiteralPath $expectedTarget) { throw 'Indeterminate recovery: unexpected live installation.' }
        if (!$committed -and $tx.PSObject.Properties['shellStarted'] -and $tx.shellStarted) {
            Sync-VergilUninstallTransactionShell $tx $false ([bool]$SkipAclCheckForUnprivilegedTest)
        }
        Remove-VergilUninstallTransactionRecord -DeploymentStateDir $DeploymentStateDir -TransactionId $txId
    }

    if ($committed -or $phase -in @('Committed', 'CleaningBackup', 'CommittedCleanupPending')) {
        if ($op -ne 'Uninstall') {
            if (-not $targetExists) {
                throw "Indeterminate recovery state: committed $op transaction '$txId' ($phase) is missing target '$expectedTarget'. Preserving any recoverable backup and transaction journal."
            }
            [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                -DirPath $expectedTarget `
                -ExpectedInstallRoot $expectedTarget `
                -TransactionInventoryPath $stageInvPath `
                -Role 'ReplacementInstallation' `
                -Mode 'CompleteIntegrity' `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
        } else {
            if ($targetExists) {
                throw "Indeterminate recovery state: committed Uninstall transaction '$txId' ($phase) still has '$expectedTarget' present. Preserving transaction journal."
            }
        }

        if ($backupExists) {
            Remove-VergilUninstallVerifiedTransientDir `
                -DirPath $expectedBackup `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.backup.$txId") `
                -ExpectedInstallRoot $expectedTarget `
                -ExternalInventoryPath $backupInvPath `
                -AllowLegacy:$hadLegacy `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
        }
        if ($stageExists) {
            Remove-VergilUninstallVerifiedTransientDir `
                -DirPath $expectedStage `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.stage.$txId") `
                -ExpectedInstallRoot $expectedTarget `
                -ExternalInventoryPath $stageInvPath `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
        }
        if ($failedExists) {
            Remove-VergilUninstallVerifiedTransientDir `
                -DirPath $failedDir `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.failed.$txId") `
                -ExpectedInstallRoot $expectedTarget `
                -ExternalInventoryPath $stageInvPath `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
        }
        & $finishRecovery
        return New-Object PSObject -Property @{ RecoveryNeeded = $true; Recovered = $true; Action = 'CompletedCommittedCleanup'; PreviousPhase = $phase }
    }

    if ($phase -in @('Staging', 'Staged')) {
        if ((!$hadPrevious -and $targetExists) -or $backupExists -or $failedExists) { throw 'Indeterminate staging participants.' }
        if ($hadPrevious) {
            if (-not $targetExists) {
                throw "Indeterminate recovery state: interrupted $op transaction '$txId' ($phase) expected existing installation at '$expectedTarget', but it is missing. Preserving journal."
            }
            [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                -DirPath $expectedTarget `
                -ExpectedInstallRoot $expectedTarget `
                -TransactionInventoryPath $backupInvPath `
                -Role 'PreviousInstallation' `
                -Mode 'CompleteIntegrity' `
                -AllowLegacy:$hadLegacy `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
        }
        if ($stageExists) {
            if ($phase -eq 'Staging' -and $tx.PSObject.Properties['inventoryScratchBytes']) {
                $scratch = Join-Path $expectedStage "inventory.$txId.tmp"
                if (Test-Path -LiteralPath $scratch) {
                    Assert-VergilUninstallNoReparseInChain -Path $scratch -ExpectLeafDirectory $false
                    if (!$SkipAclCheckForUnprivilegedTest) { Test-VergilUninstallStrictAclAndOwnership -Path $scratch -IsDirectory $false -Scope 'ApplicationOwned' }
                    $expected = [Convert]::FromBase64String($tx.inventoryScratchBytes)
                    $length = (Get-Item -LiteralPath $scratch).Length
                    if ($length -gt $expected.Length -or
                        [Convert]::ToBase64String([IO.File]::ReadAllBytes($scratch)) -cne [Convert]::ToBase64String($expected,0,[int]$length)) {
                        throw 'Unexpected inventory scratch bytes. Preserving stage.'
                    }
                    [IO.File]::Delete($scratch)
                }
            }
            Remove-VergilUninstallVerifiedTransientDir `
                -DirPath $expectedStage `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.stage.$txId") `
                -ExpectedInstallRoot $expectedTarget `
                -ExternalInventoryPath $stageInvPath `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
        }
        & $finishRecovery
        return New-Object PSObject -Property @{ RecoveryNeeded = $true; Recovered = $true; Action = 'CleanedUncommittedStage'; PreviousPhase = $phase }
    }

    if ($phase -in @('MovingTargetToBackup', 'TargetMovedToBackup', 'MovingStageToTarget', 'StageMovedToTarget')) {

        if ($hadPrevious) {
            if ($backupExists) {
                [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                    -DirPath $expectedBackup `
                    -ExpectedInstallRoot $expectedTarget `
                    -TransactionInventoryPath $backupInvPath `
                    -Role 'PreviousInstallation' `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)

                if ($targetExists) {
                    if ($op -eq 'Uninstall') {
                        throw "Indeterminate recovery state: Uninstall transaction '$txId' ($phase) has both '$expectedTarget' and '$expectedBackup' present. Preserving journal."
                    }
                    [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                        -DirPath $expectedTarget `
                        -ExpectedInstallRoot $expectedTarget `
                        -TransactionInventoryPath $stageInvPath `
                        -Role ReplacementInstallation `
                        -Mode CompleteIntegrity `
                        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
                    if ($failedExists) {
                        Remove-VergilUninstallVerifiedTransientDir `
                            -DirPath $failedDir `
                            -ProgramFilesDir $pfFull `
                            -AllowedName ("VERGIL.failed.$txId") `
                            -ExpectedInstallRoot $expectedTarget `
                            -ExternalInventoryPath $stageInvPath `
                            -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
                    }
                    [System.IO.Directory]::Move($expectedTarget, $failedDir)
                    $failedExists = $true
                }

                if ($null -ne $BeforeRestoreHook) {
                    & $BeforeRestoreHook $expectedBackup $expectedTarget
                }

                [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                    -DirPath $expectedBackup `
                    -ExpectedInstallRoot $expectedTarget `
                    -TransactionInventoryPath $backupInvPath `
                    -Role PreviousInstallation `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
                [System.IO.Directory]::Move($expectedBackup, $expectedTarget)
                [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                    -DirPath $expectedTarget `
                    -ExpectedInstallRoot $expectedTarget `
                    -TransactionInventoryPath $backupInvPath `
                    -Role 'PreviousInstallation' `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)

                if ($failedExists) {
                    Remove-VergilUninstallVerifiedTransientDir `
                        -DirPath $failedDir `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.failed.$txId") `
                        -ExpectedInstallRoot $expectedTarget `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
                }
                if ($stageExists) {
                    Remove-VergilUninstallVerifiedTransientDir `
                        -DirPath $expectedStage `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.stage.$txId") `
                        -ExpectedInstallRoot $expectedTarget `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
                }
                & $finishRecovery
                return New-Object PSObject -Property @{ RecoveryNeeded = $true; Recovered = $true; Action = 'RestoredPreviousInstallation'; PreviousPhase = $phase }
            } elseif ($targetExists) {
                [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                    -DirPath $expectedTarget `
                    -ExpectedInstallRoot $expectedTarget `
                    -TransactionInventoryPath $backupInvPath `
                    -Role 'PreviousInstallation' `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
                if ($stageExists) {
                    Remove-VergilUninstallVerifiedTransientDir `
                        -DirPath $expectedStage `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.stage.$txId") `
                        -ExpectedInstallRoot $expectedTarget `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
                }
                if ($failedExists) {
                    Remove-VergilUninstallVerifiedTransientDir `
                        -DirPath $failedDir `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.failed.$txId") `
                        -ExpectedInstallRoot $expectedTarget `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
                }
                & $finishRecovery
                return New-Object PSObject -Property @{ RecoveryNeeded = $true; Recovered = $true; Action = 'VerifiedIntactPreviousInstallation'; PreviousPhase = $phase }
            } else {
                throw "Indeterminate recovery state: previous installation was recorded for transaction '$txId' ($phase), but neither '$expectedTarget' nor '$expectedBackup' exists. Preserving transaction journal."
            }
        } else {
            if ($backupExists -or ($op -eq 'Uninstall' -and $targetExists)) { throw 'Unexpected uncommitted deployment participant.' }
            if ($targetExists) {
                [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                    -DirPath $expectedTarget `
                    -ExpectedInstallRoot $expectedTarget `
                    -TransactionInventoryPath $stageInvPath `
                    -Role ReplacementInstallation `
                    -Mode CompleteIntegrity `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
                [IO.Directory]::Move($expectedTarget, $failedDir)
                $failedExists = $true
            }
            if ($stageExists) {
                Remove-VergilUninstallVerifiedTransientDir `
                    -DirPath $expectedStage `
                    -ProgramFilesDir $pfFull `
                    -AllowedName ("VERGIL.stage.$txId") `
                    -ExpectedInstallRoot $expectedTarget `
                    -ExternalInventoryPath $stageInvPath `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
            }
            if ($failedExists) {
                Remove-VergilUninstallVerifiedTransientDir `
                    -DirPath $failedDir `
                    -ProgramFilesDir $pfFull `
                    -AllowedName ("VERGIL.failed.$txId") `
                    -ExpectedInstallRoot $expectedTarget `
                    -ExternalInventoryPath $stageInvPath `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
            }
            & $finishRecovery
            return New-Object PSObject -Property @{ RecoveryNeeded = $true; Recovered = $true; Action = 'RolledBackIncompleteFreshInstall'; PreviousPhase = $phase }
        }
    }

    throw "Refusing recovery: unrecognized phase '$phase' in '$txPath'."
}

function Invoke-VergilUninstallDeploymentRecovery {
    param(
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [switch]$SkipAclCheckForUnprivilegedTest,
        [scriptblock]$BeforeRestoreHook
    )

    $lock = Enter-VergilUninstallDeploymentLock -DeploymentStateDir $DeploymentStateDir -Operation 'Recover' -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
    try {
        return Invoke-VergilUninstallRecoveryCore `
            -ProgramFilesDir $ProgramFilesDir `
            -DeploymentStateDir $lock.StateDir `
            -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest `
            -BeforeRestoreHook $BeforeRestoreHook
    } finally {
        if ($null -ne $lock -and $null -ne $lock.Stream) {
            try { $lock.Stream.Dispose() } catch { }
        }
    }
}

function Invoke-VergilSafeUninstall {
    param(
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [string]$RunRegistryPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run',
        [string]$DeploymentStateDir,
        [switch]$AllowLegacyUninstall,
        [switch]$SkipAclCheckForUnprivilegedTest,
        [scriptblock]$BeforeCommitWriteHook,
        [string]$InterruptAfterPhase,
        [switch]$FailOnBackupCleanup
    )

    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $targetDir = Join-Path $pfFull 'VERGIL'
    $expectedDesktopExe = Join-Path $targetDir 'Vergil.Desktop.exe'

    Assert-VergilUninstallNoReparseInChain -Path $pfFull -ExpectLeafDirectory $true

    if ([string]::IsNullOrWhiteSpace($DeploymentStateDir)) {
        $sysPaths = Get-VergilUninstallFixedPaths
        $DeploymentStateDir = $sysPaths.DeploymentStateDir
    }

    $lock = Enter-VergilUninstallDeploymentLock `
        -DeploymentStateDir $DeploymentStateDir `
        -Operation 'Uninstall' `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    try {
        # 0. Reconcile any prior interrupted deployment transaction before uninstalling.
        $recoveryResult = Invoke-VergilUninstallRecoveryCore `
            -ProgramFilesDir $pfFull `
            -DeploymentStateDir $lock.StateDir `
            -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

        # 1. Pre-validate Start Menu shortcut ownership BEFORE modifying or removing $targetDir.
        [void](Test-VergilUninstallStartMenuShortcutOwnership `
            -StartMenuProgramsDir $StartMenuProgramsDir `
            -ExpectedDesktopExe $expectedDesktopExe `
            -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)

        # 2. Verify installation directory ownership (OwnershipOnly allows safe removal of partially missing
        #    VERGIL installations when every remaining file is VERGIL-owned, while still rejecting unexpected content).
        $hadTarget = Test-Path -LiteralPath $targetDir
        $ownership = $null
        $hadLegacy = $false
        $previousWasComplete = $true
        if ($hadTarget) {
            $ownership = Test-VergilUninstallContentOwnership `
                -TargetDir $targetDir `
                -ExpectedInstallRoot $targetDir `
                -Mode 'OwnershipOnly' `
                -AllowLegacy:$AllowLegacyUninstall `
                -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
            $hadLegacy = [bool]$ownership.IsLegacy
            $previousWasComplete = [bool]$ownership.IsComplete

            $cwd = [System.IO.Path]::GetFullPath((Get-Location).Path).TrimEnd('\')
            if ([string]::Equals($cwd, $targetDir, [System.StringComparison]::OrdinalIgnoreCase) `
                -or $cwd.StartsWith($targetDir + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
                Set-Location -LiteralPath $pfFull
            }
        }

        $txId = [Guid]::NewGuid().ToString('N')
        $backupDir = Join-Path $pfFull ("VERGIL.backup.$txId")
        $txPath = Join-Path $lock.StateDir $script:VergilUninstallTransactionFileName
        $backupInvPath = $null
        if ($hadTarget -and $null -ne $ownership) {
            $backupInvPath = Write-VergilUninstallInventorySidecar `
                -DeploymentStateDir $lock.StateDir `
                -FileName ("backup-inventory.$txId.json") `
                -BoundInstallRoot $targetDir `
                -Version $ownership.Version `
                -RelativeFileHashes $ownership.ExpectedFiles `
                -PresentFileHashes $ownership.ActualFileHashes
        }

        $shellPlan = [ordered]@{ shortcut=$true; before=$null; after=$null; account=$null; startup=$null }
        if ($shellPlan.shortcut) {
            $owned = Test-VergilUninstallStartMenuShortcutOwnership -StartMenuProgramsDir $StartMenuProgramsDir -ExpectedDesktopExe $expectedDesktopExe -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
            if ($owned.Exists) { $shellPlan.before = [Convert]::ToBase64String([IO.File]::ReadAllBytes($owned.ShortcutPath)) }
            if (Test-Path -LiteralPath (Join-Path $StartMenuProgramsDir "VERGIL.$txId.lnk")) { throw 'Transaction shortcut scratch path already occupied.' }
        }
        if ($RunRegistryPath) {
            if ($RunRegistryPath -ine 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run') { throw 'Unexpected startup registry path.' }
            $entry = Get-VergilRunValue
            if (Test-VergilOwnedRunValue $entry $expectedDesktopExe) {
                $shellPlan.startup = $entry
                $shellPlan.account = Get-VergilShellAccount
            }
        }
        $txRecord = [ordered]@{
            schemaVersion        = 1
            transactionId        = $txId
            operation            = 'Uninstall'
            phase                = 'MovingTargetToBackup'
            startedUtc           = [DateTime]::UtcNow.ToString('o')
            updatedUtc           = [DateTime]::UtcNow.ToString('o')
            programFilesDir      = $pfFull
            targetDir            = $targetDir
            stageDir             = $null
            backupDir            = $backupDir
            shell                = $shellPlan
            shellStarted         = $false
            startMenuProgramsDir = $StartMenuProgramsDir
            hadPrevious          = $hadTarget
            hadLegacyPrevious    = $hadLegacy
            previousWasComplete  = $previousWasComplete
            committed            = $false
            backupCleanupPending = $false
            lastError            = $null
        }
        Write-VergilUninstallAtomicJsonFile -Path $txPath -Object $txRecord

        $restoreMode = if ($previousWasComplete) { 'CompleteIntegrity' } else { 'OwnershipOnly' }
        $movedToBackup = $false
        $removedShortcut = $false
        $removedStartup = $false
        $committed = $false
        $simulatedInterruption = $false

        try {
            if ($hadTarget) {
                [VergilUninstallNative]::AssertSafeFilesystemObject($targetDir, $true)
                if ($InterruptAfterPhase -eq 'MovingTargetToBackup') {
                    $simulatedInterruption = $true
                    throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:MovingTargetToBackup'
                }

                [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory `
                    -DirPath $targetDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $backupInvPath `
                    -Role PreviousInstallation `
                    -Mode $restoreMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest)
                [System.IO.Directory]::Move($targetDir, $backupDir)
                $movedToBackup = $true

                $txRecord['phase'] = 'TargetMovedToBackup'
                $txRecord['updatedUtc'] = [DateTime]::UtcNow.ToString('o')
                Write-VergilUninstallAtomicJsonFile -Path $txPath -Object $txRecord
                if ($InterruptAfterPhase -eq 'TargetMovedToBackup') {
                    $simulatedInterruption = $true
                    throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:TargetMovedToBackup'
                }
            }

            $txRecord.shellStarted = $true
            Write-VergilUninstallAtomicJsonFile -Path $txPath -Object $txRecord
            Sync-VergilUninstallTransactionShell $txRecord $true ([bool]$SkipAclCheckForUnprivilegedTest) $InterruptAfterPhase
            $removedShortcut = $null -ne $shellPlan.before
            $removedStartup = $null -ne $shellPlan.startup

            # Record durable uninstallation commitment BEFORE marking $committed = $true or deleting backup!
            if ($null -ne $BeforeCommitWriteHook) {
                & $BeforeCommitWriteHook $targetDir $backupDir
            }
            if (Test-Path -LiteralPath $targetDir) { throw 'Unexpected live installation before uninstall commit.' }
            if ($hadTarget) { [void](Assert-VergilUninstallDirectoryMatchesTransactionInventory -DirPath $backupDir -ExpectedInstallRoot $targetDir -TransactionInventoryPath $backupInvPath -Role PreviousInstallation -Mode $restoreMode -AllowLegacy:$hadLegacy -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest) }
            Sync-VergilUninstallTransactionShell $txRecord $true ([bool]$SkipAclCheckForUnprivilegedTest) -VerifyOnly
            $commitRecord = [ordered]@{}
            foreach ($k in $txRecord.Keys) { $commitRecord[$k] = $txRecord[$k] }
            $commitRecord['committed'] = $true
            $commitRecord['phase'] = 'Committed'
            $commitRecord['updatedUtc'] = [DateTime]::UtcNow.ToString('o')
            Write-VergilUninstallAtomicJsonFile -Path $txPath -Object $commitRecord
            $txRecord = $commitRecord
            $committed = $true
            if ($InterruptAfterPhase -eq 'Committed') {
                $simulatedInterruption = $true
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:Committed'
            }
        }
        catch {
            if ($simulatedInterruption -or ($InterruptAfterPhase -and $_.Exception.Message -eq "SIMULATED_INTERRUPTION_AFTER_PHASE:$InterruptAfterPhase")) { throw }
            $uninstallErr = $_
            try {
                $reconciled = Invoke-VergilUninstallRecoveryCore -ProgramFilesDir $pfFull -DeploymentStateDir $lock.StateDir -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
                if (!$reconciled.Recovered) { throw 'Missing durable transaction.' }
            } catch {
                throw "Uninstallation failed ($($uninstallErr.Exception.Message)) and rollback could NOT be verified ($($_.Exception.Message)). Recoverable transaction state has been preserved."
            }
            if ($reconciled.Action -eq 'CompletedCommittedCleanup') {
                throw 'Recovered a durably committed transaction after a write error. Committed cleanup completed.'
            }
            $note = if ($movedToBackup) { ' Existing VERGIL installation was restored and verified.' } else { '' }
            throw "Uninstallation failed: $($uninstallErr.Exception.Message)$note"
        }

        # Post-commit backup removal — separated from committed uninstall outcome!
        $backupCleanupSucceeded = $true
        $cleanupWarning = $null
        if ($movedToBackup -and (Test-Path -LiteralPath $backupDir)) {
            $txRecord['phase'] = 'CleaningBackup'
            $txRecord['updatedUtc'] = [DateTime]::UtcNow.ToString('o')
            Write-VergilUninstallAtomicJsonFile -Path $txPath -Object $txRecord
            if ($InterruptAfterPhase -eq 'CleaningBackup') {
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:CleaningBackup'
            }
            try {
                if ($FailOnBackupCleanup) {
                    throw 'Simulated post-commit backup cleanup failure during uninstall.'
                }
                if (Test-Path -LiteralPath $targetDir) { throw 'Unexpected live installation before uninstall cleanup.' }
                Remove-VergilUninstallVerifiedTransientDir `
                    -DirPath $backupDir `
                    -ProgramFilesDir $pfFull `
                    -AllowedName ("VERGIL.backup.$txId") `
                    -ExpectedInstallRoot $targetDir `
                    -ExternalInventoryPath $backupInvPath `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest
                Remove-VergilUninstallTransactionRecord -DeploymentStateDir $lock.StateDir -TransactionId $txId
            }
            catch {
                $backupCleanupSucceeded = $false
                $cleanupWarning = "VERGIL uninstallation is committed, but cleanup of '$backupDir' failed: $($_.Exception.Message). Re-run with -RecoverOnly to clean up the leftover backup."
                $txRecord['phase'] = 'CommittedCleanupPending'
                $txRecord['backupCleanupPending'] = $true
                $txRecord['lastError'] = $_.Exception.Message
                $txRecord['updatedUtc'] = [DateTime]::UtcNow.ToString('o')
                Write-VergilUninstallAtomicJsonFile -Path $txPath -Object $txRecord
            }
        } else {
            Remove-VergilUninstallTransactionRecord -DeploymentStateDir $lock.StateDir -TransactionId $txId
        }

        return New-Object PSObject -Property @{
            TargetDir              = $targetDir
            RemovedDir             = $movedToBackup
            RemovedShortcut        = $removedShortcut
            RemovedStartup         = $removedStartup
            Committed              = $committed
            BackupCleanupSucceeded = $backupCleanupSucceeded
            PendingBackupDir       = if ($backupCleanupSucceeded) { $null } else { $backupDir }
            CleanupWarning         = $cleanupWarning
            RecoveredPriorState    = $recoveryResult.RecoveryNeeded
            RemovedWasComplete     = $previousWasComplete
        }
    }
    finally {
        if ($null -ne $lock -and $null -ne $lock.Stream) {
            try { $lock.Stream.Dispose() } catch { }
        }
    }
}

# Main execution entry point (skipped when dot-sourced for isolated verification tests).
if ($MyInvocation.InvocationName -ne '.') {
    if (-not (Test-VergilUninstallIsAdministrator)) {
        throw 'Uninstall-Vergil.ps1 must be run from an elevated PowerShell prompt to remove Program Files\VERGIL.'
    }

    $activeServicing = Get-Process -Name 'sfc', 'dism' -ErrorAction SilentlyContinue
    if ($activeServicing) {
        throw 'Active Windows servicing process (sfc.exe or dism.exe) detected. Wait for servicing to finish before uninstalling or recovering VERGIL.'
    }

    $runningVergil = Get-Process -Name 'Vergil.Desktop', 'Vergil.Launcher', 'Vergil.Elevated' -ErrorAction SilentlyContinue
    if ($runningVergil) {
        throw 'VERGIL is currently running. Exit VERGIL cleanly first and re-run Uninstall-Vergil.ps1.'
    }

    $paths = Get-VergilUninstallFixedPaths

    if ($RecoverOnly) {
        $lock = Enter-VergilUninstallDeploymentLock -DeploymentStateDir $paths.DeploymentStateDir -Operation 'Recover'
        try {
            $rec = Invoke-VergilUninstallRecoveryCore -ProgramFilesDir $paths.ProgramFiles -DeploymentStateDir $lock.StateDir
            if ($rec.RecoveryNeeded) {
                Write-Host "VERGIL deployment recovery completed: $($rec.Action) (previous phase: $($rec.PreviousPhase))." -ForegroundColor Green
            } else {
                Write-Host 'No pending VERGIL deployment transaction requires recovery.' -ForegroundColor Cyan
            }
        } finally {
            try { $lock.Stream.Dispose() } catch { }
        }
        return
    }

    $result = Invoke-VergilSafeUninstall `
        -ProgramFilesDir $paths.ProgramFiles `
        -StartMenuProgramsDir $paths.StartMenuPrograms `
        -DeploymentStateDir $paths.DeploymentStateDir `
        -AllowLegacyUninstall:$AllowLegacyUninstall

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
        Write-Host '  Removed startup   : HKCU\Software\Microsoft\Windows\CurrentVersion\Run\VERGIL (verified target, current account)'
    }
    if (-not $result.BackupCleanupSucceeded) {
        Write-Warning $result.CleanupWarning
    }
    Write-Host ''
    Write-Host 'Local user data (%LOCALAPPDATA%\VERGIL) was intentionally preserved and is NEVER deleted from an elevated process.' -ForegroundColor Yellow
    Write-Host 'To optionally delete your local VERGIL settings, SQLite history, and WebView2 cache, open a STANDARD (non-elevated) Windows PowerShell prompt and run:'
    Write-Host '  Remove-Item -LiteralPath (Join-Path $env:LOCALAPPDATA ''VERGIL'') -Recurse -Force'
    Write-Host 'If "Start VERGIL with Windows" was enabled under another standard user account, disable it inside VERGIL Settings -> General before uninstalling, or verify that the HKCU\...\Run\VERGIL entry points to C:\Program Files\VERGIL\Vergil.Desktop.exe before removing it.'
}
