using System.Text;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// NVIDIA 独显采集器：每次采样前先通过 Windows 设备电源状态检查是否处于 D3 休眠，
/// 若休眠则跳过 NVML 调用，避免唤醒笔记本 Optimus 独显（如 125H + RTX 4050）。
/// 扩展详情（显存、功耗上限、风扇、编解码引擎）仅在详情面板展开时按需读取。
/// </summary>
public sealed class NvidiaGpuProvider : IDisposable
{
    private const long InitRetryCooldownMs = 15_000;
    private const long HotplugReinitCooldownMs = 10_000;
    private const int MaxConsecutiveAllFailTicks = 3;

    private readonly List<GpuEntry> _entries = [];
    private bool _initialized;
    private long _lastInitFailureTickMs;
    private long _lastHotplugReinitTickMs;
    private string _lastInitializedTopologySig = string.Empty;
    private int _consecutiveAllFailTicks;
    private string? _lastLoggedFailure;

    private sealed class GpuEntry
    {
        public required string Id { get; init; }
        public string? InstanceId { get; init; }
        public required string FullName { get; init; }
        public required string ShortName { get; init; }
        public uint? PciBus { get; init; }
        public uint? PciDevice { get; init; }
        public IntPtr Handle { get; init; }
        public SystemProcessSampler.Luid? CachedD3dLuid { get; set; }
        public long NextD3dLuidRetryTickMs { get; set; }
    }

    public string StatusNote { get; private set; } = "未初始化";

    public void EnsureInitialized(IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters)
    {
        if (_initialized) return;

        var nvAdapters = adapters.Where(a => a.IsNvidia).ToList();
        if (nvAdapters.Count == 0)
        {
            StatusNote = "未检测到 NVIDIA 物理显卡";
            return;
        }

        if (nvAdapters.All(a => a.IsSleeping))
        {
            if (_entries.Count == 0)
            {
                foreach (var a in nvAdapters)
                {
                    _entries.Add(new GpuEntry
                    {
                        Id = $"nv:{a.InstanceId}",
                        InstanceId = a.InstanceId,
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

        if (_lastInitFailureTickMs != 0 && Environment.TickCount64 - _lastInitFailureTickMs < InitRetryCooldownMs)
        {
            return;
        }

        try
        {
            int rc = NvmlNative.Init();
            if (rc != NvmlNative.NVML_SUCCESS)
            {
                RecordInitFailure($"NVML 初始化失败 (rc={rc})");
                return;
            }

            if (NvmlNative.DeviceGetCount(out uint count) != NvmlNative.NVML_SUCCESS || count == 0)
            {
                // 驱动重置期间可能短暂返回 0，释放后进入冷却重探，不永久锁死为空列表
                try { _ = NvmlNative.Shutdown(); } catch { }
                RecordInitFailure("NVML 暂未枚举到显卡，将在冷却后重试");
                return;
            }

            var newEntries = new List<GpuEntry>((int)count);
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

                uint? domain = null;
                uint? bus = null;
                uint? dev = null;
                if (NvmlNative.DeviceGetPciInfo(handle, out var pci) == NvmlNative.NVML_SUCCESS)
                {
                    domain = pci.Domain;
                    bus = pci.Bus;
                    dev = pci.Device;
                }

                // 与 D3 休眠态共用同一套 PnP InstanceId 标识，防止显卡唤醒后 ID 漂移导致用户隐藏配置失效
                var matchedAdapter = MatchNvidiaAdapter(nvAdapters, bus, dev);
                string id = BuildStableGpuId(matchedAdapter, domain, bus, dev, i);

                newEntries.Add(new GpuEntry
                {
                    Id = id,
                    InstanceId = matchedAdapter?.InstanceId,
                    FullName = fullName,
                    ShortName = HardwareFormatter.ShortenGpuName(fullName),
                    PciBus = bus ?? matchedAdapter?.PciBus,
                    PciDevice = dev ?? matchedAdapter?.PciDevice,
                    Handle = handle
                });
            }

            // 驱动 TDR 恢复瞬间可能出现 count>0 但全部 DeviceGetHandleByIndex 失败，绝不置 _initialized=true 永久锁死为空
            if (newEntries.Count == 0)
            {
                try { _ = NvmlNative.Shutdown(); } catch { }
                RecordInitFailure("NVML 未获取到有效显卡句柄，将在冷却后重试");
                return;
            }

            _entries.Clear();
            _entries.AddRange(newEntries);
            _initialized = true;
            _lastInitFailureTickMs = 0;
            _lastInitializedTopologySig = BuildNvidiaTopologySignature(nvAdapters);
            _consecutiveAllFailTicks = 0;
            _lastLoggedFailure = null;

            StatusNote = $"NVML 就绪 ({_entries.Count} 张卡)";
            AppLogger.Info(StatusNote);
        }
        catch (DllNotFoundException)
        {
            RecordInitFailure("未找到 nvml.dll");
        }
        catch (Exception ex)
        {
            RecordInitFailure($"NVML 异常: {ex.Message}", ex);
        }
    }

    private void RecordInitFailure(string message, Exception? ex = null)
    {
        _lastInitFailureTickMs = Environment.TickCount64;
        StatusNote = message;
        if (!string.Equals(_lastLoggedFailure, message, StringComparison.Ordinal))
        {
            _lastLoggedFailure = message;
            if (ex is not null) AppLogger.Error(message, ex);
            else AppLogger.Warn(message);
        }
    }

    /// <summary>
    /// 判断 NVML 返回码是否属于不可自动恢复的句柄失效状态（驱动 TDR 重置、系统休眠唤醒或掉卡）
    /// </summary>
    internal static bool IsFatalNvmlReturnCode(int rc) =>
        rc is NvmlNative.NVML_ERROR_UNINITIALIZED
           or NvmlNative.NVML_ERROR_GPU_IS_LOST
           or NvmlNative.NVML_ERROR_RESET_REQUIRED;

    /// <summary>
    /// 驱动重置或句柄失效后主动释放旧 NVML 上下文并清空缓存 LUID/句柄，待冷却后重新初始化自愈
    /// </summary>
    private void ResetNvmlForReinit(string reason)
    {
        if (_initialized)
        {
            try { _ = NvmlNative.Shutdown(); } catch { }
            _initialized = false;
        }
        _entries.Clear();
        _consecutiveAllFailTicks = 0;
        RecordInitFailure(reason);
    }

    internal static DevicePowerMonitor.DisplayAdapterPowerInfo? MatchNvidiaAdapter(
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> nvAdapters,
        uint? pciBus,
        uint? pciDevice)
    {
        if (pciBus.HasValue)
        {
            var byPci = nvAdapters.FirstOrDefault(a =>
                a.PciBus == pciBus &&
                (!pciDevice.HasValue || !a.PciDevice.HasValue || a.PciDevice == pciDevice));
            if (byPci is not null) return byPci;

            // 若仅存在一张 N 卡且 cfgmgr32 未能读取其 BusNumber，允许单卡兜底避免产生重复槽位
            return nvAdapters.Count == 1 && !nvAdapters[0].PciBus.HasValue ? nvAdapters[0] : null;
        }

        // 仅当未拿到 PCI 总线号时才允许单卡兜底，防止拔出外接显卡后错误借用休眠主卡状态生成幽灵槽位
        return nvAdapters.Count == 1 ? nvAdapters[0] : null;
    }

    private static string BuildNvidiaTopologySignature(List<DevicePowerMonitor.DisplayAdapterPowerInfo> nvAdapters)
    {
        if (nvAdapters.Count == 0) return string.Empty;
        return string.Join('|', nvAdapters
            .OrderBy(a => a.InstanceId, StringComparer.OrdinalIgnoreCase)
            .Select(a => $"{a.InstanceId}:{(a.IsSleeping ? 'S' : 'A')}"));
    }

    internal static string BuildStableGpuId(
        DevicePowerMonitor.DisplayAdapterPowerInfo? matchedAdapter,
        uint? pciDomain,
        uint? pciBus,
        uint? pciDevice,
        uint fallbackIndex)
    {
        if (matchedAdapter is not null)
        {
            return $"nv:{matchedAdapter.InstanceId}";
        }

        if (pciDomain.HasValue && pciBus.HasValue && pciDevice.HasValue)
        {
            return $"nv:pci:{pciDomain.Value:X4}:{pciBus.Value:X2}:{pciDevice.Value:X2}";
        }

        return $"nv:index:{fallbackIndex}";
    }

    public List<DeviceMetrics> Sample(
        IReadOnlyList<DevicePowerMonitor.DisplayAdapterPowerInfo> adapters,
        bool includeDetails = false,
        string? targetDeviceId = null)
    {
        var nvAdapters = adapters.Where(a => a.IsNvidia).ToList();

        // 仅在 cfgmgr32 在位拓扑相对上次成功初始化发生真实变化且冷却已过时触发重枚举，
        // 独立维护 _lastHotplugReinitTickMs（不被 EnsureInitialized 清零），彻底杜绝双 API 差异导致 1Hz 无限重启 NVML
        if (_initialized)
        {
            string currentTopo = BuildNvidiaTopologySignature(nvAdapters);
            if (!string.Equals(currentTopo, _lastInitializedTopologySig, StringComparison.Ordinal))
            {
                long now = Environment.TickCount64;
                if (_lastHotplugReinitTickMs == 0 || now - _lastHotplugReinitTickMs >= HotplugReinitCooldownMs)
                {
                    bool hasNewAwakeCard = nvAdapters.Any(a => !a.IsSleeping && _entries.All(e =>
                        !string.Equals(e.InstanceId, a.InstanceId, StringComparison.OrdinalIgnoreCase)));
                    bool hasUnpluggedCard = _entries.Any(e => !string.IsNullOrEmpty(e.InstanceId) && nvAdapters.All(a =>
                        !string.Equals(a.InstanceId, e.InstanceId, StringComparison.OrdinalIgnoreCase)));

                    if (hasNewAwakeCard || hasUnpluggedCard)
                    {
                        _lastHotplugReinitTickMs = now;
                        ResetNvmlForReinit("检测到 NVIDIA 显卡热插拔变更，正在重新枚举 NVML 设备");
                        _lastInitFailureTickMs = 0; // 允许立即重初始化一次，后续受 _lastHotplugReinitTickMs 10 秒冷却保护
                    }
                    else
                    {
                        _lastInitializedTopologySig = currentTopo;
                    }
                }
            }
        }

        EnsureInitialized(adapters);
        var results = new List<DeviceMetrics>(Math.Max(_entries.Count, adapters.Count));
        var emittedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sawAwakeGpu = false;
        bool anyCoreMetricSucceeded = false;
        int? fatalRc = null;

        foreach (var entry in _entries)
        {
            var matchedAdapter = MatchNvidiaAdapter(nvAdapters, entry.PciBus, entry.PciDevice);

            if (matchedAdapter is { IsSleeping: true })
            {
                emittedIds.Add(entry.Id);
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
            sawAwakeGpu = true;

            float? temp = null;
            float? power = null;
            float? clock = null;
            float? load = null;

            int rcTemp = NvmlNative.DeviceGetTemperature(entry.Handle, NvmlNative.NVML_TEMPERATURE_GPU, out uint t);
            if (rcTemp == NvmlNative.NVML_SUCCESS)
            {
                temp = t;
                anyCoreMetricSucceeded = true;
            }
            else if (IsFatalNvmlReturnCode(rcTemp))
            {
                fatalRc ??= rcTemp;
            }

            int rcPower = NvmlNative.DeviceGetPowerUsage(entry.Handle, out uint mw);
            if (rcPower == NvmlNative.NVML_SUCCESS)
            {
                power = mw / 1000f;
                anyCoreMetricSucceeded = true;
            }
            else if (IsFatalNvmlReturnCode(rcPower))
            {
                fatalRc ??= rcPower;
            }

            int rcClock = NvmlNative.DeviceGetClockInfo(entry.Handle, NvmlNative.NVML_CLOCK_GRAPHICS, out uint mhz);
            if (rcClock == NvmlNative.NVML_SUCCESS)
            {
                clock = mhz;
                anyCoreMetricSucceeded = true;
            }
            else
            {
                if (IsFatalNvmlReturnCode(rcClock)) fatalRc ??= rcClock;
                int rcSm = NvmlNative.DeviceGetClockInfo(entry.Handle, NvmlNative.NVML_CLOCK_SM, out uint smMhz);
                if (rcSm == NvmlNative.NVML_SUCCESS)
                {
                    clock = smMhz;
                    anyCoreMetricSucceeded = true;
                }
                else if (IsFatalNvmlReturnCode(rcSm))
                {
                    fatalRc ??= rcSm;
                }
            }

            int rcUtil = NvmlNative.DeviceGetUtilizationRates(entry.Handle, out var util);
            if (rcUtil == NvmlNative.NVML_SUCCESS)
            {
                load = util.Gpu;
                anyCoreMetricSucceeded = true;
            }
            else if (IsFatalNvmlReturnCode(rcUtil))
            {
                fatalRc ??= rcUtil;
            }

            bool needThisGpuDetail = includeDetails && !fatalRc.HasValue &&
                (string.IsNullOrEmpty(targetDeviceId) || string.Equals(targetDeviceId, entry.Id, StringComparison.OrdinalIgnoreCase));
            GpuDetailInfo? detail = needThisGpuDetail ? SampleDetail(entry) : null;

            emittedIds.Add(entry.Id);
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
                SourceNote: "NVML",
                GpuDetail: detail));
        }

        if (fatalRc.HasValue)
        {
            ResetNvmlForReinit($"NVML 句柄失效 (rc={fatalRc.Value})，已重置并等待重连");
        }
        else if (sawAwakeGpu)
        {
            if (anyCoreMetricSucceeded)
            {
                _consecutiveAllFailTicks = 0;
            }
            else if (++_consecutiveAllFailTicks >= MaxConsecutiveAllFailTicks)
            {
                ResetNvmlForReinit($"NVML 连续 {MaxConsecutiveAllFailTicks} 次采集全部失败，已重置句柄等待自愈");
            }
        }

        // 兜底稳定槽位：当物理 N 卡处于 D3->D0 唤醒瞬态或驱动 TDR 15 秒重连冷却期时，
        // 仍按同一稳定 ID 输出降级占位，确保任务栏总宽不骤缩且已打开的 GPU 详情窗不被强行关闭
        foreach (var adapter in nvAdapters)
        {
            string stableId = $"nv:{adapter.InstanceId}";
            if (emittedIds.Contains(stableId)) continue;

            if (adapter.IsSleeping)
            {
                results.Add(new DeviceMetrics(
                    stableId,
                    HardwareFormatter.ShortenGpuName(adapter.FriendlyName),
                    adapter.FriendlyName,
                    IsGpu: true,
                    TemperatureC: null,
                    PowerW: 0f,
                    ClockMHz: null,
                    LoadPercent: 0f,
                    IsSleeping: true,
                    SourceNote: "NVML (D3 休眠跳过查询)"));
            }
            else
            {
                results.Add(new DeviceMetrics(
                    stableId,
                    HardwareFormatter.ShortenGpuName(adapter.FriendlyName),
                    adapter.FriendlyName,
                    IsGpu: true,
                    TemperatureC: null,
                    PowerW: null,
                    ClockMHz: null,
                    LoadPercent: null,
                    IsSleeping: false,
                    SourceNote: StatusNote));
            }
        }

        return results;
    }

    private static GpuDetailInfo SampleDetail(GpuEntry entry)
    {
        IntPtr handle = entry.Handle;
        long? vramUsed = null;
        long? vramTotal = null;
        if (NvmlNative.DeviceGetMemoryInfo(handle, out var mem) == NvmlNative.NVML_SUCCESS)
        {
            vramUsed = (long)mem.Used;
            vramTotal = (long)mem.Total;
        }

        float? memClock = null;
        if (NvmlNative.DeviceGetClockInfo(handle, NvmlNative.NVML_CLOCK_MEM, out uint mClk) == NvmlNative.NVML_SUCCESS)
        {
            memClock = mClk;
        }

        float? powerLimit = null;
        if (NvmlNative.DeviceGetPowerManagementLimit(handle, out uint limMw) == NvmlNative.NVML_SUCCESS)
        {
            powerLimit = limMw / 1000f;
        }

        int? fan = null;
        if (NvmlNative.DeviceGetFanSpeed(handle, out uint fanPct) == NvmlNative.NVML_SUCCESS)
        {
            fan = (int)fanPct;
        }

        float? enc = null;
        if (NvmlNative.DeviceGetEncoderUtilization(handle, out uint encPct, out _) == NvmlNative.NVML_SUCCESS)
        {
            enc = encPct;
        }

        float? dec = null;
        if (NvmlNative.DeviceGetDecoderUtilization(handle, out uint decPct, out _) == NvmlNative.NVML_SUCCESS)
        {
            dec = decPct;
        }

        var topProcesses = SampleTopGpuProcesses(entry, vramTotal ?? 0);

        return new GpuDetailInfo(
            VramUsedBytes: vramUsed,
            VramTotalBytes: vramTotal,
            MemoryClockMHz: memClock,
            PowerLimitW: powerLimit,
            FanSpeedPercent: fan,
            VideoEncodePercent: enc,
            VideoDecodePercent: dec,
            D3d3dPercent: null,
            D3dVideoProcessPercent: null,
            TopProcesses: topProcesses);
    }

    private static IReadOnlyList<ProcessUsageEntry> SampleTopGpuProcesses(GpuEntry entry, long vramTotalBytes)
    {
        var pidMem = new Dictionary<int, long>();
        var unknownMemPids = new HashSet<int>();
        CollectNvmlProcesses(entry.Handle, isCompute: false, pidMem, unknownMemPids);
        CollectNvmlProcesses(entry.Handle, isCompute: true, pidMem, unknownMemPids);

        // Windows WDDM 下 NVML 返回的活动进程列表显存字段通常为 NVML_VALUE_NOT_AVAILABLE，
        // 仅按当前活跃卡 InstanceId 换取 LUID 并对 NVML 活动 PID 调用 D3DKMTQueryStatistics(Local) 补全精确驻留显存（零唤醒兄弟卡）
        if (unknownMemPids.Count > 0)
        {
            if (!entry.CachedD3dLuid.HasValue && Environment.TickCount64 >= entry.NextD3dLuidRetryTickMs)
            {
                entry.CachedD3dLuid = SystemProcessSampler.TryFindAdapterLuidByDeviceInstanceId(entry.InstanceId);
                if (!entry.CachedD3dLuid.HasValue)
                {
                    entry.NextD3dLuidRetryTickMs = Environment.TickCount64 + InitRetryCooldownMs;
                }
            }

            if (entry.CachedD3dLuid.HasValue)
            {
                var d3dMem = SystemProcessSampler.QueryProcessDedicatedVramBatch(entry.CachedD3dLuid.Value, unknownMemPids);
                foreach (var (pid, bytes) in d3dMem)
                {
                    if (!pidMem.TryGetValue(pid, out long prev) || bytes > prev)
                    {
                        pidMem[pid] = bytes;
                    }
                }
            }
        }

        if (pidMem.Count == 0) return [];

        var pidNames = SystemProcessSampler.BuildPidNameMap();
        var raw = new List<(int Pid, string Name, double Metric)>(pidMem.Count);
        foreach (var (pid, memBytes) in pidMem)
        {
            if (memBytes <= 0) continue;
            string name = pidNames.TryGetValue(pid, out var resolved) ? resolved : $"PID {pid}";
            raw.Add((pid, name, memBytes));
        }

        if (raw.Count == 0) return [];
        double totalRef = vramTotalBytes > 0 ? vramTotalBytes : raw.Sum(x => x.Metric);
        return SystemProcessSampler.AggregateTopProcesses(
            raw,
            maxCount: 5,
            totalReference: totalRef,
            formatter: val => HardwareFormatter.FormatBytesReadable((long)Math.Round(val)));
    }

    private static void CollectNvmlProcesses(
        IntPtr handle,
        bool isCompute,
        Dictionary<int, long> pidMem,
        HashSet<int> unknownMemPids)
    {
        try
        {
            uint count = 64;
            var infos = new NvmlNative.NvmlProcessInfoV2[count];
            int rc = isCompute
                ? NvmlNative.DeviceGetComputeRunningProcesses(handle, ref count, infos)
                : NvmlNative.DeviceGetGraphicsRunningProcesses(handle, ref count, infos);

            if (rc == NvmlNative.NVML_ERROR_INSUFFICIENT_SIZE && count > 0)
            {
                infos = new NvmlNative.NvmlProcessInfoV2[count];
                rc = isCompute
                    ? NvmlNative.DeviceGetComputeRunningProcesses(handle, ref count, infos)
                    : NvmlNative.DeviceGetGraphicsRunningProcesses(handle, ref count, infos);
            }

            if (rc != NvmlNative.NVML_SUCCESS || count == 0) return;

            int validCount = (int)Math.Min(count, (uint)infos.Length);
            for (int i = 0; i < validCount; i++)
            {
                int pid = unchecked((int)infos[i].Pid);
                ulong rawMem = infos[i].UsedGpuMemory;
                if (pid <= 0) continue;

                if (rawMem == NvmlNative.NVML_VALUE_NOT_AVAILABLE || rawMem == 0)
                {
                    unknownMemPids.Add(pid);
                    continue;
                }

                long memBytes = rawMem > long.MaxValue ? long.MaxValue : (long)rawMem;
                if (!pidMem.TryGetValue(pid, out long prev) || memBytes > prev)
                {
                    pidMem[pid] = memBytes;
                }
            }
        }
        catch
        {
            // 部分老驱动或受限环境可能不支持 _v2 枚举，优雅降级为空列表
        }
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
