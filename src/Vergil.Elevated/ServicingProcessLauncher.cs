using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Vergil.Elevated;

/// <summary>
/// Launches ONLY authorized Windows servicing processes (SFC / DISM) detached from Vergil.Launcher's
/// JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE Job Object via Win32 CreateProcessW(CREATE_BREAKAWAY_FROM_JOB),
/// using PROC_THREAD_ATTRIBUTE_HANDLE_LIST to inherit strictly a file-backed stdout/stderr handle and NUL stdin.
///
/// Guarantees:
/// - Closing VERGIL, switching monitoring modes, IPC disconnects, worker exit, or launcher crashes NEVER
///   forcibly terminate an active Windows servicing process or break its stdout/stderr handles.
/// - Fails closed if CREATE_BREAKAWAY_FROM_JOB is rejected (never runs servicing inside a kill-on-close job).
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
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint CreateAlways = 2;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x00000080;

    internal sealed class DetachedServicingHandle : IDisposable
    {
        public required int ProcessId { get; init; }
        public required SafeProcessHandle ProcessHandle { get; init; }
        public required string OutputFilePath { get; init; }

        public bool WaitForExit(int millisecondsTimeout)
        {
            uint wait = WaitForSingleObject(ProcessHandle.DangerousGetHandle(), millisecondsTimeout < 0 ? 0xFFFFFFFFu : (uint)millisecondsTimeout);
            return wait == 0;
        }

        public bool TryGetExitCode(out int exitCode)
        {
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
        string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        Directory.CreateDirectory(outputDirectory);
        string outputPath = Path.Combine(outputDirectory, $"servicing-{jobId}.log");

        var inheritableSa = new SecurityAttributes
        {
            nLength = Marshal.SizeOf<SecurityAttributes>(),
            lpSecurityDescriptor = IntPtr.Zero,
            bInheritHandle = true
        };

        IntPtr hOutFile = CreateFileW(
            outputPath,
            GenericWrite,
            FileShareRead | FileShareWrite | FileShareDelete,
            ref inheritableSa,
            CreateAlways,
            FileAttributeNormal,
            IntPtr.Zero);

        if (hOutFile == IntPtr.Zero || hOutFile == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"Failed to create servicing output capture file (Win32 error {err}).");
        }

        IntPtr hNulIn = CreateFileW(
            "NUL",
            GenericRead,
            FileShareRead | FileShareWrite,
            ref inheritableSa,
            OpenExisting,
            FileAttributeNormal,
            IntPtr.Zero);

        if (hNulIn == IntPtr.Zero || hNulIn == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            CloseHandle(hOutFile);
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

            // Explicitly restrict handle inheritance strictly to NUL stdin and the file-backed stdout/stderr handle.
            IntPtr[] inheritedHandles = [hNulIn, hOutFile];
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
                    hStdOutput = hOutFile,
                    hStdError = hOutFile
                },
                lpAttributeList = attrListPtr
            };

            string fullCmdLine = string.IsNullOrWhiteSpace(arguments)
                ? $"\"{executablePath}\""
                : $"\"{executablePath}\" {arguments}";
            var cmdLineBuilder = new StringBuilder(fullCmdLine);

            uint flags = CreateNoWindow | ExtendedStartupInfoPresent | CreateBreakawayFromJob;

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

            if (pi.hThread != IntPtr.Zero)
            {
                CloseHandle(pi.hThread);
            }

            return new DetachedServicingHandle
            {
                ProcessId = unchecked((int)pi.dwProcessId),
                ProcessHandle = new SafeProcessHandle(pi.hProcess, ownsHandle: true),
                OutputFilePath = outputPath
            };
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
            // Close our parent copies of the file handles; the detached child owns its duplicated kernel handles.
            CloseHandle(hOutFile);
            CloseHandle(hNulIn);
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
