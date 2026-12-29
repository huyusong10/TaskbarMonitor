using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 封装 LibreHardwareMonitorLib 0.9.6（原生 PawnIO 驱动）读取 CPU 与非 NVIDIA GPU（Intel 核显 / AMD GPU）。
/// 降级保障：若目标机未装 PawnIO 或 LHM 读不到 CPU 频率/占用率，自动由 Win32CpuFallback 接管，确保基础指标不空屏。
/// 关键约束：绝不对 HardwareType.GpuNvidia 调用 Update()，防止唤醒笔记本 D3 休眠中的 NVIDIA 独显。
/// </summary>
public sealed class LhmHardwareProvider : IDisposable
{
    private readonly Computer _computer;
    private readonly Win32CpuFallback _cpuFallback = new();
    private bool _opened;
    private bool _gpuGroupEnabled;
    private float? _lastFallbackCpuLoad;

    public bool IsPawnIoInstalled { get; private set; }
    public string PawnIoVersionText { get; private set; } = "未安装";
    public string StatusNote { get; private set; } = "未初始化";

    public LhmHardwareProvider()
    {
        // 启动阶段不开启 IsGpuEnabled：避免在核显休眠或无非 N 卡时加载 ~125MB Intel LevelZero/IGC 与 nvapi64，
        // 亦防止启动瞬间唤醒处于 D3 休眠的物理显卡；仅在检测到活跃（D0）Intel/AMD 物理卡时按需延迟开启
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = false,
            IsMotherboardEnabled = false,
            IsMemoryEnabled = false,
            IsStorageEnabled = false,
            IsNetworkEnabled = false,
            IsControllerEnabled = false,
            IsPsuEnabled = false,
            IsBatteryEnabled = false
        };
    }

    public void Open()
    {
        if (_opened) return;

        try
        {
            IsPawnIoInstalled = PawnIo.IsInstalled;
            PawnIoVersionText = IsPawnIoInstalled ? (PawnIo.Version?.ToString() ?? "已安装") : "未安装";
        }
        catch (Exception ex)
        {
            IsPawnIoInstalled = false;
            PawnIoVersionText = "检测失败";
            AppLogger.Warn("检测 PawnIO 驱动状态失败", ex);
        }

        try
        {
            _computer.Open();
            _opened = true;
            StatusNote = IsPawnIoInstalled
                ? $"LHM 就绪 (PawnIO {PawnIoVersionText})"
                : "未检测到 PawnIO 驱动（CPU 温功耗已降级，频率与负载使用 Win32 兜底）";
            AppLogger.Info(StatusNote);
        }
        catch (Exception ex)
        {
            StatusNote = $"LHM 初始化失败（已切 Win32 降级模式）: {ex.Message}";
            AppLogger.Error("LHM 初始化失败，已启用 Win32 CPU 降级采集", ex);
        }
    }

    public (DeviceMetrics? Cpu, List<DeviceMetrics> NonNvidiaGpus) Sample(
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> physicalAdapters,
        bool includeCpuDetails = false,
        bool includeGpuDetails = false,
        string? targetGpuId = null,
        bool isAdHocRefresh = false)
    {
        var gpus = new List<DeviceMetrics>();
        var emittedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DeviceMetrics? cpu = null;

        // 仅当存在至少一块处于活跃（非 D3）态的 Intel/AMD 物理显卡时，才延迟启用 LHM GPU 采集组
        if (_opened && !_gpuGroupEnabled && physicalAdapters.Any(a => (a.IsIntel || a.IsAmd) && !a.IsSleeping))
        {
            try
            {
                _computer.IsGpuEnabled = true;
                _gpuGroupEnabled = true;
                AppLogger.Info("检测到活跃 Intel/AMD 物理显卡，已按需启用 LHM GPU 采集组");
            }
            catch (Exception ex)
            {
                AppLogger.Warn("延迟启用 LHM GPU 采集组失败", ex);
            }
        }

        if (_opened)
        {
            foreach (var hw in _computer.Hardware)
            {
                if (hw.HardwareType == HardwareType.Cpu)
                {
                    cpu = SampleCpu(hw, includeCpuDetails, isAdHocRefresh);
                }
                else if (_gpuGroupEnabled && hw.HardwareType is HardwareType.GpuIntel or HardwareType.GpuAmd)
                {
                    var gpu = SampleNonNvidiaGpu(hw, physicalAdapters, includeGpuDetails, targetGpuId);
                    if (gpu is not null)
                    {
                        emittedIds.Add(gpu.Id);
                        gpus.Add(gpu);
                    }
                }
                // HardwareType.GpuNvidia 明确跳过，绝不调用 hw.Update()
            }
        }

        // 处于 D3 休眠的 Intel/AMD 物理显卡直接依据 cfgmgr32 输出稳定休眠槽位，不触发 LHM 显卡组加载与硬件唤醒
        foreach (var adapter in physicalAdapters)
        {
            if (!adapter.IsIntel && !adapter.IsAmd) continue;
            string stableId = $"gpu:{adapter.InstanceId}";
            if (emittedIds.Contains(stableId)) continue;

            if (adapter.IsSleeping)
            {
                gpus.Add(new DeviceMetrics(
                    Id: stableId,
                    ShortName: HardwareFormatter.ShortenGpuName(adapter.FriendlyName),
                    FullName: adapter.FriendlyName,
                    IsGpu: true,
                    TemperatureC: null,
                    PowerW: 0f,
                    ClockMHz: null,
                    LoadPercent: 0f,
                    IsSleeping: true,
                    SourceNote: "CfgMgr (D3 休眠跳过 LHM 显卡组)"));
            }
        }

        // 兜底：若 LHM 打开失败或未识别到 CPU，仍通过 Win32 原生接口提供 CPU 频率与占用率
        if (cpu is null)
        {
            cpu = BuildFallbackCpu(includeCpuDetails, isAdHocRefresh);
        }

        return (cpu, gpus);
    }

    private DeviceMetrics SampleCpu(IHardware cpuHw, bool includeDetails, bool isAdHocRefresh)
    {
        try
        {
            cpuHw.Update();
        }
        catch
        {
            // 单次硬件读取异常不阻断界面
        }

        var sensors = cpuHw.Sensors;

        float? temp = FindSensorValue(sensors, SensorType.Temperature, "CPU Package")
                      ?? FindSensorValue(sensors, SensorType.Temperature, "Core (Tctl/Tdie)")
                      ?? FindSensorValue(sensors, SensorType.Temperature, "Core Max")
                      ?? FindSensorValue(sensors, SensorType.Temperature, "Core Average");

        float? coreMaxTemp = FindSensorValue(sensors, SensorType.Temperature, "Core Max");

        float? power = FindSensorValue(sensors, SensorType.Power, "CPU Package")
                       ?? FindSensorValue(sensors, SensorType.Power, "Package")
                       ?? FindSensorValue(sensors, SensorType.Power, "CPU Cores");

        float? corePower = FindSensorValue(sensors, SensorType.Power, "CPU Cores");

        // 统计全核最高频率，并顺带拆分 P-Core 与 E-Core（适配 14900K / 125H 异构架构）
        float? maxCoreClock = null;
        float? pMax = null;
        float pSum = 0;
        int pCount = 0;
        float? eMax = null;
        float eSum = 0;
        int eCount = 0;

        foreach (var s in sensors)
        {
            if (s.SensorType != SensorType.Clock || !s.Value.HasValue) continue;
            if (s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase)) continue;
            float val = s.Value.Value;
            if (val <= 0) continue;

            if (!maxCoreClock.HasValue || val > maxCoreClock.Value)
            {
                maxCoreClock = val;
            }

            if (includeDetails)
            {
                if (s.Name.StartsWith("P-Core", StringComparison.OrdinalIgnoreCase))
                {
                    if (!pMax.HasValue || val > pMax.Value) pMax = val;
                    pSum += val;
                    pCount++;
                }
                else if (s.Name.StartsWith("E-Core", StringComparison.OrdinalIgnoreCase))
                {
                    if (!eMax.HasValue || val > eMax.Value) eMax = val;
                    eSum += val;
                    eCount++;
                }
            }
        }

        float? load = FindSensorValue(sensors, SensorType.Load, "CPU Total")
                      ?? FindSensorValue(sensors, SensorType.Load, "CPU Core Max");

        // 无 PawnIO 时的透明降级补齐：仅在 LHM 未返回频率或占用率时才调 Win32 兜底，平时零额外系统调用
        bool usedFallback = !IsPawnIoInstalled || (!temp.HasValue && !power.HasValue);
        if (!maxCoreClock.HasValue)
        {
            maxCoreClock = Win32CpuFallback.SampleMaxClockMHz();
        }
        if (!load.HasValue)
        {
            load = isAdHocRefresh && _lastFallbackCpuLoad.HasValue
                ? _lastFallbackCpuLoad
                : (_lastFallbackCpuLoad = _cpuFallback.SampleCpuLoadPercent() ?? _lastFallbackCpuLoad);
        }

        CpuDetailInfo? detail = includeDetails
            ? new CpuDetailInfo(
                CoreMaxTempC: coreMaxTemp,
                CorePowerW: corePower,
                PCoreMaxMHz: pMax,
                PCoreAvgMHz: pCount > 0 ? pSum / pCount : null,
                ECoreMaxMHz: eMax,
                ECoreAvgMHz: eCount > 0 ? eSum / eCount : null,
                LogicalCoreCount: Environment.ProcessorCount,
                IsFallbackMode: usedFallback)
            : null;

        string note = IsPawnIoInstalled ? $"LHM+PawnIO {PawnIoVersionText}" : "Win32 降级（缺少 PawnIO）";
        return new DeviceMetrics(
            Id: "cpu:0",
            ShortName: "CPU",
            FullName: cpuHw.Name,
            IsGpu: false,
            TemperatureC: temp,
            PowerW: power,
            ClockMHz: maxCoreClock,
            LoadPercent: load,
            IsSleeping: false,
            SourceNote: note,
            CpuDetail: detail);
    }

    private DeviceMetrics BuildFallbackCpu(bool includeDetails, bool isAdHocRefresh)
    {
        float? clock = Win32CpuFallback.SampleMaxClockMHz();
        float? load = isAdHocRefresh && _lastFallbackCpuLoad.HasValue
            ? _lastFallbackCpuLoad
            : (_lastFallbackCpuLoad = _cpuFallback.SampleCpuLoadPercent() ?? _lastFallbackCpuLoad);
        CpuDetailInfo? detail = includeDetails
            ? new CpuDetailInfo(null, null, null, null, null, null, Environment.ProcessorCount, IsFallbackMode: true)
            : null;

        return new DeviceMetrics(
            Id: "cpu:0",
            ShortName: "CPU",
            FullName: "Processor",
            IsGpu: false,
            TemperatureC: null,
            PowerW: null,
            ClockMHz: clock,
            LoadPercent: load,
            IsSleeping: false,
            SourceNote: "Win32 降级模式",
            CpuDetail: detail);
    }

    private static DeviceMetrics? SampleNonNvidiaGpu(
        IHardware gpuHw,
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> physicalAdapters,
        bool includeDetails,
        string? targetGpuId)
    {
        bool isIntel = gpuHw.HardwareType == HardwareType.GpuIntel;
        var matchedAdapter = MatchPhysicalAdapter(gpuHw, physicalAdapters, isIntel);

        string id = matchedAdapter is not null
            ? $"gpu:{matchedAdapter.InstanceId}"
            : $"lhm:{gpuHw.Identifier}";
        string fullName = matchedAdapter?.FriendlyName ?? gpuHw.Name;
        string shortName = HardwareFormatter.ShortenGpuName(fullName);

        bool needThisGpuDetail = includeDetails &&
            (string.IsNullOrEmpty(targetGpuId) || string.Equals(targetGpuId, id, StringComparison.OrdinalIgnoreCase));

        if (matchedAdapter is { IsSleeping: true })
        {
            return new DeviceMetrics(
                Id: id,
                ShortName: shortName,
                FullName: fullName,
                IsGpu: true,
                TemperatureC: null,
                PowerW: 0f,
                ClockMHz: null,
                LoadPercent: 0f,
                IsSleeping: true,
                SourceNote: "LHM/IGCL (D3 休眠跳过查询)");
        }

        try
        {
            gpuHw.Update();
        }
        catch
        {
            // 忽略单次采样失败
        }

        var sensors = gpuHw.Sensors;

        float? temp = FindSensorValue(sensors, SensorType.Temperature, "GPU Core")
                      ?? FindFirstSensorValue(sensors, SensorType.Temperature);

        float? power = FindSensorValue(sensors, SensorType.Power, "GPU Power")
                       ?? FindSensorValue(sensors, SensorType.Power, "GPU Package")
                       ?? FindFirstSensorValue(sensors, SensorType.Power);

        float? clock = FindSensorValue(sensors, SensorType.Clock, "GPU Core")
                       ?? FindFirstSensorValue(sensors, SensorType.Clock, excludeKeyword: "Memory");

        float? load = FindSensorValue(sensors, SensorType.Load, "GPU Core");
        float? d3d3d = null;
        float? d3dDecode = null;
        float? d3dVideoProc = null;
        float? maxD3dLoad = null;

        foreach (var s in sensors)
        {
            if (s.SensorType != SensorType.Load || !s.Value.HasValue) continue;
            if (!s.Name.StartsWith("D3D", StringComparison.OrdinalIgnoreCase)) continue;
            float val = s.Value.Value;
            if (!maxD3dLoad.HasValue || val > maxD3dLoad.Value) maxD3dLoad = val;

            if (needThisGpuDetail)
            {
                if (s.Name.Equals("D3D 3D", StringComparison.OrdinalIgnoreCase))
                    d3d3d = MathF.Max(d3d3d ?? 0f, val);
                else if (s.Name.Contains("Video Decode", StringComparison.OrdinalIgnoreCase))
                    d3dDecode = MathF.Max(d3dDecode ?? 0f, val);
                else if (s.Name.Contains("Video Processing", StringComparison.OrdinalIgnoreCase))
                    d3dVideoProc = MathF.Max(d3dVideoProc ?? 0f, val);
            }
        }

        load ??= maxD3dLoad;

        GpuDetailInfo? detail = null;
        if (needThisGpuDetail)
        {
            float? memClock = FindSensorValue(sensors, SensorType.Clock, "GPU Memory");
            float? sharedUsedMb = FindSensorValue(sensors, SensorType.SmallData, "D3D Shared Memory Used")
                                  ?? FindSensorValue(sensors, SensorType.SmallData, "GPU Memory Used");
            float? dedicatedTotalMb = FindSensorValue(sensors, SensorType.SmallData, "GPU Memory Total");
            float? fanPct = FindSensorValue(sensors, SensorType.Control, "GPU Fan");

            detail = new GpuDetailInfo(
                VramUsedBytes: sharedUsedMb.HasValue ? (long)(sharedUsedMb.Value * 1024 * 1024) : null,
                VramTotalBytes: dedicatedTotalMb.HasValue ? (long)(dedicatedTotalMb.Value * 1024 * 1024) : null,
                MemoryClockMHz: memClock,
                PowerLimitW: null,
                FanSpeedPercent: fanPct.HasValue ? (int)MathF.Round(fanPct.Value) : null,
                VideoEncodePercent: null,
                VideoDecodePercent: d3dDecode,
                D3d3dPercent: d3d3d,
                D3dVideoProcessPercent: d3dVideoProc);
        }

        return new DeviceMetrics(
            Id: id,
            ShortName: shortName,
            FullName: fullName,
            IsGpu: true,
            TemperatureC: temp,
            PowerW: power,
            ClockMHz: clock,
            LoadPercent: load,
            IsSleeping: false,
            SourceNote: isIntel ? "LHM (IGCL/D3D)" : "LHM (AMD)",
            GpuDetail: detail);
    }

    private static DevicePowerMonitor.DisplayAdapterPowerInfo? MatchPhysicalAdapter(
        IHardware gpuHw,
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters,
        bool isIntel)
    {
        var vendorAdapters = adapters.Where(a => isIntel ? a.IsIntel : a.IsAmd).ToList();
        if (vendorAdapters.Count == 0) return null;
        if (vendorAdapters.Count == 1) return vendorAdapters[0];

        string decodedId = Uri.UnescapeDataString(gpuHw.Identifier.ToString()).Replace('#', '\\');
        return vendorAdapters.FirstOrDefault(a =>
                   decodedId.Contains(a.InstanceId, StringComparison.OrdinalIgnoreCase))
               ?? vendorAdapters.FirstOrDefault(a =>
                   a.FriendlyName.Equals(gpuHw.Name, StringComparison.OrdinalIgnoreCase))
               ?? vendorAdapters[0];
    }

    private static float? FindSensorValue(ISensor[] sensors, SensorType type, string exactName)
    {
        foreach (var s in sensors)
        {
            if (s.SensorType == type && s.Value.HasValue &&
                s.Name.Equals(exactName, StringComparison.OrdinalIgnoreCase))
            {
                return s.Value.Value;
            }
        }
        return null;
    }

    private static float? FindFirstSensorValue(ISensor[] sensors, SensorType type, string? excludeKeyword = null)
    {
        foreach (var s in sensors)
        {
            if (s.SensorType != type || !s.Value.HasValue) continue;
            if (!string.IsNullOrEmpty(excludeKeyword) &&
                s.Name.Contains(excludeKeyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            return s.Value.Value;
        }
        return null;
    }

    public void Dispose()
    {
        if (_opened)
        {
            try { _computer.Close(); } catch { }
            _opened = false;
        }
    }
}
