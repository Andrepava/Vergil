using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Vergil.Elevated;

/// <summary>
/// Launches ONLY authorized Windows servicing processes (SFC / DISM) detached from Vergil.Launcher's
/// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE Job Object via Win32 CreateProcessW(CREATE_BREAKAWAY_FROM_JOB),
/// using PROC_THREAD_ATTRIBUTE_HANDLE_LIST to inherit strictly an exclusively created file-backed
/// stdout/stderr handle and NUL stdin.
///
/// Guarantees:
/// - Closing VERGIL, switching monitoring modes, IPC disconnects, worker exit, or launcher crashes NEVER
///   forcibly terminate an active Windows servicing process or break its stdout/stderr handles.
/// - Fails closed if CREATE_BREAKAWAY_FROM_JOB is rejected (never runs servicing inside a kill-on-close job).
/// - Creates output capture files strictly with CREATE_NEW | FILE_FLAG_OPEN_REPARSE_POINT and FILE_SHARE_READ only,
///   preventing overwrites, collisions, and symlink redirection.
/// - Non-servicing processes do not use this launcher and remain contained in Vergil.Launcher's Job Object.
/// </summary>
internal static class ServicingProcessLauncher
{
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const int ProcThreadAttributeHandleList = 0x00020002;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileGenericWrite = 0x00120116; // STANDARD_RIGHTS_WRITE | FILE_WRITE_DATA | FILE_WRITE_ATTRIBUTES | FILE_WRITE_EA | FILE_APPEND_DATA | SYNCHRONIZE
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int FileDispositionInfoClass = 4;
    private const int ErrorFileExists = 80;

    internal sealed class DetachedServicingHandle : IDisposable
    {
        public required int ProcessId { get; init; }
        public required SafeProcessHandle ProcessHandle { get; init; }
        public required string OutputFilePath { get; init; }
        public long? ProcessCreationTime100ns { get; init; }
        public DateTimeOffset? ProcessCreationTimeUtc { get; init; }
        public uint? CaptureFileVolumeSerial { get; init; }
        public ulong? CaptureFileIndex { get; init; }

        public bool WaitForExit(int millisecondsTimeout)
        {
            const uint WaitObject0 = 0x00000000u;
            const uint WaitTimeout = 0x00000102u;

            if (ProcessHandle.IsClosed || ProcessHandle.IsInvalid)
            {
                throw new InvalidOperationException("Detached servicing process handle is closed or invalid; termination cannot be verified.");
            }

            uint wait = WaitForSingleObject(ProcessHandle.DangerousGetHandle(), millisecondsTimeout < 0 ? 0xFFFFFFFFu : (uint)millisecondsTimeout);
            if (wait == WaitObject0)
            {
                return true;
            }
            if (wait == WaitTimeout)
            {
                return false;
            }

            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"WaitForSingleObject failed on detached servicing process handle (result 0x{wait:X8}, Win32 error {err}); termination cannot be verified.");
        }

        public bool TryGetExitCode(out int exitCode)
        {
            if (ProcessHandle.IsClosed || ProcessHandle.IsInvalid)
            {
                exitCode = -1;
                return false;
            }
            if (GetExitCodeProcess(ProcessHandle.DangerousGetHandle(), out uint code) && code != 259u /* STILL_ACTIVE */)
            {
                exitCode = unchecked((int)code);
                return true;
            }
            exitCode = -1;
            return false;
        }

        /// <summary>
        /// Releases only our handle to the process; NEVER terminates the Windows servicing process.
        /// </summary>
        public void Dispose()
        {
            ProcessHandle.Dispose();
        }
    }

    internal static DetachedServicingHandle StartDetached(
        string executablePath,
        string arguments,
        string workingDirectory,
        string outputDirectory,
        string jobId,
        bool applyRestrictiveFileAcl = false,
        VerifiedServicingDirectory? verifiedDirectory = null) =>
        StartInternal(
            executablePath,
            arguments,
            workingDirectory,
            outputDirectory,
            jobId,
            applyRestrictiveFileAcl,
            verifiedDirectory,
            requireBreakawayFromJob: true);

    /// <summary>
    /// Internal test entry point that runs the IDENTICAL production capture-file creation,
    /// handle narrowing, handle-list restriction, and pre-launch cleanup path, allowing
    /// non-destructive live capture-file read tests inside CI/test-runner Job Objects that
    /// disallow CREATE_BREAKAWAY_FROM_JOB. Production code ALWAYS calls StartDetached().
    /// </summary>
    internal static DetachedServicingHandle StartForCaptureSharingTest(
        string executablePath,
        string arguments,
        string workingDirectory,
        string outputDirectory,
        string jobId,
        bool requireBreakawayFromJob,
        bool applyRestrictiveFileAcl = false,
        VerifiedServicingDirectory? verifiedDirectory = null) =>
        StartInternal(
            executablePath,
            arguments,
            workingDirectory,
            outputDirectory,
            jobId,
            applyRestrictiveFileAcl,
            verifiedDirectory,
            requireBreakawayFromJob);

    private static DetachedServicingHandle StartInternal(
        string executablePath,
        string arguments,
        string workingDirectory,
        string outputDirectory,
        string jobId,
        bool applyRestrictiveFileAcl,
        VerifiedServicingDirectory? verifiedDirectory,
        bool requireBreakawayFromJob)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        if (!IsValidJobIdToken(jobId))
        {
            throw PreExecutionRejectionMarker.Create("Servicing jobId contains invalid characters.");
        }

        // Verify directory handle before capture-file creation (rejects missing dir, reparse point, or substituted object identity).
        try
        {
            VerifyOutputDirectoryHandle(outputDirectory, verifiedDirectory);
        }
        catch (Exception ex)
        {
            PreExecutionRejectionMarker.Mark(ex);
            throw;
        }

        string outputPath = Path.Combine(outputDirectory, $"servicing-{jobId}.log");

        IntPtr fileSdPtr = IntPtr.Zero;
        if (applyRestrictiveFileAcl)
        {
            byte[] sdBytes = BuildRestrictiveCaptureFileSecurityDescriptor();
            fileSdPtr = Marshal.AllocHGlobal(sdBytes.Length);
            Marshal.Copy(sdBytes, 0, fileSdPtr, sdBytes.Length);
        }

        IntPtr hOutFile = IntPtr.Zero;
        IntPtr hChildOut = IntPtr.Zero;
        IntPtr hNulIn = IntPtr.Zero;
        bool processStarted = false;

        try
        {
            var outputSa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = fileSdPtr,
                bInheritHandle = false // Parent-only handle (holds DELETE strictly for pre-launch handle-bound cleanup).
            };

            // Exclusive creation (CREATE_NEW) + no reparse-point traversal + FILE_SHARE_READ only.
            // Include DELETE access on the parent-only handle so we can safely unlink by handle if post-create
            // verification or CreateProcessW fails. Child processes never inherit DELETE access (see hChildOut below).
            hOutFile = CreateFileW(
                outputPath,
                GenericWrite | DeleteAccess | FileReadAttributes,
                FileShareRead,
                ref outputSa,
                CreateNew,
                FileAttributeNormal | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (hOutFile == IntPtr.Zero || hOutFile == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ErrorFileExists)
                {
                    throw new InvalidOperationException(
                        $"Servicing output capture file already exists (refusing to overwrite '{Path.GetFileName(outputPath)}').");
                }
                throw new Win32Exception(err, $"Failed to exclusively create servicing output capture file (Win32 error {err}).");
            }

            // R-011A-01: Confirm the created file's canonical parent path and directory object identity
            // STILL match the verified servicing directory before launching the servicing process!
            if (verifiedDirectory is not null)
            {
                if (!Win32ServicingDirectoryFileSystem.TryGetFinalPath(hOutFile, out string finalFilePath))
                {
                    throw new InvalidOperationException("Unable to verify canonical path of newly created servicing capture file.");
                }

                string? actualParent = Path.GetDirectoryName(finalFilePath)?.TrimEnd(Path.DirectorySeparatorChar);
                string expectedParent = verifiedDirectory.CanonicalPath.TrimEnd(Path.DirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(actualParent)
                    || !actualParent.Equals(expectedParent, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Servicing capture file resolved outside the verified protected directory (possible substitution).");
                }

                VerifyOutputDirectoryHandle(outputDirectory, verifiedDirectory);
            }

            uint? captureVolumeSerial = null;
            ulong? captureFileIndex = null;
            if (GetFileInformationByHandle(hOutFile, out ByHandleFileInformation outFileInfo))
            {
                captureVolumeSerial = outFileInfo.dwVolumeSerialNumber;
                captureFileIndex = ((ulong)outFileInfo.nFileIndexHigh << 32) | outFileInfo.nFileIndexLow;
            }

            // R-011A-05: Duplicate an inheritable write-only handle (FILE_GENERIC_WRITE only, NO DELETE access)
            // for the detached child's stdout/stderr so the child cannot mark its own capture file for deletion.
            IntPtr currentProc = GetCurrentProcess();
            if (!DuplicateHandle(
                    currentProc,
                    hOutFile,
                    currentProc,
                    out hChildOut,
                    FileGenericWrite,
                    bInheritHandle: true,
                    dwOptions: 0)
                || hChildOut == IntPtr.Zero
                || hChildOut == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"Failed to duplicate write-only inheritable capture handle (Win32 error {err}).");
            }

            var nulSa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = IntPtr.Zero,
                bInheritHandle = true
            };

            hNulIn = CreateFileW(
                "NUL",
                GenericRead,
                FileShareRead | FileShareWrite,
                ref nulSa,
                OpenExisting,
                FileAttributeNormal,
                IntPtr.Zero);

            if (hNulIn == IntPtr.Zero || hNulIn == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"Failed to open NUL stdin handle for servicing process (Win32 error {err}).");
            }

            IntPtr attrListPtr = IntPtr.Zero;
            IntPtr handleArrayPtr = IntPtr.Zero;
            bool attrListInitialized = false;

            try
            {
                IntPtr attrSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
                if (attrSize == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to query PROC_THREAD_ATTRIBUTE_LIST size.");
                }

                attrListPtr = Marshal.AllocHGlobal(attrSize);
                if (!InitializeProcThreadAttributeList(attrListPtr, 1, 0, ref attrSize))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to initialize PROC_THREAD_ATTRIBUTE_LIST.");
                }
                attrListInitialized = true;

                // Explicitly restrict handle inheritance strictly to NUL stdin and the narrowed write-only capture handle.
                IntPtr[] inheritedHandles = [hNulIn, hChildOut];
                int arrayBytes = inheritedHandles.Length * IntPtr.Size;
                handleArrayPtr = Marshal.AllocHGlobal(arrayBytes);
                Marshal.Copy(inheritedHandles, 0, handleArrayPtr, inheritedHandles.Length);

                if (!UpdateProcThreadAttribute(
                        attrListPtr,
                        0,
                        new IntPtr(ProcThreadAttributeHandleList),
                        handleArrayPtr,
                        new IntPtr(arrayBytes),
                        IntPtr.Zero,
                        IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to configure PROC_THREAD_ATTRIBUTE_HANDLE_LIST.");
                }

                var siEx = new StartupInfoExW
                {
                    StartupInfo = new StartupInfoW
                    {
                        cb = Marshal.SizeOf<StartupInfoExW>(),
                        dwFlags = StartfUseStdHandles,
                        hStdInput = hNulIn,
                        hStdOutput = hChildOut,
                        hStdError = hChildOut
                    },
                    lpAttributeList = attrListPtr
                };

                string fullCmdLine = string.IsNullOrWhiteSpace(arguments)
                    ? $"\"{executablePath}\""
                    : $"\"{executablePath}\" {arguments}";
                var cmdLineBuilder = new StringBuilder(fullCmdLine);

                uint flags = CreateNoWindow | ExtendedStartupInfoPresent | (requireBreakawayFromJob ? CreateBreakawayFromJob : 0u);

                if (!CreateProcessW(
                        executablePath,
                        cmdLineBuilder,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        bInheritHandles: true,
                        flags,
                        IntPtr.Zero,
                        workingDirectory,
                        ref siEx,
                        out ProcessInformation pi))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 5 /* ERROR_ACCESS_DENIED */)
                    {
                        throw new InvalidOperationException(
                            "Unable to launch Windows servicing process detached from the launcher Job Object (CREATE_BREAKAWAY_FROM_JOB denied). Update Vergil.Launcher.exe to enable safe servicing breakaway.");
                    }
                    throw new Win32Exception(err, $"Failed to start servicing executable '{Path.GetFileName(executablePath)}' (Win32 error {err}).");
                }

                processStarted = true;

                if (pi.hThread != IntPtr.Zero)
                {
                    CloseHandle(pi.hThread);
                }

                long? creationTime100ns = null;
                DateTimeOffset? creationTimeUtc = null;
                if (TryGetProcessCreationTime(pi.hProcess, out long ctime100ns, out DateTimeOffset ctimeUtc))
                {
                    creationTime100ns = ctime100ns;
                    creationTimeUtc = ctimeUtc;
                }

                return new DetachedServicingHandle
                {
                    ProcessId = unchecked((int)pi.dwProcessId),
                    ProcessHandle = new SafeProcessHandle(pi.hProcess, ownsHandle: true),
                    OutputFilePath = outputPath,
                    ProcessCreationTime100ns = creationTime100ns,
                    ProcessCreationTimeUtc = creationTimeUtc,
                    CaptureFileVolumeSerial = captureVolumeSerial,
                    CaptureFileIndex = captureFileIndex
                };
            }
            catch (Exception ex) when (!processStarted)
            {
                // R-011B-02: Explicitly mark exceptions proven to occur strictly BEFORE CreateProcessW succeeded.
                PreExecutionRejectionMarker.Mark(ex);
                throw;
            }
            finally
            {
                if (attrListInitialized)
                {
                    DeleteProcThreadAttributeList(attrListPtr);
                }
                if (attrListPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(attrListPtr);
                }
                if (handleArrayPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(handleArrayPtr);
                }
            }
        }
        catch (Exception ex) when (!processStarted)
        {
            PreExecutionRejectionMarker.Mark(ex);
            throw;
        }
        finally
        {
            if (fileSdPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(fileSdPtr);
            }
            // Close our parent copies of the file handles; the detached child owns its duplicated write-only handle.
            if (hChildOut != IntPtr.Zero && hChildOut != new IntPtr(-1))
            {
                CloseHandle(hChildOut);
            }
            if (hOutFile != IntPtr.Zero && hOutFile != new IntPtr(-1))
            {
                if (!processStarted)
                {
                    // Handle-bound cleanup (never delete by pathname!) if verification or CreateProcessW failed.
                    var disp = new FileDispositionInfo { DeleteFile = true };
                    _ = SetFileInformationByHandle(hOutFile, FileDispositionInfoClass, ref disp, (uint)Marshal.SizeOf<FileDispositionInfo>());
                }
                CloseHandle(hOutFile);
            }
            if (hNulIn != IntPtr.Zero && hNulIn != new IntPtr(-1))
            {
                CloseHandle(hNulIn);
            }
        }
    }

    private static void VerifyOutputDirectoryHandle(string outputDirectory, VerifiedServicingDirectory? verifiedDirectory)
    {
        IntPtr hDir = CreateFileW(
            outputDirectory,
            FileReadAttributes,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (hDir == IntPtr.Zero || hDir == new IntPtr(-1))
        {
            throw new InvalidOperationException($"Protected servicing output directory does not exist or cannot be opened: '{outputDirectory}'.");
        }

        try
        {
            if (!GetFileInformationByHandle(hDir, out ByHandleFileInformation info))
            {
                throw new InvalidOperationException("Unable to inspect servicing output directory handle metadata.");
            }

            if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
            {
                throw new InvalidOperationException("Servicing output directory cannot be a reparse point.");
            }

            if ((info.dwFileAttributes & FileAttributeDirectory) == 0)
            {
                throw new InvalidOperationException("Servicing output path is not a directory.");
            }

            if (verifiedDirectory is not null)
            {
                ulong actualIndex = ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow;
                if (info.dwVolumeSerialNumber != verifiedDirectory.VolumeSerialNumber
                    || actualIndex != verifiedDirectory.FileIndex)
                {
                    throw new InvalidOperationException(
                        "Servicing output directory object identity changed between validation and capture-file creation (directory substitution detected).");
                }

                if (!Win32ServicingDirectoryFileSystem.TryGetFinalPath(hDir, out string canonical)
                    || !canonical.TrimEnd(Path.DirectorySeparatorChar).Equals(
                        verifiedDirectory.CanonicalPath.TrimEnd(Path.DirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Servicing output directory canonical path changed before capture-file creation.");
                }
            }
        }
        finally
        {
            CloseHandle(hDir);
        }
    }

    private static bool IsValidJobIdToken(string jobId)
    {
        if (jobId.Length < 4 || jobId.Length > 64) return false;
        foreach (char c in jobId)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-' || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    internal static byte[] BuildRestrictiveCaptureFileSecurityDescriptor()
    {
        var fs = new FileSecurity();
        fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        fs.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        fs.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        return fs.GetSecurityDescriptorBinaryForm();
    }

    internal static void WriteProtectedFileExclusive(string tempPath, byte[] bytes, bool applyRestrictiveAcl)
    {
        const uint FileFlagWriteThrough = 0x80000000;
        IntPtr sdPtr = IntPtr.Zero;
        if (applyRestrictiveAcl)
        {
            byte[] sdBytes = BuildRestrictiveCaptureFileSecurityDescriptor();
            sdPtr = Marshal.AllocHGlobal(sdBytes.Length);
            Marshal.Copy(sdBytes, 0, sdPtr, sdBytes.Length);
        }

        try
        {
            var sa = new SecurityAttributes
            {
                nLength = Marshal.SizeOf<SecurityAttributes>(),
                lpSecurityDescriptor = sdPtr,
                bInheritHandle = false
            };

            IntPtr hFile = CreateFileW(
                tempPath,
                GenericWrite,
                0,
                ref sa,
                CreateNew,
                FileAttributeNormal | FileFlagOpenReparsePoint | FileFlagWriteThrough,
                IntPtr.Zero);

            if (hFile == IntPtr.Zero || hFile == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"Failed to create protected evidence temp file (Win32 error {err}).");
            }

            using var safeHandle = new SafeFileHandle(hFile, ownsHandle: true);
            using var fs = new FileStream(safeHandle, FileAccess.Write, bufferSize: 4096, isAsync: false);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        finally
        {
            if (sdPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(sdPtr);
            }
        }
    }

    internal static string ReadBoundedCaptureFile(string path, bool isUtf16, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            // R-011A-05: FileShare.ReadWrite | FileShare.Delete declares sharing compatibility with the
            // active servicing FILE_OBJECT (originally created with GenericWrite | DeleteAccess and
            // FileShareRead-only). This grants NO write or delete authorization and does not allow
            // concurrent writers/deleters (still blocked by the creator handle's FileShareRead).
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int maxBytes = Math.Min((int)Math.Min(fs.Length, 256 * 1024), isUtf16 ? maxChars * 2 : maxChars * 2);
            if (maxBytes <= 0)
            {
                return string.Empty;
            }

            // If file is larger than our read window, read the tail (contains final summary & latest progress) plus head if small.
            bool truncated = fs.Length > maxBytes;
            if (truncated)
            {
                long offset = fs.Length - maxBytes;
                if (isUtf16 && (offset % 2) != 0)
                {
                    offset++;
                    maxBytes--;
                }
                fs.Seek(offset, SeekOrigin.Begin);
            }

            byte[] buf = new byte[maxBytes];
            int totalRead = 0;
            while (totalRead < maxBytes)
            {
                int n = fs.Read(buf, totalRead, maxBytes - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }

            Encoding enc = isUtf16 ? Encoding.Unicode : Encoding.UTF8;
            string text = enc.GetString(buf, 0, totalRead);
            if (text.Length > maxChars)
            {
                text = text[^maxChars..];
                truncated = true;
            }

            return truncated ? "[Earlier output truncated]\n" + text : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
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
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr lpAttributeList,
        int dwAttributeCount,
        int dwFlags,
        ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        IntPtr attribute,
        IntPtr lpValue,
        IntPtr cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoExW lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    internal static bool TryGetProcessCreationTime(IntPtr processHandle, out long creationTime100ns, out DateTimeOffset creationTimeUtc)
    {
        creationTime100ns = 0;
        creationTimeUtc = default;
        if (processHandle == IntPtr.Zero || processHandle == new IntPtr(-1))
        {
            return false;
        }

        if (!GetProcessTimes(processHandle, out System.Runtime.InteropServices.ComTypes.FILETIME creation, out _, out _, out _))
        {
            return false;
        }

        long raw = (((long)creation.dwHighDateTime) << 32) | unchecked((uint)creation.dwLowDateTime);
        if (raw <= 0)
        {
            return false;
        }

        creationTime100ns = raw;
        try
        {
            creationTimeUtc = DateTimeOffset.FromFileTime(raw).ToUniversalTime();
        }
        catch
        {
            creationTimeUtc = DateTimeOffset.UtcNow;
        }
        return true;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpCreationTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpExitTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpKernelTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
