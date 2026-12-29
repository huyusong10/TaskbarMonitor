using System.Globalization;
using System.Text;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 统一硬件采集服务：按单一时钟周期汇总 CPU + 核显 + 独显快照，屏蔽底层多来源差异与单点异常
/// </summary>
public sealed class HardwareMonitorService : IDisposable
{
    private readonly LhmHardwareProvider _lhmProvider = new();
    private readonly NvidiaGpuProvider _nvidiaProvider = new();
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

    public HardwareSnapshot Collect()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return new HardwareSnapshot(null, [], DateTime.Now, "已释放");
            }

            var adapters = DevicePowerMonitor.GetPhysicalDisplayAdapters();
            var (cpu, nonNvidiaGpus) = _lhmProvider.Sample(adapters);
            var nvidiaGpus = _nvidiaProvider.Sample(adapters);

            // 按核显在前、NVIDIA 独显在后的固定阅读顺序排列，保证双 GPU 位置稳定不跳动
            var allGpus = new List<DeviceMetrics>(nonNvidiaGpus.Count + nvidiaGpus.Count);
            allGpus.AddRange(nonNvidiaGpus);
            allGpus.AddRange(nvidiaGpus);

            string diag = BuildDiagnosticSummary(adapters, cpu, allGpus);
            return new HardwareSnapshot(cpu, allGpus, DateTime.Now, diag);
        }
    }

    private string BuildDiagnosticSummary(
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters,
        DeviceMetrics? cpu,
        IReadOnlyList<DeviceMetrics> gpus)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"CPU 采集：{_lhmProvider.StatusNote}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"NVIDIA 采集：{_nvidiaProvider.StatusNote}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"日志文件：{AppLogger.LogFilePath}");
        sb.AppendLine();
        sb.AppendLine("物理显示适配器与电源状态：");
        foreach (var a in adapters)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {a.FriendlyName} [{a.PowerState}] (Bus {a.PciBus}, Dev {a.PciDevice})");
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
