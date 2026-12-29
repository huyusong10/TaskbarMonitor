namespace TaskbarMonitor.Models;

/// <summary>
/// 详情面板当前展开的分区类型（用于命名管道按需采样与任务栏槽位精准路由）
/// </summary>
public enum DetailSectionKind
{
    None = 0,
    Cpu = 1,
    Gpu = 2,
    Memory = 3,
    Network = 4
}

/// <summary>
/// 任务栏常驻条单个槽位的命中区间与视觉锚点（物理像素，相对于任务栏子窗左缘）
/// </summary>
public sealed record BarSlotHitRegion(
    DetailSectionKind Kind,
    string SlotKey,
    string? DeviceId,
    string Label,
    int HitLeftPx,
    int HitRightPx,
    int AnchorCenterPx);

/// <summary>
/// 单个逻辑核心的实时负载占比（用户态 + 内核态，仅在 CPU 详情展开时按需采集）
/// </summary>
public sealed record CoreLoadSample(
    float UserPercent,
    float KernelPercent)
{
    public float TotalPercent => Math.Clamp(UserPercent + KernelPercent, 0f, 100f);
}

/// <summary>
/// 按应用聚合的进程排行条目（通用于 CPU 占比、内存专用工作集、GPU 显存与活跃 TCP 连接数 Top 5）
/// </summary>
public sealed record ProcessUsageEntry(
    int Pid,
    string Name,
    double MetricValue,
    string FormattedValue,
    double SharePercent,
    int InstanceCount = 1);

/// <summary>
/// 活动物理网卡扩展详情（仅在网络详情展开时读取，零常驻开销）
/// </summary>
public sealed record NetworkAdapterDetail(
    string Name,
    string Description,
    string InterfaceTypeLabel,
    long? LinkSpeedBitsPerSec,
    string? IPv4Address,
    string? GatewayAddress);

/// <summary>
/// CPU 扩展详情（仅在 CPU 详情展开时按需采集每核负载、大小核频率与 Top 5 进程）
/// </summary>
public sealed record CpuDetailInfo(
    float? CoreMaxTempC,
    float? CorePowerW,
    float? PCoreMaxMHz,
    float? PCoreAvgMHz,
    float? ECoreMaxMHz,
    float? ECoreAvgMHz,
    int LogicalCoreCount,
    bool IsFallbackMode,
    IReadOnlyList<CoreLoadSample>? PerCoreLoads = null,
    IReadOnlyList<ProcessUsageEntry>? TopProcesses = null,
    int? ProcessCount = null,
    int? ThreadCount = null,
    long? UptimeSeconds = null);

/// <summary>
/// GPU 扩展详情（仅在对应活跃 GPU 详情展开时按需采集，防止平时浪费轮询与唤醒休眠卡）
/// </summary>
public sealed record GpuDetailInfo(
    long? VramUsedBytes,
    long? VramTotalBytes,
    float? MemoryClockMHz,
    float? PowerLimitW,
    int? FanSpeedPercent,
    float? VideoEncodePercent,
    float? VideoDecodePercent,
    float? D3d3dPercent,
    float? D3dVideoProcessPercent,
    IReadOnlyList<ProcessUsageEntry>? TopProcesses = null);

/// <summary>
/// 单个硬件单元（CPU 或单个物理 GPU）的基础监控快照与可选扩展详情
/// </summary>
public sealed record DeviceMetrics(
    string Id,
    string ShortName,
    string FullName,
    bool IsGpu,
    float? TemperatureC,
    float? PowerW,
    float? ClockMHz,
    float? LoadPercent,
    bool IsSleeping = false,
    string? SourceNote = null,
    CpuDetailInfo? CpuDetail = null,
    GpuDetailInfo? GpuDetail = null);

/// <summary>
/// 内存监控快照：覆盖物理实际占用、已提交页（Commit Charge）、系统缓存、内核池与按需 Top 5 进程
/// </summary>
public sealed record MemoryMetrics(
    long PhysicalTotalBytes,
    long PhysicalUsedBytes,
    long PhysicalAvailableBytes,
    long SystemCacheBytes,
    long CommitTotalBytes,
    long CommitLimitBytes,
    long CommitPeakBytes,
    long KernelPagedBytes,
    long KernelNonPagedBytes,
    int ProcessCount,
    int ThreadCount,
    IReadOnlyList<ProcessUsageEntry>? TopProcesses = null)
{
    public float PhysicalUsedPercent => PhysicalTotalBytes > 0
        ? (float)(PhysicalUsedBytes * 100.0 / PhysicalTotalBytes)
        : 0f;

    public float CommitPercent => CommitLimitBytes > 0
        ? (float)(CommitTotalBytes * 100.0 / CommitLimitBytes)
        : 0f;

    /// <summary>
    /// 页面文件净溢出估算（已提交超出物理总量的部分，或至少为 0）
    /// </summary>
    public long PagefileTotalBytes => Math.Max(0, CommitLimitBytes - PhysicalTotalBytes);
}

/// <summary>
/// 实时网络吞吐快照（自动过滤虚拟网卡与 TUN 防双算，按需附带网卡详情与活跃 TCP 连接排行）
/// </summary>
public sealed record NetworkMetrics(
    double DownloadBytesPerSec,
    double UploadBytesPerSec,
    string ActiveAdapterSummary,
    bool IsFallbackVirtual,
    long SessionDownloadBytes = 0,
    long SessionUploadBytes = 0,
    NetworkAdapterDetail? PrimaryAdapter = null,
    IReadOnlyList<ProcessUsageEntry>? TopTcpProcesses = null);

/// <summary>
/// 笔记本电池快照（台式机无电池时返回 null 自动隐藏）
/// </summary>
public sealed record BatteryMetrics(
    int ChargePercent,
    bool IsAcOnline,
    bool IsCharging,
    int? RemainingSeconds,
    float? PowerRateW);

/// <summary>
/// 历史走势采样点（常驻后台仅维护极轻的 60 点环形缓冲，覆盖 CPU/主 GPU/内存/网速核心曲线）
/// </summary>
public sealed record TelemetryHistoryPoint(
    float? CpuTempC,
    float? CpuPowerW,
    float? PrimaryGpuTempC,
    float? PrimaryGpuPowerW,
    double NetDownBytesPerSec = 0,
    double NetUpBytesPerSec = 0,
    float? CpuLoadPercent = null,
    float? PrimaryGpuLoadPercent = null,
    float? MemoryUsedPercent = null);

/// <summary>
/// 单个活跃 GPU 的独立 60 秒历史点（支持双活跃显卡分别查看专属走势曲线）
/// </summary>
public sealed record GpuHistoryPoint(
    float? TempC,
    float? PowerW,
    float? LoadPercent);

/// <summary>
/// 每次轮询产出的整机硬件快照
/// </summary>
public sealed record HardwareSnapshot(
    DeviceMetrics? Cpu,
    MemoryMetrics? Memory,
    IReadOnlyList<DeviceMetrics> Gpus,
    NetworkMetrics? Network,
    BatteryMetrics? Battery,
    IReadOnlyList<TelemetryHistoryPoint> History,
    bool IsPawnIoInstalled,
    DateTime Timestamp,
    string? DiagnosticSummary,
    DetailSectionKind DetailScope = DetailSectionKind.None,
    string? DetailDeviceId = null,
    IReadOnlyList<GpuHistoryPoint>? SelectedGpuHistory = null);
