using System.Text;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// NVIDIA 独显采集器：每次采样前先通过 Windows 设备电源状态检查是否处于 D3 休眠，
/// 若休眠则跳过 NVML 调用，避免唤醒笔记本 Optimus 独显（如 125H + RTX 4050）。
/// </summary>
public sealed class NvidiaGpuProvider : IDisposable
{
    private readonly List<GpuEntry> _entries = [];
    private bool _initialized;

    private sealed class GpuEntry
    {
        public required string Id { get; init; }
        public required string FullName { get; init; }
        public required string ShortName { get; init; }
        public uint? PciBus { get; init; }
        public uint? PciDevice { get; init; }
        public IntPtr Handle { get; init; }
    }

    public string StatusNote { get; private set; } = "未初始化";

    /// <summary>
    /// 延迟初始化 NVML：仅当存在非休眠的 NVIDIA 显卡时建立句柄，
    /// 防止程序启动瞬间在笔记本电池模式下意外唤醒 D3 独显。
    /// </summary>
    public void EnsureInitialized(IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters)
    {
        if (_initialized) return;

        var nvAdapters = adapters.Where(a => a.IsNvidia).ToList();
        if (nvAdapters.Count == 0)
        {
            StatusNote = "未检测到 NVIDIA 物理显卡";
            return;
        }

        // 若所有 NVIDIA 显卡当前均处于 D3 休眠，先用 PnP 信息占位，待其自行唤醒后再初始化 NVML
        if (nvAdapters.All(a => a.IsSleeping))
        {
            if (_entries.Count == 0)
            {
                foreach (var a in nvAdapters)
                {
                    _entries.Add(new GpuEntry
                    {
                        Id = $"nv:{a.InstanceId}",
                        FullName = a.FriendlyName,
                        ShortName = HardwareFormatter.ShortenGpuName(a.FriendlyName),
                        PciBus = a.PciBus,
                        PciDevice = a.PciDevice,
                        Handle = IntPtr.Zero
                    });
                }
            }
            StatusNote = "NVIDIA 独显休眠中（已推迟 NVML 初始化以防唤醒）";
            return;
        }

        try
        {
            int rc = NvmlNative.Init();
            if (rc != NvmlNative.NVML_SUCCESS)
            {
                StatusNote = $"NVML 初始化失败 (rc={rc})";
                AppLogger.Warn(StatusNote);
                return;
            }

            _initialized = true;
            _entries.Clear();

            if (NvmlNative.DeviceGetCount(out uint count) != NvmlNative.NVML_SUCCESS || count == 0)
            {
                StatusNote = "NVML 未枚举到显卡";
                return;
            }

            byte[] nameBuf = new byte[128];
            for (uint i = 0; i < count; i++)
            {
                if (NvmlNative.DeviceGetHandleByIndex(i, out IntPtr handle) != NvmlNative.NVML_SUCCESS)
                {
                    continue;
                }

                string fullName = "NVIDIA GPU";
                if (NvmlNative.DeviceGetName(handle, nameBuf, (uint)nameBuf.Length) == NvmlNative.NVML_SUCCESS)
                {
                    int zero = Array.IndexOf(nameBuf, (byte)0);
                    fullName = Encoding.UTF8.GetString(nameBuf, 0, zero >= 0 ? zero : nameBuf.Length).Trim();
                }

                uint? bus = null;
                uint? dev = null;
                string id = $"nv:index:{i}";
                if (NvmlNative.DeviceGetPciInfo(handle, out var pci) == NvmlNative.NVML_SUCCESS)
                {
                    bus = pci.Bus;
                    dev = pci.Device;
                    id = $"nv:pci:{pci.Domain:X4}:{pci.Bus:X2}:{pci.Device:X2}";
                }

                _entries.Add(new GpuEntry
                {
                    Id = id,
                    FullName = fullName,
                    ShortName = HardwareFormatter.ShortenGpuName(fullName),
                    PciBus = bus,
                    PciDevice = dev,
                    Handle = handle
                });
            }

            StatusNote = $"NVML 就绪 ({_entries.Count} 张卡)";
            AppLogger.Info(StatusNote);
        }
        catch (DllNotFoundException)
        {
            StatusNote = "未找到 nvml.dll";
            AppLogger.Warn(StatusNote);
        }
        catch (Exception ex)
        {
            StatusNote = $"NVML 异常: {ex.Message}";
            AppLogger.Error("NVML 初始化异常", ex);
        }
    }

    public List<DeviceMetrics> Sample(IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters)
    {
        EnsureInitialized(adapters);
        var results = new List<DeviceMetrics>(_entries.Count);
        var nvAdapters = adapters.Where(a => a.IsNvidia).ToList();

        foreach (var entry in _entries)
        {
            var matchedAdapter = nvAdapters.FirstOrDefault(a =>
                entry.PciBus.HasValue && a.PciBus == entry.PciBus &&
                (!entry.PciDevice.HasValue || !a.PciDevice.HasValue || a.PciDevice == entry.PciDevice))
                ?? (nvAdapters.Count == 1 ? nvAdapters[0] : null);

            if (matchedAdapter is { IsSleeping: true })
            {
                results.Add(new DeviceMetrics(
                    entry.Id,
                    entry.ShortName,
                    entry.FullName,
                    IsGpu: true,
                    TemperatureC: null,
                    PowerW: 0f,
                    ClockMHz: null,
                    LoadPercent: 0f,
                    IsSleeping: true,
                    SourceNote: "NVML (D3 休眠跳过查询)"));
                continue;
            }

            if (entry.Handle == IntPtr.Zero) continue;

            float? temp = null;
            float? power = null;
            float? clock = null;
            float? load = null;

            if (NvmlNative.DeviceGetTemperature(entry.Handle, NvmlNative.NVML_TEMPERATURE_GPU, out uint t) == NvmlNative.NVML_SUCCESS)
            {
                temp = t;
            }

            if (NvmlNative.DeviceGetPowerUsage(entry.Handle, out uint mw) == NvmlNative.NVML_SUCCESS)
            {
                power = mw / 1000f;
            }

            if (NvmlNative.DeviceGetClockInfo(entry.Handle, NvmlNative.NVML_CLOCK_GRAPHICS, out uint mhz) == NvmlNative.NVML_SUCCESS)
            {
                clock = mhz;
            }
            else if (NvmlNative.DeviceGetClockInfo(entry.Handle, NvmlNative.NVML_CLOCK_SM, out uint smMhz) == NvmlNative.NVML_SUCCESS)
            {
                clock = smMhz;
            }

            if (NvmlNative.DeviceGetUtilizationRates(entry.Handle, out var util) == NvmlNative.NVML_SUCCESS)
            {
                load = util.Gpu;
            }

            results.Add(new DeviceMetrics(
                entry.Id,
                entry.ShortName,
                entry.FullName,
                IsGpu: true,
                TemperatureC: temp,
                PowerW: power,
                ClockMHz: clock,
                LoadPercent: load,
                IsSleeping: false,
                SourceNote: "NVML"));
        }

        return results;
    }

    public void Dispose()
    {
        if (_initialized)
        {
            try { _ = NvmlNative.Shutdown(); } catch { }
            _initialized = false;
        }
    }
}
