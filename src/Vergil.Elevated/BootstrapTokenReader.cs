using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Vergil.Core.Privilege;

namespace Vergil.Elevated;

internal enum BootstrapTokenReadFailure
{
    None = 0,
    InvalidPath = 5,
    UnsafeObjectOrSecurity = 5,
    OversizedOrIoFailure = 6,
    InvalidTokenFormat = 7
}

internal sealed record BootstrapTokenReadResult(
    bool Succeeded,
    string? Token,
    BootstrapTokenReadFailure FailureCode,
    string? Error);

/// <summary>
/// Handle-bound, bounded reader for IPC bootstrap session tokens inside Vergil.Elevated (V-04).
/// Opens ONE Win32 handle with FILE_FLAG_OPEN_REPARSE_POINT and FILE_SHARE_READ only, validates
/// object type, attributes, single-link count, optional launcher-pinned (VolumeSerial, FileIndex),
/// canonical path, owner SID, and restrictive DACL on THAT SAME HANDLE, reads at most MaxTokenFileBytes
/// from THAT SAME HANDLE, and NEVER deletes the user-controlled pathname from the elevated process.
/// </summary>
internal static class BootstrapTokenReader
{
    internal const int ExpectedHexTokenLength = 64;
    internal const int MaxTokenFileBytes = 128;

    private const uint GenericRead = 0x80000000;
    private const uint ReadControl = 0x00020000;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileTypeDisk = 1;
    private const uint FileNameNormalized = 0x0;
    private const uint VolumeNameDos = 0x0;

    private const uint SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const byte AccessAllowedAceType = 0x00;
    private const byte AccessDeniedAceType = 0x01;
    private const byte SystemAuditAceType = 0x02;
    private const byte SystemAlarmAceType = 0x03;
    private const byte InheritOnlyAceFlag = 0x08;
    private const int AclSizeInformationClass = 2;

    internal static BootstrapTokenReadResult ReadAndValidateToken(
        string tokenFilePath,
        SecurityIdentifier callerSid,
        (uint VolumeSerial, ulong FileIndex)? expectedIdentity = null)
    {
        if (string.IsNullOrWhiteSpace(tokenFilePath))
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.InvalidPath, "Token path is empty.");
        }

        string fullTokenPath;
        try
        {
            fullTokenPath = Path.GetFullPath(tokenFilePath);
        }
        catch
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.InvalidPath, "Token path is malformed.");
        }

        if (tokenFilePath.Length < 3 || !char.IsAsciiLetter(tokenFilePath[0]) || tokenFilePath[1] != ':'
            || tokenFilePath[2] != '\\' || tokenFilePath.AsSpan(2).Contains(':')
            || !string.Equals(tokenFilePath, fullTokenPath, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(fullTokenPath).StartsWith("token-", StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(fullTokenPath)?.EndsWith(@"\VERGIL\ipc", StringComparison.OrdinalIgnoreCase) != true
            || !fullTokenPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || HasReparsePointInParentChain(fullTokenPath))
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.InvalidPath, "Token path shape or parent chain failed validation.");
        }

        // Open ONE handle without following reparse points and without granting concurrent write/delete sharing.
        IntPtr rawHandle = CreateFileW(
            fullTokenPath,
            GenericRead | ReadControl,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (rawHandle == IntPtr.Zero || rawHandle == new IntPtr(-1))
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, "Unable to open bootstrap token handle.");
        }

        using var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);
        IntPtr h = safeHandle.DangerousGetHandle();

        if (GetFileType(h) != FileTypeDisk)
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, "Bootstrap token object is not a regular disk file.");
        }

        if (!GetFileInformationByHandle(h, out ByHandleFileInformation info))
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, "Unable to inspect bootstrap token handle metadata.");
        }

        if ((info.dwFileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory)) != 0)
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, "Bootstrap token object is a reparse point or directory.");
        }

        if (info.nNumberOfLinks != 1)
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, "Bootstrap token object has multiple hard links.");
        }

        ulong actualIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
        if (expectedIdentity.HasValue)
        {
            if (info.dwVolumeSerialNumber != expectedIdentity.Value.VolumeSerial
                || actualIndex != expectedIdentity.Value.FileIndex)
            {
                return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, "Bootstrap token object identity changed since launcher verification.");
            }
        }

        ulong fileSize = ((ulong)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        if (fileSize == 0 || fileSize > MaxTokenFileBytes)
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.OversizedOrIoFailure, "Bootstrap token file is empty or exceeds maximum allowed size.");
        }

        // Verify canonical path of the opened handle matches the expected normalized path.
        if (!TryGetFinalPath(h, out string canonicalPath)
            || !canonicalPath.Equals(fullTokenPath, StringComparison.OrdinalIgnoreCase))
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, "Bootstrap token handle canonical path mismatch.");
        }

        // Verify owner SID and restrictive DACL on THIS EXACT HANDLE (no pathname re-query).
        SecurityDescriptorSnapshot sdSnapshot = ReadHandleSecurityDescriptor(h);
        SecurityDescriptorEvaluationResult sdEval = TrustedPrincipalPolicy.EvaluateBootstrapTokenDescriptor(sdSnapshot, callerSid.Value, fullTokenPath);
        if (!sdEval.IsTrusted)
        {
            return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.UnsafeObjectOrSecurity, sdEval.FailureReason ?? "Bootstrap token security descriptor failed validation.");
        }

        // Bounded read directly from THIS EXACT HANDLE (reads at most MaxTokenFileBytes + 1).
        byte[] buffer = new byte[MaxTokenFileBytes + 1];
        int totalRead = 0;
        try
        {
            while (totalRead < buffer.Length)
            {
                if (!ReadFile(h, buffer, totalRead, (uint)(buffer.Length - totalRead), out uint chunkRead))
                {
                    return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.OversizedOrIoFailure, "Failed to read bootstrap token from handle.");
                }

                if (chunkRead == 0)
                {
                    break;
                }

                totalRead += checked((int)chunkRead);
                if (totalRead > MaxTokenFileBytes)
                {
                    return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.OversizedOrIoFailure, "Bootstrap token exceeded maximum byte limit during read.");
                }
            }

            string rawToken = Encoding.ASCII.GetString(buffer, 0, totalRead).Trim();
            if (rawToken.Length != ExpectedHexTokenLength || !IsAsciiHex(rawToken))
            {
                return new BootstrapTokenReadResult(false, null, BootstrapTokenReadFailure.InvalidTokenFormat, "Bootstrap token format is invalid.");
            }

            return new BootstrapTokenReadResult(true, rawToken, BootstrapTokenReadFailure.None, null);
        }
        finally
        {
            Array.Clear(buffer, 0, buffer.Length);
        }
    }

    internal static bool TryParseTokenIdentityArg(string? raw, out (uint VolumeSerial, ulong FileIndex) identity)
    {
        identity = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string[] parts = raw.Split(':');
        if (parts.Length != 2 || parts[0].Length != 8 || parts[1].Length != 16)
        {
            return false;
        }

        if (!uint.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out uint vol)
            || !ulong.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out ulong idx))
        {
            return false;
        }

        if (vol == 0 && idx == 0)
        {
            return false;
        }

        identity = (vol, idx);
        return true;
    }

    private static bool ReadFile(IntPtr handle, byte[] buffer, int offset, uint count, out uint bytesRead)
    {
        bytesRead = 0;
        GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            IntPtr ptr = IntPtr.Add(pin.AddrOfPinnedObject(), offset);
            return ReadFileNative(handle, ptr, count, out bytesRead, IntPtr.Zero);
        }
        finally
        {
            pin.Free();
        }
    }

    private static bool TryGetFinalPath(IntPtr handle, out string canonicalPath)
    {
        canonicalPath = string.Empty;
        char[] buf = new char[1024];
        uint len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, FileNameNormalized | VolumeNameDos);
        if (len == 0 || len >= buf.Length)
        {
            return false;
        }

        string raw = new(buf, 0, (int)len);
        if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            canonicalPath = @"\\" + raw[8..];
        }
        else if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            canonicalPath = raw[4..];
        }
        else
        {
            canonicalPath = raw;
        }
        return true;
    }

    private static bool HasReparsePointInParentChain(string fullPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrWhiteSpace(dir))
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
                string? parent = Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(parent) || parent.Equals(dir, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                dir = parent;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static SecurityDescriptorSnapshot ReadHandleSecurityDescriptor(IntPtr handle)
    {
        IntPtr sd = IntPtr.Zero;
        try
        {
            uint status = GetSecurityInfo(
                handle,
                SeFileObject,
                OwnerSecurityInformation | DaclSecurityInformation,
                out IntPtr ownerSidPtr,
                out _,
                out IntPtr daclPtr,
                out _,
                out sd);

            if (status != 0 || sd == IntPtr.Zero)
            {
                return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"GetSecurityInfo failed ({status}).");
            }

            string? ownerSid = TrySidPointerToString(ownerSidPtr);
            if (string.IsNullOrWhiteSpace(ownerSid))
            {
                return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), "Unable to resolve owner SID.");
            }

            if (daclPtr == IntPtr.Zero)
            {
                return new SecurityDescriptorSnapshot(true, ownerSid, HasDacl: false, Array.Empty<SecurityDescriptorAce>(), "NULL DACL.");
            }

            var aclInfo = new AclSizeInformation();
            if (!GetAclInformation(daclPtr, ref aclInfo, (uint)Marshal.SizeOf<AclSizeInformation>(), AclSizeInformationClass))
            {
                return new SecurityDescriptorSnapshot(false, ownerSid, false, Array.Empty<SecurityDescriptorAce>(), "GetAclInformation failed.");
            }

            var aces = new List<SecurityDescriptorAce>(checked((int)aclInfo.AceCount));
            for (uint i = 0; i < aclInfo.AceCount; i++)
            {
                if (!GetAce(daclPtr, i, out IntPtr acePtr) || acePtr == IntPtr.Zero)
                {
                    return new SecurityDescriptorSnapshot(false, ownerSid, false, Array.Empty<SecurityDescriptorAce>(), "GetAce failed.");
                }

                AceHeader header = Marshal.PtrToStructure<AceHeader>(acePtr);
                bool isInheritOnly = (header.AceFlags & InheritOnlyAceFlag) != 0;
                if (header.AceType == AccessAllowedAceType)
                {
                    uint mask = unchecked((uint)Marshal.ReadInt32(acePtr, 4));
                    string? sid = TrySidPointerToString(IntPtr.Add(acePtr, 8));
                    aces.Add(new SecurityDescriptorAce(sid, mask, IsAllowAce: true, IsInheritOnly: isInheritOnly));
                }
                else if (header.AceType is AccessDeniedAceType or SystemAuditAceType or SystemAlarmAceType)
                {
                    aces.Add(new SecurityDescriptorAce(null, 0, IsAllowAce: false, IsInheritOnly: isInheritOnly));
                }
                else
                {
                    aces.Add(new SecurityDescriptorAce(null, 0, IsAllowAce: true, IsInheritOnly: isInheritOnly, IsUnsupportedAllowAceType: true));
                }
            }

            return new SecurityDescriptorSnapshot(true, ownerSid, HasDacl: true, aces);
        }
        catch (Exception ex)
        {
            return new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), ex.Message);
        }
        finally
        {
            if (sd != IntPtr.Zero)
            {
                LocalFree(sd);
            }
        }
    }

    private static string? TrySidPointerToString(IntPtr sidPtr)
    {
        if (sidPtr == IntPtr.Zero) return null;
        try { return new SecurityIdentifier(sidPtr).Value; }
        catch { return null; }
    }

    private static bool IsAsciiHex(string value)
    {
        foreach (char c in value)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return value.Length > 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint dwFileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AceHeader
    {
        public byte AceType;
        public byte AceFlags;
        public ushort AceSize;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr hFile, out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", EntryPoint = "ReadFile", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFileNative(
        IntPtr hFile,
        IntPtr lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetSecurityInfo(
        IntPtr handle,
        uint objectType,
        uint securityInfo,
        out IntPtr ppsidOwner,
        out IntPtr ppsidGroup,
        out IntPtr ppDacl,
        out IntPtr ppSacl,
        out IntPtr ppSecurityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAclInformation(IntPtr pAcl, ref AclSizeInformation pAclInformation, uint nAclInformationLength, int dwAclInformationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAce(IntPtr pAcl, uint dwAceIndex, out IntPtr pAce);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
