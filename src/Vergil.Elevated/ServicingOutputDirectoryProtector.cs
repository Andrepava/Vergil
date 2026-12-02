using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Vergil.Core.Privilege;

namespace Vergil.Elevated;

internal sealed record VerifiedServicingDirectory(
    string CanonicalPath,
    uint VolumeSerialNumber,
    ulong FileIndex);

internal sealed record VerifiedEvidenceFileReadResult(
    bool Succeeded,
    bool NotFound,
    byte[]? ContentBytes,
    uint VolumeSerialNumber = 0,
    ulong FileIndex = 0,
    string? Error = null);

internal sealed record DirectoryHandleInspectionResult(
    bool Opened,
    bool IsDirectory,
    bool IsReparsePoint,
    string? CanonicalPath,
    uint VolumeSerialNumber,
    ulong FileIndex,
    SecurityDescriptorSnapshot SecurityDescriptor,
    string? Error = null);

internal enum AtomicDirectoryCreateStatus
{
    Created,
    AlreadyExists,
    Failed
}

internal sealed record AtomicDirectoryCreateResult(
    AtomicDirectoryCreateStatus Status,
    int Win32Error = 0,
    string? Error = null);

/// <summary>
/// Low-level handle-bound directory operations for atomic servicing directory provisioning (R-011A-01).
/// Allows deterministic regression testing of concurrent creation, substitution, and security failures
/// without weakening production security policy.
/// </summary>
internal interface IServicingDirectoryFileSystem
{
    AtomicDirectoryCreateResult CreateDirectoryWithSecurityDescriptor(string path, byte[] securityDescriptorBytes);
    DirectoryHandleInspectionResult InspectDirectoryHandle(string path);
}

internal interface IServicingOutputDirectoryProtector
{
    VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory);
}

/// <summary>
/// Win32 implementation using CreateDirectoryW(path, SECURITY_ATTRIBUTES) for atomic ACL application
/// at creation time and CreateFileW(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT) +
/// GetSecurityInfo + GetFinalPathNameByHandleW + GetFileInformationByHandle on one single handle.
/// </summary>
internal sealed class Win32ServicingDirectoryFileSystem : IServicingDirectoryFileSystem
{
    private const uint FileReadAttributes = 0x00000080;
    private const uint ReadControl = 0x00020000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileNameNormalized = 0x0;
    private const uint VolumeNameDos = 0x0;
    private const int ErrorAlreadyExists = 183;

    private const uint SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const byte AccessAllowedAceType = 0x00;
    private const byte AccessDeniedAceType = 0x01;
    private const byte SystemAuditAceType = 0x02;
    private const byte SystemAlarmAceType = 0x03;
    private const byte InheritOnlyAceFlag = 0x08;
    private const int AclSizeInformationClass = 2;

    public AtomicDirectoryCreateResult CreateDirectoryWithSecurityDescriptor(string path, byte[] securityDescriptorBytes)
    {
        if (securityDescriptorBytes is null || securityDescriptorBytes.Length == 0)
        {
            return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.Failed, 0, "Security descriptor bytes are empty.");
        }

        IntPtr sdPtr = Marshal.AllocHGlobal(securityDescriptorBytes.Length);
        try
        {
            Marshal.Copy(securityDescriptorBytes, 0, sdPtr, securityDescriptorBytes.Length);
            var sa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = sdPtr,
                bInheritHandle = false
            };

            if (CreateDirectoryW(path, ref sa))
            {
                return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.Created);
            }

            int err = Marshal.GetLastWin32Error();
            if (err == ErrorAlreadyExists)
            {
                return new AtomicDirectoryCreateResult(AtomicDirectoryCreateStatus.AlreadyExists, err);
            }

            return new AtomicDirectoryCreateResult(
                AtomicDirectoryCreateStatus.Failed,
                err,
                $"CreateDirectoryW with restrictive security descriptor failed (Win32 error {err}).");
        }
        finally
        {
            Marshal.FreeHGlobal(sdPtr);
        }
    }

    public DirectoryHandleInspectionResult InspectDirectoryHandle(string path)
    {
        IntPtr rawHandle = CreateFileW(
            path,
            FileReadAttributes | ReadControl,
            FileShareReadWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (rawHandle == IntPtr.Zero || rawHandle == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            return new DirectoryHandleInspectionResult(
                Opened: false,
                IsDirectory: false,
                IsReparsePoint: false,
                CanonicalPath: null,
                VolumeSerialNumber: 0,
                FileIndex: 0,
                SecurityDescriptor: new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"Win32 error {err}"),
                Error: $"Unable to open directory handle for '{path}' (Win32 error {err}).");
        }

        using var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);
        IntPtr h = safeHandle.DangerousGetHandle();

        if (!GetFileInformationByHandle(h, out ByHandleFileInformation info))
        {
            int err = Marshal.GetLastWin32Error();
            return new DirectoryHandleInspectionResult(
                Opened: true,
                IsDirectory: false,
                IsReparsePoint: false,
                CanonicalPath: null,
                VolumeSerialNumber: 0,
                FileIndex: 0,
                SecurityDescriptor: new SecurityDescriptorSnapshot(false, null, false, Array.Empty<SecurityDescriptorAce>(), $"Win32 error {err}"),
                Error: $"GetFileInformationByHandle failed for '{path}' (Win32 error {err}).");
        }

        bool isReparse = (info.dwFileAttributes & FileAttributeReparsePoint) != 0;
        bool isDir = (info.dwFileAttributes & FileAttributeDirectory) != 0;
        ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;

        string? canonical = TryGetFinalPath(h, out string resolved) ? resolved : null;
        SecurityDescriptorSnapshot sd = ReadHandleSecurityDescriptorNative(h);

        return new DirectoryHandleInspectionResult(
            Opened: true,
            IsDirectory: isDir,
            IsReparsePoint: isReparse,
            CanonicalPath: canonical,
            VolumeSerialNumber: info.dwVolumeSerialNumber,
            FileIndex: fileIndex,
            SecurityDescriptor: sd);
    }

    /// <summary>
    /// R-011B-01: Handle-bound verification and bounded read of a worker-side servicing evidence file.
    /// Opens ONE Win32 handle with FILE_FLAG_OPEN_REPARSE_POINT and validates reparse-point safety,
    /// non-directory type, canonical parent directory, file identity, maximum size, and owner/ACL
    /// BEFORE reading bytes from that exact handle.
    /// </summary>
    internal static VerifiedEvidenceFileReadResult ReadVerifiedEvidenceFile(
        string fullPath,
        VerifiedServicingDirectory expectedParentDir,
        int maxBytes,
        bool enforceTrustedAcl)
    {
        const uint FileGenericReadAccess = 0x00120089;
        const uint FileShareReadOnly = 0x00000001;
        const int ErrorFileNotFound = 2;
        const int ErrorPathNotFound = 3;

        IntPtr rawHandle = CreateFileW(
            fullPath,
            FileGenericReadAccess | ReadControl,
            FileShareReadOnly,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (rawHandle == IntPtr.Zero || rawHandle == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            if (err is ErrorFileNotFound or ErrorPathNotFound)
            {
                return new VerifiedEvidenceFileReadResult(false, NotFound: true, null, Error: "Evidence file does not exist.");
            }
            return new VerifiedEvidenceFileReadResult(false, NotFound: false, null, Error: $"Unable to open evidence file handle (Win32 error {err}).");
        }

        using var safeHandle = new SafeFileHandle(rawHandle, ownsHandle: true);
        IntPtr h = safeHandle.DangerousGetHandle();

        if (!GetFileInformationByHandle(h, out ByHandleFileInformation info))
        {
            int err = Marshal.GetLastWin32Error();
            return new VerifiedEvidenceFileReadResult(false, false, null, Error: $"GetFileInformationByHandle failed on evidence file (Win32 error {err}).");
        }

        if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
        {
            return new VerifiedEvidenceFileReadResult(false, false, null, Error: "Rejected evidence file: file is a reparse point/symlink.");
        }

        if ((info.dwFileAttributes & FileAttributeDirectory) != 0)
        {
            return new VerifiedEvidenceFileReadResult(false, false, null, Error: "Rejected evidence file: target is a directory.");
        }

        if (!TryGetFinalPath(h, out string canonicalFilePath) || string.IsNullOrWhiteSpace(canonicalFilePath))
        {
            return new VerifiedEvidenceFileReadResult(false, false, null, Error: "Rejected evidence file: unable to resolve canonical path from handle.");
        }

        string? actualParent = Path.GetDirectoryName(canonicalFilePath)?.TrimEnd(Path.DirectorySeparatorChar);
        string expectedParent = expectedParentDir.CanonicalPath.TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(actualParent)
            || !actualParent.Equals(expectedParent, StringComparison.OrdinalIgnoreCase))
        {
            return new VerifiedEvidenceFileReadResult(false, false, null, Error: "Rejected evidence file: canonical path is outside the verified servicing directory.");
        }

        ulong fileSize = ((ulong)info.nFileSizeHigh << 32) | info.nFileSizeLow;
        if (fileSize == 0 || fileSize > (ulong)maxBytes)
        {
            return new VerifiedEvidenceFileReadResult(false, false, null, Error: $"Rejected evidence file: size {fileSize} bytes is empty or exceeds maximum {maxBytes} bytes.");
        }

        if (enforceTrustedAcl)
        {
            SecurityDescriptorSnapshot sd = ReadHandleSecurityDescriptorNative(h);
            SecurityDescriptorEvaluationResult policy = TrustedPrincipalPolicy.Evaluate(
                sd,
                SecurityDescriptorScope.ApplicationOwned,
                canonicalFilePath);
            if (!policy.IsTrusted)
            {
                return new VerifiedEvidenceFileReadResult(false, false, null, Error: $"Rejected untrusted evidence file ACL/owner: {policy.FailureReason}");
            }
        }

        ulong fileIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;

        using var fs = new FileStream(safeHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
        int expectedLen = checked((int)fileSize);
        byte[] buffer = new byte[expectedLen + 1];
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int n = fs.Read(buffer, totalRead, buffer.Length - totalRead);
            if (n <= 0) break;
            totalRead += n;
            if (totalRead > maxBytes)
            {
                return new VerifiedEvidenceFileReadResult(false, false, null, Error: $"Rejected evidence file: read exceeded maximum {maxBytes} bytes.");
            }
        }

        if (totalRead == 0)
        {
            return new VerifiedEvidenceFileReadResult(false, false, null, Error: "Rejected evidence file: empty content.");
        }

        byte[] content = totalRead == buffer.Length ? buffer : buffer[..totalRead];
        return new VerifiedEvidenceFileReadResult(
            Succeeded: true,
            NotFound: false,
            ContentBytes: content,
            VolumeSerialNumber: info.dwVolumeSerialNumber,
            FileIndex: fileIndex);
    }

    internal static SecurityDescriptorSnapshot ReadHandleSecurityDescriptorNative(IntPtr handle)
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
            if (sd != IntPtr.Zero) LocalFree(sd);
        }
    }

    internal static bool TryGetFinalPath(IntPtr handle, out string canonicalPath)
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

    private static string? TrySidPointerToString(IntPtr sidPtr)
    {
        if (sidPtr == IntPtr.Zero) return null;
        try { return new SecurityIdentifier(sidPtr).Value; }
        catch { return null; }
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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string lpPathName, ref SecurityAttributes lpSecurityAttributes);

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr hFile, out ByHandleFileInformation lpFileInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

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

/// <summary>
/// Enforces atomic, fail-closed protection for Windows servicing output capture directories (V-05 / R-011A-01):
/// - Validates all Windows-managed ancestors by opened handle (drive root, ProgramData root).
/// - Creates missing application-owned directories ATOMICALLY with a restrictive Administrators + SYSTEM
///   protected security descriptor supplied at CreateDirectoryW time (no unprotected creation window).
/// - NEVER repairs, modifies ACLs on, or takes ownership of pre-existing directories; existing directories
///   (including concurrently created ones) must already satisfy full ApplicationOwned ownership and DACL policy
///   on an opened handle or fail closed immediately.
/// - Returns the verified handle-bound (CanonicalPath, VolumeSerialNumber, FileIndex) identity so capture-file
///   creation verifies it operates on the exact validated directory object.
/// </summary>
internal sealed class WindowsServicingOutputDirectoryProtector : IServicingOutputDirectoryProtector
{
    private readonly IServicingDirectoryFileSystem _fileSystem;
    private readonly Func<byte[]> _securityDescriptorBuilder;
    private readonly string _programDataRoot;

    public WindowsServicingOutputDirectoryProtector(
        IServicingDirectoryFileSystem? fileSystem = null,
        Func<byte[]>? securityDescriptorBuilder = null,
        string? programDataRoot = null)
    {
        _fileSystem = fileSystem ?? new Win32ServicingDirectoryFileSystem();
        _securityDescriptorBuilder = securityDescriptorBuilder ?? BuildProtectedDirectorySecurityDescriptor;
        _programDataRoot = string.IsNullOrWhiteSpace(programDataRoot)
            ? Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)).TrimEnd(Path.DirectorySeparatorChar)
            : Path.GetFullPath(programDataRoot).TrimEnd(Path.DirectorySeparatorChar);
    }

    public VerifiedServicingDirectory EnsureAndValidateProtectedDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("Servicing output directory path is empty.");
        }

        string fullPath = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        if (fullPath.Length < 4
            || !char.IsAsciiLetter(fullPath[0])
            || fullPath[1] != ':'
            || fullPath[2] != '\\')
        {
            throw new InvalidOperationException($"Servicing output directory '{directory}' must be a local drive-letter absolute path.");
        }

        // Build ordered ancestor chain from drive root down to target directory.
        var chain = new List<string>();
        string? cursor = fullPath;
        while (!string.IsNullOrWhiteSpace(cursor))
        {
            chain.Add(cursor);
            string? parent = Path.GetDirectoryName(cursor);
            if (string.IsNullOrEmpty(parent) || parent.Equals(cursor, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            cursor = parent;
        }
        chain.Reverse();

        // 1. Validate drive root (e.g., C:\) via opened handle.
        var verifiedChain = new List<(string Path, SecurityDescriptorScope Scope, VerifiedServicingDirectory Identity)>();
        string driveRoot = chain[0];
        verifiedChain.Add((driveRoot, SecurityDescriptorScope.WindowsDriveRoot,
            ValidateExistingDirectoryByHandle(driveRoot, SecurityDescriptorScope.WindowsDriveRoot)));

        bool isUnderProgramData = fullPath.StartsWith(_programDataRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        byte[] protectedSdBytes;
        try
        {
            protectedSdBytes = _securityDescriptorBuilder();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to build restrictive servicing directory security descriptor: {ex.Message}", ex);
        }

        if (protectedSdBytes is null || protectedSdBytes.Length == 0)
        {
            throw new InvalidOperationException("Servicing directory security descriptor builder returned an empty descriptor.");
        }

        VerifiedServicingDirectory? leafVerified = null;

        for (int i = 1; i < chain.Count; i++)
        {
            string segment = chain[i].TrimEnd(Path.DirectorySeparatorChar);

            if (isUnderProgramData && segment.Equals(_programDataRoot, StringComparison.OrdinalIgnoreCase))
            {
                VerifiedServicingDirectory pdId = ValidateExistingDirectoryByHandle(segment, SecurityDescriptorScope.WindowsProgramDataRoot);
                verifiedChain.Add((segment, SecurityDescriptorScope.WindowsProgramDataRoot, pdId));
                continue;
            }

            if (isUnderProgramData && _programDataRoot.StartsWith(segment + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                VerifiedServicingDirectory ancestorId = ValidateExistingDirectoryByHandle(segment, SecurityDescriptorScope.ApplicationOwned);
                verifiedChain.Add((segment, SecurityDescriptorScope.ApplicationOwned, ancestorId));
                continue;
            }

            // Application-owned directory segment (e.g., ProgramData\VERGIL and ProgramData\VERGIL\servicing):
            // Attempt atomic creation with restrictive security descriptor FIRST (handles concurrent creation safely).
            AtomicDirectoryCreateResult createResult = _fileSystem.CreateDirectoryWithSecurityDescriptor(segment, protectedSdBytes);
            if (createResult.Status == AtomicDirectoryCreateStatus.Failed)
            {
                throw new InvalidOperationException(
                    $"Failed to atomically create protected servicing directory '{segment}': {createResult.Error ?? $"Win32 error {createResult.Win32Error}"}");
            }

            // Whether newly created OR already existing (including concurrent creation),
            // strictly verify via ONE opened handle under full ApplicationOwned policy.
            // NEVER modify or silently repair an existing directory!
            leafVerified = ValidateExistingDirectoryByHandle(segment, SecurityDescriptorScope.ApplicationOwned);
            verifiedChain.Add((segment, SecurityDescriptorScope.ApplicationOwned, leafVerified));
        }

        if (leafVerified is null)
        {
            throw new InvalidOperationException($"Unable to resolve verified servicing directory for '{directory}'.");
        }

        // 2. Re-verify object identity (VolumeSerialNumber, FileIndex, CanonicalPath) across the entire chain
        //    to detect any ancestor or leaf directory substitution that occurred during provisioning (R-011A-01).
        foreach (var (segPath, segScope, initialIdentity) in verifiedChain)
        {
            VerifiedServicingDirectory rechecked = ValidateExistingDirectoryByHandle(segPath, segScope);
            if (rechecked.VolumeSerialNumber != initialIdentity.VolumeSerialNumber
                || rechecked.FileIndex != initialIdentity.FileIndex
                || !rechecked.CanonicalPath.Equals(initialIdentity.CanonicalPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Servicing directory identity changed during provisioning for '{segPath}' (possible directory substitution).");
            }
        }

        return leafVerified;
    }

    private VerifiedServicingDirectory ValidateExistingDirectoryByHandle(string expectedPath, SecurityDescriptorScope scope)
    {
        DirectoryHandleInspectionResult inspection = _fileSystem.InspectDirectoryHandle(expectedPath);
        if (!inspection.Opened)
        {
            throw new InvalidOperationException(
                $"Servicing directory security validation failed: {inspection.Error ?? $"unable to open '{expectedPath}'"}");
        }

        if (inspection.IsReparsePoint)
        {
            throw new InvalidOperationException($"Servicing directory '{expectedPath}' cannot be a symbolic link, junction, or reparse point.");
        }

        if (!inspection.IsDirectory)
        {
            throw new InvalidOperationException($"Servicing path '{expectedPath}' is not a directory.");
        }

        string normalizedExpected = expectedPath.Length == 3 && expectedPath[1] == ':' && expectedPath[2] == '\\'
            ? expectedPath
            : expectedPath.TrimEnd(Path.DirectorySeparatorChar);

        string normalizedCanonical = string.IsNullOrWhiteSpace(inspection.CanonicalPath)
            ? string.Empty
            : (inspection.CanonicalPath.Length == 3 && inspection.CanonicalPath[1] == ':' && inspection.CanonicalPath[2] == '\\'
                ? inspection.CanonicalPath
                : inspection.CanonicalPath.TrimEnd(Path.DirectorySeparatorChar));

        if (string.IsNullOrEmpty(normalizedCanonical)
            || !normalizedCanonical.Equals(normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Servicing directory '{expectedPath}' resolved to unexpected canonical path '{inspection.CanonicalPath ?? "<unresolved>"}' (possible redirection or substitution).");
        }

        SecurityDescriptorEvaluationResult eval = TrustedPrincipalPolicy.Evaluate(
            inspection.SecurityDescriptor,
            scope,
            expectedPath);

        if (!eval.IsTrusted)
        {
            throw new InvalidOperationException(
                $"Servicing directory '{expectedPath}' failed strict security policy ({scope}): {eval.FailureReason}");
        }

        return new VerifiedServicingDirectory(
            normalizedCanonical,
            inspection.VolumeSerialNumber,
            inspection.FileIndex);
    }

    internal static byte[] BuildProtectedDirectorySecurityDescriptor()
    {
        var ds = new DirectorySecurity();
        ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        ds.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        ds.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            inherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return ds.GetSecurityDescriptorBinaryForm();
    }
}
