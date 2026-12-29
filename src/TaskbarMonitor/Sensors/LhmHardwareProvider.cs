using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 封装 LibreHardwareMonitorLib 0.9.6（原生使用 PawnIO 驱动）读取 CPU 与非 NVIDIA GPU（Intel 核显 / AMD GPU）。
/// 关键约束：绝不对 HardwareType.GpuNvidia 调用 Update()，防止唤醒笔记本 D3 休眠中的 NVIDIA 独显；
/// NVIDIA 独显统一交由 NvidiaGpuProvider（DevicePowerMonitor + nvml.dll）处理。
/// </summary>
public sealed class LhmHardwareProvider : IDisposable
{
    private readonly Computer _computer;
    private bool _opened;

    public bool IsPawnIoInstalled { get; private set; }
    public string PawnIoVersionText { get; private set; } = "未安装";
    public string StatusNote { get; private set; } = "未初始化";

    public LhmHardwareProvider()
    {
        // 按需仅开启 CPU 和 GPU，关闭主板/内存/硬盘/网卡/控制器扫描以降低常驻开销并避免唤醒休眠磁盘
        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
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
                : "LHM 已打开但未检测到 PawnIO 驱动（CPU 温度/功耗可能无法读取）";
            AppLogger.Info(StatusNote);
        }
        catch (Exception ex)
        {
            StatusNote = $"LHM 初始化失败: {ex.Message}";
            AppLogger.Error("LHM 初始化失败", ex);
        }
    }

    public (DeviceMetrics? Cpu, List<DeviceMetrics> NonNvidiaGpus) Sample(
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> physicalAdapters)
    {
        var gpus = new List<DeviceMetrics>();
        if (!_opened) return (null, gpus);

        DeviceMetrics? cpu = null;

        foreach (var hw in _computer.Hardware)
        {
            if (hw.HardwareType == HardwareType.Cpu)
            {
                cpu = SampleCpu(hw);
            }
            else if (hw.HardwareType is HardwareType.GpuIntel or HardwareType.GpuAmd)
            {
                var gpu = SampleNonNvidiaGpu(hw, physicalAdapters);
                if (gpu is not null)
                {
                    gpus.Add(gpu);
                }
            }
            // HardwareType.GpuNvidia 明确跳过，不调用 hw.Update()
        }

        return (cpu, gpus);
    }

    private DeviceMetrics SampleCpu(IHardware cpuHw)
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

        // 温度口径：优先 CPU Package（封装总温），缺失时回退 AMD Tctl/Tdie、Core Max、Core Average
        float? temp = FindSensorValue(sensors, SensorType.Temperature, "CPU Package")
                      ?? FindSensorValue(sensors, SensorType.Temperature, "Core (Tctl/Tdie)")
                      ?? FindSensorValue(sensors, SensorType.Temperature, "Core Max")
                      ?? FindSensorValue(sensors, SensorType.Temperature, "Core Average");

        // 功耗口径：优先 CPU Package，回退 CPU Cores
        float? power = FindSensorValue(sensors, SensorType.Power, "CPU Package")
                       ?? FindSensorValue(sensors, SensorType.Power, "Package")
                       ?? FindSensorValue(sensors, SensorType.Power, "CPU Cores");

        // 频率口径：针对 14900K / 125H 大小核异构架构，取所有核心时钟（排除 Bus Speed）的最大值，直观反映当前睿频
        float? maxCoreClock = null;
        foreach (var s in sensors)
        {
            if (s.SensorType != SensorType.Clock || !s.Value.HasValue) continue;
            if (s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase)) continue;
            float val = s.Value.Value;
            if (val > 0 && (!maxCoreClock.HasValue || val > maxCoreClock.Value))
            {
                maxCoreClock = val;
            }
        }

        float? load = FindSensorValue(sensors, SensorType.Load, "CPU Total")
                      ?? FindSensorValue(sensors, SensorType.Load, "CPU Core Max");

        string note = IsPawnIoInstalled ? $"LHM+PawnIO {PawnIoVersionText}" : "LHM (缺少 PawnIO)";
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
            SourceNote: note);
    }

    private static DeviceMetrics? SampleNonNvidiaGpu(
        IHardware gpuHw,
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> physicalAdapters)
    {
        bool isIntel = gpuHw.HardwareType == HardwareType.GpuIntel;
        var matchedAdapter = MatchPhysicalAdapter(gpuHw, physicalAdapters, isIntel);

        string id = matchedAdapter is not null
            ? $"gpu:{matchedAdapter.InstanceId}"
            : $"lhm:{gpuHw.Identifier}";
        string fullName = matchedAdapter?.FriendlyName ?? gpuHw.Name;
        string shortName = HardwareFormatter.ShortenGpuName(fullName);

        // 防唤醒保护：当核显/独显处于 D3 深度休眠时（如台式机未接线的 UHD 770），跳过 Update 避免反复唤醒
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

        // 占用率：优先 GPU Core，Intel 核显仅暴露多个 D3D 引擎负载时，按任务管理器口径取最大值
        float? load = FindSensorValue(sensors, SensorType.Load, "GPU Core");
        if (!load.HasValue)
        {
            float? maxD3dLoad = null;
            foreach (var s in sensors)
            {
                if (s.SensorType != SensorType.Load || !s.Value.HasValue) continue;
                if (!s.Name.StartsWith("D3D", StringComparison.OrdinalIgnoreCase)) continue;
                float val = s.Value.Value;
                if (!maxD3dLoad.HasValue || val > maxD3dLoad.Value)
                {
                    maxD3dLoad = val;
                }
            }
            load = maxD3dLoad;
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
            SourceNote: isIntel ? "LHM (IGCL/D3D)" : "LHM (AMD)");
    }

    private static DevicePowerMonitor.DisplayAdapterPowerInfo? MatchPhysicalAdapter(
        IHardware gpuHw,
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters,
        bool isIntel)
    {
        var vendorAdapters = adapters.Where(a => isIntel ? a.IsIntel : a.IsAmd).ToList();
        if (vendorAdapters.Count == 0) return null;
        if (vendorAdapters.Count == 1) return vendorAdapters[0];

        // LHM 的 Intel GPU Identifier 包含 URL 编码后的设备路径，解码并统一分隔符后匹配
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
