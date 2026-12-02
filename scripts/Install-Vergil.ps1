<#
.SYNOPSIS
    Safely installs or upgrades VERGIL 0.1.0-alpha (Windows 11 x64, Unsigned Educational Alpha)
    into the fixed trusted Program Files\VERGIL directory with complete SHA-256 integrity verification,
    protected Administrator-owned staging, restrictive NTFS ACL hardening, and automatic rollback.
.DESCRIPTION
    - Resolves Program Files and ProgramData strictly via Win32 SHGetKnownFolderPath (ignores environment overrides).
    - Restricts deployment exclusively to <Program Files>\VERGIL (no configurable install root).
    - Rejects reparse points, junctions, symbolic links, unexpected hard links, and unsafe filesystem objects.
    - Validates the complete release package and every distributed file against SHA256SUMS.txt
      (rejecting missing, unexpected, or modified files).
    - Stages into a protected Administrator-owned directory with restrictive ACLs applied BEFORE copying
      privileged components, verifies staged integrity/ownership/ACLs, swaps atomically, and rolls back on failure.
    - Preserves %LOCALAPPDATA%\VERGIL user data and refuses to interrupt active Windows servicing (sfc/dism).
    - Note: SHA-256 checksums verify integrity against corruption/tampering of the archive contents,
      but do NOT establish cryptographic authenticity for an unsigned release.
#>
[CmdletBinding()]
param(
    [switch]$SkipStartMenuShortcut
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# C# 5-compatible Win32 helper (compatible with both Windows PowerShell 5.1 and PowerShell 7+).
if (-not ('VergilInstallNative' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class VergilInstallNative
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
    private const uint SDDL_REVISION_1              = 1;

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

    // Exact bitmasks synchronized with TrustedPrincipalPolicy.cs and LauncherSecurity.cpp (V-03 / R-011A-04).
    private const uint ForbiddenUnprivilegedWriteMask =
        0x00000002u   // FILE_WRITE_DATA
        | 0x00000004u // FILE_APPEND_DATA
        | 0x00000010u // FILE_WRITE_EA
        | 0x00000040u // FILE_DELETE_CHILD
        | 0x00000100u // FILE_WRITE_ATTRIBUTES
        | 0x00010000u // DELETE
        | 0x00040000u // WRITE_DAC
        | 0x00080000u // WRITE_OWNER
        | 0x40000000u // GENERIC_WRITE
        | 0x10000000u;// GENERIC_ALL

    private const uint ProgramDataForbiddenMask =
        0x00000040u   // FILE_DELETE_CHILD
        | 0x00010000u // DELETE
        | 0x00040000u // WRITE_DAC
        | 0x00080000u // WRITE_OWNER
        | 0x40000000u // GENERIC_WRITE
        | 0x10000000u;// GENERIC_ALL

    private const uint WindowsProgramDataUsersCreateMask = 0x00000116u;

    private const uint DriveRootForbiddenMask =
        0x00000040u   // FILE_DELETE_CHILD
        | 0x00010000u // DELETE
        | 0x00040000u // WRITE_DAC
        | 0x00080000u // WRITE_OWNER
        | 0x40000000u // GENERIC_WRITE
        | 0x10000000u;// GENERIC_ALL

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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorOwner(
        IntPtr pSecurityDescriptor,
        out IntPtr pOwner,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbOwnerDefaulted);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorDacl(
        IntPtr pSecurityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclPresent,
        out IntPtr pDacl,
        [MarshalAs(UnmanagedType.Bool)] out bool lpbDaclDefaulted);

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
        if (string.IsNullOrWhiteSpace(sid))
        {
            return false;
        }
        return string.Equals(sid, BuiltinAdministratorsSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, LocalSystemSid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sid, TrustedInstallerSid, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrySidPointerToString(IntPtr sidPtr)
    {
        if (sidPtr == IntPtr.Zero || !IsValidSid(sidPtr))
        {
            return null;
        }
        IntPtr strPtr = IntPtr.Zero;
        if (!ConvertSidToStringSidW(sidPtr, out strPtr) || strPtr == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(strPtr);
        }
        finally
        {
            LocalFree(strPtr);
        }
    }

    private static bool IsPermittedWindowsAncestorAce(string scope, string sid, uint mask, bool isInheritOnly)
    {
        if (string.Equals(scope, "ApplicationOwned", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(scope, "WindowsProgramFilesRoot", StringComparison.OrdinalIgnoreCase))
        {
            return isInheritOnly && string.Equals(sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(scope, "WindowsProgramDataRoot", StringComparison.OrdinalIgnoreCase))
        {
            if (isInheritOnly && string.Equals(sid, CreatorOwnerSid, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (string.Equals(sid, BuiltinUsersSid, StringComparison.OrdinalIgnoreCase)
                && (mask & ProgramDataForbiddenMask) == 0
                && ((mask & ForbiddenUnprivilegedWriteMask) & ~WindowsProgramDataUsersCreateMask) == 0)
            {
                return true;
            }
            return false;
        }
        if (string.Equals(scope, "WindowsDriveRoot", StringComparison.OrdinalIgnoreCase))
        {
            if (isInheritOnly)
            {
                return true;
            }
            if (string.Equals(sid, AuthenticatedUsersSid, StringComparison.OrdinalIgnoreCase)
                && (mask & DriveRootForbiddenMask) == 0
                && ((mask & ForbiddenUnprivilegedWriteMask) & ~WindowsDriveRootAuthenticatedUsersAppendBit) == 0)
            {
                return true;
            }
            return false;
        }
        return false;
    }

    private static string EvaluateRawDescriptor(IntPtr ownerSidPtr, IntPtr daclPtr, string scope, string pathLabel)
    {
        if (!string.Equals(scope, "ApplicationOwned", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(scope, "WindowsProgramFilesRoot", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(scope, "WindowsProgramDataRoot", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(scope, "WindowsDriveRoot", StringComparison.OrdinalIgnoreCase))
        {
            return "Unknown security descriptor scope '" + scope + "' for '" + pathLabel + "'.";
        }

        string ownerSid = TrySidPointerToString(ownerSidPtr);
        if (string.IsNullOrWhiteSpace(ownerSid))
        {
            return "Security descriptor for '" + pathLabel + "' has no resolvable owner SID.";
        }

        if (!IsTrustedPrincipalSid(ownerSid))
        {
            return "Untrusted owner SID '" + ownerSid + "' on '" + pathLabel + "'. Expected Administrators, SYSTEM, or TrustedInstaller.";
        }

        if (daclPtr == IntPtr.Zero)
        {
            return "Security descriptor for '" + pathLabel + "' has a null or missing DACL.";
        }

        ACL_SIZE_INFORMATION aclInfo = new ACL_SIZE_INFORMATION();
        if (!GetAclInformation(daclPtr, ref aclInfo, (uint)Marshal.SizeOf(typeof(ACL_SIZE_INFORMATION)), AclSizeInformationClass))
        {
            int err = Marshal.GetLastWin32Error();
            return "GetAclInformation failed for '" + pathLabel + "' (Win32 error " + err + ").";
        }

        if (aclInfo.AceCount == 0)
        {
            return "Security descriptor for '" + pathLabel + "' has an empty DACL (0 ACEs).";
        }

        for (uint i = 0; i < aclInfo.AceCount; i++)
        {
            IntPtr acePtr;
            if (!GetAce(daclPtr, i, out acePtr) || acePtr == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return "GetAce(" + i + ") failed for '" + pathLabel + "' (Win32 error " + err + ").";
            }

            ACE_HEADER header = (ACE_HEADER)Marshal.PtrToStructure(acePtr, typeof(ACE_HEADER));
            if (header.AceType == ACCESS_DENIED_ACE_TYPE
                || header.AceType == SYSTEM_AUDIT_ACE_TYPE
                || header.AceType == SYSTEM_ALARM_ACE_TYPE)
            {
                continue;
            }

            if (header.AceType != ACCESS_ALLOWED_ACE_TYPE)
            {
                return "Unsupported or ambiguous allow ACE type (0x" + header.AceType.ToString("X2") + ") rejected on '" + pathLabel + "'.";
            }

            uint mask = unchecked((uint)Marshal.ReadInt32(acePtr, 4));
            IntPtr sidPtr = new IntPtr(acePtr.ToInt64() + 8);
            string aceSid = TrySidPointerToString(sidPtr);
            if (string.IsNullOrWhiteSpace(aceSid))
            {
                return "Unresolvable principal SID in allow ACE on '" + pathLabel + "'.";
            }

            if (IsTrustedPrincipalSid(aceSid))
            {
                continue;
            }

            if ((mask & ForbiddenUnprivilegedWriteMask) == 0)
            {
                continue;
            }

            bool isInheritOnly = (header.AceFlags & INHERIT_ONLY_ACE) != 0;
            if (IsPermittedWindowsAncestorAce(scope, aceSid, mask, isInheritOnly))
            {
                continue;
            }

            return "Untrusted principal '" + aceSid + "' has forbidden rights 0x" + mask.ToString("X8") + " on '" + pathLabel + "' (scope=" + scope + ").";
        }

        return null;
    }

    public static string EvaluateSddlSecurityDescriptor(string sddl, string scope, string pathLabel)
    {
        if (string.IsNullOrWhiteSpace(sddl))
        {
            return "SDDL is empty for '" + pathLabel + "'.";
        }

        IntPtr sd = IntPtr.Zero;
        try
        {
            uint sdSize;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out sd, out sdSize) || sd == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return "ConvertStringSecurityDescriptorToSecurityDescriptorW failed for '" + pathLabel + "' (Win32 error " + err + ").";
            }

            IntPtr ownerSidPtr;
            bool ownerDefaulted;
            if (!GetSecurityDescriptorOwner(sd, out ownerSidPtr, out ownerDefaulted))
            {
                int err = Marshal.GetLastWin32Error();
                return "GetSecurityDescriptorOwner failed for '" + pathLabel + "' (Win32 error " + err + ").";
            }

            bool daclPresent;
            IntPtr daclPtr;
            bool daclDefaulted;
            if (!GetSecurityDescriptorDacl(sd, out daclPresent, out daclPtr, out daclDefaulted))
            {
                int err = Marshal.GetLastWin32Error();
                return "GetSecurityDescriptorDacl failed for '" + pathLabel + "' (Win32 error " + err + ").";
            }

            return EvaluateRawDescriptor(ownerSidPtr, daclPresent ? daclPtr : IntPtr.Zero, scope, pathLabel);
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    public static void AssertStrictAclAndOwnership(string path, bool expectDirectory, string scope)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("Filesystem path cannot be empty.");
        }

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

            IntPtr ownerSidPtr;
            IntPtr groupSidPtr;
            IntPtr daclPtr;
            IntPtr saclPtr;
            IntPtr sd = IntPtr.Zero;
            uint status = GetSecurityInfo(
                handle,
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                out ownerSidPtr,
                out groupSidPtr,
                out daclPtr,
                out saclPtr,
                out sd);

            if (status != 0 || sd == IntPtr.Zero)
            {
                if (sd != IntPtr.Zero)
                {
                    LocalFree(sd);
                }
                throw new Win32Exception((int)status, "GetSecurityInfo failed for '" + path + "' (Win32 error " + status + ").");
            }

            try
            {
                string failure = EvaluateRawDescriptor(ownerSidPtr, daclPtr, scope, path);
                if (failure != null)
                {
                    throw new InvalidOperationException(failure);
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

function Test-VergilIsAdministrator {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-VergilFixedSystemPaths {
    $programFiles = [VergilInstallNative]::GetKnownFolderPath([VergilInstallNative]::FolderIdProgramFiles).TrimEnd('\')
    $programData  = [VergilInstallNative]::GetKnownFolderPath([VergilInstallNative]::FolderIdProgramData).TrimEnd('\')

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
        ElevatedDir       = (Join-Path $installDir 'Elevated')
        StartMenuPrograms = $startMenuPrograms
        ShortcutPath      = (Join-Path $startMenuPrograms 'VERGIL.lnk')
    }
}

function Assert-VergilNoReparseInChain {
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
            [VergilInstallNative]::AssertSafeFilesystemObject($current, $expectDir)
        }
    }
}

function Assert-VergilSafeSubtree {
    param([Parameter(Mandatory = $true)][string]$RootDir)

    Assert-VergilNoReparseInChain -Path $RootDir -ExpectLeafDirectory $true

    $stack = New-Object System.Collections.Stack
    $stack.Push([System.IO.Path]::GetFullPath($RootDir))

    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        $entries = [System.IO.Directory]::GetFileSystemEntries($dir)
        foreach ($entry in $entries) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            if (($attrs -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Reparse point, junction, or symbolic link rejected inside '$RootDir': '$entry'."
            }
            $isDir = ($attrs -band [System.IO.FileAttributes]::Directory) -ne 0
            [VergilInstallNative]::AssertSafeFilesystemObject($entry, $isDir)
            if ($isDir) {
                $stack.Push($entry)
            }
        }
    }
}

function Assert-VergilTargetBoundary {
    param(
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$CandidatePath
    )

    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $expected = Join-Path $pfFull 'VERGIL'
    $candidateFull = [System.IO.Path]::GetFullPath($CandidatePath).TrimEnd('\')

    if (-not [string]::Equals($candidateFull, $expected, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing operation outside fixed VERGIL directory '$expected' (got '$candidateFull')."
    }
}

function Read-VergilManifest {
    param([Parameter(Mandatory = $true)][string]$ManifestPath)

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "Required SHA-256 manifest not found: '$ManifestPath'."
    }
    [VergilInstallNative]::AssertSafeFilesystemObject($ManifestPath, $false)

    $lines = Get-Content -LiteralPath $ManifestPath -Encoding UTF8
    if ($null -eq $lines -or @($lines).Count -eq 0) {
        throw "SHA-256 manifest '$ManifestPath' is empty."
    }

    $entries = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)

    foreach ($rawLine in $lines) {
        $line = [string]$rawLine
        if ([string]::IsNullOrWhiteSpace($line)) {
            continue
        }
        $trimmed = $line.Trim()
        if ($trimmed.StartsWith('#')) {
            continue
        }
        if ($trimmed -notmatch '^([0-9a-fA-F]{64})\s{2}(.+)$') {
            throw "Malformed line in SHA256SUMS.txt: '$trimmed'."
        }

        $hash = $Matches[1].ToLowerInvariant()
        $relPath = $Matches[2].Replace('/', '\').Trim()

        if ([string]::IsNullOrWhiteSpace($relPath) `
            -or [System.IO.Path]::IsPathRooted($relPath) `
            -or $relPath.StartsWith('\') `
            -or $relPath.Contains(':') `
            -or ($relPath.Split('\') -contains '..') `
            -or ($relPath.Split('\') -contains '.') `
            -or [string]::Equals($relPath, 'SHA256SUMS.txt', [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Unsafe relative path in SHA256SUMS.txt rejected: '$relPath'."
        }

        if ($entries.ContainsKey($relPath)) {
            throw "Duplicate path entry in SHA256SUMS.txt rejected: '$relPath'."
        }

        $entries.Add($relPath, $hash)
    }

    if ($entries.Count -eq 0) {
        throw "No valid file entries found in SHA256SUMS.txt."
    }

    return $entries
}

function Test-VergilReleasePackageIntegrity {
    param([Parameter(Mandatory = $true)][string]$PackageRoot)

    $pkgFull = [System.IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
    Assert-VergilSafeSubtree -RootDir $pkgFull

    $manifestPath = Join-Path $pkgFull 'SHA256SUMS.txt'
    $manifest = Read-VergilManifest -ManifestPath $manifestPath

    $requiredFiles = @(
        'Desktop\Vergil.Desktop.exe',
        'Desktop\wwwroot\index.html',
        'Elevated\Vergil.Launcher.exe',
        'Elevated\Vergil.Elevated.exe',
        'Elevated\Vergil.Elevated.runtimeconfig.json',
        'Install-Vergil.ps1',
        'Uninstall-Vergil.ps1',
        'THIRD_PARTY_NOTICES.md',
        'RELEASE_NOTES.md'
    )
    foreach ($req in $requiredFiles) {
        if (-not $manifest.ContainsKey($req)) {
            throw "Release manifest is incomplete: missing required entry '$req'."
        }
    }

    # Enumerate ALL files actually present in the release directory (excluding SHA256SUMS.txt).
    $actualFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $prefixLen = $pkgFull.Length + 1

    $stack = New-Object System.Collections.Stack
    $stack.Push($pkgFull)
    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            if (($attrs -band [System.IO.FileAttributes]::Directory) -ne 0) {
                $stack.Push($entry)
            } else {
                $rel = $entry.Substring($prefixLen)
                if (-not [string]::Equals($rel, 'SHA256SUMS.txt', [System.StringComparison]::OrdinalIgnoreCase)) {
                    [void]$actualFiles.Add($rel)
                }
            }
        }
    }

    # 1. Reject unexpected files not listed in SHA256SUMS.txt.
    foreach ($actual in $actualFiles) {
        if (-not $manifest.ContainsKey($actual)) {
            throw "Unexpected payload file not present in SHA256SUMS.txt rejected: '$actual'."
        }
    }

    # 2. Reject missing files and verify SHA-256 of EVERY manifest entry.
    foreach ($kv in $manifest.GetEnumerator()) {
        $rel = $kv.Key
        $expectedHash = $kv.Value
        $fullFile = Join-Path $pkgFull $rel

        if (-not $actualFiles.Contains($rel) -or -not (Test-Path -LiteralPath $fullFile -PathType Leaf)) {
            throw "Missing release payload file declared in SHA256SUMS.txt: '$rel'."
        }

        [VergilInstallNative]::AssertSafeFilesystemObject($fullFile, $false)
        $actualHash = (Get-FileHash -LiteralPath $fullFile -Algorithm SHA256).Hash.ToLowerInvariant()
        if (-not [string]::Equals($actualHash, $expectedHash, [System.StringComparison]::Ordinal)) {
            throw "SHA-256 integrity mismatch for '$rel' (expected $expectedHash, got $actualHash)."
        }
    }

    return $manifest
}

function Set-VergilProtectedDirectoryAcl {
    param([Parameter(Mandatory = $true)][string]$DirPath)

    [VergilInstallNative]::AssertSafeFilesystemObject($DirPath, $true)

    $adminSid  = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)
    $systemSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::LocalSystemSid, $null)
    $usersSid  = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)

    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetOwner($adminSid)
    $acl.SetAccessRuleProtection($true, $false)

    $inherit = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $prop    = [System.Security.AccessControl.PropagationFlags]::None
    $allow   = [System.Security.AccessControl.AccessControlType]::Allow

    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($adminSid,  [System.Security.AccessControl.FileSystemRights]::FullControl,    $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($systemSid, [System.Security.AccessControl.FileSystemRights]::FullControl,    $inherit, $prop, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usersSid,  [System.Security.AccessControl.FileSystemRights]::ReadAndExecute, $inherit, $prop, $allow)))

    Set-Acl -LiteralPath $DirPath -AclObject $acl
}

function Reset-VergilChildAclsToCleanInheritance {
    param([Parameter(Mandatory = $true)][string]$RootDir)

    $adminSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null)

    $stack = New-Object System.Collections.Stack
    $stack.Push([System.IO.Path]::GetFullPath($RootDir))

    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            $isDir = ($attrs -band [System.IO.FileAttributes]::Directory) -ne 0
            [VergilInstallNative]::AssertSafeFilesystemObject($entry, $isDir)

            # Build a clean Security object with ZERO explicit ACEs and inheritance enabled,
            # so any unintended explicit write/delete/ACL rules are completely stripped.
            if ($isDir) {
                $cleanAcl = New-Object System.Security.AccessControl.DirectorySecurity
            } else {
                $cleanAcl = New-Object System.Security.AccessControl.FileSecurity
            }
            $cleanAcl.SetOwner($adminSid)
            $cleanAcl.SetAccessRuleProtection($false, $false)
            Set-Acl -LiteralPath $entry -AclObject $cleanAcl

            if ($isDir) {
                $stack.Push($entry)
            }
        }
    }
}

function Test-VergilStrictAclAndOwnership {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][bool]$IsDirectory,
        [ValidateSet('ApplicationOwned', 'WindowsProgramFilesRoot', 'WindowsProgramDataRoot', 'WindowsDriveRoot')]
        [string]$Scope = 'ApplicationOwned'
    )

    # Raw handle-bound Win32 security descriptor inspection (GetSecurityInfo + GetAclInformation + GetAce),
    # enforcing exact policy equivalence with TrustedPrincipalPolicy.cs and LauncherSecurity.cpp (R-011A-04).
    [VergilInstallNative]::AssertStrictAclAndOwnership($Path, $IsDirectory, $Scope)
}

function Assert-VergilSubtreeAclAndOwnership {
    param([Parameter(Mandatory = $true)][string]$RootDir)

    Test-VergilStrictAclAndOwnership -Path $RootDir -IsDirectory $true

    $stack = New-Object System.Collections.Stack
    $stack.Push([System.IO.Path]::GetFullPath($RootDir))

    while ($stack.Count -gt 0) {
        $dir = [string]$stack.Pop()
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($dir)) {
            $attrs = [System.IO.File]::GetAttributes($entry)
            $isDir = ($attrs -band [System.IO.FileAttributes]::Directory) -ne 0
            Test-VergilStrictAclAndOwnership -Path $entry -IsDirectory $isDir
            if ($isDir) {
                $stack.Push($entry)
            }
        }
    }
}

function Copy-VergilFileSafely {
    param(
        [Parameter(Mandatory = $true)][string]$SourceFile,
        [Parameter(Mandatory = $true)][string]$DestFile
    )

    [VergilInstallNative]::AssertSafeFilesystemObject($SourceFile, $false)
    $destDir = [System.IO.Path]::GetDirectoryName($DestFile)
    if (-not (Test-Path -LiteralPath $destDir)) {
        [void][System.IO.Directory]::CreateDirectory($destDir)
    }
    Assert-VergilNoReparseInChain -Path $destDir -ExpectLeafDirectory $true
    [System.IO.File]::Copy($SourceFile, $DestFile, $true)
    [VergilInstallNative]::AssertSafeFilesystemObject($DestFile, $false)
}

function Invoke-VergilStagedInstall {
    param(
        [Parameter(Mandatory = $true)][string]$PackageRoot,
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [switch]$SkipShortcut,
        [switch]$SkipAclHardeningForUnprivilegedTest,
        [scriptblock]$BeforeSwapHook,
        [scriptblock]$AfterSwapBeforeCleanupHook
    )

    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $targetDir = Join-Path $pfFull 'VERGIL'
    Assert-VergilTargetBoundary -ProgramFilesDir $pfFull -CandidatePath $targetDir
    Assert-VergilNoReparseInChain -Path $pfFull -ExpectLeafDirectory $true

    # 1. Validate complete release package and SHA-256 manifest before modifying anything.
    $manifest = Test-VergilReleasePackageIntegrity -PackageRoot $PackageRoot

    # 2. If an existing VERGIL installation is present, verify it is safe before replacing it.
    $hadPrevious = Test-Path -LiteralPath $targetDir
    if ($hadPrevious) {
        Assert-VergilSafeSubtree -RootDir $targetDir
        if (-not $SkipAclHardeningForUnprivilegedTest) {
            Assert-VergilSubtreeAclAndOwnership -RootDir $targetDir
        }
    }

    $nonce = [Guid]::NewGuid().ToString('N')
    $stageDir = Join-Path $pfFull ("VERGIL.stage.$nonce")
    $backupDir = Join-Path $pfFull ("VERGIL.backup.$nonce")
    $pkgFull = [System.IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
    $swappedToBackup = $false
    $swappedToTarget = $false

    try {
        # 3. Create protected staging directory and apply restrictive ACLs BEFORE copying any files.
        [void][System.IO.Directory]::CreateDirectory($stageDir)
        $stageElevated = Join-Path $stageDir 'Elevated'
        [void][System.IO.Directory]::CreateDirectory($stageElevated)

        if (-not $SkipAclHardeningForUnprivilegedTest) {
            Set-VergilProtectedDirectoryAcl -DirPath $stageDir
            Set-VergilProtectedDirectoryAcl -DirPath $stageElevated
        }

        # 4. Copy ONLY manifest-validated payload files into the protected staging directory.
        $deployedCheckMap = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)

        foreach ($kv in $manifest.GetEnumerator()) {
            $rel = $kv.Key
            $expectedHash = $kv.Value
            $srcPath = Join-Path $pkgFull $rel
            $destPath = $null

            if ($rel.StartsWith('Desktop\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $destPath = Join-Path $stageDir ($rel.Substring('Desktop\'.Length))
            } elseif ($rel.StartsWith('Elevated\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $destPath = Join-Path $stageDir $rel
            } elseif (@('THIRD_PARTY_NOTICES.md', 'RELEASE_NOTES.md', 'Uninstall-Vergil.ps1') -contains $rel) {
                $destPath = Join-Path $stageDir $rel
            } else {
                # Install-Vergil.ps1 is verified in manifest, not deployed into Program Files\VERGIL.
                continue
            }

            Copy-VergilFileSafely -SourceFile $srcPath -DestFile $destPath
            $deployedCheckMap.Add($destPath, $expectedHash)
        }

        # Copy SHA256SUMS.txt for reference alongside deployed files.
        Copy-VergilFileSafely -SourceFile (Join-Path $pkgFull 'SHA256SUMS.txt') -DestFile (Join-Path $stageDir 'SHA256SUMS.txt')

        # 5. Strip any unintended explicit child ACEs, enforce trusted ownership, and verify EVERY staged file.
        if (-not $SkipAclHardeningForUnprivilegedTest) {
            Reset-VergilChildAclsToCleanInheritance -RootDir $stageDir
            Set-VergilProtectedDirectoryAcl -DirPath $stageDir
            Set-VergilProtectedDirectoryAcl -DirPath $stageElevated
            Assert-VergilSubtreeAclAndOwnership -RootDir $stageDir
        } else {
            Assert-VergilSafeSubtree -RootDir $stageDir
        }

        # Re-verify SHA-256 of EVERY staged file before touching the existing installation.
        foreach ($kv in $deployedCheckMap.GetEnumerator()) {
            $stagedFile = $kv.Key
            $expectedHash = $kv.Value
            [VergilInstallNative]::AssertSafeFilesystemObject($stagedFile, $false)
            $stagedHash = (Get-FileHash -LiteralPath $stagedFile -Algorithm SHA256).Hash.ToLowerInvariant()
            if (-not [string]::Equals($stagedHash, $expectedHash, [System.StringComparison]::Ordinal)) {
                throw "Staged integrity verification failed for '$stagedFile'."
            }
        }

        if ($null -ne $BeforeSwapHook) {
            & $BeforeSwapHook $stageDir $targetDir
        }

        # 6. Atomic replacement preserving previous working installation until swap succeeds.
        if ($hadPrevious) {
            [System.IO.Directory]::Move($targetDir, $backupDir)
            $swappedToBackup = $true
        }

        [System.IO.Directory]::Move($stageDir, $targetDir)
        $swappedToTarget = $true

        if ($null -ne $AfterSwapBeforeCleanupHook) {
            & $AfterSwapBeforeCleanupHook $targetDir $backupDir
        }

        # 7. Final post-swap ownership & ACL check on live installation directory.
        if (-not $SkipAclHardeningForUnprivilegedTest) {
            Assert-VergilSubtreeAclAndOwnership -RootDir $targetDir
        }

        # 8. Create Start Menu shortcut launching Vergil.Desktop.exe as standard user.
        if (-not $SkipShortcut) {
            Assert-VergilNoReparseInChain -Path $StartMenuProgramsDir -ExpectLeafDirectory $true
            $shortcutPath = Join-Path $StartMenuProgramsDir 'VERGIL.lnk'
            if (Test-Path -LiteralPath $shortcutPath) {
                [VergilInstallNative]::AssertSafeFilesystemObject($shortcutPath, $false)
            }
            $wsh = New-Object -ComObject WScript.Shell
            $sc = $wsh.CreateShortcut($shortcutPath)
            $sc.TargetPath = Join-Path $targetDir 'Vergil.Desktop.exe'
            $sc.WorkingDirectory = $targetDir
            $sc.IconLocation = (Join-Path $targetDir 'Assets\vergil.ico') + ',0'
            $sc.Description = 'VERGIL — Hardware Monitoring & System Management (0.1.0-alpha)'
            $sc.Save()
        }

        # 9. Remove backup only AFTER replacement and verification succeed.
        if ($swappedToBackup -and (Test-Path -LiteralPath $backupDir)) {
            Remove-Item -LiteralPath $backupDir -Recurse -Force
        }

        return New-Object PSObject -Property @{
            TargetDir     = $targetDir
            ElevatedDir   = (Join-Path $targetDir 'Elevated')
            DeployedFiles = $deployedCheckMap.Count
            Upgraded      = $hadPrevious
        }
    }
    catch {
        $installError = $_

        # Automatic rollback: preserve/restore previous working installation on ANY failure.
        try {
            if ($swappedToTarget -and (Test-Path -LiteralPath $targetDir)) {
                Remove-Item -LiteralPath $targetDir -Recurse -Force -ErrorAction SilentlyContinue
            }
            if ($swappedToBackup -and (Test-Path -LiteralPath $backupDir) -and (-not (Test-Path -LiteralPath $targetDir))) {
                [System.IO.Directory]::Move($backupDir, $targetDir)
            }
            if (Test-Path -LiteralPath $stageDir) {
                Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
        catch {
            throw "Installation failed ($($installError.Exception.Message)) and rollback encountered an error: $($_.Exception.Message)"
        }

        $rollbackNote = if ($swappedToBackup) { ' Previous working VERGIL installation was restored.' } else { ' No existing installation was modified.' }
        throw "Installation failed: $($installError.Exception.Message)$rollbackNote"
    }
}

# Main execution entry point (skipped when dot-sourced for isolated verification tests).
if ($MyInvocation.InvocationName -ne '.') {
    if (-not (Test-VergilIsAdministrator)) {
        throw 'Install-Vergil.ps1 must be run from an elevated PowerShell prompt to deploy into Program Files and enforce restrictive NTFS ACLs.'
    }

    # Never interrupt active Windows servicing operations.
    $activeServicing = Get-Process -Name 'sfc', 'dism' -ErrorAction SilentlyContinue
    if ($activeServicing) {
        throw 'Active Windows servicing process (sfc.exe or dism.exe) detected. Wait for servicing to finish before installing or upgrading VERGIL.'
    }

    # Refuse to overwrite while VERGIL is actively running.
    $runningVergil = Get-Process -Name 'Vergil.Desktop', 'Vergil.Launcher', 'Vergil.Elevated' -ErrorAction SilentlyContinue
    if ($runningVergil) {
        throw 'VERGIL is currently running. Close VERGIL (using "Exit VERGIL" from the system tray if minimized) and re-run Install-Vergil.ps1.'
    }

    $paths = Get-VergilFixedSystemPaths
    Write-Host "Validating release package integrity and installing VERGIL 0.1.0-alpha (unsigned) to: $($paths.InstallDir)" -ForegroundColor Cyan

    $result = Invoke-VergilStagedInstall `
        -PackageRoot $PSScriptRoot `
        -ProgramFilesDir $paths.ProgramFiles `
        -StartMenuProgramsDir $paths.StartMenuPrograms `
        -SkipShortcut:$SkipStartMenuShortcut

    Write-Host ''
    Write-Host 'VERGIL 0.1.0-alpha installed and verified successfully.' -ForegroundColor Green
    Write-Host "  Desktop  : $(Join-Path $result.TargetDir 'Vergil.Desktop.exe') (always runs as standard user)"
    Write-Host "  Elevated : $($result.ElevatedDir) (restrictive Program Files ACLs & ownership verified)"
    Write-Host "  Files    : $($result.DeployedFiles) manifest-verified payload files deployed"
    Write-Host '  Data     : %LOCALAPPDATA%\VERGIL preserved untouched'
    Write-Host '  Startup  : Not registered automatically (opt-in inside Settings -> General)'
    Write-Host '  Notice   : This is an UNSIGNED educational alpha release. SHA-256 checksums verify integrity only, not cryptographic authenticity.'
    Write-Host '  Next     : Close this elevated prompt and launch VERGIL from the Start Menu as a standard user.'
}
