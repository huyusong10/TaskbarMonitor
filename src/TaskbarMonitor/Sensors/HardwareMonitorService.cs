using System.Globalization;
using System.Text;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 统一硬件采集服务：按单一时钟周期汇总 CPU、内存、核显/独显、网速、电池与 60 点历史走势，
/// 详情扩展字段仅在展开面板可见时按需读取，平时常驻保持最低开销。
/// </summary>
public sealed class HardwareMonitorService : IDisposable
{
    private const int HistoryCapacity = 60;

    private readonly LhmHardwareProvider _lhmProvider = new();
    private readonly NvidiaGpuProvider _nvidiaProvider = new();
    private readonly NetworkSensorProvider _networkProvider = new();
    private readonly Queue<TelemetryHistoryPoint> _history = new(HistoryCapacity);
    private readonly object _syncLock = new();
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

            var adapters = DevicePowerMonitor.GetPhysicalDisplayAdapters();
            var (cpu, nonNvidiaGpus) = _lhmProvider.Sample(adapters, includeDetails);
            var nvidiaGpus = _nvidiaProvider.Sample(adapters, includeDetails);
            var memory = MemorySensorProvider.Sample();
            var network = _networkProvider.Sample();
            // 电池信息仅在详情面板展开时读取（台式机直接返回 null 零开销）
            var battery = includeDetails ? BatterySensorProvider.Sample(includePowerRate: true) : null;

            // 按核显在前、独显在后的固定阅读顺序排列，保证双 GPU 位置稳定不跳动
            var allGpus = new List<DeviceMetrics>(nonNvidiaGpus.Count + nvidiaGpus.Count);
            allGpus.AddRange(nonNvidiaGpus);
            allGpus.AddRange(nvidiaGpus);

            // 记录轻量 60 秒温度功耗历史供展开折线图即开即看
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
            string diag = BuildDiagnosticSummary(adapters, cpu, memory, allGpus, network);
            return new HardwareSnapshot(
                Cpu: cpu,
                Memory: memory,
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
            _nvidiaProvider.Dispose();
            _lhmProvider.Dispose();
        }
    }
}
