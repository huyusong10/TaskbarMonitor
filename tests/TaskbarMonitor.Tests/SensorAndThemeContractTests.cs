using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Ipc;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;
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
        Assert.Equal("D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;S-1-5-21-100-200-300-1001)S:(ML;;NW;;;ME)", sddl);
        Assert.DoesNotContain("GA;;;S-1-5-21", sddl, StringComparison.Ordinal);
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

    [Fact]
    public void SensorPipeProtocol_RoundTripsScopedDetailCommandAndGpuHistory()
    {
        var cmd = new SensorPipeCommand("adhoc", DetailOpen: true, DetailScope: DetailSectionKind.Gpu, DetailDeviceId: "nv:PCI\\1");
        var restored = SensorPipeProtocol.DeserializeCommand(SensorPipeProtocol.SerializeCommand(cmd));
        Assert.NotNull(restored);
        Assert.Equal(DetailSectionKind.Gpu, restored.DetailScope);
        Assert.Equal("nv:PCI\\1", restored.DetailDeviceId);

        var snap = new HardwareSnapshot(
            Cpu: new DeviceMetrics("cpu:0", "CPU", "Core i9-14900K", false, 60f, 95f, 5500f, 18f,
                CpuDetail: new CpuDetailInfo(64f, 70f, 5500f, 5200f, 4300f, 4100f, 32, false,
                    PerCoreLoads: [new CoreLoadSample(12f, 4f), new CoreLoadSample(8f, 2f)],
                    TopProcesses: [new ProcessUsageEntry(1234, "Code", 14.5, "14.5%", 14.5, 4)],
                    ProcessCount: 280, ThreadCount: 4100, UptimeSeconds: 7200)),
            Memory: null,
            Gpus: [],
            Network: new NetworkMetrics(1024, 512, "以太网", false, 10_000_000, 2_000_000,
                new NetworkAdapterDetail("以太网", "Intel I226-V", "以太网", 2_500_000_000, "192.168.1.10", "192.168.1.1"),
                [new ProcessUsageEntry(500, "msedge", 12, "12 连接", 60.0, 3)]),
            Battery: null,
            History: [],
            IsPawnIoInstalled: true,
            Timestamp: new DateTime(2026, 12, 29, 13, 45, 0),
            DiagnosticSummary: null,
            DetailScope: DetailSectionKind.Gpu,
            DetailDeviceId: "nv:PCI\\1",
            SelectedGpuHistory: [new GpuHistoryPoint(52f, 90f, 76f)]);

        var restoredMsg = SensorPipeProtocol.DeserializeMessage(SensorPipeProtocol.SerializeMessage(new SensorPipeMessage("snapshot", Snapshot: snap)));
        Assert.NotNull(restoredMsg?.Snapshot);
        Assert.Equal(DetailSectionKind.Gpu, restoredMsg.Snapshot.DetailScope);
        Assert.Equal("nv:PCI\\1", restoredMsg.Snapshot.DetailDeviceId);
        Assert.Single(restoredMsg.Snapshot.SelectedGpuHistory!);
        Assert.Equal(76f, restoredMsg.Snapshot.SelectedGpuHistory![0].LoadPercent);
        Assert.Equal(2, restoredMsg.Snapshot.Cpu!.CpuDetail!.PerCoreLoads!.Count);
        Assert.Equal("192.168.1.10", restoredMsg.Snapshot.Network!.PrimaryAdapter!.IPv4Address);
        Assert.Equal(12, restoredMsg.Snapshot.Network.TopTcpProcesses![0].MetricValue);
    }

    [Fact]
    public void BarSlotHitRegions_SeamlessMidpointCoverageAndAccurateHitTest()
    {
        var visualSlots = new (DetailSectionKind, string, string?, string, int, int)[]
        {
            (DetailSectionKind.Cpu, "cpu:0", "cpu:0", "CPU", 8, 126),
            (DetailSectionKind.Memory, "ram", null, "RAM", 138, 260),
            (DetailSectionKind.Gpu, "nv:1", "nv:1", "5060Ti", 272, 390),
            (DetailSectionKind.Network, "net", null, "NET", 402, 470)
        };

        var regions = TaskbarBarRenderer.BuildSeamlessHitRegions(visualSlots, totalWidthPx: 480);

        Assert.Equal(4, regions.Count);
        // 首槽覆盖至左缘 0，末槽覆盖至右缘 totalWidthPx - 1，相邻区间无缝衔接零死区
        Assert.Equal(0, regions[0].HitLeftPx);
        Assert.Equal(479, regions[^1].HitRightPx);
        for (int i = 1; i < regions.Count; i++)
        {
            Assert.Equal(regions[i - 1].HitRightPx + 1, regions[i].HitLeftPx);
        }

        // 视觉锚点保持在各自槽位的精确中点
        Assert.Equal(67, regions[0].AnchorCenterPx);
        Assert.Equal(199, regions[1].AnchorCenterPx);
        Assert.Equal(331, regions[2].AnchorCenterPx);
        Assert.Equal(436, regions[3].AnchorCenterPx);

        // 点击外边距、分隔线与各槽位都能稳定路由
        Assert.Equal("cpu:0", TaskbarBarRenderer.HitTestRegion(regions, 0)!.SlotKey);
        Assert.Equal("cpu:0", TaskbarBarRenderer.HitTestRegion(regions, 130)!.SlotKey);
        Assert.Equal("ram", TaskbarBarRenderer.HitTestRegion(regions, 135)!.SlotKey);
        Assert.Equal("nv:1", TaskbarBarRenderer.HitTestRegion(regions, 300)!.SlotKey);
        Assert.Equal("net", TaskbarBarRenderer.HitTestRegion(regions, 479)!.SlotKey);
    }

    [Fact]
    public void SystemProcessSampler_AggregatesMultiInstanceAppsAndRanksDescending()
    {
        var raw = new (int Pid, string Name, double Metric)[]
        {
            (101, "msedge.exe", 500),
            (102, "MSEdge.EXE", 900),
            (103, @"C:\Program Files\VSCode\Code.exe", 1200),
            (104, "dwm.exe", 300),
            (105, "ignored.exe", 0),
            (106, "chrome.exe", 200),
            (107, "explorer.exe", 150),
            (108, "notepad.exe", 80)
        };

        var top = SystemProcessSampler.AggregateTopProcesses(raw, maxCount: 5, totalReference: 4000, val => $"{val:0}");

        Assert.Equal(5, top.Count);
        Assert.Equal("msedge", top[0].Name);
        Assert.Equal(1400, top[0].MetricValue);
        Assert.Equal(2, top[0].InstanceCount);
        Assert.Equal(102, top[0].Pid); // 选单实例占用最高者的 PID 为主 PID

        Assert.Equal("Code", top[1].Name);
        Assert.Equal(1200, top[1].MetricValue);
        Assert.Equal(1, top[1].InstanceCount);

        Assert.Equal("dwm", top[2].Name);
        Assert.Equal("chrome", top[3].Name);
        Assert.Equal("explorer", top[4].Name);
    }

    [Theory]
    [InlineData(45, "不足 1 分钟")]
    [InlineData(300, "5 分钟")]
    [InlineData(3720, "1 小时 2 分")]
    [InlineData(93600, "1 天 2 小时")]
    public void HardwareFormatter_FormatUptime_MatchesExpected(long seconds, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatUptime(seconds));
    }

    [Theory]
    [InlineData(2_500_000_000L, "2.5 Gbps")]
    [InlineData(1_000_000_000L, "1 Gbps")]
    [InlineData(866_000_000L, "866 Mbps")]
    [InlineData(null, "--")]
    public void HardwareFormatter_FormatLinkSpeed_MatchesExpected(long? bps, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatLinkSpeed(bps));
    }

    [Theory]
    [InlineData(0L, "0 KB")]
    [InlineData(512_000L, "500 KB")]
    [InlineData(25_600_000L, "24.4 MB")]
    [InlineData(2_147_483_648L, "2.00 GB")]
    public void HardwareFormatter_FormatSessionTraffic_MatchesExpected(long bytes, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatSessionTraffic(bytes));
    }

    [Fact]
    public void PdhCpuUtilitySampler_SortsCoresNumericallyAndClampsTurbo()
    {
        // PDH 实例名按字典序返回（0,10 排在 0,2 前），且睿频时 Utility 可能超过 100%
        var total = new Dictionary<string, double>
        {
            ["_Total"] = 68.4,
            ["0,_Total"] = 68.4,
            ["0,10"] = 114.2,
            ["0,2"] = 40.0,
            ["0,0"] = 25.0,
            ["1,0"] = 50.0
        };

        var (totalPct, cores) = PdhCpuUtilitySampler.BuildCoreSamples(total);

        Assert.NotNull(totalPct);
        Assert.Equal(68.4f, totalPct.Value, precision: 2);
        Assert.Equal(4, cores.Count);

        // 严格按 (Group, CoreIndex) 数值序排列：0,0 -> 0,2 -> 0,10 -> 1,0，睿频 >100% 钳位至 100%
        Assert.Equal(25f, cores[0].TotalPercent, precision: 2);
        Assert.Equal(40f, cores[1].TotalPercent, precision: 2);
        Assert.Equal(100f, cores[2].TotalPercent, precision: 2);
        Assert.Equal(50f, cores[3].TotalPercent, precision: 2);
    }

    [Fact]
    public void SystemProcessSampler_ComputesCpuPercentFromCycleTimeEvenWhenLegacyTickIsZero()
    {
        // 复现 Win11 23H2 / 14900K 真实场景：非 Core 0 进程传统 100ns 滴答为 0，仅硬件 CycleTime 真实增长
        var deltas = new (int Pid, string Name, ulong DeltaCycles, long DeltaTime100Ns)[]
        {
            (100, "ffmpeg.exe", 80_000_000, 0),
            (200, "chrome.exe", 20_000_000, 0)
        };

        var result = SystemProcessSampler.ComputeProcessCpuPercentages(
            deltas,
            idleDeltaCycles: 100_000_000,
            authoritativeTotalCpuPct: 80.0f,
            elapsedSeconds: 1.0,
            logicalCoreCount: 32);

        Assert.Equal(2, result.Count);
        Assert.Equal(64.0, result[0].Metric, precision: 2); // 80% * (80 / 100)
        Assert.Equal(16.0, result[1].Metric, precision: 2); // 80% * (20 / 100)
    }

    [Theory]
    [InlineData(48, 1.0, 38.0)]   // 1080p 100% 标准 48px 任务栏
    [InlineData(72, 1.5, 38.0)]   // 2.5K/1080p 150% 标准任务栏
    [InlineData(84, 1.75, 38.0)]  // 2.8K 175% 标准任务栏
    [InlineData(96, 2.0, 38.0)]   // 4K 200% 标准任务栏
    [InlineData(60, 1.5, 32.0)]   // 150% 紧凑 40 DIP 任务栏自动收口防裁切
    public void TaskbarBarRenderer_ComputeBarHeightDip_AdaptsAcrossScales(int taskbarHeightPx, double scale, double expectedDip)
    {
        Assert.Equal(expectedDip, TaskbarBarRenderer.ComputeBarHeightDip(taskbarHeightPx, scale));
    }

    [Theory]
    [InlineData(603, 38, 1.0, 603, 38)]
    [InlineData(603, 38, 1.25, 754, 48)]  // 603*1.25=753.75 -> 向上取整 754 防右边框裁切
    [InlineData(603, 38, 1.5, 905, 57)]   // 603*1.5=904.5 -> 905
    [InlineData(603, 38, 1.75, 1056, 67)] // 603*1.75=1055.25 -> 1056, 38*1.75=66.5 -> 67
    [InlineData(603, 38, 2.0, 1206, 76)]
    [InlineData(603, 38, 2.25, 1357, 86)]
    public void TaskbarBarRenderer_ComputeRenderPixelSize_CeilsFractionalDpiCleanly(
        double widthDip, double heightDip, double scale, int expectedW, int expectedH)
    {
        var (w, h) = TaskbarBarRenderer.ComputeRenderPixelSize(widthDip, heightDip, scale);
        Assert.Equal(expectedW, w);
        Assert.Equal(expectedH, h);
    }

    [Theory]
    [InlineData(1032, 464, 1.0)]  // 1080p @ 100%
    [InlineData(672, 464, 1.0)]   // 1080p @ 150%
    [InlineData(569, 464, 1.0)]   // 1080p @ 175%
    [InlineData(752, 464, 1.0)]   // 2560x1600 @ 200%
    [InlineData(464, 464, 0.9827)] // 1366x768 @ 150% 极端小工作区平滑缩放不裁切
    public void DetailPopoverWindow_ComputePopoverFitScale_OnlyScalesWhenCramped(
        double availHeightDip, double targetHeightDip, double expectedScale)
    {
        double actual = DetailPopoverWindow.ComputePopoverFitScale(availHeightDip, targetHeightDip);
        Assert.Equal(expectedScale, actual, precision: 3);
    }

    [Theory]
    [InlineData(NvmlNative.NVML_SUCCESS, false)]
    [InlineData(NvmlNative.NVML_ERROR_INSUFFICIENT_SIZE, false)]
    [InlineData(NvmlNative.NVML_ERROR_UNINITIALIZED, true)]
    [InlineData(NvmlNative.NVML_ERROR_GPU_IS_LOST, true)]
    [InlineData(NvmlNative.NVML_ERROR_RESET_REQUIRED, true)]
    public void NvidiaGpuProvider_IsFatalNvmlReturnCode_MatchesResetAndLostErrors(int rc, bool expectedFatal)
    {
        Assert.Equal(expectedFatal, NvidiaGpuProvider.IsFatalNvmlReturnCode(rc));
    }

    [Fact]
    public void AppLogger_ConfigureProcessLogFile_IsolatesAgentAndUiPaths()
    {
        try
        {
            AppLogger.ConfigureProcessLogFile("sensor-agent.log");
            Assert.EndsWith("sensor-agent.log", AppLogger.LogFilePath, StringComparison.OrdinalIgnoreCase);

            // 忽略路径穿越段，仅保留文件名
            AppLogger.ConfigureProcessLogFile(@"..\..\evil.log");
            Assert.EndsWith("evil.log", AppLogger.LogFilePath, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(AppLogger.LogDirectory, AppLogger.LogFilePath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AppLogger.ConfigureProcessLogFile("app.log");
        }
    }

    [Fact]
    public void DetailPopoverWindow_IsSnapshotCompatibleWithSlot_FiltersMismatchedAndNoneScopes()
    {
        var cpuSlot = new BarSlotHitRegion(DetailSectionKind.Cpu, "cpu:0", "cpu:0", "CPU", 0, 100, 50);
        var gpu1Slot = new BarSlotHitRegion(DetailSectionKind.Gpu, "nv:1", "nv:1", "5060Ti", 101, 200, 150);

        HardwareSnapshot MakeSnap(DetailSectionKind scope, string? deviceId = null) => new(
            Cpu: null, Memory: null, Gpus: [], Network: null, Battery: null, History: [],
            IsPawnIoInstalled: true, Timestamp: DateTime.Now, DiagnosticSummary: null,
            DetailScope: scope, DetailDeviceId: deviceId);

        Assert.True(DetailPopoverWindow.IsSnapshotCompatibleWithSlot(MakeSnap(DetailSectionKind.Cpu, "cpu:0"), cpuSlot));
        Assert.False(DetailPopoverWindow.IsSnapshotCompatibleWithSlot(MakeSnap(DetailSectionKind.None), cpuSlot));
        Assert.False(DetailPopoverWindow.IsSnapshotCompatibleWithSlot(MakeSnap(DetailSectionKind.Memory), cpuSlot));

        Assert.True(DetailPopoverWindow.IsSnapshotCompatibleWithSlot(MakeSnap(DetailSectionKind.Gpu, "nv:1"), gpu1Slot));
        Assert.False(DetailPopoverWindow.IsSnapshotCompatibleWithSlot(MakeSnap(DetailSectionKind.Gpu, "intel:0"), gpu1Slot));
        Assert.False(DetailPopoverWindow.IsSnapshotCompatibleWithSlot(MakeSnap(DetailSectionKind.Cpu, "cpu:0"), gpu1Slot));
    }

    [Fact]
    public void SensorPipeProtocol_SessionScopedPipeName_IsolatesSessionsAndUsers()
    {
        string s1UserA = SensorPipeProtocol.BuildSessionScopedPipeName(1, "S-1-5-21-100-200-300-1001");
        string s1UserA2 = SensorPipeProtocol.BuildSessionScopedPipeName(1, "S-1-5-21-100-200-300-1001");
        string s2UserA = SensorPipeProtocol.BuildSessionScopedPipeName(2, "S-1-5-21-100-200-300-1001");
        string s1UserB = SensorPipeProtocol.BuildSessionScopedPipeName(1, "S-1-5-21-100-200-300-1002");

        Assert.Equal(s1UserA, s1UserA2);
        Assert.NotEqual(s1UserA, s2UserA);
        Assert.NotEqual(s1UserA, s1UserB);
        Assert.DoesNotContain("S-1-5-21", s1UserA, StringComparison.Ordinal);
    }

    [Fact]
    public void SensorPipeProtocol_CorruptedJson_ReturnsNullInsteadOfThrowing()
    {
        AppLogger.SuppressFileWriteForTests = true;
        try
        {
            Assert.Null(SensorPipeProtocol.DeserializeCommand("{ truncated"));
            Assert.Null(SensorPipeProtocol.DeserializeMessage("{ truncated"));
        }
        finally
        {
            AppLogger.SuppressFileWriteForTests = false;
        }
    }

    [Fact]
    public void SystemProcessSampler_D3dkmtProcessSegmentGroupUsageOffset_Is16BytesAfterQueryResult()
    {
        // 验证 WDK d3dkmthk.h 布局：Budget(+0), Requested(+8), Usage(+16)，避免再次错读 Requested
        Assert.Equal(0, (int)Marshal.OffsetOf<SystemProcessSampler.D3dkmtProcessSegmentGroupInfo>("Budget"));
        Assert.Equal(8, (int)Marshal.OffsetOf<SystemProcessSampler.D3dkmtProcessSegmentGroupInfo>("Requested"));
        Assert.Equal(16, (int)Marshal.OffsetOf<SystemProcessSampler.D3dkmtProcessSegmentGroupInfo>("Usage"));
    }

    [Fact]
    public void LhmHardwareProvider_SameVendorDualGpu_ClaimsDistinctAdaptersWithoutWakingSleepingSibling()
    {
        var igpu = new DevicePowerMonitor.DisplayAdapterPowerInfo(
            InstanceId: @"PCI\VEN_1002&DEV_164E\1",
            FriendlyName: "AMD Radeon(TM) Graphics",
            PciBus: 0x0C,
            PciDevice: 0,
            PowerState: DevicePowerMonitor.DevicePowerState.D0);

        var dgpu = new DevicePowerMonitor.DisplayAdapterPowerInfo(
            InstanceId: @"PCI\VEN_1002&DEV_747E\2",
            FriendlyName: "AMD Radeon RX 7800 XT",
            PciBus: 0x03,
            PciDevice: 0,
            PowerState: DevicePowerMonitor.DevicePowerState.D3);

        var adapters = new[] { igpu, dgpu };
        var lhmOrder = new (string Identifier, string Name, bool IsIntel)[]
        {
            ("/gpu-amd/0", "Radeon Graphics", false),
            ("/gpu-amd/1", "Radeon RX 7800 XT", false)
        };

        // 1. 常规顺序 [igpu, dgpu]
        var forward = LhmHardwareProvider.AssignPhysicalAdapters(lhmOrder, adapters);
        Assert.Equal(igpu.InstanceId, forward[0]?.InstanceId);
        Assert.Equal(dgpu.InstanceId, forward[1]?.InstanceId);
        Assert.True(forward[1]!.IsSleeping);

        // 2. 真实 PCI 总线逆序 [dgpu(Bus 3, D3), igpu(Bus 12, D0)]：清洗 (TM) 后仍能精准匹配，绝不把休眠独显错配给活跃核显
        var reversed = LhmHardwareProvider.AssignPhysicalAdapters(lhmOrder, [dgpu, igpu]);
        Assert.Equal(igpu.InstanceId, reversed[0]?.InstanceId);
        Assert.Equal(dgpu.InstanceId, reversed[1]?.InstanceId);
        Assert.False(reversed[0]!.IsSleeping);
        Assert.True(reversed[1]!.IsSleeping);
    }

    [Fact]
    public void LhmHardwareProvider_ResolveNonNvidiaVramMb_HandlesDiscreteAndIntegratedGpusDistinctly()
    {
        // Intel 核显（UHD 770 / 125H）：无 GPU Memory Total，D3D Dedicated 常报 0 MB，必须取 D3D Shared Memory Used
        var (igpuUsed, igpuTotal) = LhmHardwareProvider.ResolveNonNvidiaVramMb(
            gpuMemUsedMb: null,
            d3dDedicatedUsedMb: 0f,
            d3dSharedUsedMb: 640f,
            gpuMemTotalMb: null);
        Assert.Equal(640f, igpuUsed);
        Assert.Null(igpuTotal);

        // AMD / Intel Arc 独显：有 GPU Memory Total，必须优先取专用已用显存，不被共享内存覆盖
        var (dgpuUsed, dgpuTotal) = LhmHardwareProvider.ResolveNonNvidiaVramMb(
            gpuMemUsedMb: 6144f,
            d3dDedicatedUsedMb: 6100f,
            d3dSharedUsedMb: 128f,
            gpuMemTotalMb: 16384f);
        Assert.Equal(6144f, dgpuUsed);
        Assert.Equal(16384f, dgpuTotal);
    }

    [Fact]
    public void SensorPipeProtocol_PreservesRequestIdAcrossCommandAndResponse()
    {
        var cmd = new SensorPipeCommand("startup", StartupEnable: true, RequestId: 42);
        var restoredCmd = SensorPipeProtocol.DeserializeCommand(SensorPipeProtocol.SerializeCommand(cmd));
        Assert.Equal(42, restoredCmd?.RequestId);

        var msg = new SensorPipeMessage("startup_result", StartupEnabled: true, StartupOk: true, RequestId: 42);
        var restoredMsg = SensorPipeProtocol.DeserializeMessage(SensorPipeProtocol.SerializeMessage(msg));
        Assert.Equal(42, restoredMsg?.RequestId);
    }

    [Fact]
    public void StartupManager_BuildTaskXml_EscapesSpecialCharactersAndSetsBatterySafeFlags()
    {
        string xml = StartupManager.BuildTaskXml(@"C:\Program Files\My&App\TaskbarMonitor.exe", @"C:\Program Files\My&App", @"DOMAIN\User<1>");
        Assert.Contains("My&amp;App", xml, StringComparison.Ordinal);
        Assert.Contains("User&lt;1&gt;", xml, StringComparison.Ordinal);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml, StringComparison.Ordinal);
        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void HardwareFormatter_NonFiniteValues_ReturnSafeFallbacksAndNormalAlert()
    {
        Assert.Equal("--", HardwareFormatter.FormatClockValue(float.PositiveInfinity));
        Assert.Equal("--", HardwareFormatter.FormatClockValue(float.NaN));
        Assert.Equal(TemperatureAlertLevel.Normal, HardwareFormatter.GetTemperatureAlertLevel(float.PositiveInfinity, 80));
        Assert.Equal(TemperatureAlertLevel.Normal, HardwareFormatter.GetTemperatureAlertLevel(float.NaN, 80));
    }

    [Theory]
    [InlineData(59f, 70f, MemoryPressureLevel.Normal)]
    [InlineData(84.9f, 89.9f, MemoryPressureLevel.Normal)]
    [InlineData(85f, 70f, MemoryPressureLevel.Warning)]
    [InlineData(60f, 90f, MemoryPressureLevel.Warning)]
    [InlineData(92f, 80f, MemoryPressureLevel.Danger)]
    [InlineData(70f, 95f, MemoryPressureLevel.Danger)]
    [InlineData(float.NaN, float.PositiveInfinity, MemoryPressureLevel.Normal)]
    public void HardwareFormatter_GetMemoryPressureLevel_MatchesThresholds(
        float physPct, float commitPct, MemoryPressureLevel expected)
    {
        Assert.Equal(expected, HardwareFormatter.GetMemoryPressureLevel(physPct, commitPct));
    }

    [Fact]
    public void NvidiaGpuProvider_MatchNvidiaAdapter_DoesNotBorrowSleepingSiblingWhenPciMissingFromActiveList()
    {
        var sleeping4050 = new DevicePowerMonitor.DisplayAdapterPowerInfo(
            InstanceId: @"PCI\VEN_10DE&DEV_28A1\1",
            FriendlyName: "NVIDIA GeForce RTX 4050 Laptop GPU",
            PciBus: 1,
            PciDevice: 0,
            PowerState: DevicePowerMonitor.DevicePowerState.D3);

        // 外接 RTX 4080 (Bus 9) 拔出后，绝不可误匹配到休眠中的 RTX 4050 (Bus 1)
        var unmatched = NvidiaGpuProvider.MatchNvidiaAdapter([sleeping4050], pciBus: 9, pciDevice: 0);
        Assert.Null(unmatched);

        // 仅在未知 PCI 总线或唯一在位卡自身缺失 BusNumber 时才允许单卡兜底
        var fallback = NvidiaGpuProvider.MatchNvidiaAdapter([sleeping4050], pciBus: null, pciDevice: null);
        Assert.Equal(sleeping4050.InstanceId, fallback?.InstanceId);

        var noBusCard = sleeping4050 with { PciBus = null, PciDevice = null };
        var noBusFallback = NvidiaGpuProvider.MatchNvidiaAdapter([noBusCard], pciBus: 1, pciDevice: 0);
        Assert.Equal(noBusCard.InstanceId, noBusFallback?.InstanceId);
    }

    [Fact]
    public void StartupManager_BuildScopedTaskName_IsolatesMultiAdminUsers()
    {
        string taskA = StartupManager.BuildScopedTaskName("S-1-5-21-100-200-300-1001");
        string taskB = StartupManager.BuildScopedTaskName("S-1-5-21-100-200-300-1002");
        Assert.NotEqual(taskA, taskB);
        Assert.StartsWith("TaskbarMonitor_AutoStart_", taskA, StringComparison.Ordinal);
    }

    [Fact]
    public void TaskbarChildHost_ComputeMaxOffsetPx_SubtractsTrayAreaOnRightDock()
    {
        var tb = new TaskbarTracker.MonitorTaskbarInfo(
            DeviceName: @"\\.\DISPLAY1",
            IsPrimary: true,
            MonitorHandle: IntPtr.Zero,
            TaskbarHandle: IntPtr.Zero,
            MonitorRectPx: new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 },
            MonitorWorkAreaPx: new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1032 },
            TaskbarRectPx: new NativeMethods.RECT { Left = 0, Top = 1032, Right = 1920, Bottom = 1080 },
            TrayAreaLeftPx: 1620,
            Dpi: 96);

        Assert.Equal(1320, TaskbarChildHost.ComputeMaxOffsetPx(tb, TaskbarDockAlignment.Left, widthPx: 600));
        // 靠右停靠：托盘左缘 1620 - 宽 600 = 1020（严格扣除 300px 托盘区，无死区累积）
        Assert.Equal(1020, TaskbarChildHost.ComputeMaxOffsetPx(tb, TaskbarDockAlignment.Right, widthPx: 600));
    }

    [Fact]
    public void CpuTopologyProvider_ClassifiesHybrid14900K_125H_AndHomogeneousSmtCleanly()
    {
        // 1. 14900K: 8 颗超线程 P 核 (Eff=1) + 16 颗单线程 E 核 (Eff=0)
        var raw14900K = new List<CpuTopologyProvider.RawPhysicalCore>();
        for (int p = 0; p < 8; p++)
            raw14900K.Add(new CpuTopologyProvider.RawPhysicalCore(1, true, [(0, p * 2), (0, p * 2 + 1)]));
        for (int e = 0; e < 16; e++)
            raw14900K.Add(new CpuTopologyProvider.RawPhysicalCore(0, false, [(0, 16 + e)]));

        var topo14900K = CpuTopologyProvider.BuildTopology(raw14900K);
        Assert.True(topo14900K.IsHybrid);
        Assert.True(topo14900K.HasSmt);
        Assert.Equal("8P16T + 16E", topo14900K.SummaryLabel);
        Assert.Equal(32, topo14900K.DisplaySlots.Count);
        Assert.Equal(CpuCoreKind.Performance, topo14900K.DisplaySlots[0].Kind);
        Assert.Equal(0, topo14900K.DisplaySlots[0].SmtThreadIndex);
        Assert.Equal(1, topo14900K.DisplaySlots[1].SmtThreadIndex);
        Assert.Equal(CpuCoreKind.Efficiency, topo14900K.DisplaySlots[16].Kind);
        Assert.False(topo14900K.DisplaySlots[16].HasSmt);

        // 验证 296 DIP 布局无溢出且含 1 条 P/E 分隔线与 8 条 SMT 配对底线
        var layout = DetailPopoverWindow.ComputeTopologyBarLayout(topo14900K.DisplaySlots, 296.0);
        Assert.Equal(32, layout.Bars.Count);
        Assert.Single(layout.GroupDividerXs);
        Assert.Equal(8, layout.SmtBrackets.Count);
        Assert.InRange(layout.Bars[^1].LeftX + layout.Bars[^1].Width, 295.0, 296.1);

        // 2. Core Ultra 5 125H 三档混合（4P8T + 8E + 2LPE）
        var raw125H = new List<CpuTopologyProvider.RawPhysicalCore>();
        for (int p = 0; p < 4; p++)
            raw125H.Add(new CpuTopologyProvider.RawPhysicalCore(2, true, [(0, p * 2), (0, p * 2 + 1)]));
        for (int e = 0; e < 8; e++)
            raw125H.Add(new CpuTopologyProvider.RawPhysicalCore(1, false, [(0, 8 + e)]));
        for (int l = 0; l < 2; l++)
            raw125H.Add(new CpuTopologyProvider.RawPhysicalCore(0, false, [(0, 16 + l)]));

        var topo125H = CpuTopologyProvider.BuildTopology(raw125H);
        Assert.Equal("4P8T + 8E + 2LPE", topo125H.SummaryLabel);
        var layout125H = DetailPopoverWindow.ComputeTopologyBarLayout(topo125H.DisplaySlots, 296.0);
        Assert.Equal(2, layout125H.GroupDividerXs.Count);
        Assert.Equal(4, layout125H.SmtBrackets.Count);

        // 3. 均质 8 核 16 线程 AMD Ryzen（全部 Eff=0，不拆分 P/E 但保留超线程成对）
        var rawRyzen = new List<CpuTopologyProvider.RawPhysicalCore>();
        for (int c = 0; c < 8; c++)
            rawRyzen.Add(new CpuTopologyProvider.RawPhysicalCore(0, true, [(0, c * 2), (0, c * 2 + 1)]));

        var topoRyzen = CpuTopologyProvider.BuildTopology(rawRyzen);
        Assert.False(topoRyzen.IsHybrid);
        Assert.True(topoRyzen.HasSmt);
        Assert.Equal("8核 16线程", topoRyzen.SummaryLabel);
        var layoutRyzen = DetailPopoverWindow.ComputeTopologyBarLayout(topoRyzen.DisplaySlots, 296.0);
        Assert.Empty(layoutRyzen.GroupDividerXs);
        Assert.Equal(8, layoutRyzen.SmtBrackets.Count);

        // 4. ToolTip 文案检查
        Assert.Equal("P核 0 主线程：82%", DetailPopoverWindow.FormatCoreTooltip(topo14900K.DisplaySlots[0], 82f));
        Assert.Equal("P核 0 超线程：14%", DetailPopoverWindow.FormatCoreTooltip(topo14900K.DisplaySlots[1], 14f));
        Assert.Equal("E核 0：44%", DetailPopoverWindow.FormatCoreTooltip(topo14900K.DisplaySlots[16], 44f));
    }

    [Fact]
    public void DetailPopoverWindow_SplitSlotsIntoRows_NeverSplitsSmtPairAcrossRows()
    {
        var raw64T = new List<CpuTopologyProvider.RawPhysicalCore>();
        for (int c = 0; c < 32; c++)
            raw64T.Add(new CpuTopologyProvider.RawPhysicalCore(0, true, [(0, c * 2), (0, c * 2 + 1)]));

        var topo = CpuTopologyProvider.BuildTopology(raw64T);
        var rows = DetailPopoverWindow.SplitSlotsIntoRows(topo.DisplaySlots, targetRows: 2);
        Assert.Equal(2, rows.Count);
        Assert.Equal(64, rows.Sum(r => r.Count));
        // 每行末尾与下一行首部绝不共享同一个物理核
        Assert.NotEqual(rows[0][^1].PhysicalCoreOrdinal, rows[1][0].PhysicalCoreOrdinal);
    }
}
