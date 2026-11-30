using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Vergil.Core.Privilege;
using Vergil.Core.Security;

// Restrict every P/Invoke in Vergil.Elevated strictly to C:\Windows\System32 (never CWD or PATH).
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace Vergil.Elevated;

internal static class NativeDllSearchHardening
{
    private const uint LoadLibrarySearchApplicationDir = 0x00000200;
    private const uint LoadLibrarySearchSystem32 = 0x00000800;

    internal static bool IsHardened { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    /// <summary>
    /// Executes when the Vergil.Elevated assembly loads (before Main and before static constructors)
    /// to lock process-wide dynamic DLL resolution to the protected application directory and System32,
    /// excluding both CWD and all PATH directories (including user-writable HKCU\Environment\Path entries).
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize()
    {
        IsHardened = SetDefaultDllDirectories(LoadLibrarySearchApplicationDir | LoadLibrarySearchSystem32);
    }
}

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Fail closed if process-wide DLL search hardening (ApplicationDir + System32 only) did not succeed.
        if (!NativeDllSearchHardening.IsHardened)
        {
            return 10;
        }

        // Defense-in-depth: refuse to execute elevated outside an OS-protected Program Files directory or through a reparse point.
        if (!IsRunningFromProtectedProgramFiles())
        {
            return 11;
        }

        // Strictly require administrative elevation (inherited exclusively from Vergil.Launcher.exe).
        bool isElevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        if (!isElevated)
        {
            return 2;
        }

        // Reject direct launch bypassing native Vergil.Launcher.exe.
        if (!IsLaunchedByProtectedLauncher())
        {
            return 12;
        }

        // Verify the sanitized allowlisted environment constructed by Vergil.Launcher.exe.
        if (!HasSanitizedLauncherEnvironment())
        {
            return 13;
        }

        if (!TryParseArgs(args, out string pipeName, out int callerPid, out string callerSidString, out string tokenFilePath))
        {
            return 3;
        }

        SecurityIdentifier callerSid;
        try
        {
            callerSid = new SecurityIdentifier(callerSidString);
        }
        catch
        {
            return 4;
        }

        string authToken;
        try
        {
            string fullTokenPath = Path.GetFullPath(tokenFilePath);
            if (!File.Exists(fullTokenPath)
                || !fullTokenPath.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                || !fullTokenPath.Contains(@"\VERGIL\ipc\token-", StringComparison.OrdinalIgnoreCase)
                || (File.GetAttributes(fullTokenPath) & FileAttributes.ReparsePoint) != 0
                || !IsTokenFileOwnedByCallerOrAdmin(fullTokenPath, callerSid))
            {
                return 5;
            }
            authToken = (await File.ReadAllTextAsync(fullTokenPath)).Trim();
            File.Delete(fullTokenPath);
        }
        catch
        {
            return 6;
        }

        if (authToken.Length != 64 || !IsAsciiHex(authToken))
        {
            return 7;
        }

        using var cts = new CancellationTokenSource();
        using var sensorProvider = new AdvancedSensorProvider();
        using var diagnosticRunner = new ElevatedDiagnosticRunner();
        var handlers = new LiveElevatedHandlers(sensorProvider, diagnosticRunner, cts);
        var dispatcher = new PrivilegedRequestDispatcher(authToken, callerPid, handlers);
        var pipeServer = new ElevatedPipeServer(pipeName, callerSid, dispatcher);

        // Automatically terminate if the launching Vergil.Desktop standard-user process exits.
        _ = WatchCallerProcessAsync(callerPid, cts);

        // Fail closed if initial authenticated IPC handshake does not complete within 10 seconds,
        // ensuring Vergil.Elevated and parent Vergil.Launcher never linger on aborted startups.
        bool handshakeTimedOut = false;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), cts.Token).ConfigureAwait(false);
                if (!dispatcher.IsHandshakeCompleted)
                {
                    handshakeTimedOut = true;
                    await cts.CancelAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        await pipeServer.RunAsync(cts.Token).ConfigureAwait(false);
        return handshakeTimedOut ? 14 : 0;
    }

    private static async Task WatchCallerProcessAsync(int callerPid, CancellationTokenSource cts)
    {
        try
        {
            using var proc = Process.GetProcessById(callerPid);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Caller already exited or became inaccessible.
        }
        finally
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
        }
    }

    private static bool TryParseArgs(
        string[] args,
        out string pipeName,
        out int callerPid,
        out string callerSid,
        out string tokenFile)
    {
        pipeName = string.Empty;
        callerPid = 0;
        callerSid = string.Empty;
        tokenFile = string.Empty;

        for (int i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--pipe":
                    pipeName = args[++i];
                    break;
                case "--caller-pid":
                    _ = int.TryParse(args[++i], out callerPid);
                    break;
                case "--caller-sid":
                    callerSid = args[++i];
                    break;
                case "--token-file":
                    tokenFile = args[++i];
                    break;
            }
        }

        return !string.IsNullOrWhiteSpace(pipeName)
            && pipeName.StartsWith("vergil-elevated-", StringComparison.Ordinal)
            && callerPid > 0
            && !string.IsNullOrWhiteSpace(callerSid)
            && !string.IsNullOrWhiteSpace(tokenFile);
    }

    private static bool IsRunningFromProtectedProgramFiles()
    {
        try
        {
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath))
            {
                return false;
            }

            string fullPath = Path.GetFullPath(processPath);
            if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            DirectoryInfo? dir = new FileInfo(fullPath).Directory;
            while (dir is not null)
            {
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }
                dir = dir.Parent;
            }

            string[] protectedRoots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            ];

            foreach (string root in protectedRoots)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                string normalized = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTokenFileOwnedByCallerOrAdmin(string fullTokenPath, SecurityIdentifier callerSid)
    {
        try
        {
            FileSecurity security = new FileInfo(fullTokenPath).GetAccessControl(AccessControlSections.Owner);
            if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier ownerSid)
            {
                return false;
            }

            return ownerSid.Equals(callerSid)
                || ownerSid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                || ownerSid.IsWellKnown(WellKnownSidType.LocalSystemSid);
        }
        catch
        {
            return false;
        }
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

    private static bool IsLaunchedByProtectedLauncher()
    {
        try
        {
            string? processPath = Environment.ProcessPath;
            string? installDir = string.IsNullOrWhiteSpace(processPath) ? null : Path.GetDirectoryName(Path.GetFullPath(processPath));
            if (string.IsNullOrWhiteSpace(installDir))
            {
                return false;
            }

            string expectedLauncher = Path.GetFullPath(Path.Combine(installDir, "Vergil.Launcher.exe"));
            if (!File.Exists(expectedLauncher) || (File.GetAttributes(expectedLauncher) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            if (!TryGetParentProcessId(out int parentPid) || parentPid <= 0)
            {
                return false;
            }

            IntPtr parentHandle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)parentPid);
            if (parentHandle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                char[] buf = new char[1024];
                uint len = (uint)buf.Length;
                if (!QueryFullProcessImageNameW(parentHandle, 0, buf, ref len) || len == 0)
                {
                    return false;
                }

                string parentPath = Path.GetFullPath(new string(buf, 0, (int)len));
                return parentPath.Equals(expectedLauncher, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                CloseHandle(parentHandle);
            }
        }
        catch
        {
            return false;
        }
    }

    internal static bool HasSanitizedLauncherEnvironment()
    {
        return IsExpectedZero("CORECLR_ENABLE_PROFILING")
            && IsExpectedZero("DOTNET_ENABLE_PROFILING")
            && IsExpectedZero("DOTNET_EnableDiagnostics")
            && IsExpectedZero("DOTNET_MULTILEVEL_LOOKUP")
            && IsExpectedZero("COMPlus_EnableDiagnostics")
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ADDITIONAL_DEPS"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_SHARED_STORE"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CORECLR_PROFILER"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CORECLR_PROFILER_PATH"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CORECLR_PROFILER_PATH_64"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_DiagnosticPorts"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_JitName"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_GCName"));
    }

    private static bool IsExpectedZero(string name) =>
        string.Equals(Environment.GetEnvironmentVariable(name)?.Trim(), "0", StringComparison.Ordinal);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    private static bool TryGetParentProcessId(out int parentPid)
    {
        parentPid = 0;
        var pbi = new ProcessBasicInformation();
        int status = NtQueryInformationProcess(
            Process.GetCurrentProcess().Handle,
            0,
            ref pbi,
            Marshal.SizeOf<ProcessBasicInformation>(),
            out _);

        if (status != 0)
        {
            return false;
        }

        long raw = pbi.InheritedFromUniqueProcessId.ToInt64();
        if (raw <= 0 || raw > int.MaxValue)
        {
            return false;
        }

        parentPid = (int)raw;
        return true;
    }

    [DllImport("ntdll.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref ProcessBasicInformation processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private sealed class LiveElevatedHandlers : IElevatedOperationHandlers
    {
        private readonly AdvancedSensorProvider _sensors;
        private readonly ElevatedDiagnosticRunner _diagnostics;
        private readonly CancellationTokenSource _cts;

        public LiveElevatedHandlers(
            AdvancedSensorProvider sensors,
            ElevatedDiagnosticRunner diagnostics,
            CancellationTokenSource cts)
        {
            _sensors = sensors;
            _diagnostics = diagnostics;
            _cts = cts;
        }

        public HelperCapabilitiesPayload GetCapabilities()
        {
            var (installed, version, accessible) = _sensors.ProbePawnIoStatus();
            return new HelperCapabilitiesPayload(
                IsElevated: true,
                IsPawnIoInstalled: installed,
                PawnIoVersion: version,
                IsPawnIoAccessible: accessible,
                SupportedOperations: PrivilegedOperations.AllowedOperations.ToList());
        }

        public AdvancedSensorSnapshotPayload SampleAdvancedSensors(bool allowActiveGpuPolling, bool includeMotherboardFans) =>
            _sensors.Sample(allowActiveGpuPolling, includeMotherboardFans);

        public DefenderStatus GetDefenderStatus() =>
            ElevatedDefenderProvider.QueryReadOnly();

        public ElevatedDiagnosticJobStartPayload StartDiagnosticJob(string operation, string? volumeLetter) =>
            _diagnostics.StartJob(operation, volumeLetter);

        public ElevatedDiagnosticJobStatusPayload PollDiagnosticJob(string jobId) =>
            _diagnostics.PollJob(jobId);

        public ElevatedDiagnosticCancelPayload CancelDiagnosticJob(string jobId) =>
            _diagnostics.CancelJob(jobId);

        public void RequestShutdown()
        {
            try { _cts.Cancel(); } catch { }
        }
    }
}
