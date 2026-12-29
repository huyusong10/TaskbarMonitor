using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 实时网速采集器（三级精准过滤 + 网卡列表缓存）：
/// 1. 仅在首次、每 10 个周期或收到系统网络变更事件时重新扫描全机网卡与默认网关；
/// 2. 平时每秒快路径直接对缓存的目标物理网卡读统计字节，大幅降低枚举与 GC 开销；
/// 3. 过滤 NDIS LWF 过滤层（-000x）与虚拟/TUN 网卡防流量翻倍，无物理网卡时自动逐级降级。
/// </summary>
internal sealed class NetworkSensorProvider : IDisposable
{
    private static readonly string[] ExcludedKeywords =
    [
        "virtual", "pseudo", "tap", "tun", "wintun", "mihomo", "clash", "meta tunnel",
        "tailscale", "zerotier", "wireguard", "vmware", "hyper-v", "vethernet", "vbox",
        "wan miniport", "packet driver", "lightweight", "scheduler", "filter", "wfp",
        "qos", "tnfcap", "tpacket", "teredo", "isatap", "bluetooth", "npcap", "loopback"
    ];

    private List<NetworkInterface> _cachedTargets = [];
    private string _cachedSummary = "无活动网络连接";
    private bool _cachedIsFallback;
    private string _targetSignature = string.Empty;
    private volatile bool _needsRescan = true;

    private long _lastRxBytes;
    private long _lastTxBytes;
    private long _sessionRxBytes;
    private long _sessionTxBytes;
    private long _lastTimestamp;
    private bool _hasBaseline;
    private NetworkMetrics? _lastMetrics;

    public NetworkSensorProvider()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkTopologyChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkTopologyChanged;
    }

    private void OnNetworkTopologyChanged(object? sender, EventArgs e)
    {
        _needsRescan = true;
    }

    public NetworkMetrics Sample(bool forceRescan = false, bool isAdHocRefresh = false, bool includeDetails = false)
    {
        try
        {
            // 按需展开补采若距上次主采样不足 400ms，复用上次速率并仅按需补充网卡详情，避免短时间窗口把网速归零
            if (isAdHocRefresh && _hasBaseline && _lastMetrics is not null && !_needsRescan)
            {
                double sinceLastSec = (Stopwatch.GetTimestamp() - _lastTimestamp) / (double)Stopwatch.Frequency;
                if (sinceLastSec < 0.4)
                {
                    return _lastMetrics with
                    {
                        SessionDownloadBytes = _sessionRxBytes,
                        SessionUploadBytes = _sessionTxBytes,
                        PrimaryAdapter = includeDetails ? BuildPrimaryAdapterDetail() : null
                    };
                }
            }

            if (_needsRescan || forceRescan)
            {
                RescanTargets();
            }

            if (_cachedTargets.Count == 0)
            {
                _hasBaseline = false;
                _lastMetrics = new NetworkMetrics(
                    0, 0, "无活动网络连接", IsFallbackVirtual: false,
                    SessionDownloadBytes: _sessionRxBytes,
                    SessionUploadBytes: _sessionTxBytes);
                return _lastMetrics;
            }

            long totalRx = 0;
            long totalTx = 0;
            bool readFailed = false;
            foreach (var nic in _cachedTargets)
            {
                try
                {
                    var stats = nic.GetIPStatistics();
                    totalRx += stats.BytesReceived;
                    totalTx += stats.BytesSent;
                }
                catch
                {
                    readFailed = true;
                }
            }

            if (readFailed)
            {
                // 多网卡场景下若有任意网卡统计读取失败，禁止用残缺总和推进差分基线，
                // 避免下一拍该网卡恢复后凭空计入其历史累计字节引发 GB/s 假尖峰与累计流量污染
                _needsRescan = true;
                _hasBaseline = false;
                _lastMetrics = new NetworkMetrics(
                    0,
                    0,
                    _cachedSummary,
                    _cachedIsFallback,
                    SessionDownloadBytes: _sessionRxBytes,
                    SessionUploadBytes: _sessionTxBytes,
                    PrimaryAdapter: includeDetails ? BuildPrimaryAdapterDetail() : null);
                return _lastMetrics;
            }

            long now = Stopwatch.GetTimestamp();
            double rxRate = 0;
            double txRate = 0;

            if (_hasBaseline && totalRx >= _lastRxBytes && totalTx >= _lastTxBytes)
            {
                long deltaRx = totalRx - _lastRxBytes;
                long deltaTx = totalTx - _lastTxBytes;
                double elapsedSec = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 0.1)
                {
                    rxRate = deltaRx / elapsedSec;
                    txRate = deltaTx / elapsedSec;
                }

                // 仅累加正向增量，且基线同步前移确保不重复计入会话累计流量
                _sessionRxBytes += deltaRx;
                _sessionTxBytes += deltaTx;
            }

            _lastRxBytes = totalRx;
            _lastTxBytes = totalTx;
            _lastTimestamp = now;
            _hasBaseline = true;

            _lastMetrics = new NetworkMetrics(
                rxRate,
                txRate,
                _cachedSummary,
                _cachedIsFallback,
                SessionDownloadBytes: _sessionRxBytes,
                SessionUploadBytes: _sessionTxBytes,
                PrimaryAdapter: includeDetails ? BuildPrimaryAdapterDetail() : null);
            return _lastMetrics;
        }
        catch
        {
            _needsRescan = true;
            return new NetworkMetrics(
                0, 0, "网络状态暂不可用", IsFallbackVirtual: false,
                SessionDownloadBytes: _sessionRxBytes,
                SessionUploadBytes: _sessionTxBytes);
        }
    }

    private NetworkAdapterDetail? BuildPrimaryAdapterDetail()
    {
        if (_cachedTargets.Count == 0) return null;
        var nic = _cachedTargets[0];
        try
        {
            string typeLabel = nic.NetworkInterfaceType switch
            {
                NetworkInterfaceType.Wireless80211 => "Wi-Fi",
                NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => "以太网",
                _ => nic.NetworkInterfaceType.ToString()
            };

            long? linkSpeed = nic.Speed > 0 ? nic.Speed : null;
            string? ipv4 = null;
            string? gateway = null;

            var ipProps = nic.GetIPProperties();
            foreach (var uni in ipProps.UnicastAddresses)
            {
                if (uni.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    ipv4 = uni.Address.ToString();
                    break;
                }
            }

            foreach (var gw in ipProps.GatewayAddresses)
            {
                if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    gateway = gw.Address.ToString();
                    break;
                }
            }

            return new NetworkAdapterDetail(
                Name: nic.Name,
                Description: nic.Description,
                InterfaceTypeLabel: typeLabel,
                LinkSpeedBitsPerSec: linkSpeed,
                IPv4Address: ipv4,
                GatewayAddress: gateway);
        }
        catch
        {
            return new NetworkAdapterDetail(nic.Name, nic.Description, "网络", nic.Speed > 0 ? nic.Speed : null, null, null);
        }
    }

    private void RescanTargets()
    {
        _needsRescan = false;

        var upAdapters = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is not NetworkInterfaceType.Loopback
                                              and not NetworkInterfaceType.Tunnel)
            .ToList();

        var physicalAll = upAdapters.Where(IsLikelyPhysicalAdapter).ToList();
        var physicalWithGateway = physicalAll.Where(HasGateway).ToList();

        List<NetworkInterface> targets;
        bool isFallback = false;

        if (physicalWithGateway.Count > 0)
        {
            targets = physicalWithGateway;
        }
        else if (physicalAll.Count > 0)
        {
            targets = physicalAll;
        }
        else
        {
            var nonFilter = upAdapters.Where(n => !HasFilterDriverSuffix(n)).ToList();
            var withGw = nonFilter.Where(HasGateway).ToList();
            targets = withGw.Count > 0 ? withGw : nonFilter;
            isFallback = targets.Count > 0;
        }

        string newSig = string.Join('|', targets.Select(t => t.Id));
        if (newSig != _targetSignature)
        {
            // 网卡集合发生变化时重置基线，防止跨网卡切换出现虚假尖峰
            _hasBaseline = false;
            _targetSignature = newSig;
        }

        _cachedTargets = targets;
        _cachedIsFallback = isFallback;
        _cachedSummary = targets.Count switch
        {
            0 => "无活动网络连接",
            1 => targets[0].Name,
            _ => $"{targets[0].Name} 等 {targets.Count} 块网卡"
        };
    }

    private static bool HasGateway(NetworkInterface nic)
    {
        try
        {
            return nic.GetIPProperties().GatewayAddresses.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasFilterDriverSuffix(NetworkInterface nic)
    {
        return nic.Name.Contains("-000", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyPhysicalAdapter(NetworkInterface nic) =>
        IsPhysicalAdapterCandidate(nic.NetworkInterfaceType, nic.Name, nic.Description);

    /// <summary>
    /// 纯逻辑物理网卡候选判定（排除 NDIS -000x 过滤层与常见虚拟/TUN 驱动），独立暴露供单元测试回归
    /// </summary>
    internal static bool IsPhysicalAdapterCandidate(NetworkInterfaceType type, string name, string description)
    {
        if (type is not NetworkInterfaceType.Ethernet
                and not NetworkInterfaceType.Wireless80211
                and not NetworkInterfaceType.GigabitEthernet
                and not NetworkInterfaceType.FastEthernetT)
        {
            return false;
        }

        if (name.Contains("-000", StringComparison.OrdinalIgnoreCase)) return false;

        foreach (string kw in ExcludedKeywords)
        {
            if (name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                description.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkTopologyChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkTopologyChanged;
    }
}
