namespace TaskbarMonitor.Models;

/// <summary>
/// 单个硬件单元（CPU 或单个物理 GPU）的四项基础监控快照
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
    string? SourceNote = null);

/// <summary>
/// 每次轮询产出的整机硬件快照
/// </summary>
public sealed record HardwareSnapshot(
    DeviceMetrics? Cpu,
    IReadOnlyList<DeviceMetrics> Gpus,
    DateTime Timestamp,
    string? DiagnosticSummary);
