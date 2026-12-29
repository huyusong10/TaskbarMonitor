using System.Net.NetworkInformation;
using TaskbarMonitor.Ipc;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.UI;
using Xunit;

namespace TaskbarMonitor.Tests;

/// <summary>
/// 覆盖传感器纯逻辑契约（物理网卡防翻倍过滤、NVIDIA D3/D0 稳定 ID 一致性）与主题色板冻结性校验
/// </summary>
public sealed class SensorAndThemeContractTests
{
    [Theory]
    [InlineData(NetworkInterfaceType.Ethernet, "以太网", "Realtek PCIe 2.5GbE Family Controller", true)]
    [InlineData(NetworkInterfaceType.Wireless80211, "WLAN", "Intel(R) Wi-Fi 6E AX211 160MHz", true)]
    [InlineData(NetworkInterfaceType.Ethernet, "以太网-WFP Native MAC Layer LightWeight Filter-0000", "Realtek PCIe 2.5GbE", false)]
    [InlineData(NetworkInterfaceType.Ethernet, "以太网-Tnfcap-0001", "Tnfcap Filter Driver", false)]
    [InlineData(NetworkInterfaceType.Ethernet, "以太网 2", "Mihomo Meta Tunnel Adapter", false)]
    [InlineData(NetworkInterfaceType.Ethernet, "vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", false)]
    [InlineData(NetworkInterfaceType.Ethernet, "Tailscale", "Tailscale Tunnel", false)]
    [InlineData(NetworkInterfaceType.Ethernet, "VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter", false)]
    [InlineData(NetworkInterfaceType.Tunnel, "Teredo", "Microsoft Teredo Tunneling Adapter", false)]
    [InlineData(NetworkInterfaceType.Loopback, "Loopback", "Software Loopback Interface 1", false)]
    public void NetworkFilter_AcceptsPhysicalAndRejectsFilterOrVirtualAdapters(
        NetworkInterfaceType type,
        string name,
        string description,
        bool expected)
    {
        Assert.Equal(expected, NetworkSensorProvider.IsPhysicalAdapterCandidate(type, name, description));
    }

    [Fact]
    public void NvidiaStableId_RemainsIdenticalAcrossD3SleepAndD0Wakeup()
    {
        var sleepingAdapter = new DevicePowerMonitor.DisplayAdapterPowerInfo(
            InstanceId: @"PCI\VEN_10DE&DEV_28A1&SUBSYS_12345678&REV_A1\4&1A2B3C&0&0008",
            FriendlyName: "NVIDIA GeForce RTX 4050 Laptop GPU",
            PciBus: 1,
            PciDevice: 0,
            PowerState: DevicePowerMonitor.DevicePowerState.D3);

        var awakeAdapter = sleepingAdapter with { PowerState = DevicePowerMonitor.DevicePowerState.D0 };

        // D3 休眠期与 D0 唤醒初始化 NVML 后，必须生成完全一致的稳定 ID，防止用户隐藏显卡设置失效
        string d3Id = $"nv:{sleepingAdapter.InstanceId}";
        var matched = NvidiaGpuProvider.MatchNvidiaAdapter([awakeAdapter], pciBus: 1, pciDevice: 0);
        string d0Id = NvidiaGpuProvider.BuildStableGpuId(matched, pciDomain: 0, pciBus: 1, pciDevice: 0, fallbackIndex: 0);

        Assert.Equal(d3Id, d0Id);
    }

    [Fact]
    public void NvidiaStableId_FallsBackToPciOrIndexWhenAdapterMissing()
    {
        Assert.Equal("nv:pci:0000:01:00", NvidiaGpuProvider.BuildStableGpuId(null, 0, 1, 0, 0));
        Assert.Equal("nv:index:2", NvidiaGpuProvider.BuildStableGpuId(null, null, null, null, 2));
    }

    [Theory]
    [InlineData(TaskbarColorTheme.SolidBadge, true, false, false)]
    [InlineData(TaskbarColorTheme.SolidBadge, false, false, false)]
    [InlineData(TaskbarColorTheme.Obsidian, true, false, false)]
    [InlineData(TaskbarColorTheme.Obsidian, false, false, false)]
    [InlineData(TaskbarColorTheme.SemanticColor, true, false, true)]
    [InlineData(TaskbarColorTheme.SemanticColor, false, false, true)]
    [InlineData(TaskbarColorTheme.CyberCyan, true, true, false)]
    [InlineData(TaskbarColorTheme.CyberCyan, false, true, false)]
    public void BarThemePalette_AllThemesFrozenAndMatchContracts(
        TaskbarColorTheme theme,
        bool isSystemLight,
        bool expectTopAccent,
        bool expectColoredNet)
    {
        var p = BarThemePalette.Resolve(theme, isSystemLight);

        Assert.True(p.DockBackground.IsFrozen);
        Assert.True(p.DockBorderBrush.IsFrozen);
        Assert.True(p.PrimaryText.IsFrozen);
        Assert.True(p.CpuAccent.TagBg.IsFrozen);
        Assert.True(p.CpuAccent.PrimaryValueText.IsFrozen);
        Assert.True(p.MemoryAccent.TagBg.IsFrozen);
        Assert.True(p.SleepAccent.TagBg.IsFrozen);
        Assert.Equal(expectTopAccent, p.TopAccentBrush is not null);
        Assert.Equal(expectColoredNet, p.ColoredNetNumbers);
        if (p.TopAccentBrush is not null)
        {
            Assert.True(p.TopAccentBrush.IsFrozen);
        }
    }

    [Fact]
    public void BarThemePalette_PrefersDarkPopoverOnlyForDarkThemes()
    {
        Assert.False(BarThemePalette.PrefersDarkPopover(TaskbarColorTheme.SolidBadge));
        Assert.False(BarThemePalette.PrefersDarkPopover(TaskbarColorTheme.SemanticColor));
        Assert.True(BarThemePalette.PrefersDarkPopover(TaskbarColorTheme.Obsidian));
        Assert.True(BarThemePalette.PrefersDarkPopover(TaskbarColorTheme.CyberCyan));
    }

    [Fact]
    public void PipeSddl_RestrictsToCurrentUserSidAndMediumIntegrityLabel()
    {
        string sddl = ProcessElevationHelper.BuildCurrentUserMediumPipeSddl("S-1-5-21-100-200-300-1001");
        Assert.Equal("D:(A;;GA;;;S-1-5-21-100-200-300-1001)S:(ML;;NW;;;ME)", sddl);
    }

    [Fact]
    public void SensorPipeProtocol_RoundTripsCommandAndSnapshotMessage()
    {
        var cmd = new SensorPipeCommand("config", IntervalMs: 2000, DetailOpen: true);
        var restoredCmd = SensorPipeProtocol.DeserializeCommand(SensorPipeProtocol.SerializeCommand(cmd));
        Assert.NotNull(restoredCmd);
        Assert.Equal("config", restoredCmd.Cmd);
        Assert.Equal(2000, restoredCmd.IntervalMs);
        Assert.True(restoredCmd.DetailOpen);

        var snap = new HardwareSnapshot(
            Cpu: new DeviceMetrics("cpu:0", "CPU", "Core i9-14900K", false, 68f, 112f, 5400f, 14f),
            Memory: new MemoryMetrics(32_000_000_000, 22_000_000_000, 10_000_000_000, 5_000_000_000, 35_000_000_000, 44_000_000_000, 40_000_000_000, 1_000_000_000, 1_000_000_000, 300, 6000),
            Gpus: [new DeviceMetrics("nv:PCI\\1", "5060Ti", "RTX 5060 Ti", true, 42f, 24f, 1800f, 12f)],
            Network: new NetworkMetrics(4_200_000, 1_500_000, "以太网", false),
            Battery: null,
            History: [new TelemetryHistoryPoint(68f, 112f, 42f, 24f, 4_200_000, 1_500_000)],
            IsPawnIoInstalled: true,
            Timestamp: new DateTime(2026, 12, 29, 13, 30, 0),
            DiagnosticSummary: null);

        var msg = new SensorPipeMessage("snapshot", Snapshot: snap, IsElevatedAgent: true);
        var restoredMsg = SensorPipeProtocol.DeserializeMessage(SensorPipeProtocol.SerializeMessage(msg));
        Assert.NotNull(restoredMsg);
        Assert.Equal("snapshot", restoredMsg.Type);
        Assert.NotNull(restoredMsg.Snapshot);
        Assert.Equal("5060Ti", restoredMsg.Snapshot.Gpus[0].ShortName);
        Assert.Equal(4_200_000, restoredMsg.Snapshot.History[0].NetDownBytesPerSec);
    }
}
