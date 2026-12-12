<#
.SYNOPSIS
    Safely installs, upgrades, or recovers VERGIL 0.1.0-alpha (Windows 11 x64, Unsigned Educational Alpha)
    into the fixed trusted Program Files\VERGIL directory with complete SHA-256 integrity verification,
    persistent installation ownership inventory, shared deployment transaction locking, durable recovery,
    restrictive NTFS ACL hardening, and verified rollback.
.DESCRIPTION
    - Resolves Program Files and ProgramData strictly via Win32 SHGetKnownFolderPath (ignores environment overrides).
    - Restricts deployment exclusively to <Program Files>\VERGIL (no configurable install root).
    - Rejects reparse points, junctions, symbolic links, unexpected hard links, and unsafe filesystem objects.
    - Serializes installation, upgrade, recovery, and uninstallation via an exclusive lock under
      <ProgramData>\VERGIL\deployment\deployment.lock with a durable journal at transaction.json.
    - Establishes persistent installation identity & file inventory (vergil-install-inventory.json) bound
      to the canonical installation directory and protected by 011A trusted-owner and ACL policy.
    - Refuses to overwrite unrelated protected directories, directories with unexpected files, directories
      with missing/invalid installation inventory (unless explicit -AllowLegacyMigration passes strict
      SHA256SUMS.txt verification), or unrelated same-name Start Menu shortcuts.
    - Preserves a verified previous installation until replacement is verified and committed, verifies
      restoration before reporting rollback success, and separates committed success from backup-cleanup failure.
    - Preserves %LOCALAPPDATA%\VERGIL user data and refuses to interrupt running VERGIL or Windows servicing.
#>
[CmdletBinding()]
param(
    [switch]$SkipStartMenuShortcut,
    [switch]$AllowLegacyMigration,
    [switch]$RecoverOnly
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

    // Serialize the shell plan before journaling without creating an unjournaled .lnk.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(IntPtr path, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription(IntPtr text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory(IntPtr path, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments(IntPtr text, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation(IntPtr path, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistStream
    {
        void GetClassID(out Guid clsid);
        [PreserveSig] int IsDirty();
        void Load(System.Runtime.InteropServices.ComTypes.IStream stream);
        void Save(System.Runtime.InteropServices.ComTypes.IStream stream, [MarshalAs(UnmanagedType.Bool)] bool clearDirty);
        void GetSizeMax(out long size);
    }

    [DllImport("ole32.dll", PreserveSig = false)]
    private static extern void CreateStreamOnHGlobal(IntPtr memory, [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease,
        out System.Runtime.InteropServices.ComTypes.IStream stream);

    public static byte[] CreateShortcutBytes(string exe, string directory, string icon, string description)
    {
        Guid shellLinkClass = new Guid("00021401-0000-0000-C000-000000000046");
        IShellLinkW link = (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(shellLinkClass));
        System.Runtime.InteropServices.ComTypes.IStream stream = null;
        try
        {
            link.SetPath(exe);
            link.SetWorkingDirectory(directory);
            link.SetIconLocation(icon, 0);
            link.SetDescription(description);
            CreateStreamOnHGlobal(IntPtr.Zero, true, out stream);
            ((IPersistStream)link).Save(stream, true);
            System.Runtime.InteropServices.ComTypes.STATSTG stat;
            stream.Stat(out stat, 1);
            byte[] bytes = new byte[checked((int)stat.cbSize)];
            stream.Seek(0, 0, IntPtr.Zero);
            stream.Read(bytes, bytes.Length, IntPtr.Zero);
            return bytes;
        }
        finally
        {
            if (stream != null) Marshal.ReleaseComObject(stream);
            Marshal.ReleaseComObject(link);
        }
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
            if (!isDir && info.NumberOfLinks != 1)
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
            if (!isDir && info.NumberOfLinks != 1)
            {
                throw new InvalidOperationException("Unexpected hard-linked file rejected (links=" + info.NumberOfLinks + "): '" + path + "'.");
            }
        }
    }
}
"@
}

$script:VergilInventoryFileName = 'vergil-install-inventory.json'
$script:VergilProductId = 'VERGIL-WIN-X64'
$script:VergilTransactionFileName = 'transaction.json'
$script:VergilLockFileName = 'deployment.lock'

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
    $deploymentStateDir = Join-Path (Join-Path $programData 'VERGIL') 'deployment'

    return New-Object PSObject -Property @{
        ProgramFiles       = $programFiles
        ProgramData        = $programData
        InstallDir         = $installDir
        ElevatedDir        = (Join-Path $installDir 'Elevated')
        StartMenuPrograms  = $startMenuPrograms
        ShortcutPath       = (Join-Path $startMenuPrograms 'VERGIL.lnk')
        DeploymentStateDir = $deploymentStateDir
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
        throw 'No valid file entries found in SHA256SUMS.txt.'
    }

    return $entries
}

function Read-VergilPackageProvenance {
    param([string]$Root, $Manifest)
    $prov = Get-Content -LiteralPath (Join-Path $Root 'RELEASE_PROVENANCE.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if (($prov.schemaVersion -isnot [int] -and $prov.schemaVersion -isnot [long]) -or $prov.schemaVersion -ne 1 -or $prov.product -cne 'VERGIL' -or
        $prov.version -isnot [string] -or $prov.version.Length -gt 64 -or
        $prov.version -cnotmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-(?:0|[1-9]\d*|\d*[A-Za-z-][A-Za-z0-9-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][A-Za-z0-9-]*))*)?$' -or
        $prov.gitCommit -isnot [string] -or $prov.gitCommit -notmatch '^[a-f0-9]{40}$' -or
        $prov.gitTreeClean -isnot [bool] -or !$prov.gitTreeClean -or $prov.signed -isnot [bool] -or $prov.signed -or
        [string]::IsNullOrWhiteSpace($prov.gitBranch) -or $prov.targetRuntime -cne 'win-x64' -or
        $prov.frontendDependencyRestoration -cne 'npm ci' -or $prov.frontendLockfileSha256 -notmatch '^[a-f0-9]{64}$') {
        throw 'Invalid VERGIL release provenance.'
    }
    if (!$prov.builtUtc) { throw 'Missing provenance build date.' }
    $null = [datetimeoffset]$prov.builtUtc
    foreach ($tool in @('dotnetSdk','node','npm','msbuild','git','powershell','os')) {
        if ([string]::IsNullOrWhiteSpace($prov.toolchains.$tool)) { throw "Missing toolchain provenance for $tool." }
    }
    foreach ($group in @('nugetDirect','frontendProduction')) {
        if (@($prov.dependencies.$group.PSObject.Properties).Count -eq 0) { throw "Missing $group dependency provenance." }
    }
    foreach ($path in @('Desktop\Vergil.Desktop.exe','Desktop\Vergil.Desktop.dll','Desktop\wwwroot\index.html',
                        'Elevated\Vergil.Launcher.exe','Elevated\Vergil.Elevated.exe','Elevated\Vergil.Elevated.dll')) {
        if (!$prov.components.PSObject.Properties[$path]) { throw "Missing component provenance for $path." }
    }
    foreach ($component in $prov.components.PSObject.Properties) {
        if (!$Manifest.ContainsKey($component.Name) -or $component.Value -isnot [string] -or $component.Value -ne $Manifest[$component.Name]) {
            throw "Component hash disagrees with manifest for $($component.Name)."
        }
    }
    $html = Get-Content -LiteralPath (Join-Path $Root 'Desktop\wwwroot\index.html') -Raw -Encoding UTF8
    $assets = [regex]::Matches($html, '(?i)\b(?:src|href)=["''](?:\./|/)?(assets/[^"'']+)["'']')
    if (!($assets | Where-Object { $_.Groups[1].Value -match '\.js$' })) { throw 'Missing frontend script entry point.' }
    foreach ($match in $assets) {
        $asset = 'Desktop\wwwroot\' + $match.Groups[1].Value.Replace('/','\')
        if (!$Manifest.ContainsKey($asset)) { throw "Missing frontend asset $asset." }
    }
    foreach ($hostName in @('Desktop','Elevated')) {
        $base = Join-Path $Root $hostName
        $config = Get-Content -LiteralPath (Join-Path $base "Vergil.$hostName.runtimeconfig.json") -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($config.runtimeOptions.tfm -ne 'net10.0' -or 'Microsoft.NETCore.App' -notin $config.runtimeOptions.includedFrameworks.name) { throw "Invalid self-contained $hostName runtime configuration." }
        $deps = Get-Content -LiteralPath (Join-Path $base "Vergil.$hostName.deps.json") -Raw -Encoding UTF8 | ConvertFrom-Json
        $target = $deps.targets.($deps.runtimeTarget.name)
        if ($deps.runtimeTarget.name -cne '.NETCoreApp,Version=v10.0/win-x64' -or
            !$target.PSObject.Properties["Vergil.$hostName/$($prov.version)"]) { throw "Dependency metadata disagrees with $hostName release identity." }
        foreach ($library in $target.PSObject.Properties) {
            foreach ($kind in @('runtime','native')) {
                $assets = $library.Value.PSObject.Properties[$kind]
                if (!$assets) { continue }
                foreach ($asset in $assets.Value.PSObject.Properties) {
                    $relative = "$hostName\$([IO.Path]::GetFileName($asset.Name))"
                    if (!$Manifest.ContainsKey($relative)) { throw "Missing published dependency $relative." }
                }
            }
        }
        foreach ($dll in @("Vergil.$hostName.dll",'Vergil.Core.dll') + @('Vergil.Infrastructure.dll' | Where-Object { $hostName -eq 'Desktop' })) {
            $info = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $base $dll))
            if ($info.ProductVersion -cne "$($prov.version)+$($prov.gitCommit)") { throw "Assembly provenance mismatch for $hostName\$dll." }
        }
    }
    return $prov
}

function Test-VergilReleasePackageIntegrity {
    param([Parameter(Mandatory = $true)][string]$PackageRoot, [ref]$VerifiedProvenance)

    $pkgFull = [System.IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
    Assert-VergilSafeSubtree -RootDir $pkgFull
    $manifestPath = Join-Path $pkgFull 'SHA256SUMS.txt'
    $manifest = Read-VergilManifest -ManifestPath $manifestPath

    $requiredFiles = @('Desktop\wwwroot\index.html','Desktop\Assets\vergil.ico','Desktop\Vergil.Infrastructure.dll',
        'Desktop\Microsoft.Web.WebView2.Wpf.dll','Desktop\Microsoft.Web.WebView2.Core.dll','Desktop\WebView2Loader.dll',
        'Desktop\PresentationFramework.dll','Desktop\e_sqlite3.dll','Elevated\Vergil.Launcher.exe',
        'Install-Vergil.ps1','Uninstall-Vergil.ps1','THIRD_PARTY_NOTICES.md','RELEASE_NOTES.md','RELEASE_PROVENANCE.json')
    foreach ($hostName in @('Desktop','Elevated')) {
        foreach ($leaf in @("Vergil.$hostName.exe","Vergil.$hostName.dll","Vergil.$hostName.runtimeconfig.json",
                "Vergil.$hostName.deps.json",'Vergil.Core.dll','hostfxr.dll','hostpolicy.dll','coreclr.dll','clrjit.dll','System.Private.CoreLib.dll')) {
            $requiredFiles += "$hostName\$leaf"
        }
    }
    foreach ($req in $requiredFiles) {
        if (-not $manifest.ContainsKey($req)) {
            throw "Release manifest is incomplete: missing required entry '$req'."
        }
    }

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

    foreach ($actual in $actualFiles) {
        if (-not $manifest.ContainsKey($actual)) {
            throw "Unexpected payload file not present in SHA256SUMS.txt rejected: '$actual'."
        }
    }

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

    $provenance = Read-VergilPackageProvenance $pkgFull $manifest
    if ($VerifiedProvenance) { $VerifiedProvenance.Value = $provenance }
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

function Set-VergilAdminOnlyDirectoryAcl {
    param([Parameter(Mandatory = $true)][string]$DirPath)

    [VergilInstallNative]::AssertSafeFilesystemObject($DirPath, $true)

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

function Write-VergilAtomicJsonFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$Object
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $parentDir = [System.IO.Path]::GetDirectoryName($fullPath)
    if (-not (Test-Path -LiteralPath $parentDir)) {
        [void][System.IO.Directory]::CreateDirectory($parentDir)
    }
    Assert-VergilNoReparseInChain -Path $parentDir -ExpectLeafDirectory $true
    if (Test-Path -LiteralPath $fullPath) {
        [VergilInstallNative]::AssertSafeFilesystemObject($fullPath, $false)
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
                [VergilInstallNative]::AssertSafeFilesystemObject($tmpPath, $false)
                [VergilInstallNative]::AssertSafeFilesystemObject($fullPath, $false)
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

function New-VergilInstallInventory {
    param(
        [Parameter(Mandatory = $true)][string]$BoundInstallRoot,
        [Parameter(Mandatory = $true)][string]$Version,
        [AllowNull()][string]$GitCommit,
        [Parameter(Mandatory = $true)]$RelativeFileHashes
    )

    $sortedFiles = [ordered]@{}
    foreach ($rel in ($RelativeFileHashes.Keys | Sort-Object { $_.ToLowerInvariant() })) {
        $sortedFiles[$rel] = [string]$RelativeFileHashes[$rel]
    }

    $inventory = [ordered]@{
        schemaVersion = 1
        productId     = $script:VergilProductId
        version       = $Version
        gitCommit     = $GitCommit
        installRoot   = [System.IO.Path]::GetFullPath($BoundInstallRoot).TrimEnd('\')
        installedUtc  = [DateTime]::UtcNow.ToString('o')
        files         = $sortedFiles
    }

    return $inventory
}

function Test-VergilSafeRelativePath {
    param([string]$RelPath)

    if ([string]::IsNullOrWhiteSpace($RelPath)) { return $false }
    $normalized = $RelPath.Replace('/', '\').Trim()
    if ([System.IO.Path]::IsPathRooted($normalized) -or $normalized.StartsWith('\') -or $normalized.Contains(':')) {
        return $false
    }
    $parts = $normalized.Split('\')
    if (($parts -contains '..') -or ($parts -contains '.') -or ($parts -contains '')) {
        return $false
    }
    return $true
}

function Test-VergilInstalledContentOwnership {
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

    Assert-VergilSafeSubtree -RootDir $targetFull
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Assert-VergilSubtreeAclAndOwnership -RootDir $targetFull
    }

    $invPath = Join-Path $targetFull $script:VergilInventoryFileName
    $expectedFiles = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $isLegacy = $false
    $detectedVersion = $null
    $resolvedInvSource = $null

    if ($RequireExternalInventory) {
        if ([string]::IsNullOrWhiteSpace($ExternalInventoryPath) -or (-not (Test-Path -LiteralPath $ExternalInventoryPath -PathType Leaf))) {
            throw "Refusing operation on '$targetFull': required transaction inventory '$ExternalInventoryPath' is missing."
        }
        Assert-VergilNoReparseInChain -Path $ExternalInventoryPath -ExpectLeafDirectory $false
        if (-not $SkipAclCheckForUnprivilegedTest) {
            Test-VergilStrictAclAndOwnership -Path $ExternalInventoryPath -IsDirectory $false -Scope 'ApplicationOwned'
        }
        $resolvedInvSource = $ExternalInventoryPath
    } elseif (Test-Path -LiteralPath $invPath -PathType Leaf) {
        $resolvedInvSource = $invPath
    } elseif ($Mode -eq 'OwnershipOnly' -and (-not [string]::IsNullOrWhiteSpace($ExternalInventoryPath)) -and (Test-Path -LiteralPath $ExternalInventoryPath -PathType Leaf)) {
        Assert-VergilNoReparseInChain -Path $ExternalInventoryPath -ExpectLeafDirectory $false
        if (-not $SkipAclCheckForUnprivilegedTest) {
            Test-VergilStrictAclAndOwnership -Path $ExternalInventoryPath -IsDirectory $false -Scope 'ApplicationOwned'
        }
        $resolvedInvSource = $ExternalInventoryPath
    }

    if ($null -ne $resolvedInvSource) {
        [VergilInstallNative]::AssertSafeFilesystemObject($resolvedInvSource, $false)
        try {
            $inv = Get-Content -LiteralPath $resolvedInvSource -Raw -Encoding UTF8 | ConvertFrom-Json
        } catch {
            throw "Refusing operation on '$targetFull': installation inventory '$resolvedInvSource' is malformed JSON ($($_.Exception.Message))."
        }

        if ($null -eq $inv) {
            throw "Refusing operation on '$targetFull': installation inventory '$resolvedInvSource' is empty."
        }
        $schemaProp = $inv.PSObject.Properties['schemaVersion']
        $productProp = $inv.PSObject.Properties['productId']
        $rootProp = $inv.PSObject.Properties['installRoot']
        $filesProp = $inv.PSObject.Properties['files']
        $verProp = $inv.PSObject.Properties['version']

        if ($null -eq $schemaProp -or [int]$schemaProp.Value -ne 1) {
            throw "Refusing operation on '$targetFull': unsupported installation inventory schemaVersion."
        }
        if ($null -eq $productProp -or ([string]$productProp.Value) -ne $script:VergilProductId) {
            throw "Refusing operation on '$targetFull': installation inventory productId mismatch."
        }
        if ($null -eq $rootProp -or [string]::IsNullOrWhiteSpace([string]$rootProp.Value)) {
            throw "Refusing operation on '$targetFull': installation inventory is missing installRoot binding."
        }
        $recordedRoot = [System.IO.Path]::GetFullPath([string]$rootProp.Value).TrimEnd('\')
        if (-not [string]::Equals($recordedRoot, $boundFull, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing operation on '$targetFull': installation inventory installRoot '$recordedRoot' does not match expected installation path '$boundFull'."
        }
        if ($null -eq $filesProp -or $null -eq $filesProp.Value) {
            throw "Refusing operation on '$targetFull': installation inventory has no files map."
        }

        $detectedVersion = if ($null -ne $verProp) { [string]$verProp.Value } else { 'unknown' }

        foreach ($fp in $filesProp.Value.PSObject.Properties) {
            $rel = ([string]$fp.Name).Replace('/', '\').Trim()
            $hash = ([string]$fp.Value).Trim().ToLowerInvariant()
            if (-not (Test-VergilSafeRelativePath -RelPath $rel) -or [string]::Equals($rel, $script:VergilInventoryFileName, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Refusing operation on '$targetFull': invalid relative path '$rel' in installation inventory."
            }
            if ($hash -notmatch '^[0-9a-f]{64}$') {
                throw "Refusing operation on '$targetFull': invalid SHA-256 hash for '$rel' in installation inventory."
            }
            if ($expectedFiles.ContainsKey($rel)) {
                throw "Refusing operation on '$targetFull': duplicate file entry '$rel' in installation inventory."
            }
            $expectedFiles.Add($rel, $hash)
        }

        if ($expectedFiles.Count -eq 0) {
            throw "Refusing operation on '$targetFull': installation inventory declares zero owned files."
        }
    } else {
        # Missing installation inventory — NEVER silently adopt an unverified directory!
        $legacyManifestPath = Join-Path $targetFull 'SHA256SUMS.txt'
        $hasLegacyMarker = (Test-Path -LiteralPath $legacyManifestPath -PathType Leaf) `
            -and (Test-Path -LiteralPath (Join-Path $targetFull 'Vergil.Desktop.exe') -PathType Leaf) `
            -and (Test-Path -LiteralPath (Join-Path $targetFull 'Elevated\Vergil.Launcher.exe') -PathType Leaf)

        if (-not $AllowLegacy) {
            if ($hasLegacyMarker) {
                throw "Refusing operation on '$targetFull': installation inventory '$script:VergilInventoryFileName' is missing. A legacy pre-011E VERGIL layout with SHA256SUMS.txt was detected; inspect the directory and re-run with -AllowLegacyMigration (install) or -AllowLegacyUninstall (uninstall) only if all files are verified VERGIL files."
            }
            throw "Refusing operation on '$targetFull': installation inventory '$script:VergilInventoryFileName' is missing. Directory ownership by VERGIL is not established; unrelated protected directories are never modified or removed."
        }

        if (-not $hasLegacyMarker) {
            throw "Refusing legacy operation on '$targetFull': directory does not contain verifiable legacy VERGIL markers (SHA256SUMS.txt, Vergil.Desktop.exe, Elevated\Vergil.Launcher.exe)."
        }

        $legacyManifest = Read-VergilManifest -ManifestPath $legacyManifestPath
        foreach ($kv in $legacyManifest.GetEnumerator()) {
            $rel = $kv.Key
            $hash = $kv.Value
            if ($rel.StartsWith('Desktop\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $deployedRel = $rel.Substring('Desktop\'.Length)
                $expectedFiles[$deployedRel] = $hash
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

    # Verify required core VERGIL binaries are declared in the inventory.
    $coreRelPaths = @(
        'Vergil.Desktop.exe',
        'Elevated\Vergil.Launcher.exe',
        'Elevated\Vergil.Elevated.exe'
    )
    foreach ($core in $coreRelPaths) {
        if (-not $expectedFiles.ContainsKey($core)) {
            throw "Refusing operation on '$targetFull': installation inventory does not declare core VERGIL binary '$core'."
        }
    }

    # Build allowed ancestor directory set from owned inventory files.
    $allowedDirs = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rel in $expectedFiles.Keys) {
        $dirPart = [System.IO.Path]::GetDirectoryName($rel)
        while (-not [string]::IsNullOrWhiteSpace($dirPart)) {
            [void]$allowedDirs.Add($dirPart)
            $dirPart = [System.IO.Path]::GetDirectoryName($dirPart)
        }
    }

    # Enumerate ALL actual files and subdirectories in $targetFull; reject unexpected files/dirs and hash mismatches!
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
                if (-not $allowedDirs.Contains($rel)) {
                    $unexpectedDirs.Add($rel)
                }
                $stack.Push($entry)
            } else {
                if ([string]::Equals($rel, $script:VergilInventoryFileName, [System.StringComparison]::OrdinalIgnoreCase)) {
                    continue
                }
                if (-not $expectedFiles.ContainsKey($rel)) {
                    $unexpectedFiles.Add($rel)
                } else {
                    [void]$actualOwnedFiles.Add($rel)
                }
            }
        }
    }

    if ($unexpectedFiles.Count -gt 0) {
        $sample = ($unexpectedFiles | Select-Object -First 8) -join ', '
        throw "Refusing operation on '$targetFull': unexpected non-VERGIL file(s) present ($sample). Move or remove unrelated content manually before upgrading or uninstalling."
    }
    if ($unexpectedDirs.Count -gt 0) {
        $sample = ($unexpectedDirs | Select-Object -First 8) -join ', '
        throw "Refusing operation on '$targetFull': unexpected non-VERGIL directory(ies) present ($sample). Move or remove unrelated content manually before upgrading or uninstalling."
    }

    # Check missing declared files. CompleteIntegrity requires EVERY declared file to exist.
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

    # Verify every present owned file matches its recorded SHA-256 hash.
    $actualFileHashes = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rel in $actualOwnedFiles) {
        $fullFile = Join-Path $targetFull $rel
        $actualHash = (Get-FileHash -LiteralPath $fullFile -Algorithm SHA256).Hash.ToLowerInvariant()
        $expectedHash = $expectedFiles[$rel]
        if (-not [string]::Equals($actualHash, $expectedHash, [System.StringComparison]::Ordinal)) {
            throw "Refusing operation on '$targetFull': file '$rel' hash does not match installation inventory (expected $expectedHash, got $actualHash). Existing content may have been externally modified."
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

function New-VergilShortcutStream {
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

function Assert-VergilProvisionedShortcut {
    param([string]$Path)
    Test-VergilStrictAclAndOwnership -Path $Path -IsDirectory $false -Scope 'ApplicationOwned'
    if (!(Get-Acl -LiteralPath $Path).AreAccessRulesProtected) {
        throw "Unprotected transaction shortcut DACL on '$Path'."
    }
}

function Sync-VergilTransactionShell {
    param($Transaction, [bool]$Forward, [bool]$Fixture, [string]$InterruptAfterPhase, [switch]$VerifyOnly)
    $plan = $Transaction.shell
    $menu = $Transaction.startMenuProgramsDir
    $exe = Join-Path $Transaction.targetDir 'Vergil.Desktop.exe'
    if (!$Fixture -and $menu -ine (Get-VergilFixedSystemPaths).StartMenuPrograms) { throw 'Invalid transaction Start Menu location.' }
    if ($plan.shortcut) {
        $prior = $plan.before
        $next = $plan.after
        $desired = if ($Forward) { $next } else { $prior }
        $check = Test-VergilStartMenuShortcutOwnership -StartMenuProgramsDir $menu -ExpectedDesktopExe $exe -SkipAclCheckForUnprivilegedTest:$Fixture
        $path = $check.ShortcutPath
        $current = if ($check.Exists) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) }
        if ($VerifyOnly -and !$Fixture -and $check.Exists -and $null -ne $desired -and $prior -cne $next) {
            # Ownership above verifies the strict ACL. A file published by this
            # transaction must also retain its protected DACL through commit.
            if (!(Get-Acl -LiteralPath $path).AreAccessRulesProtected) { throw 'Published shortcut lost DACL protection.' }
        }
        $scratch = Join-Path $menu ("VERGIL." + $Transaction.transactionId + '.lnk')
        Assert-VergilNoReparseInChain -Path $scratch -ExpectLeafDirectory $false
        if (Test-Path -LiteralPath $scratch) {
            # Atomic publication leaves the canonical bytes at the source state until the move succeeds.
            $intended = if ($current -ceq $prior) { $next } elseif ($current -ceq $next) { $prior }
            if ($Forward -or $VerifyOnly -or $prior -ceq $next -or [string]::IsNullOrEmpty($intended)) {
                throw 'Unconfirmed transaction shortcut scratch ownership.'
            }
            if (!$Fixture) { Test-VergilStrictAclAndOwnership -Path $scratch -IsDirectory $false -Scope 'ApplicationOwned' }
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
                $stream = New-VergilShortcutStream $scratch $Fixture
                try {
                    if ($InterruptAfterPhase -eq 'ShortcutCreated') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:ShortcutCreated' }
                    $stream.Write($bytes, 0, $bytes.Length)
                    $stream.Flush($true)
                } finally { $stream.Dispose() }
                if (!$Fixture) { Assert-VergilProvisionedShortcut $scratch }
                if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($scratch)) -cne $desired) { throw 'Unexpected transaction shortcut scratch content.' }
                $wsh = New-Object -ComObject WScript.Shell
                if ($wsh.CreateShortcut($scratch).TargetPath -ine $exe) { throw 'Unowned transaction shortcut target.' }
                if ($InterruptAfterPhase -eq 'ShortcutPrepared') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:ShortcutPrepared' }
                if ($check.Exists) {
                    $existing = Test-VergilStartMenuShortcutOwnership -StartMenuProgramsDir $menu -ExpectedDesktopExe $exe -SkipAclCheckForUnprivilegedTest:$Fixture
                    if (!$existing.Exists -or [Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -cne $current) {
                        throw 'Start Menu shortcut changed before replacement.'
                    }
                }
                [VergilInstallNative]::PublishShortcut($scratch, $path, $check.Exists)
                if (!$Fixture) { Assert-VergilProvisionedShortcut $path }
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

function Test-VergilStartMenuShortcutOwnership {
    param(
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [Parameter(Mandatory = $true)][string]$ExpectedDesktopExe,
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    Assert-VergilNoReparseInChain -Path $StartMenuProgramsDir -ExpectLeafDirectory $true
    $shortcutPath = Join-Path $StartMenuProgramsDir 'VERGIL.lnk'
    if (-not (Test-Path -LiteralPath $shortcutPath)) {
        return New-Object PSObject -Property @{
            Exists        = $false
            OwnedByVergil = $false
            ShortcutPath  = $shortcutPath
            TargetPath    = $null
        }
    }

    Assert-VergilNoReparseInChain -Path $shortcutPath -ExpectLeafDirectory $false
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilStrictAclAndOwnership -Path $shortcutPath -IsDirectory $false -Scope 'ApplicationOwned'
    }

    $wsh = New-Object -ComObject WScript.Shell
    $sc = $wsh.CreateShortcut($shortcutPath)
    $targetPath = [string]$sc.TargetPath
    $expectedFull = [System.IO.Path]::GetFullPath($ExpectedDesktopExe)

    if ([string]::IsNullOrWhiteSpace($targetPath)) {
        throw "Refusing to modify Start Menu shortcut '$shortcutPath': existing shortcut has an empty target and is not verified as VERGIL-owned."
    }

    $resolvedTarget = [System.IO.Path]::GetFullPath($targetPath)
    if (-not [string]::Equals($resolvedTarget, $expectedFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to modify Start Menu shortcut '$shortcutPath': existing same-name shortcut points to unrelated target '$resolvedTarget' (expected '$expectedFull')."
    }

    return New-Object PSObject -Property @{
        Exists        = $true
        OwnedByVergil = $true
        ShortcutPath  = $shortcutPath
        TargetPath    = $resolvedTarget
    }
}

function Initialize-VergilDeploymentStateDir {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [switch]$SkipAclHardeningForUnprivilegedTest
    )

    $stateFull = [System.IO.Path]::GetFullPath($DeploymentStateDir).TrimEnd('\')
    Assert-VergilNoReparseInChain -Path $stateFull -ExpectLeafDirectory $true

    $parentDir = [System.IO.Path]::GetDirectoryName($stateFull).TrimEnd('\')
    if (-not (Test-Path -LiteralPath $parentDir)) {
        [void][System.IO.Directory]::CreateDirectory($parentDir)
        if (-not $SkipAclHardeningForUnprivilegedTest) {
            Set-VergilAdminOnlyDirectoryAcl -DirPath $parentDir
        }
    }
    Assert-VergilNoReparseInChain -Path $parentDir -ExpectLeafDirectory $true
    if (-not $SkipAclHardeningForUnprivilegedTest) {
        Test-VergilStrictAclAndOwnership -Path $parentDir -IsDirectory $true -Scope 'ApplicationOwned'
    }

    if (-not (Test-Path -LiteralPath $stateFull)) {
        [void][System.IO.Directory]::CreateDirectory($stateFull)
        if (-not $SkipAclHardeningForUnprivilegedTest) {
            Set-VergilAdminOnlyDirectoryAcl -DirPath $stateFull
        }
    }
    Assert-VergilNoReparseInChain -Path $stateFull -ExpectLeafDirectory $true
    if (-not $SkipAclHardeningForUnprivilegedTest) {
        Test-VergilStrictAclAndOwnership -Path $stateFull -IsDirectory $true -Scope 'ApplicationOwned'
    }

    return $stateFull
}

function Enter-VergilDeploymentLock {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [Parameter(Mandatory = $true)][string]$Operation,
        [switch]$SkipAclHardeningForUnprivilegedTest
    )

    $stateFull = Initialize-VergilDeploymentStateDir -DeploymentStateDir $DeploymentStateDir -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
    $lockPath = Join-Path $stateFull $script:VergilLockFileName
    if (Test-Path -LiteralPath $lockPath) {
        [VergilInstallNative]::AssertSafeFilesystemObject($lockPath, $false)
        if (-not $SkipAclHardeningForUnprivilegedTest) {
            Test-VergilStrictAclAndOwnership -Path $lockPath -IsDirectory $false -Scope 'ApplicationOwned'
        }
    }

    try {
        $stream = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    } catch [System.IO.IOException] {
        throw "Concurrent VERGIL deployment operation rejected: another installation, upgrade, recovery, or uninstallation currently holds '$lockPath'."
    }

    try {
        $stream.SetLength(0)
        $meta = "pid=$PID;operation=$Operation;startedUtc=$([DateTime]::UtcNow.ToString('o'))"
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($meta)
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

function Exit-VergilDeploymentLock {
    param($LockHandle)

    if ($null -ne $LockHandle -and $null -ne $LockHandle.Stream) {
        try {
            $LockHandle.Stream.Dispose()
        } catch {
            # Best-effort handle close on unwind.
        }
    }
}

function Read-VergilValidatedTransaction {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [Parameter(Mandatory = $true)][string]$ExpectedProgramFilesDir,
        [switch]$SkipAclHardeningForUnprivilegedTest
    )

    $txPath = Join-Path $DeploymentStateDir $script:VergilTransactionFileName
    if (-not (Test-Path -LiteralPath $txPath)) {
        return $null
    }

    Assert-VergilNoReparseInChain -Path $txPath -ExpectLeafDirectory $false
    if (-not $SkipAclHardeningForUnprivilegedTest) {
        Test-VergilStrictAclAndOwnership -Path $txPath -IsDirectory $false -Scope 'ApplicationOwned'
    }

    try {
        $tx = Get-Content -LiteralPath $txPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        throw "Refusing recovery: transaction journal '$txPath' is corrupted JSON ($($_.Exception.Message))."
    }

    if ($null -eq $tx -or [int]$tx.schemaVersion -ne 1) {
        throw "Refusing recovery: unsupported or missing schemaVersion in '$txPath'."
    }

    $txId = [string]$tx.transactionId
    if ($txId -notmatch '^[0-9a-fA-F]{32}$') {
        throw "Refusing recovery: invalid transactionId '$txId' in '$txPath'."
    }

    $op = [string]$tx.operation
    if (@('Install', 'Upgrade', 'Uninstall') -notcontains $op) {
        throw "Refusing recovery: invalid operation '$op' in '$txPath'."
    }

    $phase = [string]$tx.phase
    $validPhases = @('Staging', 'Staged', 'MovingTargetToBackup', 'TargetMovedToBackup', 'MovingStageToTarget', 'StageMovedToTarget', 'Committed', 'CleaningBackup', 'CommittedCleanupPending')
    if ($validPhases -notcontains $phase) {
        throw "Refusing recovery: unrecognized transaction phase '$phase' in '$txPath'."
    }
    if ($op -eq 'Uninstall' -and $phase -in @('Staging', 'Staged', 'MovingStageToTarget', 'StageMovedToTarget')) {
        throw "Refusing recovery: invalid phase '$phase' for Uninstall transaction in '$txPath'."
    }

    $pfFull = [System.IO.Path]::GetFullPath($ExpectedProgramFilesDir).TrimEnd('\')
    $expectedTarget = Join-Path $pfFull 'VERGIL'
    $expectedStage  = Join-Path $pfFull ("VERGIL.stage.$txId")
    $expectedBackup = Join-Path $pfFull ("VERGIL.backup.$txId")

    $recPf     = [System.IO.Path]::GetFullPath([string]$tx.programFilesDir).TrimEnd('\')
    $recTarget = [System.IO.Path]::GetFullPath([string]$tx.targetDir).TrimEnd('\')
    $recBackup = [System.IO.Path]::GetFullPath([string]$tx.backupDir).TrimEnd('\')

    if (-not [string]::Equals($recPf, $pfFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing recovery: transaction journal programFilesDir '$recPf' does not match expected '$pfFull'."
    }
    if (-not [string]::Equals($recTarget, $expectedTarget, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing recovery: transaction journal targetDir '$recTarget' does not match expected '$expectedTarget'."
    }
    if (-not [string]::Equals($recBackup, $expectedBackup, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing recovery: transaction journal backupDir '$recBackup' does not match expected '$expectedBackup'."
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

    return $tx
}

function Write-VergilTransactionInventorySidecar {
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
        productId     = $script:VergilProductId
        version       = $Version
        installRoot   = [System.IO.Path]::GetFullPath($BoundInstallRoot).TrimEnd('\')
        recordedUtc   = [DateTime]::UtcNow.ToString('o')
        files         = $sortedFiles
        presentFiles  = $sortedPresent
    }
    $path = Join-Path $DeploymentStateDir $FileName
    Write-VergilAtomicJsonFile -Path $path -Object $inventory
    return $path
}

function Read-VergilTransactionInventorySidecar {
    param(
        [Parameter(Mandatory = $true)][string]$SidecarPath,
        [Parameter(Mandatory = $true)][string]$ExpectedInstallRoot,
        [string]$Role = 'Transaction',
        [switch]$SkipAclCheckForUnprivilegedTest
    )

    if ([string]::IsNullOrWhiteSpace($SidecarPath) -or (-not (Test-Path -LiteralPath $SidecarPath -PathType Leaf))) {
        throw "Refusing recovery: required $Role transaction inventory '$SidecarPath' is missing. Preserving transaction journal and recoverable content."
    }

    Assert-VergilNoReparseInChain -Path $SidecarPath -ExpectLeafDirectory $false
    if (-not $SkipAclCheckForUnprivilegedTest) {
        Test-VergilStrictAclAndOwnership -Path $SidecarPath -IsDirectory $false -Scope 'ApplicationOwned'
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
    if ($null -eq $productProp -or ([string]$productProp.Value) -ne $script:VergilProductId) {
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
        if (-not (Test-VergilSafeRelativePath -RelPath $rel) -or [string]::Equals($rel, $script:VergilInventoryFileName, [System.StringComparison]::OrdinalIgnoreCase)) {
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

function Compare-VergilFileHashDictionaries {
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

function Assert-VergilDirectoryMatchesTransactionInventory {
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

    $ref = Read-VergilTransactionInventorySidecar `
        -SidecarPath $TransactionInventoryPath `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Role $Role `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    $dirCheck = Test-VergilInstalledContentOwnership `
        -TargetDir $DirPath `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Mode $Mode `
        -AllowLegacy:$AllowLegacy `
        -SkipAclCheckForUnprivilegedTest:$SkipAclCheckForUnprivilegedTest

    # Compare both declared inventory and actual present files against the transaction-recorded identity!
    Compare-VergilFileHashDictionaries `
        -ActualMap $dirCheck.ExpectedFiles `
        -ExpectedMap $ref.DeclaredFiles `
        -ContextLabel "Refusing recovery on '$DirPath' ($Role declared inventory)"

    $expectedPresent = if ($Mode -eq 'CompleteIntegrity') { $ref.DeclaredFiles } else { $ref.PresentFiles }
    Compare-VergilFileHashDictionaries `
        -ActualMap $dirCheck.ActualFileHashes `
        -ExpectedMap $expectedPresent `
        -ContextLabel "Refusing recovery on '$DirPath' ($Role content)"

    return $dirCheck
}

function Write-VergilTransactionRecord {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [Parameter(Mandatory = $true)]$Record
    )

    $Record['updatedUtc'] = [DateTime]::UtcNow.ToString('o')
    $txPath = Join-Path $DeploymentStateDir $script:VergilTransactionFileName
    Write-VergilAtomicJsonFile -Path $txPath -Object $Record
}

function Remove-VergilTransactionRecord {
    param(
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [string]$TransactionId
    )

    $txPath = Join-Path $DeploymentStateDir $script:VergilTransactionFileName
    if (Test-Path -LiteralPath $txPath) {
        [VergilInstallNative]::AssertSafeFilesystemObject($txPath, $false)
        [System.IO.File]::Delete($txPath)
    }
    if (-not [string]::IsNullOrWhiteSpace($TransactionId) -and ($TransactionId -match '^[0-9a-fA-F]{32}$')) {
        foreach ($sidecarName in @("stage-inventory.$TransactionId.json", "backup-inventory.$TransactionId.json")) {
            $sidecarPath = Join-Path $DeploymentStateDir $sidecarName
            if (Test-Path -LiteralPath $sidecarPath) {
                [VergilInstallNative]::AssertSafeFilesystemObject($sidecarPath, $false)
                [System.IO.File]::Delete($sidecarPath)
            }
        }
    }
}

function Remove-VergilVerifiedTransientDir {
    param(
        [Parameter(Mandatory = $true)][string]$DirPath,
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$AllowedName,
        [Parameter(Mandatory = $true)][string]$ExpectedInstallRoot,
        [Parameter(Mandatory = $true)][string]$ExternalInventoryPath,
        [switch]$AllowLegacy,
        [switch]$SkipAclHardeningForUnprivilegedTest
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

    # Verify filesystem safety, ACLs, AND strict transaction-bound ownership (never rely on prefix or contradictory internal inventory).
    $ref = Read-VergilTransactionInventorySidecar `
        -SidecarPath $ExternalInventoryPath `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Role 'TransientCleanup' `
        -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest

    [void](Test-VergilInstalledContentOwnership `
        -TargetDir $dirFull `
        -ExpectedInstallRoot $ExpectedInstallRoot `
        -Mode 'OwnershipOnly' `
        -ExternalInventoryPath $ExternalInventoryPath `
        -RequireExternalInventory `
        -AllowLegacy:$AllowLegacy `
        -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)

    # If the transient directory still has its own internal inventory file, ensure it does not belong to a contradictory build.
    $internalInvPath = Join-Path $dirFull $script:VergilInventoryFileName
    if (Test-Path -LiteralPath $internalInvPath -PathType Leaf) {
        $internalRef = Read-VergilTransactionInventorySidecar `
            -SidecarPath $internalInvPath `
            -ExpectedInstallRoot $ExpectedInstallRoot `
            -Role 'TransientInternalInventory' `
            -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
        Compare-VergilFileHashDictionaries `
            -ActualMap $internalRef.DeclaredFiles `
            -ExpectedMap $ref.DeclaredFiles `
            -ContextLabel "Refusing transient cleanup of '$dirFull' (contradictory internal inventory)"
    }

    Remove-Item -LiteralPath $dirFull -Recurse -Force
}

function Invoke-VergilDeploymentRecoveryCore {
    param(
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [switch]$SkipAclHardeningForUnprivilegedTest,
        [scriptblock]$BeforeRestoreHook
    )

    $tx = Read-VergilValidatedTransaction `
        -DeploymentStateDir $DeploymentStateDir `
        -ExpectedProgramFilesDir $ProgramFilesDir `
        -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest

    if ($null -eq $tx) {
        return New-Object PSObject -Property @{
            RecoveryNeeded = $false
            Recovered      = $false
            Action         = 'None'
            PreviousPhase  = $null
        }
    }

    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $txId = [string]$tx.transactionId
    $op = [string]$tx.operation
    $phase = [string]$tx.phase
    $targetDir = [string]$tx.targetDir
    $backupDir = [string]$tx.backupDir
    $stageDir  = if ($null -ne $tx.PSObject.Properties['stageDir'] -and -not [string]::IsNullOrWhiteSpace([string]$tx.stageDir)) { [string]$tx.stageDir } else { $null }
    $hadPrevious = [bool]$tx.hadPrevious
    $hadLegacy = if ($null -ne $tx.PSObject.Properties['hadLegacyPrevious']) { [bool]$tx.hadLegacyPrevious } else { $false }
    $previousWasComplete = if ($null -ne $tx.PSObject.Properties['previousWasComplete']) { [bool]$tx.previousWasComplete } else { $true }
    $committed = [bool]$tx.committed

    $stageInvPath  = Join-Path $DeploymentStateDir ("stage-inventory.$txId.json")
    $backupInvPath = Join-Path $DeploymentStateDir ("backup-inventory.$txId.json")

    $targetExists = Test-Path -LiteralPath $targetDir
    $backupExists = Test-Path -LiteralPath $backupDir
    $stageExists  = (-not [string]::IsNullOrWhiteSpace($stageDir)) -and (Test-Path -LiteralPath $stageDir)
    $failedDir    = Join-Path $pfFull ("VERGIL.failed.$txId")
    $failedExists = Test-Path -LiteralPath $failedDir

    if ($committed -ne ($phase -in @('Committed','CleaningBackup','CommittedCleanupPending'))) { throw 'Indeterminate commit record.' }
    $previousVerifyMode = if ($op -eq 'Uninstall' -and !$previousWasComplete) { 'OwnershipOnly' } else { 'CompleteIntegrity' }
    $finishRecovery = {
        if ($committed -and $op -ne 'Uninstall') {
            [void](Assert-VergilDirectoryMatchesTransactionInventory `
                -DirPath $targetDir `
                -ExpectedInstallRoot $targetDir `
                -TransactionInventoryPath $stageInvPath `
                -Role ReplacementInstallation `
                -Mode CompleteIntegrity `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
        } elseif (!$committed -and $hadPrevious) {
            [void](Assert-VergilDirectoryMatchesTransactionInventory `
                -DirPath $targetDir `
                -ExpectedInstallRoot $targetDir `
                -TransactionInventoryPath $backupInvPath `
                -Role PreviousInstallation `
                -Mode $previousVerifyMode `
                -AllowLegacy:$hadLegacy `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
        } elseif (Test-Path -LiteralPath $targetDir) { throw 'Indeterminate recovery: unexpected live installation.' }
        if (!$committed -and $tx.PSObject.Properties['shellStarted'] -and $tx.shellStarted) {
            Sync-VergilTransactionShell $tx $false ([bool]$SkipAclHardeningForUnprivilegedTest)
        }
        Remove-VergilTransactionRecord -DeploymentStateDir $DeploymentStateDir -TransactionId $txId
    }

    if ($committed -or $phase -in @('Committed', 'CleaningBackup', 'CommittedCleanupPending')) {
        # Committed transaction: verify committed replacement identity BEFORE removing any recoverable backup!
        if ($op -ne 'Uninstall') {
            if (-not $targetExists) {
                throw "Indeterminate recovery state: committed $op transaction '$txId' ($phase) is missing target '$targetDir'. Preserving any recoverable backup and transaction journal."
            }
            [void](Assert-VergilDirectoryMatchesTransactionInventory `
                -DirPath $targetDir `
                -ExpectedInstallRoot $targetDir `
                -TransactionInventoryPath $stageInvPath `
                -Role 'ReplacementInstallation' `
                -Mode 'CompleteIntegrity' `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
        } else {
            if ($targetExists) {
                throw "Indeterminate recovery state: committed Uninstall transaction '$txId' ($phase) still has '$targetDir' present. Preserving transaction journal."
            }
        }

        if ($backupExists) {
            Remove-VergilVerifiedTransientDir `
                -DirPath $backupDir `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.backup.$txId") `
                -ExpectedInstallRoot $targetDir `
                -ExternalInventoryPath $backupInvPath `
                -AllowLegacy:$hadLegacy `
                -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
        }
        if ($stageExists) {
            Remove-VergilVerifiedTransientDir `
                -DirPath $stageDir `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.stage.$txId") `
                -ExpectedInstallRoot $targetDir `
                -ExternalInventoryPath $stageInvPath `
                -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
        }
        if ($failedExists) {
            Remove-VergilVerifiedTransientDir `
                -DirPath $failedDir `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.failed.$txId") `
                -ExpectedInstallRoot $targetDir `
                -ExternalInventoryPath $stageInvPath `
                -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
        }
        & $finishRecovery
        return New-Object PSObject -Property @{
            RecoveryNeeded = $true
            Recovered      = $true
            Action         = 'CompletedCommittedCleanup'
            PreviousPhase  = $phase
        }
    }

    # Uncommitted Staging/Staged transaction: verify previous installation identity before clearing stage.
    if ($phase -in @('Staging', 'Staged')) {
        if ((!$hadPrevious -and $targetExists) -or $backupExists -or $failedExists) { throw 'Indeterminate staging participants.' }
        if ($hadPrevious) {
            if (-not $targetExists) {
                throw "Indeterminate recovery state: interrupted $op transaction '$txId' ($phase) expected existing installation at '$targetDir', but it is missing. Preserving journal."
            }
            [void](Assert-VergilDirectoryMatchesTransactionInventory `
                -DirPath $targetDir `
                -ExpectedInstallRoot $targetDir `
                -TransactionInventoryPath $backupInvPath `
                -Role 'PreviousInstallation' `
                -Mode 'CompleteIntegrity' `
                -AllowLegacy:$hadLegacy `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
        }
        if ($stageExists) {
            if ($phase -eq 'Staging' -and $tx.PSObject.Properties['inventoryScratchBytes']) {
                $scratch = Join-Path $stageDir "inventory.$txId.tmp"
                if (Test-Path -LiteralPath $scratch) {
                    Assert-VergilNoReparseInChain -Path $scratch -ExpectLeafDirectory $false
                    if (!$SkipAclHardeningForUnprivilegedTest) { Test-VergilStrictAclAndOwnership -Path $scratch -IsDirectory $false -Scope 'ApplicationOwned' }
                    $expected = [Convert]::FromBase64String($tx.inventoryScratchBytes)
                    $length = (Get-Item -LiteralPath $scratch).Length
                    if ($length -gt $expected.Length -or
                        [Convert]::ToBase64String([IO.File]::ReadAllBytes($scratch)) -cne [Convert]::ToBase64String($expected,0,[int]$length)) {
                        throw 'Unexpected inventory scratch bytes. Preserving stage.'
                    }
                    [IO.File]::Delete($scratch)
                }
            }
            Remove-VergilVerifiedTransientDir `
                -DirPath $stageDir `
                -ProgramFilesDir $pfFull `
                -AllowedName ("VERGIL.stage.$txId") `
                -ExpectedInstallRoot $targetDir `
                -ExternalInventoryPath $stageInvPath `
                -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
        }
        & $finishRecovery
        return New-Object PSObject -Property @{
            RecoveryNeeded = $true
            Recovered      = $true
            Action         = 'CleanedUncommittedStage'
            PreviousPhase  = $phase
        }
    }

    if ($phase -in @('MovingTargetToBackup', 'TargetMovedToBackup', 'MovingStageToTarget', 'StageMovedToTarget')) {

        if ($hadPrevious) {
            if ($backupExists) {
                # Verify backup matches the EXACT transaction-recorded previous installation BEFORE moving anything!
                [void](Assert-VergilDirectoryMatchesTransactionInventory `
                    -DirPath $backupDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $backupInvPath `
                    -Role 'PreviousInstallation' `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)

                if ($targetExists) {
                    # Uncommitted replacement landed at $targetDir; verify it belongs strictly to this transaction's stage before moving aside.
                    if ($op -eq 'Uninstall') {
                        throw "Indeterminate recovery state: Uninstall transaction '$txId' ($phase) has both '$targetDir' and '$backupDir' present. Preserving journal."
                    }
                    [void](Assert-VergilDirectoryMatchesTransactionInventory `
                        -DirPath $targetDir `
                        -ExpectedInstallRoot $targetDir `
                        -TransactionInventoryPath $stageInvPath `
                        -Role ReplacementInstallation `
                        -Mode CompleteIntegrity `
                        -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
                    if ($failedExists) {
                        Remove-VergilVerifiedTransientDir `
                            -DirPath $failedDir `
                            -ProgramFilesDir $pfFull `
                            -AllowedName ("VERGIL.failed.$txId") `
                            -ExpectedInstallRoot $targetDir `
                            -ExternalInventoryPath $stageInvPath `
                            -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
                    }
                    [System.IO.Directory]::Move($targetDir, $failedDir)
                    $failedExists = $true
                }

                if ($null -ne $BeforeRestoreHook) {
                    & $BeforeRestoreHook $backupDir $targetDir
                }

                [void](Assert-VergilDirectoryMatchesTransactionInventory `
                    -DirPath $backupDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $backupInvPath `
                    -Role PreviousInstallation `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
                [System.IO.Directory]::Move($backupDir, $targetDir)
                # Verify restored target matches the EXACT transaction-recorded previous installation BEFORE reporting success!
                [void](Assert-VergilDirectoryMatchesTransactionInventory `
                    -DirPath $targetDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $backupInvPath `
                    -Role 'PreviousInstallation' `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)

                if ($failedExists) {
                    Remove-VergilVerifiedTransientDir `
                        -DirPath $failedDir `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.failed.$txId") `
                        -ExpectedInstallRoot $targetDir `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
                }
                if ($stageExists) {
                    Remove-VergilVerifiedTransientDir `
                        -DirPath $stageDir `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.stage.$txId") `
                        -ExpectedInstallRoot $targetDir `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
                }
                & $finishRecovery
                return New-Object PSObject -Property @{
                    RecoveryNeeded = $true
                    Recovered      = $true
                    Action         = 'RestoredPreviousInstallation'
                    PreviousPhase  = $phase
                }
            } elseif ($targetExists) {
                # Backup absent while target exists: REQUIRE transaction-specific evidence that $targetDir IS the expected previous installation!
                [void](Assert-VergilDirectoryMatchesTransactionInventory `
                    -DirPath $targetDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $backupInvPath `
                    -Role 'PreviousInstallation' `
                    -Mode $previousVerifyMode `
                    -AllowLegacy:$hadLegacy `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
                if ($stageExists) {
                    Remove-VergilVerifiedTransientDir `
                        -DirPath $stageDir `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.stage.$txId") `
                        -ExpectedInstallRoot $targetDir `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
                }
                if ($failedExists) {
                    Remove-VergilVerifiedTransientDir `
                        -DirPath $failedDir `
                        -ProgramFilesDir $pfFull `
                        -AllowedName ("VERGIL.failed.$txId") `
                        -ExpectedInstallRoot $targetDir `
                        -ExternalInventoryPath $stageInvPath `
                        -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
                }
                & $finishRecovery
                return New-Object PSObject -Property @{
                    RecoveryNeeded = $true
                    Recovered      = $true
                    Action         = 'VerifiedIntactPreviousInstallation'
                    PreviousPhase  = $phase
                }
            } else {
                throw "Indeterminate recovery state: previous installation was recorded for transaction '$txId' ($phase), but neither '$targetDir' nor '$backupDir' exists. Preserving transaction journal."
            }
        } else {
            # Interrupted fresh install (no previous installation).
            if ($backupExists -or ($op -eq 'Uninstall' -and $targetExists)) { throw 'Unexpected uncommitted deployment participant.' }
            if ($targetExists) {
                [void](Assert-VergilDirectoryMatchesTransactionInventory `
                    -DirPath $targetDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $stageInvPath `
                    -Role ReplacementInstallation `
                    -Mode CompleteIntegrity `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
                [IO.Directory]::Move($targetDir, $failedDir)
                $failedExists = $true
            }
            if ($stageExists) {
                Remove-VergilVerifiedTransientDir `
                    -DirPath $stageDir `
                    -ProgramFilesDir $pfFull `
                    -AllowedName ("VERGIL.stage.$txId") `
                    -ExpectedInstallRoot $targetDir `
                    -ExternalInventoryPath $stageInvPath `
                    -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
            }
            if ($failedExists) {
                Remove-VergilVerifiedTransientDir `
                    -DirPath $failedDir `
                    -ProgramFilesDir $pfFull `
                    -AllowedName ("VERGIL.failed.$txId") `
                    -ExpectedInstallRoot $targetDir `
                    -ExternalInventoryPath $stageInvPath `
                    -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
            }
            & $finishRecovery
            return New-Object PSObject -Property @{
                RecoveryNeeded = $true
                Recovered      = $true
                Action         = 'RolledBackIncompleteFreshInstall'
                PreviousPhase  = $phase
            }
        }
    }

    throw "Refusing recovery: unrecognized transaction phase '$phase' in transaction '$txId'."
}

function Invoke-VergilDeploymentRecovery {
    param(
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$DeploymentStateDir,
        [switch]$SkipAclHardeningForUnprivilegedTest,
        [scriptblock]$BeforeRestoreHook
    )

    $lock = Enter-VergilDeploymentLock -DeploymentStateDir $DeploymentStateDir -Operation 'Recover' -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
    try {
        return Invoke-VergilDeploymentRecoveryCore `
            -ProgramFilesDir $ProgramFilesDir `
            -DeploymentStateDir $lock.StateDir `
            -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest `
            -BeforeRestoreHook $BeforeRestoreHook
    } finally {
        Exit-VergilDeploymentLock -LockHandle $lock
    }
}

function Invoke-VergilStagedInstall {
    param(
        [Parameter(Mandatory = $true)][string]$PackageRoot,
        [Parameter(Mandatory = $true)][string]$ProgramFilesDir,
        [Parameter(Mandatory = $true)][string]$StartMenuProgramsDir,
        [string]$DeploymentStateDir,
        [switch]$SkipShortcut,
        [switch]$AllowLegacyMigration,
        [switch]$SkipAclHardeningForUnprivilegedTest,
        [scriptblock]$BeforeSwapHook,
        [scriptblock]$AfterSwapBeforeCleanupHook,
        [scriptblock]$BeforeRestoreHook,
        [scriptblock]$BeforeCommitWriteHook,
        [string]$InterruptAfterPhase,
        [switch]$FailOnBackupCleanup
    )

    $pfFull = [System.IO.Path]::GetFullPath($ProgramFilesDir).TrimEnd('\')
    $targetDir = Join-Path $pfFull 'VERGIL'
    Assert-VergilTargetBoundary -ProgramFilesDir $pfFull -CandidatePath $targetDir
    Assert-VergilNoReparseInChain -Path $pfFull -ExpectLeafDirectory $true

    if ([string]::IsNullOrWhiteSpace($DeploymentStateDir)) {
        $sysPaths = Get-VergilFixedSystemPaths
        $DeploymentStateDir = $sysPaths.DeploymentStateDir
    }

    # Acquire shared deployment transaction lock before inspecting or mutating state.
    $lock = Enter-VergilDeploymentLock `
        -DeploymentStateDir $DeploymentStateDir `
        -Operation 'Install' `
        -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest

    try {
        # 0. Automatically reconcile any prior interrupted transaction before starting a new install/upgrade.
        $recoveryResult = Invoke-VergilDeploymentRecoveryCore `
            -ProgramFilesDir $pfFull `
            -DeploymentStateDir $lock.StateDir `
            -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest

        # 1. Validate complete release package and SHA-256 manifest before modifying anything.
        $pkgFull = [System.IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
        $prov = $null
        $manifest = Test-VergilReleasePackageIntegrity -PackageRoot $pkgFull -VerifiedProvenance ([ref]$prov)
        $pkgVersion = $prov.version
        $pkgCommit = $prov.gitCommit

        # 2. Pre-validate existing Start Menu shortcut ownership BEFORE touching Program Files\VERGIL.
        $expectedDesktopExe = Join-Path $targetDir 'Vergil.Desktop.exe'
        if (-not $SkipShortcut) {
            [void](Test-VergilStartMenuShortcutOwnership `
                -StartMenuProgramsDir $StartMenuProgramsDir `
                -ExpectedDesktopExe $expectedDesktopExe `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
        }

        # 3. If an existing VERGIL directory is present, verify complete installation integrity before replacing it.
        $hadPrevious = Test-Path -LiteralPath $targetDir
        $previousOwnership = $null
        $hadLegacyPrevious = $false
        if ($hadPrevious) {
            $previousOwnership = Test-VergilInstalledContentOwnership `
                -TargetDir $targetDir `
                -ExpectedInstallRoot $targetDir `
                -Mode 'CompleteIntegrity' `
                -AllowLegacy:$AllowLegacyMigration `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
            $hadLegacyPrevious = [bool]$previousOwnership.IsLegacy
        }

        $txId = [Guid]::NewGuid().ToString('N')
        $stageDir = Join-Path $pfFull ("VERGIL.stage.$txId")
        $backupDir = Join-Path $pfFull ("VERGIL.backup.$txId")
        $failedDir = Join-Path $pfFull ("VERGIL.failed.$txId")
        $operationName = if ($hadPrevious) { 'Upgrade' } else { 'Install' }

        # Build durable expected stage & backup inventory sidecars inside protected DeploymentStateDir
        # so interrupted staging or partial post-commit backup cleanup can always verify ownership safely.
        $plannedStageRelHashes = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($kv in $manifest.GetEnumerator()) {
            $rel = $kv.Key
            if ($rel.StartsWith('Desktop\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $plannedStageRelHashes[$rel.Substring('Desktop\'.Length)] = $kv.Value
            } elseif ($rel.StartsWith('Elevated\', [System.StringComparison]::OrdinalIgnoreCase)) {
                $plannedStageRelHashes[$rel] = $kv.Value
            } elseif (@('THIRD_PARTY_NOTICES.md', 'RELEASE_NOTES.md', 'RELEASE_PROVENANCE.json', 'Uninstall-Vergil.ps1') -contains $rel) {
                $plannedStageRelHashes[$rel] = $kv.Value
            }
        }
        $pkgSumsHash = (Get-FileHash -LiteralPath (Join-Path $pkgFull 'SHA256SUMS.txt') -Algorithm SHA256).Hash.ToLowerInvariant()
        $plannedStageRelHashes['SHA256SUMS.txt'] = $pkgSumsHash
        $stageInvPath = Write-VergilTransactionInventorySidecar `
            -DeploymentStateDir $lock.StateDir `
            -FileName ("stage-inventory.$txId.json") `
            -BoundInstallRoot $targetDir `
            -Version $pkgVersion `
            -RelativeFileHashes $plannedStageRelHashes

        $backupInvPath = $null
        if ($hadPrevious -and $null -ne $previousOwnership) {
            $backupInvPath = Write-VergilTransactionInventorySidecar `
                -DeploymentStateDir $lock.StateDir `
                -FileName ("backup-inventory.$txId.json") `
                -BoundInstallRoot $targetDir `
                -Version $previousOwnership.Version `
                -RelativeFileHashes $previousOwnership.ExpectedFiles
        }

        $shellPlan = [ordered]@{ shortcut=!$SkipShortcut; before=$null; after=$null; account=$null; startup=$null }
        if ($shellPlan.shortcut) {
            $owned = Test-VergilStartMenuShortcutOwnership -StartMenuProgramsDir $StartMenuProgramsDir -ExpectedDesktopExe $expectedDesktopExe -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
            if ($owned.Exists) { $shellPlan.before = [Convert]::ToBase64String([IO.File]::ReadAllBytes($owned.ShortcutPath)) }
            if (Test-Path -LiteralPath (Join-Path $StartMenuProgramsDir "VERGIL.$txId.lnk")) { throw 'Transaction shortcut scratch path already occupied.' }
            $shortcutBytes = [VergilInstallNative]::CreateShortcutBytes($expectedDesktopExe, $targetDir,
                (Join-Path $targetDir 'Assets\vergil.ico'), "VERGIL — Hardware Monitoring & System Management ($pkgVersion)")
            $shellPlan.after = [Convert]::ToBase64String($shortcutBytes)
        }
        $txRecord = [ordered]@{
            schemaVersion        = 1
            transactionId        = $txId
            operation            = $operationName
            phase                = 'Staging'
            startedUtc           = [DateTime]::UtcNow.ToString('o')
            updatedUtc           = [DateTime]::UtcNow.ToString('o')
            programFilesDir      = $pfFull
            targetDir            = $targetDir
            stageDir             = $stageDir
            backupDir            = $backupDir
            shell                = $shellPlan
            shellStarted         = $false
            startMenuProgramsDir = $StartMenuProgramsDir
            hadPrevious          = $hadPrevious
            hadLegacyPrevious    = $hadLegacyPrevious
            previousWasComplete  = $true
            previousVersion      = if ($null -ne $previousOwnership) { $previousOwnership.Version } else { $null }
            targetVersion        = $pkgVersion
            committed            = $false
            backupCleanupPending = $false
            lastError            = $null
        }
        Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord

        $swappedToBackup = $false
        $swappedToTarget = $false
        $committed = $false
        $simulatedInterruption = $false

        try {
            # 4. Create protected staging directory and apply restrictive ACLs BEFORE copying any files.
            [void][System.IO.Directory]::CreateDirectory($stageDir)
            $stageElevated = Join-Path $stageDir 'Elevated'
            [void][System.IO.Directory]::CreateDirectory($stageElevated)

            if (-not $SkipAclHardeningForUnprivilegedTest) {
                Set-VergilProtectedDirectoryAcl -DirPath $stageDir
                Set-VergilProtectedDirectoryAcl -DirPath $stageElevated
            }

            # 5. Copy ONLY manifest-validated payload files into the protected staging directory.
            $deployedCheckMap = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
            $inventoryRelHashes = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)

            foreach ($kv in $manifest.GetEnumerator()) {
                $rel = $kv.Key
                $expectedHash = $kv.Value
                $srcPath = Join-Path $pkgFull $rel
                $deployedRel = $null

                if ($rel.StartsWith('Desktop\', [System.StringComparison]::OrdinalIgnoreCase)) {
                    $deployedRel = $rel.Substring('Desktop\'.Length)
                } elseif ($rel.StartsWith('Elevated\', [System.StringComparison]::OrdinalIgnoreCase)) {
                    $deployedRel = $rel
                } elseif (@('THIRD_PARTY_NOTICES.md', 'RELEASE_NOTES.md', 'RELEASE_PROVENANCE.json', 'Uninstall-Vergil.ps1') -contains $rel) {
                    $deployedRel = $rel
                } else {
                    # Install-Vergil.ps1 is verified in manifest, not deployed into Program Files\VERGIL.
                    continue
                }

                $destPath = Join-Path $stageDir $deployedRel
                Copy-VergilFileSafely -SourceFile $srcPath -DestFile $destPath
                $deployedCheckMap.Add($destPath, $expectedHash)
                $inventoryRelHashes.Add($deployedRel, $expectedHash)
            }

            # Copy SHA256SUMS.txt alongside deployed files and include its hash in the persistent inventory.
            $stagedSumsPath = Join-Path $stageDir 'SHA256SUMS.txt'
            Copy-VergilFileSafely -SourceFile (Join-Path $pkgFull 'SHA256SUMS.txt') -DestFile $stagedSumsPath
            $sumsHash = (Get-FileHash -LiteralPath $stagedSumsPath -Algorithm SHA256).Hash.ToLowerInvariant()
            $inventoryRelHashes.Add('SHA256SUMS.txt', $sumsHash)

            # Write persistent installation identity & inventory bound to canonical $targetDir BEFORE ACL hardening.
            $inventory = New-VergilInstallInventory -BoundInstallRoot $targetDir -Version $pkgVersion -GitCommit $pkgCommit -RelativeFileHashes $inventoryRelHashes
            $bytes = [Text.Encoding]::UTF8.GetBytes(($inventory | ConvertTo-Json -Depth 10))
            $scratch = Join-Path $stageDir "inventory.$txId.tmp"
            if (Test-Path -LiteralPath $scratch) { throw 'Inventory scratch path already occupied.' }
            $txRecord['inventoryScratchBytes'] = [Convert]::ToBase64String($bytes)
            Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
            if ($InterruptAfterPhase -eq 'BeforeInventoryCreate') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:BeforeInventoryCreate' }
            $stream = [IO.File]::Open($scratch, 'CreateNew', 'Write', 'None')
            try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
            if ($InterruptAfterPhase -eq 'BeforeInventoryRename') { throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:BeforeInventoryRename' }
            [IO.File]::Move($scratch, (Join-Path $stageDir $script:VergilInventoryFileName))
            $txRecord.Remove('inventoryScratchBytes')
            if ($InterruptAfterPhase -eq 'Staging') {
                $simulatedInterruption = $true
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:Staging'
            }

            # 6. Strip unintended explicit child ACEs, enforce trusted ownership, and verify EVERY staged file.
            if (-not $SkipAclHardeningForUnprivilegedTest) {
                Reset-VergilChildAclsToCleanInheritance -RootDir $stageDir
                Set-VergilProtectedDirectoryAcl -DirPath $stageDir
                Set-VergilProtectedDirectoryAcl -DirPath $stageElevated
                Assert-VergilSubtreeAclAndOwnership -RootDir $stageDir
            } else {
                Assert-VergilSafeSubtree -RootDir $stageDir
            }

            foreach ($kv in $deployedCheckMap.GetEnumerator()) {
                $stagedFile = $kv.Key
                $expectedHash = $kv.Value
                [VergilInstallNative]::AssertSafeFilesystemObject($stagedFile, $false)
                $stagedHash = (Get-FileHash -LiteralPath $stagedFile -Algorithm SHA256).Hash.ToLowerInvariant()
                if (-not [string]::Equals($stagedHash, $expectedHash, [System.StringComparison]::Ordinal)) {
                    throw "Staged integrity verification failed for '$stagedFile'."
                }
            }

            # Verify staged directory satisfies persistent ownership/inventory contract bound to $targetDir.
            [void](Test-VergilInstalledContentOwnership `
                -TargetDir $stageDir `
                -ExpectedInstallRoot $targetDir `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)

            $txRecord['phase'] = 'Staged'
            Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
            if ($InterruptAfterPhase -eq 'Staged') {
                $simulatedInterruption = $true
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:Staged'
            }

            if ($null -ne $BeforeSwapHook) {
                & $BeforeSwapHook $stageDir $targetDir
            }

            # 7. Transactional directory replacement preserving verified previous installation until commit.
            if ($hadPrevious) {
                $txRecord['phase'] = 'MovingTargetToBackup'
                Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
                if ($InterruptAfterPhase -eq 'MovingTargetToBackup') {
                    $simulatedInterruption = $true
                    throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:MovingTargetToBackup'
                }

                [void](Assert-VergilDirectoryMatchesTransactionInventory `
                    -DirPath $targetDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $backupInvPath `
                    -Role PreviousInstallation `
                    -Mode CompleteIntegrity `
                    -AllowLegacy:$hadLegacyPrevious `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
                [System.IO.Directory]::Move($targetDir, $backupDir)
                $swappedToBackup = $true

                $txRecord['phase'] = 'TargetMovedToBackup'
                Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
                if ($InterruptAfterPhase -eq 'TargetMovedToBackup') {
                    $simulatedInterruption = $true
                    throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:TargetMovedToBackup'
                }
            }

            $txRecord['phase'] = 'MovingStageToTarget'
            Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
            if ($InterruptAfterPhase -eq 'MovingStageToTarget') {
                $simulatedInterruption = $true
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:MovingStageToTarget'
            }

            [void](Assert-VergilDirectoryMatchesTransactionInventory `
                -DirPath $stageDir `
                -ExpectedInstallRoot $targetDir `
                -TransactionInventoryPath $stageInvPath `
                -Role ReplacementInstallation `
                -Mode CompleteIntegrity `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
            [System.IO.Directory]::Move($stageDir, $targetDir)
            $swappedToTarget = $true

            $txRecord['phase'] = 'StageMovedToTarget'
            Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
            if ($InterruptAfterPhase -eq 'StageMovedToTarget') {
                $simulatedInterruption = $true
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:StageMovedToTarget'
            }

            if ($null -ne $AfterSwapBeforeCleanupHook) {
                & $AfterSwapBeforeCleanupHook $targetDir $backupDir
            }

            # 8. Final post-swap ownership, inventory & ACL verification on live installation directory.
            [void](Assert-VergilDirectoryMatchesTransactionInventory `
                -DirPath $targetDir `
                -ExpectedInstallRoot $targetDir `
                -TransactionInventoryPath $stageInvPath `
                -Role ReplacementInstallation `
                -Mode CompleteIntegrity `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)

            $txRecord.shellStarted = $true
            Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
            Sync-VergilTransactionShell $txRecord $true ([bool]$SkipAclHardeningForUnprivilegedTest) $InterruptAfterPhase

            # 10. Record durable transaction commitment BEFORE marking $committed = $true or touching backup!
            if ($null -ne $BeforeCommitWriteHook) {
                & $BeforeCommitWriteHook $targetDir $backupDir
            }
            [void](Assert-VergilDirectoryMatchesTransactionInventory `
                -DirPath $targetDir `
                -ExpectedInstallRoot $targetDir `
                -TransactionInventoryPath $stageInvPath `
                -Role ReplacementInstallation `
                -Mode CompleteIntegrity `
                -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
            if ($hadPrevious) { [void](Assert-VergilDirectoryMatchesTransactionInventory -DirPath $backupDir -ExpectedInstallRoot $targetDir -TransactionInventoryPath $backupInvPath -Role PreviousInstallation -Mode CompleteIntegrity -AllowLegacy:$hadLegacyPrevious -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest) }
            Sync-VergilTransactionShell $txRecord $true ([bool]$SkipAclHardeningForUnprivilegedTest) -VerifyOnly
            $commitRecord = [ordered]@{}
            foreach ($k in $txRecord.Keys) { $commitRecord[$k] = $txRecord[$k] }
            $commitRecord['committed'] = $true
            $commitRecord['phase'] = 'Committed'
            Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $commitRecord
            $txRecord = $commitRecord
            $committed = $true
            if ($InterruptAfterPhase -eq 'Committed') {
                $simulatedInterruption = $true
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:Committed'
            }
        }
        catch {
            if ($simulatedInterruption -or ($InterruptAfterPhase -and $_.Exception.Message -eq "SIMULATED_INTERRUPTION_AFTER_PHASE:$InterruptAfterPhase")) {
                # Preserve exact durable transaction journal on disk to simulate abrupt process termination!
                throw
            }

            $installError = $_
            try {
                $reconciled = Invoke-VergilDeploymentRecoveryCore -ProgramFilesDir $pfFull -DeploymentStateDir $lock.StateDir -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest -BeforeRestoreHook $BeforeRestoreHook
                if (!$reconciled.Recovered) { throw 'Missing durable transaction.' }
            } catch {
                throw "Installation failed ($($installError.Exception.Message)) and rollback could NOT be verified ($($_.Exception.Message)). Recoverable transaction state has been preserved."
            }
            if ($reconciled.Action -eq 'CompletedCommittedCleanup') {
                throw 'Recovered a durably committed transaction after a write error. Committed cleanup completed.'
            }
            $rollbackNote = if ($swappedToBackup) {
                ' Previous working VERGIL installation was restored and verified.'
            } elseif ($hadPrevious) {
                ' Existing verified VERGIL installation remained untouched.'
            } else {
                ' No existing installation was modified.'
            }
            throw "Installation failed: $($installError.Exception.Message)$rollbackNote"
        }

        # 11. Post-commit backup cleanup — separated from committed installation outcome!
        $backupCleanupSucceeded = $true
        $cleanupWarning = $null
        if ($swappedToBackup -and (Test-Path -LiteralPath $backupDir)) {
            $txRecord['phase'] = 'CleaningBackup'
            Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
            if ($InterruptAfterPhase -eq 'CleaningBackup') {
                throw 'SIMULATED_INTERRUPTION_AFTER_PHASE:CleaningBackup'
            }

            try {
                if ($FailOnBackupCleanup) {
                    throw 'Simulated post-commit backup cleanup failure (e.g. locked backup file).'
                }
                [void](Assert-VergilDirectoryMatchesTransactionInventory `
                    -DirPath $targetDir `
                    -ExpectedInstallRoot $targetDir `
                    -TransactionInventoryPath $stageInvPath `
                    -Role ReplacementInstallation `
                    -Mode CompleteIntegrity `
                    -SkipAclCheckForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest)
                Remove-VergilVerifiedTransientDir -DirPath $backupDir -ProgramFilesDir $pfFull -AllowedName ("VERGIL.backup.$txId") -ExpectedInstallRoot $targetDir -ExternalInventoryPath $backupInvPath -AllowLegacy:$hadLegacyPrevious -SkipAclHardeningForUnprivilegedTest:$SkipAclHardeningForUnprivilegedTest
                Remove-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -TransactionId $txId
            }
            catch {
                $backupCleanupSucceeded = $false
                $cleanupWarning = "VERGIL installation was committed at '$targetDir', but backup cleanup of '$backupDir' failed: $($_.Exception.Message). Re-run with -RecoverOnly to clean up the leftover backup."
                $txRecord['phase'] = 'CommittedCleanupPending'
                $txRecord['backupCleanupPending'] = $true
                $txRecord['lastError'] = $_.Exception.Message
                Write-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -Record $txRecord
            }
        } else {
            Remove-VergilTransactionRecord -DeploymentStateDir $lock.StateDir -TransactionId $txId
        }

        return New-Object PSObject -Property @{
            TargetDir              = $targetDir
            ElevatedDir            = (Join-Path $targetDir 'Elevated')
            DeployedFiles          = $deployedCheckMap.Count
            Upgraded               = $hadPrevious
            Committed              = $committed
            BackupCleanupSucceeded = $backupCleanupSucceeded
            PendingBackupDir       = if ($backupCleanupSucceeded) { $null } else { $backupDir }
            CleanupWarning         = $cleanupWarning
            RecoveredPriorState    = $recoveryResult.RecoveryNeeded
            Version                = $pkgVersion
        }
    }
    finally {
        Exit-VergilDeploymentLock -LockHandle $lock
    }
}

# Main execution entry point (skipped when dot-sourced for isolated verification tests).
if ($MyInvocation.InvocationName -ne '.') {
    if (-not (Test-VergilIsAdministrator)) {
        throw 'Install-Vergil.ps1 must be run from an elevated PowerShell prompt to deploy into Program Files and enforce restrictive NTFS ACLs.'
    }

    $activeServicing = Get-Process -Name 'sfc', 'dism' -ErrorAction SilentlyContinue
    if ($activeServicing) {
        throw 'Active Windows servicing process (sfc.exe or dism.exe) detected. Wait for servicing to finish before installing, upgrading, or recovering VERGIL.'
    }

    $runningVergil = Get-Process -Name 'Vergil.Desktop', 'Vergil.Launcher', 'Vergil.Elevated' -ErrorAction SilentlyContinue
    if ($runningVergil) {
        throw 'VERGIL is currently running. Close VERGIL (using "Exit VERGIL" from the system tray if minimized) and re-run Install-Vergil.ps1.'
    }

    $paths = Get-VergilFixedSystemPaths

    if ($RecoverOnly) {
        $rec = Invoke-VergilDeploymentRecovery `
            -ProgramFilesDir $paths.ProgramFiles `
            -DeploymentStateDir $paths.DeploymentStateDir
        if ($rec.RecoveryNeeded) {
            Write-Host "VERGIL deployment recovery completed: $($rec.Action) (previous phase: $($rec.PreviousPhase))." -ForegroundColor Green
        } else {
            Write-Host 'No pending VERGIL deployment transaction requires recovery.' -ForegroundColor Cyan
        }
        return
    }

    Write-Host "Validating release package integrity and installing VERGIL (unsigned) to: $($paths.InstallDir)" -ForegroundColor Cyan

    $result = Invoke-VergilStagedInstall `
        -PackageRoot $PSScriptRoot `
        -ProgramFilesDir $paths.ProgramFiles `
        -StartMenuProgramsDir $paths.StartMenuPrograms `
        -DeploymentStateDir $paths.DeploymentStateDir `
        -SkipShortcut:$SkipStartMenuShortcut `
        -AllowLegacyMigration:$AllowLegacyMigration

    Write-Host ''
    Write-Host "VERGIL $($result.Version) installed and verified successfully." -ForegroundColor Green
    Write-Host "  Desktop  : $(Join-Path $result.TargetDir 'Vergil.Desktop.exe') (always runs as standard user)"
    Write-Host "  Elevated : $($result.ElevatedDir) (restrictive Program Files ACLs & ownership verified)"
    Write-Host "  Files    : $($result.DeployedFiles) manifest-verified payload files deployed (inventory recorded)"
    Write-Host '  Data     : %LOCALAPPDATA%\VERGIL preserved untouched'
    Write-Host '  Startup  : Not registered automatically (opt-in inside Settings -> General)'
    if (-not $result.BackupCleanupSucceeded) {
        Write-Warning $result.CleanupWarning
    }
    Write-Host '  Notice   : This is an UNSIGNED educational alpha release. SHA-256 checksums verify integrity only, not cryptographic authenticity.'
    Write-Host '  Next     : Close this elevated prompt and launch VERGIL from the Start Menu as a standard user.'
}
