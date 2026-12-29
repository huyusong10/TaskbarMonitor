using System.Diagnostics;
using System.Net.NetworkInformation;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 实时网速采集器（三级精准过滤与降级）：
/// 1. 优先仅统计“配置了默认网关”的真实物理网卡，彻底规避企业安全过滤驱动（如 WFP/QoS/Tnfcap/TPacket）、WAN Miniport 与 TUN 代理导致的流量翻倍；
/// 2. 无默认网关的纯内网环境降级为所有非虚拟物理网卡；
/// 3. 纯虚拟机无物理网卡时降级为有网关或非过滤驱动的在线非回环接口。
/// </summary>
internal sealed class NetworkSensorProvider
{
    private static readonly string[] ExcludedKeywords =
    [
        "virtual", "pseudo", "tap", "tun", "wintun", "mihomo", "clash", "meta tunnel",
        "tailscale", "zerotier", "wireguard", "vmware", "hyper-v", "vethernet", "vbox",
        "wan miniport", "packet driver", "lightweight", "scheduler", "filter", "wfp",
        "qos", "tnfcap", "tpacket", "teredo", "isatap", "bluetooth", "npcap", "loopback"
    ];

    private long _lastRxBytes;
    private long _lastTxBytes;
    private long _lastTimestamp;
    private bool _hasBaseline;
    private string _lastTargetSignature = string.Empty;

    public NetworkMetrics Sample()
    {
        try
        {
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
                // 纯虚拟环境降级：优先有网关且非驱动过滤层的接口
                var nonFilter = upAdapters.Where(n => !HasFilterDriverSuffix(n)).ToList();
                var withGw = nonFilter.Where(HasGateway).ToList();
                targets = withGw.Count > 0 ? withGw : nonFilter;
                isFallback = targets.Count > 0;
            }

            if (targets.Count == 0)
            {
                _hasBaseline = false;
                _lastTargetSignature = string.Empty;
                return new NetworkMetrics(0, 0, "无活动网络连接", IsFallbackVirtual: false);
            }

            string targetSig = string.Join('|', targets.Select(t => t.Id));

            long totalRx = 0;
            long totalTx = 0;
            foreach (var nic in targets)
            {
                try
                {
                    var stats = nic.GetIPStatistics();
                    totalRx += stats.BytesReceived;
                    totalTx += stats.BytesSent;
                }
                catch
                {
                    // 忽略瞬时断开的单个网卡
                }
            }

            long now = Stopwatch.GetTimestamp();
            double rxRate = 0;
            double txRate = 0;

            if (_hasBaseline && targetSig == _lastTargetSignature && totalRx >= _lastRxBytes && totalTx >= _lastTxBytes)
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
            _lastTargetSignature = targetSig;
            _hasBaseline = true;

            string summary = targets.Count == 1
                ? targets[0].Name
                : $"{targets[0].Name} 等 {targets.Count} 块网卡";

            return new NetworkMetrics(rxRate, txRate, summary, isFallback);
        }
        catch
        {
            return new NetworkMetrics(0, 0, "网络状态暂不可用", IsFallbackVirtual: false);
        }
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
        // Windows 挂载在物理网卡上的 NDIS LWF 过滤层名称通常以 "-0000" 等四位序号结尾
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

        if (HasFilterDriverSuffix(nic))
        {
            return false;
        }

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
}
