namespace TaskbarMonitor.Models;

/// <summary>
/// CPU 扩展详情（展开面板按需展示大小核频率与功耗细分）
/// </summary>
public sealed record CpuDetailInfo(
    float? CoreMaxTempC,
    float? CorePowerW,
    float? PCoreMaxMHz,
    float? PCoreAvgMHz,
    float? ECoreMaxMHz,
    float? ECoreAvgMHz,
    int LogicalCoreCount,
    bool IsFallbackMode);

/// <summary>
/// GPU 扩展详情（仅在详情面板展开时按需采集，防止平时浪费轮询开销）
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
    float? D3dVideoProcessPercent);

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
/// 内存监控快照：覆盖物理实际占用、已提交页（Commit Charge）、系统缓存与内核池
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
    int ThreadCount)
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
/// 实时网络吞吐快照（自动过滤虚拟网卡与 TUN 防双算）
/// </summary>
public sealed record NetworkMetrics(
    double DownloadBytesPerSec,
    double UploadBytesPerSec,
    string ActiveAdapterSummary,
    bool IsFallbackVirtual);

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
/// 历史走势采样点（常驻后台仅维护极轻的 60 点环形缓冲供展开面板即看温度功耗曲线与网速波形）
/// </summary>
public sealed record TelemetryHistoryPoint(
    float? CpuTempC,
    float? CpuPowerW,
    float? PrimaryGpuTempC,
    float? PrimaryGpuPowerW,
    double NetDownBytesPerSec = 0,
    double NetUpBytesPerSec = 0);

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
    string? DiagnosticSummary);
