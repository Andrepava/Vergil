using System.Management;
using Vergil.Core.Contracts;
using Vergil.Core.Persistence;
using Vergil.Core.Security;

namespace Vergil.Infrastructure.Security;

/// <summary>
/// Strictly read-only Microsoft Defender & Windows Security Center status monitor.
/// Queries documented Windows WMI interfaces under standard user privileges first,
/// falling back to the isolated Vergil.Elevated helper only when access is denied.
/// Never initiates scans, updates signatures, or alters antivirus configuration.
/// </summary>
public sealed class WindowsDefenderMonitor : IDefenderStatusProvider
{
    private readonly IMonitoringModeController? _modeController;
    private readonly IActivityEventSink? _activitySink;
    private readonly object _stateSync = new();
    private (DefenderProtectionState State, bool? RealTimeEnabled, bool UsedElevated)? _lastLoggedState;

    public WindowsDefenderMonitor(
        IMonitoringModeController? modeController = null,
        IActivityEventSink? activitySink = null)
    {
        _modeController = modeController;
        _activitySink = activitySink;
    }

    public DefenderStatus GetDefenderStatus()
    {
        DefenderStatus status = QueryStatusInternal();
        RecordStatusChangeIfNeeded(status);
        return status;
    }

    private void RecordStatusChangeIfNeeded(DefenderStatus status)
    {
        if (_activitySink is null)
        {
            return;
        }

        var key = (status.ProtectionState, status.RealTimeProtectionEnabled, status.UsedElevatedAccess);
        lock (_stateSync)
        {
            if (_lastLoggedState.HasValue && _lastLoggedState.Value == key)
            {
                return;
            }
            _lastLoggedState = key;
        }

        ActivitySeverity severity = status.ProtectionState switch
        {
            DefenderProtectionState.Disabled => ActivitySeverity.Critical,
            DefenderProtectionState.Unavailable => ActivitySeverity.Warning,
            _ => ActivitySeverity.Info
        };

        ActivityResult result = status.ProtectionState switch
        {
            DefenderProtectionState.Active or DefenderProtectionState.Passive or DefenderProtectionState.ReplacedByThirdParty => ActivityResult.Success,
            DefenderProtectionState.Unavailable => ActivityResult.Warning,
            _ => ActivityResult.Warning
        };

        try
        {
            _activitySink.RecordEvent(new ActivityEventCreateRequest(
                ActivityCategory.Security,
                severity,
                "defender:statusChanged",
                $"Microsoft Defender status: {status.ProtectionState}",
                status.Summary,
                result,
                $"Source: {status.DataSource}"));
        }
        catch
        {
            // Never allow activity logging errors to interrupt Defender queries.
        }
    }

    private DefenderStatus QueryStatusInternal()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        IReadOnlyList<RegisteredAntivirusProduct> registered = QuerySecurityCenterProducts();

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

                    var (state, summary) = DefenderStatus.ClassifyState(
                        serviceEnabled,
                        avEnabled,
                        rtEnabled,
                        mode,
                        registered);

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
                        DataSource: "Windows Defender WMI (Standard User)",
                        UsedElevatedAccess: false,
                        UnavailableReason: null);
                }
            }
        }
        catch (ManagementException mex) when (mex.ErrorCode == ManagementStatus.AccessDenied)
        {
            // Fall back to Vergil.Elevated only when standard-user WMI access is denied and Advanced Mode is connected.
            DefenderStatus? elevated = _modeController?.TryQueryElevatedDefenderStatus();
            if (elevated is not null)
            {
                return elevated;
            }

            var (state, summary) = DefenderStatus.ClassifyState(null, null, null, null, registered);
            return new DefenderStatus(
                now,
                state,
                summary,
                null, null, null, null, null, null, null, null, null, null,
                registered,
                "Windows Security Center (Standard User)",
                UsedElevatedAccess: false,
                UnavailableReason: "Microsoft Defender WMI access was denied under standard user privileges.");
        }
        catch (Exception ex)
        {
            var (state, summary) = DefenderStatus.ClassifyState(null, null, null, null, registered);
            return new DefenderStatus(
                now,
                state,
                summary,
                null, null, null, null, null, null, null, null, null, null,
                registered,
                "Windows Security Center (Standard User)",
                UsedElevatedAccess: false,
                UnavailableReason: $"Microsoft Defender WMI unavailable: {ex.Message}");
        }

        var (fallbackState, fallbackSummary) = DefenderStatus.ClassifyState(null, null, null, null, registered);
        return new DefenderStatus(
            now,
            fallbackState,
            fallbackSummary,
            null, null, null, null, null, null, null, null, null, null,
            registered,
            "Windows Defender WMI (Standard User)",
            UsedElevatedAccess: false,
            UnavailableReason: "No Microsoft Defender status record was returned.");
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
                    uint rawState = obj["productState"] is uint u
                        ? u
                        : (obj["productState"] is int i ? unchecked((uint)i) : 0u);
                    var (isEnabled, isUpToDate) = DefenderStatus.DecodeSecurityCenterProductState(rawState);
                    bool isDefender = name.Contains("Defender", StringComparison.OrdinalIgnoreCase);
                    list.Add(new RegisteredAntivirusProduct(name, isEnabled, isUpToDate, isDefender));
                }
            }
        }
        catch
        {
            // SecurityCenter2 may be absent on Windows Server or restricted environments.
        }

        return list;
    }

    private static DateTimeOffset? ParseCimDate(string? cim)
    {
        if (string.IsNullOrWhiteSpace(cim))
        {
            return null;
        }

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
