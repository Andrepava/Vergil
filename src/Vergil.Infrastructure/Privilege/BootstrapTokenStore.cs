using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Vergil.Core.Privilege;

namespace Vergil.Infrastructure.Privilege;

public readonly record struct FileObjectIdentity(uint VolumeSerialNumber, ulong FileIndex)
{
    public string ToCliToken() => $"{VolumeSerialNumber:x8}:{FileIndex:x16}";

    public static bool TryParseCliToken(string? raw, out FileObjectIdentity identity)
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

        identity = new FileObjectIdentity(vol, idx);
        return true;
    }
}

public sealed record BootstrapTokenArtifact(
    string FilePath,
    FileObjectIdentity Identity);

public sealed record BootstrapTokenCleanupResult(
    bool Cleaned,
    bool FileWasMissing,
    string? Error = null);

public interface IBootstrapTokenStore
{
    BootstrapTokenArtifact CreateProtectedTokenFile(string token);
    BootstrapTokenCleanupResult CleanupTokenFile(BootstrapTokenArtifact artifact);
}

/// <summary>
/// Manages standard-user IPC bootstrap token files safely (V-04):
/// 1. Locks the token directory and creates each token file atomically via Win32 CreateFileW(CREATE_NEW)
///    with an explicit protected SECURITY_DESCRIPTOR (current user, Administrators, SYSTEM only) BEFORE
///    a single byte of the secret is written.
/// 2. Records the kernel object identity (VolumeSerialNumber + FileIndex) from the creation handle.
/// 3. Performs deterministic cleanup strictly under the desktop's standard-user identity by re-opening
///    with FILE_FLAG_OPEN_REPARSE_POINT, verifying object identity and single-link status, and deleting
///    via SetFileInformationByHandle(FileDispositionInfo) so path swaps cannot cause unintended deletion.
/// Never logs or exposes token secrets in error messages.
/// </summary>
public sealed class WindowsBootstrapTokenStore : IBootstrapTokenStore
{
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileTypeDisk = 1;
    private const int FileDispositionInfoClass = 4;

    private readonly string _tokenDirectory;
    private readonly Func<SecurityIdentifier?> _currentUserSidProvider;

    public WindowsBootstrapTokenStore(
        string? tokenDirectory = null,
        Func<SecurityIdentifier?>? currentUserSidProvider = null)
    {
        _tokenDirectory = string.IsNullOrWhiteSpace(tokenDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VERGIL",
                "ipc")
            : Path.GetFullPath(tokenDirectory);
        _currentUserSidProvider = currentUserSidProvider ?? (() => WindowsIdentity.GetCurrent().User);
    }

    public BootstrapTokenArtifact CreateProtectedTokenFile(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length != 64 || !IsAsciiHex(token))
        {
            throw new ArgumentException("Bootstrap session token must be a 64-character ASCII hex secret.", nameof(token));
        }

        SecurityIdentifier userSid = _currentUserSidProvider()
            ?? throw new InvalidOperationException("Unable to determine current user SID for bootstrap token protection.");

        EnsureProtectedTokenDirectory(_tokenDirectory, userSid);

        string tokenPath = Path.Combine(_tokenDirectory, $"token-{Guid.NewGuid():N}.tmp");
        byte[] sdBytes = BuildProtectedFileSecurityDescriptor(userSid);
        byte[] tokenBytes = Encoding.ASCII.GetBytes(token);

        IntPtr sdPtr = Marshal.AllocHGlobal(sdBytes.Length);
        try
        {
            Marshal.Copy(sdBytes, 0, sdPtr, sdBytes.Length);
            var sa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = sdPtr,
                bInheritHandle = false
            };

            // Atomic creation with restrictive DACL in place BEFORE writing token bytes.
            IntPtr rawHandle = CreateFileW(
                tokenPath,
                GenericWrite | FileReadAttributes,
                FileShareRead,
                ref sa,
                CreateNew,
                FileAttributeNormal | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (rawHandle == IntPtr.Zero || rawHandle == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"Unable to atomically create protected bootstrap token file (Win32 error {err}).");
            }

            using var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);

            if (GetFileType(safeHandle.DangerousGetHandle()) != FileTypeDisk)
            {
                throw new InvalidOperationException("Bootstrap token target resolved to a non-disk object.");
            }

            if (!GetFileInformationByHandle(safeHandle.DangerousGetHandle(), out ByHandleFileInformation info))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"Unable to query bootstrap token object identity (Win32 error {err}).");
            }

            if ((info.dwFileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory)) != 0 || info.nNumberOfLinks != 1)
            {
                throw new InvalidOperationException("Bootstrap token creation produced an unexpected filesystem object.");
            }

            using (var stream = new FileStream(safeHandle, FileAccess.Write, bufferSize: 128, isAsync: false))
            {
                stream.Write(tokenBytes, 0, tokenBytes.Length);
                stream.Flush(flushToDisk: true);
            }

            ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            return new BootstrapTokenArtifact(tokenPath, new FileObjectIdentity(info.dwVolumeSerialNumber, fileIndex));
        }
        catch
        {
            // Never leave an unverified partial artifact behind; wipe token bytes in memory.
            Array.Clear(tokenBytes, 0, tokenBytes.Length);
            throw;
        }
        finally
        {
            Array.Clear(tokenBytes, 0, tokenBytes.Length);
            Marshal.FreeHGlobal(sdPtr);
        }
    }

    public BootstrapTokenCleanupResult CleanupTokenFile(BootstrapTokenArtifact artifact)
    {
        if (artifact is null || string.IsNullOrWhiteSpace(artifact.FilePath))
        {
            return new BootstrapTokenCleanupResult(false, FileWasMissing: true, "Missing token artifact reference.");
        }

        IntPtr handle = CreateFileW(
            artifact.FilePath,
            DeleteAccess | FileReadAttributes,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileAttributeNormal | FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            if (err is 2 /* ERROR_FILE_NOT_FOUND */ or 3 /* ERROR_PATH_NOT_FOUND */)
            {
                return new BootstrapTokenCleanupResult(true, FileWasMissing: true);
            }
            return new BootstrapTokenCleanupResult(false, FileWasMissing: false, $"Unable to open token file for cleanup (Win32 error {err}).");
        }

        using var safeHandle = new SafeFileHandle(handle, ownsHandle: true);
        try
        {
            if (GetFileType(safeHandle.DangerousGetHandle()) != FileTypeDisk)
            {
                return new BootstrapTokenCleanupResult(false, false, "Cleanup refused: target is not a regular disk file.");
            }

            if (!GetFileInformationByHandle(safeHandle.DangerousGetHandle(), out ByHandleFileInformation info))
            {
                int err = Marshal.GetLastWin32Error();
                return new BootstrapTokenCleanupResult(false, false, $"Cleanup refused: unable to query file identity (Win32 error {err}).");
            }

            if ((info.dwFileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory)) != 0)
            {
                return new BootstrapTokenCleanupResult(false, false, "Cleanup refused: target became a reparse point or directory.");
            }

            if (info.nNumberOfLinks != 1)
            {
                return new BootstrapTokenCleanupResult(false, false, "Cleanup refused: target has multiple hard links.");
            }

            ulong actualIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
            if (info.dwVolumeSerialNumber != artifact.Identity.VolumeSerialNumber
                || actualIndex != artifact.Identity.FileIndex)
            {
                return new BootstrapTokenCleanupResult(false, false, "Cleanup refused: filesystem object identity changed since creation.");
            }

            var disposition = new FileDispositionInfo { DeleteFile = true };
            if (!SetFileInformationByHandle(
                    safeHandle.DangerousGetHandle(),
                    FileDispositionInfoClass,
                    ref disposition,
                    (uint)Marshal.SizeOf<FileDispositionInfo>()))
            {
                int err = Marshal.GetLastWin32Error();
                return new BootstrapTokenCleanupResult(false, false, $"Handle-bound token deletion failed (Win32 error {err}).");
            }

            return new BootstrapTokenCleanupResult(true, FileWasMissing: false);
        }
        catch (Exception ex)
        {
            return new BootstrapTokenCleanupResult(false, false, $"Token cleanup error: {ex.Message}");
        }
    }

    private static void EnsureProtectedTokenDirectory(string directory, SecurityIdentifier userSid)
    {
        if (HasReparsePointInExistingChain(directory))
        {
            throw new InvalidOperationException("IPC token directory chain contains a symbolic link, junction, or reparse point.");
        }

        var dirInfo = Directory.CreateDirectory(directory);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("IPC token directory cannot be a reparse point.");
        }

        var ds = new DirectorySecurity();
        ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        ds.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        dirInfo.SetAccessControl(ds);

        // Verify the directory descriptor enforces our strict token principal policy.
        var reader = new WindowsSecurityDescriptorReader();
        SecurityDescriptorSnapshot snap = reader.ReadNamedFileSecurityDescriptor(directory);
        SecurityDescriptorEvaluationResult eval = TrustedPrincipalPolicy.EvaluateBootstrapTokenDescriptor(snap, userSid.Value, directory);
        if (!eval.IsTrusted)
        {
            throw new InvalidOperationException($"IPC token directory failed security verification: {eval.FailureReason}");
        }
    }

    private static byte[] BuildProtectedFileSecurityDescriptor(SecurityIdentifier userSid)
    {
        var fs = new FileSecurity();
        fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        fs.AddAccessRule(new FileSystemAccessRule(userSid, FileSystemRights.FullControl, AccessControlType.Allow));
        fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
        return fs.GetSecurityDescriptorBinaryForm();
    }

    private static bool HasReparsePointInExistingChain(string fullPath)
    {
        try
        {
            string current = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar);
            while (!string.IsNullOrWhiteSpace(current))
            {
                if (Directory.Exists(current) || File.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    {
                        return true;
                    }
                }

                string? parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || parent.Equals(current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                current = parent;
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsAsciiHex(string value)
    {
        foreach (char c in value)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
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
    private struct FileDispositionInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool DeleteFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        ref SecurityAttributes lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        IntPtr hFile,
        int fileInformationClass,
        ref FileDispositionInfo lpFileInformation,
        uint dwBufferSize);
}
