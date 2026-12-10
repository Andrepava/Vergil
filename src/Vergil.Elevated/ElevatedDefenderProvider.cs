using System.Management;
using Vergil.Core.Security;
using Vergil.Core.Privilege;

namespace Vergil.Elevated;

/// <summary>
/// Local Microsoft Defender WMI operations and read-only SecurityCenter2 observations.
/// Uses supported SecurityCenter2 product identity fields (instanceGuid, signed executable paths)
/// rather than display-name substrings, and evaluates contradictory/incomplete status conservatively.
/// </summary>
internal static class ElevatedDefenderProvider
{
    internal sealed record Method(string ClassName, string MethodName, byte? ScanType);

    internal static Method ResolveMethod(string operation) => operation switch
    {
        PrivilegedOperations.SecDefenderQuickScan => new("MSFT_MpScan", "Start", 1),
        PrivilegedOperations.SecDefenderUpdateSignatures => new("MSFT_MpSignature", "Update", null),
        _ => throw PreExecutionRejectionMarker.Create("Unsupported Defender operation.")
    };

    internal static int Invoke(Method method)
    {
        // OS-managed local provider. Omit ScanPath and UpdateSource, preserving Windows policy.
        var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Defender");
        using var provider = new ManagementClass(scope, new ManagementPath(method.ClassName), null);
        using var input = provider.GetMethodParameters(method.MethodName);
        if (method.ScanType.HasValue) input["ScanType"] = method.ScanType.Value;
        using var result = provider.InvokeMethod(method.MethodName, input, null);
        return result?["ReturnValue"] switch
        {
            uint value => unchecked((int)value),
            int value => value,
            _ => throw new InvalidOperationException("Defender returned no recognized method result.")
        };
    }

    public static DefenderStatus QueryReadOnly()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var (scSucceeded, registered, scError) = QuerySecurityCenterProducts();

        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Defender");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(
                "SELECT AMServiceEnabled, AntivirusEnabled, RealTimeProtectionEnabled, BehaviorMonitorEnabled, " +
                "AMRunningMode, AntivirusSignatureVersion, AntivirusSignatureLastUpdated, QuickScanStartTime, QuickScanEndTime, FullScanEndTime, IsTamperProtected " +
                "FROM MSFT_MpComputerStatus"));

            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    bool? serviceEnabled = obj["AMServiceEnabled"] as bool?;
                    bool? avEnabled = obj["AntivirusEnabled"] as bool?;
                    bool? rtEnabled = obj["RealTimeProtectionEnabled"] as bool?;
                    bool? behaviorEnabled = obj["BehaviorMonitorEnabled"] as bool?;
                    bool? tamper = obj["IsTamperProtected"] as bool?;
                    string? mode = obj["AMRunningMode"]?.ToString()?.Trim();
                    string? sigVer = obj["AntivirusSignatureVersion"]?.ToString()?.Trim();
                    DateTimeOffset? sigUpdated = ParseCimDate(obj["AntivirusSignatureLastUpdated"]?.ToString());
                    DateTimeOffset? lastQuick = ParseCimDate(obj["QuickScanEndTime"]?.ToString());
                    DateTimeOffset? lastFull = ParseCimDate(obj["FullScanEndTime"]?.ToString());

                    var (state, summary) = DefenderStatus.ClassifyState(
                        serviceEnabled,
                        avEnabled,
                        rtEnabled,
                        mode,
                        registered,
                        securityCenterQuerySucceeded: scSucceeded,
                        defenderProviderQuerySucceeded: true);

                    string? note = !scSucceeded
                        ? $"Windows Security Center query failed ({scError ?? "unavailable"}); third-party antivirus presence could not be ruled out."
                        : null;

                    return new DefenderStatus(
                        CapturedAtUtc: now,
                        ProtectionState: state,
                        Summary: summary,
                        RunningMode: string.IsNullOrWhiteSpace(mode) ? null : mode,
                        ServiceEnabled: serviceEnabled,
                        AntivirusEnabled: avEnabled,
                        RealTimeProtectionEnabled: rtEnabled,
                        BehaviorMonitorEnabled: behaviorEnabled,
                        TamperProtected: tamper,
                        SignatureVersion: string.IsNullOrWhiteSpace(sigVer) ? null : sigVer,
                        SignatureLastUpdatedUtc: sigUpdated,
                        LastQuickScanStartedUtc: ParseCimDate(obj["QuickScanStartTime"]?.ToString()),
                        LastQuickScanUtc: lastQuick,
                        LastFullScanUtc: lastFull,
                        RegisteredProducts: registered,
                        DataSource: scSucceeded
                            ? "Vergil.Elevated (MSFT_MpComputerStatus + SecurityCenter2)"
                            : "Vergil.Elevated (MSFT_MpComputerStatus; SecurityCenter2 unavailable)",
                        UsedElevatedAccess: true,
                        UnavailableReason: note,
                        SecurityCenterQuerySucceeded: scSucceeded,
                        DefenderProviderQuerySucceeded: true);
                }
            }
        }
        catch (Exception ex)
        {
            var (fallbackState, fallbackSummary) = DefenderStatus.ClassifyState(
                null,
                null,
                null,
                null,
                registered,
                securityCenterQuerySucceeded: scSucceeded,
                defenderProviderQuerySucceeded: false);
            return new DefenderStatus(
                now, fallbackState, fallbackSummary, null, null, null, null, null, null, null, null, null, null,
                registered, "Vergil.Elevated (SecurityCenter2)", true, ex.Message,
                SecurityCenterQuerySucceeded: scSucceeded,
                DefenderProviderQuerySucceeded: false);
        }

        var (emptyState, emptySummary) = DefenderStatus.ClassifyState(
            null,
            null,
            null,
            null,
            registered,
            securityCenterQuerySucceeded: scSucceeded,
            defenderProviderQuerySucceeded: false);

        return new DefenderStatus(
            now, emptyState, emptySummary,
            null, null, null, null, null, null, null, null, null, null,
            registered, "Vergil.Elevated (MSFT_MpComputerStatus)", true, "No MSFT_MpComputerStatus instance returned.",
            SecurityCenterQuerySucceeded: scSucceeded,
            DefenderProviderQuerySucceeded: false);
    }

    private static (bool Succeeded, IReadOnlyList<RegisteredAntivirusProduct> Products, string? Error) QuerySecurityCenterProducts()
    {
        var list = new List<RegisteredAntivirusProduct>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\SecurityCenter2");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT displayName, instanceGuid, pathToSignedProductExe, pathToSignedReportingExe, productState FROM AntiVirusProduct"));
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    string? name = obj["displayName"]?.ToString();
                    string? instanceGuid = obj["instanceGuid"]?.ToString();
                    string? signedProductExe = obj["pathToSignedProductExe"]?.ToString();
                    string? signedReportingExe = obj["pathToSignedReportingExe"]?.ToString();
                    object? rawProductState = obj["productState"];

                    list.Add(DefenderStatus.CreateRegisteredProductFromSecurityCenter(
                        name,
                        instanceGuid,
                        signedProductExe,
                        signedReportingExe,
                        rawProductState));
                }
            }
            return (true, list, null);
        }
        catch (Exception ex)
        {
            return (false, Array.Empty<RegisteredAntivirusProduct>(), ex.Message);
        }
    }

    private static DateTimeOffset? ParseCimDate(string? cim)
    {
        if (string.IsNullOrWhiteSpace(cim)) return null;
        try
        {
            DateTime dt = ManagementDateTimeConverter.ToDateTime(cim);
            return dt.Year >= 2000 ? new DateTimeOffset(dt.ToUniversalTime(), TimeSpan.Zero) : null;
        }
        catch
        {
            return null;
        }
    }
}
