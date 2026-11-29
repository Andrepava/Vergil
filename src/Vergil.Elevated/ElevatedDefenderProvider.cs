using System.Management;
using Vergil.Core.Security;

namespace Vergil.Elevated;

/// <summary>
/// Strictly read-only Microsoft Defender & SecurityCenter2 query executed inside Vergil.Elevated
/// only when standard-user WMI access is denied.
/// </summary>
internal static class ElevatedDefenderProvider
{
    public static DefenderStatus QueryReadOnly()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var registered = QuerySecurityCenterProducts();

        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Defender");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(
                "SELECT AMServiceEnabled, AntivirusEnabled, RealTimeProtectionEnabled, BehaviorMonitorEnabled, " +
                "AMRunningMode, AntivirusSignatureVersion, AntivirusSignatureLastUpdated, QuickScanEndTime, FullScanEndTime, IsTamperProtected " +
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

                    var (state, summary) = DefenderStatus.ClassifyState(serviceEnabled, avEnabled, rtEnabled, mode, registered);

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
                        LastQuickScanUtc: lastQuick,
                        LastFullScanUtc: lastFull,
                        RegisteredProducts: registered,
                        DataSource: "Vergil.Elevated (MSFT_MpComputerStatus + SecurityCenter2)",
                        UsedElevatedAccess: true,
                        UnavailableReason: null);
                }
            }
        }
        catch (Exception ex)
        {
            var (fallbackState, fallbackSummary) = DefenderStatus.ClassifyState(null, null, null, null, registered);
            return new DefenderStatus(
                now, fallbackState, fallbackSummary, null, null, null, null, null, null, null, null, null, null,
                registered, "Vergil.Elevated (SecurityCenter2)", true, ex.Message);
        }

        return new DefenderStatus(
            now, DefenderProtectionState.Unavailable, "Microsoft Defender WMI provider returned no status record.",
            null, null, null, null, null, null, null, null, null, null,
            registered, "Vergil.Elevated (MSFT_MpComputerStatus)", true, "No MSFT_MpComputerStatus instance returned.");
    }

    private static IReadOnlyList<RegisteredAntivirusProduct> QuerySecurityCenterProducts()
    {
        var list = new List<RegisteredAntivirusProduct>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\SecurityCenter2");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT displayName, productState FROM AntiVirusProduct"));
            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    string name = obj["displayName"]?.ToString()?.Trim() ?? "Unknown Antivirus";
                    uint rawState = obj["productState"] is uint u ? u : (obj["productState"] is int i ? unchecked((uint)i) : 0u);
                    var (isEnabled, isUpToDate) = DefenderStatus.DecodeSecurityCenterProductState(rawState);
                    bool isDefender = name.Contains("Defender", StringComparison.OrdinalIgnoreCase);
                    list.Add(new RegisteredAntivirusProduct(name, isEnabled, isUpToDate, isDefender));
                }
            }
        }
        catch
        {
            // SecurityCenter2 unavailable on Server SKUs or restricted hosts.
        }
        return list;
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
