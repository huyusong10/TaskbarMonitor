using System.Globalization;
using System.Text;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 统一硬件采集服务（单一主时钟 + 节拍分频 + 按分区按需详采）：
/// - 每 1 拍：CPU 温功频载、活跃 GPU 四项、实时网速与累计流量（快路径，零全量网卡扫描）
/// - 每 2 拍：内存物理占用与提交页（首次与展开内存面板时立即采集）
/// - 每 5 拍：笔记本电池与 WMI 充放电功率（仅展开 CPU 详情面板时采集，避免 WMI 高频抖动）
/// - 每 10 拍：重扫物理显卡与网络接口列表缓存，感知外接显示器与网卡变更
/// - 扩展详采（每核负载、Top 5 进程、NVML 显存进程、网卡 IP/活跃 TCP）严格按当前打开的分区按需触发，平时零开销。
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
    private readonly PdhCpuUtilitySampler _pdhCpuSampler = new();
    private readonly SystemProcessSampler _processSampler = new();
    private readonly Queue<TelemetryHistoryPoint> _history = new(HistoryCapacity);
    private readonly Dictionary<string, Queue<GpuHistoryPoint>> _gpuHistories = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _syncLock = new();

    private long _tickIndex;
    private MemoryMetrics? _cachedMemory;
    private BatteryMetrics? _cachedBattery;
    private long _lastBatteryTick = -BatteryDivideTicks;
    private List<DevicePowerMonitor.DisplayAdapterPowerInfo> _lastAdapters = [];
    private DeviceMetrics? _lastCpu;
    private List<DeviceMetrics> _lastGpus = [];
    private NetworkMetrics? _lastNetwork;
    private bool _disposed;

    public bool IsPawnIoInstalled => _lhmProvider.IsPawnIoInstalled;

    public void Initialize()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            _lhmProvider.Open();
            _pdhCpuSampler.Initialize();
        }
    }

    /// <summary>
    /// 供调用方判断 CPU 进程差分基线是否刚刚首次建立（用于非阻塞首帧返回后 160ms 后台补推一次 Top 5 进程）
    /// </summary>
    public bool NeedsCpuProcessBaseline() => _processSampler.NeedsProcessCpuBaseline();

    public void ResetCpuProcessBaseline() => _processSampler.ResetProcessCpuBaseline();

    /// <summary>
    /// 采集整机硬件快照（按 detailScope 精准按需采集对应区域的深度指标与 Top 5 进程）。
    /// isAdHocRefresh=true（点击或切换分区瞬间补采）不递增主节拍、不向 60 秒历史队列写入重复点，
    /// 并保留网速与 CPU 兜底基线，避免点击造成网速归零或时间轴畸变。
    /// </summary>
    public HardwareSnapshot Collect(
        DetailSectionKind detailScope = DetailSectionKind.None,
        string? detailDeviceId = null,
        bool isAdHocRefresh = false)
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return new HardwareSnapshot(null, null, [], null, null, [], false, DateTime.Now, null);
            }

            long tick = isAdHocRefresh ? _tickIndex : _tickIndex++;
            bool rescanTopology = !isAdHocRefresh && (tick == 0 || (tick % TopologyRescanTicks == 0));

            // 主节拍每拍刷新 PDH 全核硬件效能计数（~0.4ms，与任务管理器口径一致）；若 PDH 运行期失效则自动冷却重连并暂回退墙钟 Idle 差分
            if (!isAdHocRefresh)
            {
                if (!_pdhCpuSampler.IsReady)
                {
                    _pdhCpuSampler.TryRecoverIfNeeded();
                }

                if (_pdhCpuSampler.IsReady)
                {
                    _pdhCpuSampler.UpdateTick();
                }
                else
                {
                    _processSampler.UpdatePerCoreLoadsTick();
                }
            }

            var (pdhTotalCpuPct, pdhPerCoreLoads) = _pdhCpuSampler.GetCachedSnapshot();

            bool needCpuDetails = detailScope == DetailSectionKind.Cpu;
            bool needGpuDetails = detailScope == DetailSectionKind.Gpu;
            bool needMemoryDetails = detailScope == DetailSectionKind.Memory;
            bool needNetworkDetails = detailScope == DetailSectionKind.Network;

            // 快频（每 1 拍）：物理显卡电源态、CPU、GPU 与实时网速
            var adapters = _powerMonitor.GetPhysicalDisplayAdapters(forceRescan: rescanTopology);
            var (cpu, nonNvidiaGpus) = _lhmProvider.Sample(
                adapters,
                includeCpuDetails: needCpuDetails,
                includeGpuDetails: needGpuDetails,
                targetGpuId: detailDeviceId,
                isAdHocRefresh: isAdHocRefresh);
            var nvidiaGpus = _nvidiaProvider.Sample(
                adapters,
                includeDetails: needGpuDetails,
                targetDeviceId: detailDeviceId);
            var network = _networkProvider.Sample(
                forceRescan: rescanTopology,
                isAdHocRefresh: isAdHocRefresh,
                includeDetails: needNetworkDetails);

            // 用任务管理器同源的 PDH % Processor Utility 修正 CPU 总占用，避免 Win11 VBS/异构核心下 LHM 滴答计数误报 1%
            if (cpu is not null && pdhTotalCpuPct.HasValue)
            {
                cpu = cpu with { LoadPercent = pdhTotalCpuPct.Value };
            }

            // 按需补充 CPU 每核负载（优先 PDH 全核硬件效能，兜底墙钟 Idle 差分）与基于 CycleTime 的 Top 5 进程
            if (needCpuDetails && cpu is not null)
            {
                var (fallbackCoreLoads, topCpuProcs, procCount, threadCount, justInit) = _processSampler.SampleCpuDetails(cpu.LoadPercent);
                var effectiveCores = pdhPerCoreLoads.Count > 0 ? pdhPerCoreLoads : fallbackCoreLoads;
                var baseDetail = cpu.CpuDetail ?? new CpuDetailInfo(null, null, null, null, null, null, Environment.ProcessorCount, false);
                cpu = cpu with
                {
                    CpuDetail = baseDetail with
                    {
                        PerCoreLoads = effectiveCores,
                        // 首次建立进程差分基线时返回 null，避免 UI 在 160ms 补推到达前误显“当前低负载空载”
                        TopProcesses = justInit ? null : topCpuProcs,
                        ProcessCount = procCount > 0 ? procCount : null,
                        ThreadCount = threadCount > 0 ? threadCount : null,
                        UptimeSeconds = Environment.TickCount64 / 1000
                    }
                };
            }

            // 中频（每 2 拍，内存详情展开或首拍立即刷新）：内存物理占用、提交页与按需 Top 5 进程
            if (_cachedMemory is null || needMemoryDetails || (tick % MemoryDivideTicks == 0))
            {
                _cachedMemory = MemorySensorProvider.Sample() ?? _cachedMemory;
            }

            MemoryMetrics? memoryForSnapshot = _cachedMemory;
            if (needMemoryDetails && memoryForSnapshot is not null)
            {
                var topMemProcs = SystemProcessSampler.SampleTopMemoryProcesses(memoryForSnapshot.PhysicalTotalBytes);
                memoryForSnapshot = memoryForSnapshot with { TopProcesses = topMemProcs };
            }

            // 按需补充网络活跃 TCP 连接 Top 5（仅网络分区展开时，零 ETW 抓包开销）
            if (needNetworkDetails && network is not null)
            {
                var topTcp = SystemProcessSampler.SampleTopTcpProcesses();
                network = network with { TopTcpProcesses = topTcp };
            }

            // 低频（每 5 拍，且仅 CPU 详情展开时采集）：纯 Win32 电池电量与电源态（<0.01ms，无同步 WMI 阻塞）
            BatteryMetrics? battery = null;
            if (needCpuDetails)
            {
                if (_cachedBattery is null || tick - _lastBatteryTick >= BatteryDivideTicks)
                {
                    _cachedBattery = BatterySensorProvider.Sample();
                    _lastBatteryTick = tick;
                }
                battery = _cachedBattery;
            }

            var allGpus = new List<DeviceMetrics>(nonNvidiaGpus.Count + nvidiaGpus.Count);
            allGpus.AddRange(nonNvidiaGpus);
            allGpus.AddRange(nvidiaGpus);

            if (!isAdHocRefresh)
            {
                var primaryGpu = allGpus.LastOrDefault(g => !g.IsSleeping) ?? allGpus.LastOrDefault();
                if (_history.Count >= HistoryCapacity)
                {
                    _history.Dequeue();
                }
                _history.Enqueue(new TelemetryHistoryPoint(
                    CpuTempC: cpu?.TemperatureC,
                    CpuPowerW: cpu?.PowerW,
                    PrimaryGpuTempC: primaryGpu?.TemperatureC,
                    PrimaryGpuPowerW: primaryGpu?.PowerW,
                    NetDownBytesPerSec: network?.DownloadBytesPerSec ?? 0,
                    NetUpBytesPerSec: network?.UploadBytesPerSec ?? 0,
                    CpuLoadPercent: cpu?.LoadPercent,
                    PrimaryGpuLoadPercent: primaryGpu?.LoadPercent,
                    MemoryUsedPercent: _cachedMemory?.PhysicalUsedPercent));

                // 为每张活跃物理显卡维护 60 点专属历史（仅 12 字节/点，支持双活跃显卡独立查看曲线）
                foreach (var gpu in allGpus)
                {
                    if (gpu.IsSleeping) continue;
                    if (!_gpuHistories.TryGetValue(gpu.Id, out var q))
                    {
                        q = new Queue<GpuHistoryPoint>(HistoryCapacity);
                        _gpuHistories[gpu.Id] = q;
                    }
                    if (q.Count >= HistoryCapacity) q.Dequeue();
                    q.Enqueue(new GpuHistoryPoint(gpu.TemperatureC, gpu.PowerW, gpu.LoadPercent));
                }
            }

            _lastAdapters = adapters;
            _lastCpu = cpu;
            _lastGpus = allGpus;
            _lastNetwork = network;

            // 详情面板收起期间不做任何历史数组拷贝，常驻热路径分配压至最低
            IReadOnlyList<TelemetryHistoryPoint> historyView = detailScope is DetailSectionKind.Cpu or DetailSectionKind.Memory or DetailSectionKind.Network
                ? _history.ToArray()
                : [];

            IReadOnlyList<GpuHistoryPoint>? selectedGpuHistory = null;
            if (needGpuDetails)
            {
                string? lookupId = detailDeviceId ?? allGpus.LastOrDefault(g => !g.IsSleeping)?.Id;
                if (!string.IsNullOrEmpty(lookupId) && _gpuHistories.TryGetValue(lookupId, out var gpuQ))
                {
                    selectedGpuHistory = gpuQ.ToArray();
                }
            }

            return new HardwareSnapshot(
                Cpu: cpu,
                Memory: memoryForSnapshot,
                Gpus: allGpus,
                Network: network,
                Battery: battery,
                History: historyView,
                IsPawnIoInstalled: _lhmProvider.IsPawnIoInstalled,
                Timestamp: DateTime.Now,
                DiagnosticSummary: null,
                DetailScope: detailScope,
                DetailDeviceId: detailDeviceId,
                SelectedGpuHistory: selectedGpuHistory);
        }
    }

    /// <summary>
    /// 仅在用户点击右键“传感器与降级状态”时按需拼接诊断文本，避免每秒热路径构造大字符串
    /// </summary>
    public string GetDiagnosticSummary()
    {
        lock (_syncLock)
        {
            return BuildDiagnosticSummary(_lastAdapters, _lastCpu, _cachedMemory, _lastGpus, _lastNetwork);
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
        sb.AppendLine(CultureInfo.InvariantCulture, $"全核负载：{_pdhCpuSampler.StatusNote}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"NVIDIA 采集：{_nvidiaProvider.StatusNote}");
        if (memory is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"内存采集：GetPerformanceInfo 就绪（物理 {memory.PhysicalTotalBytes / (1024L * 1024 * 1024)} GB，提交上限 {memory.CommitLimitBytes / (1024L * 1024 * 1024)} GB）");
        }
        if (network is not null)
        {
            string netMode = network.IsFallbackVirtual ? "回退活动接口" : "物理网卡直采";
            sb.AppendLine(CultureInfo.InvariantCulture, $"网速采集：{netMode}（{network.ActiveAdapterSummary}）");
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"物理显卡检测：{adapters.Count} 张");
        foreach (var a in adapters)
        {
            string state = a.IsSleeping ? "D3 休眠" : "D0 活跃";
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {a.FriendlyName} [{state}]");
        }
        if (cpu is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"CPU 状态：{cpu.FullName}（{cpu.SourceNote}）");
        }
        foreach (var g in gpus)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"GPU 状态：{g.ShortName} -> {g.SourceNote}");
        }
        return sb.ToString().TrimEnd();
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed) return;
            _disposed = true;
            _pdhCpuSampler.Dispose();
            _nvidiaProvider.Dispose();
            _lhmProvider.Dispose();
            _networkProvider.Dispose();
        }
    }
}
