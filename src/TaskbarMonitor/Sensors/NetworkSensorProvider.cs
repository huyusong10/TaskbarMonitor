using System.Diagnostics;
using System.Net.NetworkInformation;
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
    private long _lastTimestamp;
    private bool _hasBaseline;

    public NetworkSensorProvider()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkTopologyChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkTopologyChanged;
    }

    private void OnNetworkTopologyChanged(object? sender, EventArgs e)
    {
        _needsRescan = true;
    }

    public NetworkMetrics Sample(bool forceRescan = false)
    {
        try
        {
            if (_needsRescan || forceRescan)
            {
                RescanTargets();
            }

            if (_cachedTargets.Count == 0)
            {
                _hasBaseline = false;
                return new NetworkMetrics(0, 0, "无活动网络连接", IsFallbackVirtual: false);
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
                _needsRescan = true;
            }

            long now = Stopwatch.GetTimestamp();
            double rxRate = 0;
            double txRate = 0;

            if (_hasBaseline && totalRx >= _lastRxBytes && totalTx >= _lastTxBytes)
            {
                double elapsedSec = (now - _lastTimestamp) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 0.1)
                {
                    rxRate = (totalRx - _lastRxBytes) / elapsedSec;
                    txRate = (totalTx - _lastTxBytes) / elapsedSec;
                }
            }

            _lastRxBytes = totalRx;
            _lastTxBytes = totalTx;
            _lastTimestamp = now;
            _hasBaseline = true;

            return new NetworkMetrics(rxRate, txRate, _cachedSummary, _cachedIsFallback);
        }
        catch
        {
            _needsRescan = true;
            return new NetworkMetrics(0, 0, "网络状态暂不可用", IsFallbackVirtual: false);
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

    private static bool IsLikelyPhysicalAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is not NetworkInterfaceType.Ethernet
                                    and not NetworkInterfaceType.Wireless80211
                                    and not NetworkInterfaceType.GigabitEthernet
                                    and not NetworkInterfaceType.FastEthernetT)
        {
            return false;
        }

        if (HasFilterDriverSuffix(nic)) return false;

        string combined = $"{nic.Name} {nic.Description}";
        foreach (string kw in ExcludedKeywords)
        {
            if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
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
