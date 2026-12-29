using System.Globalization;
using System.Text;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 统一硬件采集服务（单一主时钟 + 节拍分频）：
/// - 每 1 拍：CPU 温功频载、活跃 GPU 四项、实时网速（快路径，零全量网卡扫描）
/// - 每 2 拍：内存物理占用与提交页（首次与展开面板时立即采集）
/// - 每 5 拍：笔记本电池与 WMI 充放电功率（仅展开面板时采集，避免 20~80ms WMI 高频抖动）
/// - 每 10 拍：重扫物理显卡与网络接口列表缓存，感知外接显示器与网卡变更
/// 单定时器集中唤醒，兼顾性能与 CPU C-State 节能，不引入多线程锁竞态。
/// </summary>
public sealed class HardwareMonitorService : IDisposable
{
    private const int HistoryCapacity = 60;
    private const int MemoryDivideTicks = 2;
    private const int BatteryDivideTicks = 5;
    private const int TopologyRescanTicks = 10;

    private readonly DevicePowerMonitor _powerMonitor = new();
    private readonly LhmHardwareProvider _lhmProvider = new();
    private readonly NvidiaGpuProvider _nvidiaProvider = new();
    private readonly NetworkSensorProvider _networkProvider = new();
    private readonly Queue<TelemetryHistoryPoint> _history = new(HistoryCapacity);
    private readonly object _syncLock = new();

    private long _tickIndex;
    private MemoryMetrics? _cachedMemory;
    private BatteryMetrics? _cachedBattery;
    private long _lastBatteryTick = -BatteryDivideTicks;
    private bool _disposed;

    public bool IsPawnIoInstalled => _lhmProvider.IsPawnIoInstalled;

    public void Initialize()
    {
        lock (_syncLock)
        {
            _lhmProvider.Open();
        }
    }

    public HardwareSnapshot Collect(bool includeDetails = false)
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return new HardwareSnapshot(null, null, [], null, null, [], false, DateTime.Now, "已释放");
            }

            long tick = _tickIndex++;
            bool rescanTopology = tick == 0 || (tick % TopologyRescanTicks == 0);

            // 快频（每 1 拍）：物理显卡电源态、CPU、GPU 与实时网速
            var adapters = _powerMonitor.GetPhysicalDisplayAdapters(forceRescan: rescanTopology);
            var (cpu, nonNvidiaGpus) = _lhmProvider.Sample(adapters, includeDetails);
            var nvidiaGpus = _nvidiaProvider.Sample(adapters, includeDetails);
            var network = _networkProvider.Sample(forceRescan: rescanTopology);

            // 中频（每 2 拍，详情展开或首拍立即刷新）：内存物理占用与提交页
            if (_cachedMemory is null || includeDetails || (tick % MemoryDivideTicks == 0))
            {
                _cachedMemory = MemorySensorProvider.Sample() ?? _cachedMemory;
            }

            // 低频（每 5 拍，且仅详情面板展开时采集）：笔记本电池与 WMI 功率
            BatteryMetrics? battery = null;
            if (includeDetails)
            {
                if (tick - _lastBatteryTick >= BatteryDivideTicks)
                {
                    _cachedBattery = BatterySensorProvider.Sample(includePowerRate: true);
                    _lastBatteryTick = tick;
                }
                battery = _cachedBattery;
            }

            var allGpus = new List<DeviceMetrics>(nonNvidiaGpus.Count + nvidiaGpus.Count);
            allGpus.AddRange(nonNvidiaGpus);
            allGpus.AddRange(nvidiaGpus);

            var primaryGpu = allGpus.LastOrDefault(g => !g.IsSleeping) ?? allGpus.LastOrDefault();
            if (_history.Count >= HistoryCapacity)
            {
                _history.Dequeue();
            }
            _history.Enqueue(new TelemetryHistoryPoint(
                CpuTempC: cpu?.TemperatureC,
                CpuPowerW: cpu?.PowerW,
                PrimaryGpuTempC: primaryGpu?.TemperatureC,
                PrimaryGpuPowerW: primaryGpu?.PowerW));

            var historyCopy = _history.ToArray();
            string diag = BuildDiagnosticSummary(adapters, cpu, _cachedMemory, allGpus, network);
            return new HardwareSnapshot(
                Cpu: cpu,
                Memory: _cachedMemory,
                Gpus: allGpus,
                Network: network,
                Battery: battery,
                History: historyCopy,
                IsPawnIoInstalled: _lhmProvider.IsPawnIoInstalled,
                Timestamp: DateTime.Now,
                DiagnosticSummary: diag);
        }
    }

    private string BuildDiagnosticSummary(
        List<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters,
        DeviceMetrics? cpu,
        MemoryMetrics? memory,
        List<DeviceMetrics> gpus,
        NetworkMetrics? network)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"CPU 采集：{_lhmProvider.StatusNote}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"NVIDIA 采集：{_nvidiaProvider.StatusNote}");
        if (memory is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"内存采集：GetPerformanceInfo 就绪（物理 {memory.PhysicalTotalBytes / (1024L * 1024 * 1024)} GB，提交上限 {memory.CommitLimitBytes / (1024L * 1024 * 1024)} GB）");
        }
        if (network is not null)
        {
            string netMode = network.IsFallbackVirtual ? "虚拟网卡降级" : "物理网卡优先";
            sb.AppendLine(CultureInfo.InvariantCulture, $"网速采集：{network.ActiveAdapterSummary}（{netMode}）");
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"日志文件：{AppLogger.LogFilePath}");
        sb.AppendLine();
        sb.AppendLine("物理显示适配器与电源状态：");
        if (adapters.Count == 0)
        {
            sb.AppendLine("  - 未检测到物理 PCI 显示适配器（已自动降级隐藏 GPU 列）");
        }
        else
        {
            foreach (var a in adapters)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  - {a.FriendlyName} [{a.PowerState}] (Bus {a.PciBus}, Dev {a.PciDevice})");
            }
        }

        sb.AppendLine();
        sb.AppendLine("当前生效硬件项：");
        if (cpu is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {cpu.ShortName} ({cpu.FullName}) [{cpu.SourceNote}]");
        }
        foreach (var g in gpus)
        {
            string state = g.IsSleeping ? "休眠" : "活跃";
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {g.ShortName} ({g.FullName}) [{state}, {g.SourceNote}]");
        }

        return sb.ToString().TrimEnd();
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            _disposed = true;
            _networkProvider.Dispose();
            _nvidiaProvider.Dispose();
            _lhmProvider.Dispose();
        }
    }
}
