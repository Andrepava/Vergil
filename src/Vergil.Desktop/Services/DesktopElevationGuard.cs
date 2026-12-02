using System.Globalization;
using System.Runtime.InteropServices;
using Vergil.Infrastructure.Settings;

namespace Vergil.Desktop.Services;

public enum DesktopTokenInspectionStatus
{
    StandardUser,
    ElevatedAdministrator,
    InspectionFailed
}

public sealed record DesktopTokenInspectionResult(
    DesktopTokenInspectionStatus Status,
    bool IsElevated,
    bool IsActiveAdministratorMember,
    uint? ElevationType,
    uint? IntegrityLevelRid,
    string DiagnosticDetail);

public interface IProcessTokenInspector
{
    DesktopTokenInspectionResult InspectCurrentProcessToken();
}

public sealed record DesktopStartupDecision(
    bool AllowStartup,
    DesktopTokenInspectionStatus Status,
    string? ErrorTitle,
    string? ErrorMessage,
    int ExitCode);

/// <summary>
/// Inspects the live Windows process token of Vergil.Desktop using Win32 token APIs
/// (TokenElevation, TokenElevationType, TokenIntegrityLevel, and CheckTokenMembership for BUILTIN\Administrators).
/// Always fails closed if any required token attribute cannot be established.
/// </summary>
public sealed class WindowsProcessTokenInspector : IProcessTokenInspector
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationTypeClass = 18;
    private const int TokenElevationClass = 20;
    private const int TokenIntegrityLevelClass = 25;

    private const uint TokenElevationTypeFull = 2;
    private const uint SecurityMandatoryHighRid = 0x00003000;
    private const int WinBuiltinAdministratorsSid = 26;
    private const uint SecurityMaxSidSize = 68;

    public DesktopTokenInspectionResult InspectCurrentProcessToken()
    {
        IntPtr tokenHandle = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out tokenHandle) || tokenHandle == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return new DesktopTokenInspectionResult(
                    DesktopTokenInspectionStatus.InspectionFailed,
                    IsElevated: false,
                    IsActiveAdministratorMember: false,
                    ElevationType: null,
                    IntegrityLevelRid: null,
                    DiagnosticDetail: $"OpenProcessToken failed (Win32 error {err}).");
            }

            if (!TryQueryTokenUInt32(tokenHandle, TokenElevationClass, out uint tokenIsElevated))
            {
                int err = Marshal.GetLastWin32Error();
                return new DesktopTokenInspectionResult(
                    DesktopTokenInspectionStatus.InspectionFailed,
                    IsElevated: false,
                    IsActiveAdministratorMember: false,
                    ElevationType: null,
                    IntegrityLevelRid: null,
                    DiagnosticDetail: $"GetTokenInformation(TokenElevation) failed (Win32 error {err}).");
            }

            if (!TryQueryTokenUInt32(tokenHandle, TokenElevationTypeClass, out uint elevationType))
            {
                int err = Marshal.GetLastWin32Error();
                return new DesktopTokenInspectionResult(
                    DesktopTokenInspectionStatus.InspectionFailed,
                    IsElevated: tokenIsElevated != 0,
                    IsActiveAdministratorMember: false,
                    ElevationType: null,
                    IntegrityLevelRid: null,
                    DiagnosticDetail: $"GetTokenInformation(TokenElevationType) failed (Win32 error {err}).");
            }

            if (!TryQueryTokenIntegrityRid(tokenHandle, out uint integrityRid))
            {
                int err = Marshal.GetLastWin32Error();
                return new DesktopTokenInspectionResult(
                    DesktopTokenInspectionStatus.InspectionFailed,
                    IsElevated: tokenIsElevated != 0,
                    IsActiveAdministratorMember: false,
                    ElevationType: elevationType,
                    IntegrityLevelRid: null,
                    DiagnosticDetail: $"GetTokenInformation(TokenIntegrityLevel) failed (Win32 error {err}).");
            }

            if (!TryCheckBuiltinAdminMembership(out bool isAdminMember))
            {
                int err = Marshal.GetLastWin32Error();
                return new DesktopTokenInspectionResult(
                    DesktopTokenInspectionStatus.InspectionFailed,
                    IsElevated: tokenIsElevated != 0,
                    IsActiveAdministratorMember: false,
                    ElevationType: elevationType,
                    IntegrityLevelRid: integrityRid,
                    DiagnosticDetail: $"CheckTokenMembership(BUILTIN\\Administrators) failed (Win32 error {err}).");
            }

            bool elevated = tokenIsElevated != 0
                || elevationType == TokenElevationTypeFull
                || integrityRid >= SecurityMandatoryHighRid
                || isAdminMember;

            return new DesktopTokenInspectionResult(
                Status: elevated ? DesktopTokenInspectionStatus.ElevatedAdministrator : DesktopTokenInspectionStatus.StandardUser,
                IsElevated: tokenIsElevated != 0,
                IsActiveAdministratorMember: isAdminMember,
                ElevationType: elevationType,
                IntegrityLevelRid: integrityRid,
                DiagnosticDetail: elevated
                    ? $"Elevated token detected (TokenIsElevated={tokenIsElevated}, ElevationType={elevationType}, IntegrityRid=0x{integrityRid:X4}, AdminMember={isAdminMember})."
                    : $"Standard non-elevated token verified (ElevationType={elevationType}, IntegrityRid=0x{integrityRid:X4}).");
        }
        catch (Exception ex)
        {
            return new DesktopTokenInspectionResult(
                DesktopTokenInspectionStatus.InspectionFailed,
                IsElevated: false,
                IsActiveAdministratorMember: false,
                ElevationType: null,
                IntegrityLevelRid: null,
                DiagnosticDetail: $"Unexpected token inspection error: {ex.Message}");
        }
        finally
        {
            if (tokenHandle != IntPtr.Zero)
            {
                CloseHandle(tokenHandle);
            }
        }
    }

    private static bool TryQueryTokenUInt32(IntPtr tokenHandle, int tokenInfoClass, out uint value)
    {
        value = 0;
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (!GetTokenInformation(tokenHandle, tokenInfoClass, buffer, sizeof(uint), out uint returned)
                || returned < sizeof(uint))
            {
                return false;
            }

            value = unchecked((uint)Marshal.ReadInt32(buffer));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryQueryTokenIntegrityRid(IntPtr tokenHandle, out uint integrityRid)
    {
        integrityRid = 0;
        _ = GetTokenInformation(tokenHandle, TokenIntegrityLevelClass, IntPtr.Zero, 0, out uint needed);
        if (needed == 0 || needed > 4096)
        {
            return false;
        }

        IntPtr buffer = Marshal.AllocHGlobal(unchecked((int)needed));
        try
        {
            if (!GetTokenInformation(tokenHandle, TokenIntegrityLevelClass, buffer, needed, out _))
            {
                return false;
            }

            // TOKEN_MANDATORY_LABEL begins with SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; }.
            IntPtr sidPtr = Marshal.ReadIntPtr(buffer);
            if (sidPtr == IntPtr.Zero)
            {
                return false;
            }

            IntPtr countPtr = GetSidSubAuthorityCount(sidPtr);
            if (countPtr == IntPtr.Zero)
            {
                return false;
            }

            byte subAuthorityCount = Marshal.ReadByte(countPtr);
            if (subAuthorityCount == 0)
            {
                return false;
            }

            IntPtr ridPtr = GetSidSubAuthority(sidPtr, (uint)(subAuthorityCount - 1));
            if (ridPtr == IntPtr.Zero)
            {
                return false;
            }

            integrityRid = unchecked((uint)Marshal.ReadInt32(ridPtr));
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool TryCheckBuiltinAdminMembership(out bool isMember)
    {
        isMember = false;
        byte[] sidBuffer = new byte[SecurityMaxSidSize];
        uint sidSize = SecurityMaxSidSize;
        if (!CreateWellKnownSid(WinBuiltinAdministratorsSid, IntPtr.Zero, sidBuffer, ref sidSize))
        {
            return false;
        }

        if (!CheckTokenMembership(IntPtr.Zero, sidBuffer, out bool member))
        {
            return false;
        }

        isMember = member;
        return true;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateWellKnownSid(
        int wellKnownSidType,
        IntPtr domainSid,
        [Out] byte[] pSid,
        ref uint cbSid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CheckTokenMembership(
        IntPtr tokenHandle,
        byte[] sidToCheck,
        [MarshalAs(UnmanagedType.Bool)] out bool isMember);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}

/// <summary>
/// Enforces VERGIL's mandatory standard-user desktop boundary (V-02).
/// Rejects elevated administrator execution and token inspection failures before any application
/// service (SQLite, settings, monitoring, WebView2, maintenance, security, or elevated helper) initializes.
/// </summary>
public static class DesktopStartupGuard
{
    public const int ExitCodeElevatedRejected = 20;
    public const int ExitCodeTokenInspectionFailed = 21;

    public static DesktopStartupDecision EvaluateStartup(
        IProcessTokenInspector? inspector = null,
        CultureInfo? uiCulture = null)
    {
        IProcessTokenInspector effectiveInspector = inspector ?? new WindowsProcessTokenInspector();
        CultureInfo culture = uiCulture ?? CultureInfo.CurrentUICulture;
        bool isItalian = culture.TwoLetterISOLanguageName.Equals("it", StringComparison.OrdinalIgnoreCase);

        DesktopTokenInspectionResult result;
        try
        {
            result = effectiveInspector.InspectCurrentProcessToken();
        }
        catch (Exception ex)
        {
            result = new DesktopTokenInspectionResult(
                DesktopTokenInspectionStatus.InspectionFailed,
                IsElevated: false,
                IsActiveAdministratorMember: false,
                ElevationType: null,
                IntegrityLevelRid: null,
                DiagnosticDetail: $"Process token inspection threw an exception: {ex.Message}");
        }

        if (result.Status == DesktopTokenInspectionStatus.StandardUser
            && !result.IsElevated
            && !result.IsActiveAdministratorMember)
        {
            return new DesktopStartupDecision(
                AllowStartup: true,
                Status: DesktopTokenInspectionStatus.StandardUser,
                ErrorTitle: null,
                ErrorMessage: null,
                ExitCode: 0);
        }

        if (result.Status == DesktopTokenInspectionStatus.ElevatedAdministrator
            || result.IsElevated
            || result.IsActiveAdministratorMember)
        {
            string title = isItalian
                ? "VERGIL — È richiesta l'esecuzione come utente standard"
                : "VERGIL — Standard-User Execution Required";

            string message = isItalian
                ? "VERGIL Desktop non può essere avviato con privilegi di amministratore.\n\n" +
                  "Per motivi di sicurezza, l'interfaccia desktop e WebView2 devono funzionare esclusivamente in un contesto utente standard. " +
                  "Le operazioni amministrative sono consentite solo su richiesta tramite il launcher elevato dedicato.\n\n" +
                  "Chiudi questo avviso e riavvia VERGIL normalmente dal menu Start o da Esplora file senza usare \"Esegui come amministratore\" e non da un terminale elevato."
                : "VERGIL Desktop cannot run with administrator privileges.\n\n" +
                  "For security, the desktop host and WebView2 interface must run strictly in a standard-user context. " +
                  "Administrative operations are authorized on demand through VERGIL's dedicated native launcher.\n\n" +
                  "Please close this dialog and relaunch VERGIL normally from the Start Menu or File Explorer without \"Run as administrator\" and outside an elevated terminal.";

            return new DesktopStartupDecision(
                AllowStartup: false,
                Status: DesktopTokenInspectionStatus.ElevatedAdministrator,
                ErrorTitle: title,
                ErrorMessage: message,
                ExitCode: ExitCodeElevatedRejected);
        }

        string failTitle = isItalian
            ? "VERGIL — Verifica privilegi non riuscita"
            : "VERGIL — Privilege Verification Failed";

        string failMessage = isItalian
            ? "VERGIL non è riuscito a verificare il token di sicurezza del processo corrente e ha interrotto l'avvio per sicurezza.\n\n" +
              "Riavvia VERGIL da una normale sessione utente standard.\n\n" +
              $"Dettaglio tecnico: {result.DiagnosticDetail}"
            : "VERGIL could not verify the security token of the current process and refused to start (fail-closed).\n\n" +
              "Please relaunch VERGIL from a normal standard-user session.\n\n" +
              $"Technical detail: {result.DiagnosticDetail}";

        return new DesktopStartupDecision(
            AllowStartup: false,
            Status: DesktopTokenInspectionStatus.InspectionFailed,
            ErrorTitle: failTitle,
            ErrorMessage: failMessage,
            ExitCode: ExitCodeTokenInspectionFailed);
    }
}

/// <summary>
/// Testable startup coordinator guaranteeing privilege verification runs strictly before
/// single-instance acquisition or any MainWindow / service initialization.
/// </summary>
public static class DesktopStartupCoordinator
{
    public static DesktopStartupDecision ExecuteStartup(
        string[] args,
        IProcessTokenInspector inspector,
        Func<bool> acquireSingleInstance,
        Action<bool> initializeAndShowMainWindow,
        Action<string, string> showErrorDialog,
        Action<int> shutdownApplication,
        CultureInfo? uiCulture = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(inspector);
        ArgumentNullException.ThrowIfNull(acquireSingleInstance);
        ArgumentNullException.ThrowIfNull(initializeAndShowMainWindow);
        ArgumentNullException.ThrowIfNull(showErrorDialog);
        ArgumentNullException.ThrowIfNull(shutdownApplication);

        DesktopStartupDecision decision = DesktopStartupGuard.EvaluateStartup(inspector, uiCulture);
        if (!decision.AllowStartup)
        {
            showErrorDialog(
                decision.ErrorTitle ?? "VERGIL — Standard-User Execution Required",
                decision.ErrorMessage ?? "Please relaunch VERGIL from a standard-user context.");
            shutdownApplication(decision.ExitCode);
            return decision;
        }

        if (!acquireSingleInstance())
        {
            shutdownApplication(0);
            return decision;
        }

        bool launchedMinimizedArg = args.Any(a =>
            string.Equals(a, WindowsStartupRegistrar.MinimizedArgument, StringComparison.OrdinalIgnoreCase));

        initializeAndShowMainWindow(launchedMinimizedArg);
        return decision;
    }
}
