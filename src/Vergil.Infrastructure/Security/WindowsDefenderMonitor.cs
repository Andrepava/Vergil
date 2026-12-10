using System.Management;
using Vergil.Core.Contracts;
using Vergil.Core.Persistence;
using Vergil.Core.Security;

namespace Vergil.Infrastructure.Security;

public sealed record DefenderWmiComputerStatusSnapshot(
    bool? ServiceEnabled,
    bool? AntivirusEnabled,
    bool? RealTimeProtectionEnabled,
    bool? BehaviorMonitorEnabled,
    bool? TamperProtected,
    string? RunningMode,
    string? SignatureVersion,
    DateTimeOffset? SignatureLastUpdatedUtc,
    DateTimeOffset? LastQuickScanUtc,
    DateTimeOffset? LastFullScanUtc,
    DateTimeOffset? LastQuickScanStartedUtc = null);

public sealed record DefenderWmiQueryOutcome(
    bool Succeeded,
    bool AccessDenied,
    DefenderWmiComputerStatusSnapshot? Snapshot,
    string? ErrorMessage = null);

public sealed record SecurityCenterQueryOutcome(
    bool Succeeded,
    IReadOnlyList<RegisteredAntivirusProduct> Products,
    string? ErrorMessage = null);

public interface IDefenderWmiDataSource
{
    SecurityCenterQueryOutcome QuerySecurityCenterProducts();
    DefenderWmiQueryOutcome QueryDefenderComputerStatus();
}

internal sealed class WindowsDefenderWmiDataSource : IDefenderWmiDataSource
{
    public SecurityCenterQueryOutcome QuerySecurityCenterProducts()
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

            return new SecurityCenterQueryOutcome(true, list);
        }
        catch (Exception ex)
        {
            return new SecurityCenterQueryOutcome(false, Array.Empty<RegisteredAntivirusProduct>(), ex.Message);
        }
    }

    public DefenderWmiQueryOutcome QueryDefenderComputerStatus()
    {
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
                    var snapshot = new DefenderWmiComputerStatusSnapshot(
                        ServiceEnabled: obj["AMServiceEnabled"] as bool?,
                        AntivirusEnabled: obj["AntivirusEnabled"] as bool?,
                        RealTimeProtectionEnabled: obj["RealTimeProtectionEnabled"] as bool?,
                        BehaviorMonitorEnabled: obj["BehaviorMonitorEnabled"] as bool?,
                        TamperProtected: obj["IsTamperProtected"] as bool?,
                        RunningMode: obj["AMRunningMode"]?.ToString()?.Trim(),
                        SignatureVersion: obj["AntivirusSignatureVersion"]?.ToString()?.Trim(),
                        SignatureLastUpdatedUtc: ParseCimDate(obj["AntivirusSignatureLastUpdated"]?.ToString()),
                        LastQuickScanStartedUtc: ParseCimDate(obj["QuickScanStartTime"]?.ToString()),
                        LastQuickScanUtc: ParseCimDate(obj["QuickScanEndTime"]?.ToString()),
                        LastFullScanUtc: ParseCimDate(obj["FullScanEndTime"]?.ToString()));
                    return new DefenderWmiQueryOutcome(true, false, snapshot);
                }
            }

            return new DefenderWmiQueryOutcome(false, false, null, "No Microsoft Defender status record was returned.");
        }
        catch (ManagementException mex) when (mex.ErrorCode == ManagementStatus.AccessDenied)
        {
            return new DefenderWmiQueryOutcome(false, true, null, "Microsoft Defender WMI access was denied under standard user privileges.");
        }
        catch (Exception ex)
        {
            return new DefenderWmiQueryOutcome(false, false, null, $"Microsoft Defender WMI unavailable: {ex.Message}");
        }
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

/// <summary>
/// Strictly read-only Microsoft Defender & Windows Security Center status monitor (V-18).
/// Queries documented Windows WMI interfaces under standard user privileges first,
/// falling back to the isolated Vergil.Elevated helper only for read-only queries when access is denied.
/// Uses supported SecurityCenter2 product identity fields (instanceGuid, signed paths) rather than
/// product display-name substrings, and classifies contradictory or incomplete status conservatively.
/// Never initiates scans, updates signatures, or alters antivirus configuration.
/// </summary>
public sealed class WindowsDefenderMonitor : IDefenderStatusProvider
{
    private readonly IMonitoringModeController? _modeController;
    private readonly IActivityEventSink? _activitySink;
    private readonly IDefenderWmiDataSource _dataSource;
    private readonly object _stateSync = new();
    private (DefenderProtectionState State, bool? RealTimeEnabled, bool UsedElevated)? _lastLoggedState;

    public WindowsDefenderMonitor(
        IMonitoringModeController? modeController = null,
        IActivityEventSink? activitySink = null,
        IDefenderWmiDataSource? dataSource = null)
    {
        _modeController = modeController;
        _activitySink = activitySink;
        _dataSource = dataSource ?? new WindowsDefenderWmiDataSource();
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
            DefenderProtectionState.Unavailable or DefenderProtectionState.UnknownOrContradictory => ActivitySeverity.Warning,
            _ => ActivitySeverity.Info
        };

        ActivityResult result = status.ProtectionState switch
        {
            DefenderProtectionState.Active or DefenderProtectionState.Passive or DefenderProtectionState.ReplacedByThirdParty => ActivityResult.Success,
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

        SecurityCenterQueryOutcome scOutcome;
        try
        {
            scOutcome = _dataSource.QuerySecurityCenterProducts();
        }
        catch (Exception ex)
        {
            scOutcome = new SecurityCenterQueryOutcome(false, Array.Empty<RegisteredAntivirusProduct>(), ex.Message);
        }

        IReadOnlyList<RegisteredAntivirusProduct> registered = scOutcome.Products ?? Array.Empty<RegisteredAntivirusProduct>();

        DefenderWmiQueryOutcome defOutcome;
        try
        {
            defOutcome = _dataSource.QueryDefenderComputerStatus();
        }
        catch (Exception ex)
        {
            defOutcome = new DefenderWmiQueryOutcome(false, false, null, $"Microsoft Defender provider threw an exception: {ex.Message}");
        }

        if (defOutcome.Succeeded && defOutcome.Snapshot is not null)
        {
            DefenderWmiComputerStatusSnapshot snap = defOutcome.Snapshot;
            var (state, summary) = DefenderStatus.ClassifyState(
                snap.ServiceEnabled,
                snap.AntivirusEnabled,
                snap.RealTimeProtectionEnabled,
                snap.RunningMode,
                registered,
                securityCenterQuerySucceeded: scOutcome.Succeeded,
                defenderProviderQuerySucceeded: true);

            string? note = !scOutcome.Succeeded
                ? $"Windows Security Center query failed ({scOutcome.ErrorMessage ?? "unavailable"}); third-party antivirus presence could not be ruled out."
                : null;

            return new DefenderStatus(
                CapturedAtUtc: now,
                ProtectionState: state,
                Summary: summary,
                RunningMode: string.IsNullOrWhiteSpace(snap.RunningMode) ? null : snap.RunningMode,
                ServiceEnabled: snap.ServiceEnabled,
                AntivirusEnabled: snap.AntivirusEnabled,
                RealTimeProtectionEnabled: snap.RealTimeProtectionEnabled,
                BehaviorMonitorEnabled: snap.BehaviorMonitorEnabled,
                TamperProtected: snap.TamperProtected,
                SignatureVersion: string.IsNullOrWhiteSpace(snap.SignatureVersion) ? null : snap.SignatureVersion,
                SignatureLastUpdatedUtc: snap.SignatureLastUpdatedUtc,
                LastQuickScanStartedUtc: snap.LastQuickScanStartedUtc,
                LastQuickScanUtc: snap.LastQuickScanUtc,
                LastFullScanUtc: snap.LastFullScanUtc,
                RegisteredProducts: registered,
                DataSource: scOutcome.Succeeded
                    ? "Windows Defender WMI + SecurityCenter2 (Standard User)"
                    : "Windows Defender WMI (Standard User; SecurityCenter2 unavailable)",
                UsedElevatedAccess: false,
                UnavailableReason: note,
                SecurityCenterQuerySucceeded: scOutcome.Succeeded,
                DefenderProviderQuerySucceeded: true);
        }

        if (defOutcome.AccessDenied)
        {
            // Fall back to Vergil.Elevated strictly for read-only status when standard-user WMI access is denied and Advanced Mode is connected.
            try
            {
                DefenderStatus? elevated = _modeController?.TryQueryElevatedDefenderStatus();
                if (elevated is not null)
                {
                    if (!scOutcome.Succeeded) return elevated;
                    var products = registered.Concat(elevated.RegisteredProducts).Distinct().ToArray();
                    var (state, summary) = DefenderStatus.ClassifyState(elevated.ServiceEnabled, elevated.AntivirusEnabled,
                        elevated.RealTimeProtectionEnabled, elevated.RunningMode, products, true, elevated.DefenderProviderQuerySucceeded);
                    return elevated with { ProtectionState = state, Summary = summary, RegisteredProducts = products,
                        SecurityCenterQuerySucceeded = true, DataSource = elevated.DataSource + " + standard-user SecurityCenter2" };
                }
            }
            catch
            {
                // Preserve conservative fallback below if elevated read-only query throws.
            }
        }

        var (fallbackState, fallbackSummary) = DefenderStatus.ClassifyState(
            null,
            null,
            null,
            null,
            registered,
            securityCenterQuerySucceeded: scOutcome.Succeeded,
            defenderProviderQuerySucceeded: false);

        string unavailableReason = defOutcome.ErrorMessage ?? "Microsoft Defender WMI status is unavailable.";
        if (!scOutcome.Succeeded && !string.IsNullOrWhiteSpace(scOutcome.ErrorMessage))
        {
            unavailableReason += $" SecurityCenter2 query also failed: {scOutcome.ErrorMessage}.";
        }

        return new DefenderStatus(
            CapturedAtUtc: now,
            ProtectionState: fallbackState,
            Summary: fallbackSummary,
            RunningMode: null,
            ServiceEnabled: null,
            AntivirusEnabled: null,
            RealTimeProtectionEnabled: null,
            BehaviorMonitorEnabled: null,
            TamperProtected: null,
            SignatureVersion: null,
            SignatureLastUpdatedUtc: null,
            LastQuickScanUtc: null,
            LastFullScanUtc: null,
            RegisteredProducts: registered,
            DataSource: scOutcome.Succeeded
                ? "Windows Security Center (Standard User; Defender WMI unavailable)"
                : "Windows Security Providers Unavailable (Standard User)",
            UsedElevatedAccess: false,
            UnavailableReason: unavailableReason,
            SecurityCenterQuerySucceeded: scOutcome.Succeeded,
            DefenderProviderQuerySucceeded: false);
    }
}
