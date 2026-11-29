using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Vergil.Core.Telemetry;

namespace Vergil.Infrastructure.Hardware;

/// <summary>
/// Read-only network interface discovery and throughput/session traffic monitor using
/// System.Net.NetworkInformation, Windows MSFT_NetAdapter metadata (for physical vs. virtual classification),
/// and iphlpapi.dll GetIpForwardTable (for local Windows default-route primary interface selection).
/// Never inspects packet contents, transmits telemetry, or sums virtual + physical traffic together.
/// </summary>
internal sealed class NetworkMonitor
{
    private const string NetApiSource = "Windows Network API (NetworkInterface)";
    private const double BytesPerKiB = 1024.0;
    private const double BytesPerMiB = 1024.0 * 1024.0;
    private static readonly TimeSpan AdapterMetadataRefreshInterval = TimeSpan.FromSeconds(30);

    private sealed class AdapterCounterState
    {
        public long LastBytesSent;
        public long LastBytesReceived;
        public DateTimeOffset LastTimestamp;
        public long SessionBytesSent;
        public long SessionBytesReceived;
    }

    internal sealed record AdapterMetadata(
        string DeviceGuid,
        int InterfaceIndex,
        bool IsVirtual,
        bool IsHardwareInterface);

    internal sealed record PrimaryCandidate(
        string DeviceId,
        bool IsActive,
        bool IsVirtual,
        bool HasDefaultRoute,
        bool HasGateway,
        uint? DefaultRouteMetric,
        double ThroughputKiBs,
        long? LinkSpeedMbps);

    private readonly Dictionary<string, AdapterCounterState> _states = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, AdapterMetadata> _adapterMetadataByGuid = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastMetadataRefreshUtc = DateTimeOffset.MinValue;

    public IReadOnlyList<NetworkAdapterInfo> DiscoverInventory()
    {
        RefreshAdapterMetadata(DateTimeOffset.UtcNow, force: true);
        var list = new List<NetworkAdapterInfo>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!ShouldIncludeAdapter(nic, out bool isVirtual))
                {
                    continue;
                }

                long? speedMbps = nic.Speed > 0 ? nic.Speed / 1_000_000L : null;
                list.Add(new NetworkAdapterInfo(
                    DeviceId: $"net:{nic.Id}",
                    Name: nic.Name,
                    Description: nic.Description,
                    InterfaceType: FormatInterfaceType(nic.NetworkInterfaceType),
                    IsVirtual: isVirtual,
                    LinkSpeedMbps: speedMbps));
            }
        }
        catch
        {
            // Return whatever adapters were enumerated cleanly.
        }

        return list;
    }

    public NetworkTelemetry Sample(DateTimeOffset timestamp, ref int sensorErrorCount)
    {
        RefreshAdapterMetadata(timestamp, force: false);
        Dictionary<uint, uint> defaultRouteMetrics = QueryIpv4DefaultRouteMetrics();

        var interfaces = new List<NetworkInterfaceTelemetry>();
        var candidates = new List<PrimaryCandidate>();

        try
        {
            NetworkInterface[] all = NetworkInterface.GetAllNetworkInterfaces();
            var activeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (NetworkInterface nic in all)
            {
                if (!ShouldIncludeAdapter(nic, out bool isVirtual))
                {
                    continue;
                }

                string deviceId = $"net:{nic.Id}";
                activeIds.Add(deviceId);
                bool isUp = nic.OperationalStatus == OperationalStatus.Up;
                long? speedMbps = nic.Speed > 0 ? nic.Speed / 1_000_000L : null;

                var (hasDefaultRoute, routeMetric, hasGateway) = InspectRoutingForInterface(nic, defaultRouteMetrics);

                double? uploadKiBs = null;
                double? downloadKiBs = null;
                double? sessionSentMiB = null;
                double? sessionRecvMiB = null;

                try
                {
                    IPInterfaceStatistics stats = nic.GetIPStatistics();
                    long sent = stats.BytesSent;
                    long recv = stats.BytesReceived;

                    if (_states.TryGetValue(deviceId, out var prev))
                    {
                        double elapsedSec = (timestamp - prev.LastTimestamp).TotalSeconds;
                        long deltaSent = sent >= prev.LastBytesSent ? sent - prev.LastBytesSent : 0;
                        long deltaRecv = recv >= prev.LastBytesReceived ? recv - prev.LastBytesReceived : 0;

                        prev.SessionBytesSent += deltaSent;
                        prev.SessionBytesReceived += deltaRecv;
                        prev.LastBytesSent = sent;
                        prev.LastBytesReceived = recv;
                        prev.LastTimestamp = timestamp;

                        if (elapsedSec > 0.1)
                        {
                            uploadKiBs = (deltaSent / elapsedSec) / BytesPerKiB;
                            downloadKiBs = (deltaRecv / elapsedSec) / BytesPerKiB;
                        }

                        sessionSentMiB = prev.SessionBytesSent / BytesPerMiB;
                        sessionRecvMiB = prev.SessionBytesReceived / BytesPerMiB;
                    }
                    else
                    {
                        _states[deviceId] = new AdapterCounterState
                        {
                            LastBytesSent = sent,
                            LastBytesReceived = recv,
                            LastTimestamp = timestamp,
                            SessionBytesSent = 0,
                            SessionBytesReceived = 0
                        };
                        sessionSentMiB = 0;
                        sessionRecvMiB = 0;
                    }
                }
                catch
                {
                    sensorErrorCount++;
                }

                var uploadMetric = TelemetryMetric.FromReading(
                    deviceId,
                    $"{deviceId}:uploadRate",
                    "NetworkRate",
                    uploadKiBs,
                    "KiB/s",
                    timestamp,
                    NetApiSource,
                    minValid: 0,
                    missingState: MetricAvailabilityState.TemporarilyUnavailable,
                    missingReason: "Awaiting second network counter sample for rate delta.");

                var downloadMetric = TelemetryMetric.FromReading(
                    deviceId,
                    $"{deviceId}:downloadRate",
                    "NetworkRate",
                    downloadKiBs,
                    "KiB/s",
                    timestamp,
                    NetApiSource,
                    minValid: 0,
                    missingState: MetricAvailabilityState.TemporarilyUnavailable,
                    missingReason: "Awaiting second network counter sample for rate delta.");

                var sentMetric = TelemetryMetric.FromReading(
                    deviceId,
                    $"{deviceId}:sessionSent",
                    "NetworkTotal",
                    sessionSentMiB,
                    "MiB",
                    timestamp,
                    NetApiSource,
                    minValid: 0);

                var recvMetric = TelemetryMetric.FromReading(
                    deviceId,
                    $"{deviceId}:sessionReceived",
                    "NetworkTotal",
                    sessionRecvMiB,
                    "MiB",
                    timestamp,
                    NetApiSource,
                    minValid: 0);

                interfaces.Add(new NetworkInterfaceTelemetry(
                    DeviceId: deviceId,
                    Name: nic.Name,
                    Description: nic.Description,
                    InterfaceType: FormatInterfaceType(nic.NetworkInterfaceType),
                    IsVirtual: isVirtual,
                    HasDefaultRoute: hasDefaultRoute,
                    ConnectionStatus: nic.OperationalStatus.ToString(),
                    IsActive: isUp,
                    LinkSpeedMbps: speedMbps,
                    UploadRate: uploadMetric,
                    DownloadRate: downloadMetric,
                    SessionSent: sentMetric,
                    SessionReceived: recvMetric));

                candidates.Add(new PrimaryCandidate(
                    DeviceId: deviceId,
                    IsActive: isUp,
                    IsVirtual: isVirtual,
                    HasDefaultRoute: hasDefaultRoute,
                    HasGateway: hasGateway,
                    DefaultRouteMetric: routeMetric,
                    ThroughputKiBs: (uploadKiBs ?? 0) + (downloadKiBs ?? 0),
                    LinkSpeedMbps: speedMbps));
            }

            // Keep state dictionary bounded to active adapters.
            foreach (string stale in _states.Keys.Where(k => !activeIds.Contains(k)).ToList())
            {
                _states.Remove(stale);
            }
        }
        catch
        {
            sensorErrorCount++;
        }

        string? primaryId = SelectPrimaryAdapterId(candidates);

        // Order: default-route active physical first, then active physical, then active virtual, then inactive physical, then inactive virtual.
        interfaces.Sort((a, b) =>
        {
            int primaryCmp = (b.DeviceId == primaryId).CompareTo(a.DeviceId == primaryId);
            if (primaryCmp != 0) return primaryCmp;

            int activeCmp = b.IsActive.CompareTo(a.IsActive);
            if (activeCmp != 0) return activeCmp;

            int physCmp = a.IsVirtual.CompareTo(b.IsVirtual);
            if (physCmp != 0) return physCmp;

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return new NetworkTelemetry(primaryId, interfaces);
    }

    /// <summary>
    /// Deterministic, routing-aware primary network interface selection.
    /// Prefers active physical interfaces with a Windows default route over virtual interfaces
    /// (such as Hyper-V/WSL vEthernet adapters that report 10 Gbps virtual link speed).
    /// </summary>
    internal static string? SelectPrimaryAdapterId(IReadOnlyList<PrimaryCandidate> candidates)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(c => c.IsActive)
            .ThenByDescending(c => c.IsActive && !c.IsVirtual && c.HasDefaultRoute)
            .ThenByDescending(c => c.IsActive && !c.IsVirtual && c.HasGateway)
            .ThenByDescending(c => c.IsActive && !c.IsVirtual)
            .ThenByDescending(c => c.IsActive && c.HasDefaultRoute)
            .ThenByDescending(c => c.IsActive && c.HasGateway)
            .ThenBy(c => c.DefaultRouteMetric ?? uint.MaxValue)
            .ThenByDescending(c => c.ThroughputKiBs)
            .ThenByDescending(c => c.LinkSpeedMbps ?? 0)
            .ThenBy(c => c.IsVirtual)
            .First()
            .DeviceId;
    }

    private (bool HasDefaultRoute, uint? RouteMetric, bool HasGateway) InspectRoutingForInterface(
        NetworkInterface nic,
        Dictionary<uint, uint> defaultRouteMetrics)
    {
        bool hasDefaultRoute = false;
        uint? metric = null;
        bool hasGateway = false;

        try
        {
            IPInterfaceProperties ipProps = nic.GetIPProperties();
            foreach (GatewayIPAddressInformation gw in ipProps.GatewayAddresses)
            {
                if (gw.Address is not null
                    && !IPAddress.IsLoopback(gw.Address)
                    && !gw.Address.Equals(IPAddress.Any)
                    && !gw.Address.Equals(IPAddress.IPv6Any))
                {
                    hasGateway = true;
                    break;
                }
            }

            if (nic.Supports(NetworkInterfaceComponent.IPv4))
            {
                IPv4InterfaceProperties? v4 = ipProps.GetIPv4Properties();
                if (v4 is not null && defaultRouteMetrics.TryGetValue((uint)v4.Index, out uint m))
                {
                    hasDefaultRoute = true;
                    metric = m;
                }
            }

            if (!hasDefaultRoute && _adapterMetadataByGuid.TryGetValue(nic.Id, out var meta)
                && defaultRouteMetrics.TryGetValue((uint)meta.InterfaceIndex, out uint metaMetric))
            {
                hasDefaultRoute = true;
                metric = metaMetric;
            }
        }
        catch
        {
            // Interface IP properties may be unavailable on disconnected/down interfaces.
        }

        return (hasDefaultRoute, metric, hasGateway);
    }

    private bool ShouldIncludeAdapter(NetworkInterface nic, out bool isVirtual)
    {
        isVirtual = false;

        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
        {
            return false;
        }

        if (nic.OperationalStatus == OperationalStatus.NotPresent)
        {
            return false;
        }

        // When Windows MSFT_NetAdapter metadata is available, use it as the authoritative, language-independent
        // adapter registry to exclude OS lightweight filters (WFP, QoS, vSwitch extensions, localized LAN* miniports)
        // while preserving all real physical and virtual adapters (e.g., Wi-Fi, Ethernet, WSL vEthernet, VPN).
        if (_adapterMetadataByGuid.Count > 0)
        {
            if (_adapterMetadataByGuid.TryGetValue(nic.Id, out var meta))
            {
                isVirtual = meta.IsVirtual || !meta.IsHardwareInterface || IsHeuristicVirtualAdapter(nic);
                return true;
            }

            return false;
        }

        if (IsIgnoredFilterOrMiniport(nic))
        {
            return false;
        }

        isVirtual = IsHeuristicVirtualAdapter(nic);
        return true;
    }

    private void RefreshAdapterMetadata(DateTimeOffset now, bool force)
    {
        if (!force && now - _lastMetadataRefreshUtc < AdapterMetadataRefreshInterval)
        {
            return;
        }

        _lastMetadataRefreshUtc = now;
        var map = new Dictionary<string, AdapterMetadata>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var scope = new ManagementScope(@"\\.\root\StandardCimv2");
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT DeviceID, InterfaceIndex, Virtual, HardwareInterface FROM MSFT_NetAdapter"));

            foreach (ManagementObject obj in searcher.Get().OfType<ManagementObject>())
            {
                using (obj)
                {
                    string? devId = obj["DeviceID"]?.ToString()?.Trim();
                    if (string.IsNullOrWhiteSpace(devId))
                    {
                        continue;
                    }

                    int ifIndex = obj["InterfaceIndex"] is uint idx ? (int)idx : (obj["InterfaceIndex"] is int i ? i : 0);
                    bool isVirt = obj["Virtual"] is bool v && v;
                    bool isHw = obj["HardwareInterface"] is bool hw && hw;
                    map[devId] = new AdapterMetadata(devId, ifIndex, isVirt, isHw);
                }
            }
        }
        catch
        {
            // Fall back to heuristic filtering if StandardCimv2 WMI namespace is unavailable.
        }

        if (map.Count > 0)
        {
            _adapterMetadataByGuid = map;
        }
    }

    private static Dictionary<uint, uint> QueryIpv4DefaultRouteMetrics()
    {
        var result = new Dictionary<uint, uint>();
        int size = 0;
        _ = NativeMethods.GetIpForwardTable(IntPtr.Zero, ref size, bOrder: true);
        if (size <= 0)
        {
            return result;
        }

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NativeMethods.GetIpForwardTable(buffer, ref size, bOrder: true) != 0)
            {
                return result;
            }

            int count = Marshal.ReadInt32(buffer);
            int rowSize = Marshal.SizeOf<NativeMethods.MibIpForwardRow>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<NativeMethods.MibIpForwardRow>(IntPtr.Add(buffer, 4 + i * rowSize));
                if (row.ForwardDest == 0 && row.ForwardMask == 0)
                {
                    if (!result.TryGetValue(row.ForwardIfIndex, out uint existing) || row.ForwardMetric1 < existing)
                    {
                        result[row.ForwardIfIndex] = row.ForwardMetric1;
                    }
                }
            }
        }
        catch
        {
            // Ignore routing table query errors cleanly.
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    private static bool IsIgnoredFilterOrMiniport(NetworkInterface nic)
    {
        string desc = nic.Description ?? string.Empty;
        string name = nic.Name ?? string.Empty;

        return desc.Contains("Pseudo-Interface", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Kernel Debug", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Filter", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("QoS Packet Scheduler", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("WFP", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Wi-Fi Direct Virtual", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Teredo", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("ISATAP", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Virtual Switch", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("vSwitch", StringComparison.OrdinalIgnoreCase)
            || name.Contains("* ", StringComparison.Ordinal);
    }

    internal static bool IsHeuristicVirtualAdapter(NetworkInterface nic)
    {
        string desc = nic.Description ?? string.Empty;
        string name = nic.Name ?? string.Empty;

        return desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("OpenVPN", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Docker", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase)
            || name.Contains("WSL", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatInterfaceType(NetworkInterfaceType type) => type switch
    {
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => "Ethernet",
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Wman or NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => "Cellular",
        _ => type.ToString()
    };
}
