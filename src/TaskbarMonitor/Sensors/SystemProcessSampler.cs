using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 纯 Win32 内核按需遥测采集器（仅在对应分区弹窗展开时调用，收起期间零开销）：
/// 1. 每逻辑核心实时 User/Kernel 负载（NtQuerySystemInformation SystemProcessorPerformanceInformation）；
/// 2. CPU Top 5 进程与内存专用工作集 Top 5 进程（NtQuerySystemInformation SystemProcessInformation）；
/// 3. 活跃 TCP（ESTABLISHED）连接数 Top 5 进程（iphlpapi GetExtendedTcpTable，零 ETW 抓包负载）。
/// 所有结构体偏移均按 Windows 10/11 x64（win-x64）对齐定义。
/// </summary>
internal sealed class SystemProcessSampler
{
    private const int SystemProcessInformationClass = 5;
    private const int SystemProcessorPerformanceInformationClass = 8;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint MibTcpStateEstab = 5;
    private const uint ErrorInsufficientBuffer = 122;

    private const uint ProcessQueryInformation = 0x0400;
    private const int D3dkmtQueryProcessSegmentGroup = 9;
    // x64 D3DKMT_QUERYSTATISTICS.QueryResult 偏移：Type(4) + AdapterLuid(8) + Padding(4) + hProcess(8) = 24
    private const int D3dkmtQueryResultOffset = 24;
    // WDK ntddvdeo.h: GUID_DISPLAY_DEVICE_ARRIVAL，按单张活跃卡 InstanceId 解析设备接口路径而不枚举休眠兄弟卡
    private static readonly Guid GuidDisplayDeviceArrival = new("1CA05180-A699-450A-9A0C-DE4FBE3DDD89");

    // 超过 8 秒未刷新视为基线陈旧（弹窗关闭重开场景），避免跨超长间隔算平均把瞬时尖峰抹平
    private const double MaxFreshBaselineAgeSec = 8.0;

    private readonly object _lock = new();

    private ProcessorPerfSample[]? _prevCoreSamples;
    private long _prevCoreTimestamp;
    private IReadOnlyList<CoreLoadSample> _cachedPerCoreLoads = [];

    private Dictionary<int, ProcessCpuBaseline>? _prevProcessCpu;
    private long _prevProcessTimestamp;
    private IReadOnlyList<ProcessUsageEntry> _lastTopCpuProcesses = [];

    internal readonly record struct RawProcessRecord(
        int Pid,
        string Name,
        long CreateTime,
        ulong CycleTime,
        long TotalCpuTime100Ns,
        long WorkingSetPrivateBytes,
        int ThreadCount);

    private readonly record struct ProcessCpuBaseline(
        long CreateTime,
        ulong CycleTime,
        long TotalCpuTime100Ns);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPerfSample
    {
        public long IdleTime;
        public long KernelTime;   // Windows 内核约定：KernelTime 包含 IdleTime
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
        public uint Reserved;     // 8 字节对齐填充（结构总长 48 字节）
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    // x64 SYSTEM_PROCESS_INFORMATION 关键字段偏移（单位：字节，依据 Windows 10/11 ntexapi.h）
    private const int OffNextEntryOffset = 0x00;
    private const int OffNumberOfThreads = 0x04;
    private const int OffWorkingSetPrivateSize = 0x08;
    private const int OffCycleTime = 0x18;
    private const int OffCreateTime = 0x20;
    private const int OffUserTime = 0x28;
    private const int OffKernelTime = 0x30;
    private const int OffImageNameLength = 0x38;
    private const int OffImageNameBuffer = 0x40;
    private const int OffUniqueProcessId = 0x50;
    private const int MinProcessStructSize = 0x58;

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength,
        out int returnLength);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    // WDK d3dkmthk.h: D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT_GROUP_INFORMATION
    // 注意：+8 是 Requested，+16（总偏移 40）才是进程真实驻留显存 Usage（实机核对与 PDH Local Usage 完全一致）
    [StructLayout(LayoutKind.Sequential)]
    internal struct D3dkmtProcessSegmentGroupInfo
    {
        public ulong Budget;
        public ulong Requested;
        public ulong Usage;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct D3dkmtOpenAdapterFromDeviceName
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string PDeviceName;
        public uint HAdapter;
        public Luid AdapterLuid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtCloseAdapter
    {
        public uint HAdapter;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(
        out uint pulLen,
        ref Guid interfaceClassGuid,
        string pDeviceID,
        uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(
        ref Guid interfaceClassGuid,
        string pDeviceID,
        char[] buffer,
        uint bufferLen,
        uint ulFlags);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTOpenAdapterFromDeviceName(ref D3dkmtOpenAdapterFromDeviceName pData);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTCloseAdapter(ref D3dkmtCloseAdapter pData);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryStatistics(IntPtr pData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// 兜底每核负载采样（当 PDH 不可用时启用）：
    /// 采用墙钟时间减 Idle 差分（1 - dIdle/wall），避免 Windows 11 异构核心上 Kernel/User 滴答停摆导致 1..N 核恒报 0%。
    /// </summary>
    public void UpdatePerCoreLoadsTick()
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            var curCores = QueryProcessorPerformanceRaw();
            if (curCores is not { Length: > 0 }) return;

            double coreAge = _prevCoreTimestamp > 0 ? (now - _prevCoreTimestamp) / (double)Stopwatch.Frequency : double.MaxValue;
            if (_prevCoreSamples is not null && _prevCoreSamples.Length == curCores.Length && coreAge is >= 0.05 and <= MaxFreshBaselineAgeSec)
            {
                double wall100Ns = coreAge * 10_000_000.0;
                var coreLoads = new List<CoreLoadSample>(curCores.Length);
                for (int i = 0; i < curCores.Length; i++)
                {
                    long dIdle = curCores[i].IdleTime - _prevCoreSamples[i].IdleTime;
                    long dKernel = curCores[i].KernelTime - _prevCoreSamples[i].KernelTime;
                    long dUser = curCores[i].UserTime - _prevCoreSamples[i].UserTime;

                    double activeWallPct = Math.Clamp((1.0 - dIdle / wall100Ns) * 100.0, 0.0, 100.0);
                    double activeKernelPct = Math.Clamp(Math.Max(0, dKernel - dIdle) * 100.0 / wall100Ns, 0.0, activeWallPct);
                    double userPct = Math.Clamp(activeWallPct - activeKernelPct, 0.0, 100.0);

                    // 若传统 User+Kernel 完整记账（dKernel+dUser 覆盖墙钟），优先用其精准比例
                    long dTotal = dKernel + dUser;
                    if (dTotal >= wall100Ns * 0.85 && (dUser > 0 || dKernel > dIdle))
                    {
                        userPct = Math.Clamp(dUser * 100.0 / dTotal, 0.0, 100.0);
                        activeKernelPct = Math.Clamp(Math.Max(0, dKernel - dIdle) * 100.0 / dTotal, 0.0, 100.0 - userPct);
                    }

                    coreLoads.Add(new CoreLoadSample((float)userPct, (float)activeKernelPct));
                }
                _cachedPerCoreLoads = coreLoads;
            }

            _prevCoreSamples = curCores;
            _prevCoreTimestamp = now;
        }
    }

    public IReadOnlyList<CoreLoadSample> GetCachedPerCoreLoads()
    {
        lock (_lock)
        {
            return _cachedPerCoreLoads;
        }
    }

    /// <summary>
    /// 判断 CPU 进程占用差分基线是否陈旧（仅在首次点开 CPU 分区时为 true，用于触发一次 150ms 后台静默补推）
    /// </summary>
    public bool NeedsProcessCpuBaseline()
    {
        lock (_lock)
        {
            if (_prevProcessCpu is null) return true;
            double procAge = (Stopwatch.GetTimestamp() - _prevProcessTimestamp) / (double)Stopwatch.Frequency;
            return procAge > MaxFreshBaselineAgeSec;
        }
    }

    /// <summary>
    /// 清理进程差分基线（详情面板切走或关闭时释放进程字典，但保留极轻的每核常驻基线）
    /// </summary>
    public void ResetProcessCpuBaseline()
    {
        lock (_lock)
        {
            _prevProcessCpu = null;
            _prevProcessTimestamp = 0;
            _lastTopCpuProcesses = [];
        }
    }

    /// <summary>
    /// 仅在 CPU 详情展开时按需采样 Top 5 CPU 进程与全机进程/线程总数：
    /// 优先使用硬件 CycleTime 差分并按任务管理器同源 CPU 总负载归一化，彻底规避 Windows 11 传统滴答漏算多核进程（如 ffmpeg 报 0%）的缺陷。
    /// 若距上次采样不足 50ms（如 160ms 补推与 1s 主节拍紧邻到达），复用上次排行且不前移基线，防止短暂冲刷成空载。
    /// </summary>
    public (IReadOnlyList<CoreLoadSample> PerCoreLoads, IReadOnlyList<ProcessUsageEntry> TopCpuProcesses, int ProcessCount, int ThreadCount, bool JustInitializedBaseline)
        SampleCpuDetails(float? authoritativeTotalCpuPct = null, int maxTopProcesses = 5)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            var procs = QueryAllProcessesRaw();
            int procCount = 0;
            int threadCount = 0;
            foreach (var p in procs)
            {
                if (p.Pid != 0) procCount++;
                threadCount += p.ThreadCount;
            }

            double procAge = _prevProcessTimestamp > 0 ? (now - _prevProcessTimestamp) / (double)Stopwatch.Frequency : double.MaxValue;
            if (_prevProcessCpu is not null && procAge < 0.05)
            {
                return (_cachedPerCoreLoads, _lastTopCpuProcesses, procCount, threadCount, false);
            }

            IReadOnlyList<ProcessUsageEntry> topCpu = [];
            bool justInit = false;
            if (_prevProcessCpu is not null && procAge <= MaxFreshBaselineAgeSec && procs.Count > 0)
            {
                var rawDeltas = new List<(int Pid, string Name, ulong DeltaCycles, long DeltaTime100Ns)>(procs.Count);
                ulong idleDeltaCycles = 0;

                foreach (var p in procs)
                {
                    if (!_prevProcessCpu.TryGetValue(p.Pid, out var prev)) continue;
                    if (p.Pid != 0 && prev.CreateTime != p.CreateTime) continue;

                    ulong dCyc = p.CycleTime >= prev.CycleTime ? p.CycleTime - prev.CycleTime : 0;
                    long dTime = Math.Max(0, p.TotalCpuTime100Ns - prev.TotalCpuTime100Ns);

                    if (p.Pid == 0)
                    {
                        idleDeltaCycles = dCyc;
                    }
                    else if (dCyc > 0 || dTime > 0)
                    {
                        rawDeltas.Add((p.Pid, p.Name, dCyc, dTime));
                    }
                }

                var computed = ComputeProcessCpuPercentages(
                    rawDeltas,
                    idleDeltaCycles,
                    authoritativeTotalCpuPct,
                    procAge,
                    Environment.ProcessorCount);

                topCpu = AggregateTopProcesses(
                    computed,
                    maxTopProcesses,
                    totalReference: 100.0,
                    formatter: val => string.Create(CultureInfo.InvariantCulture, $"{val:F1}%"));
                _lastTopCpuProcesses = topCpu;
            }
            else if (procs.Count > 0)
            {
                justInit = true;
                _lastTopCpuProcesses = [];
            }

            if (procs.Count > 0)
            {
                _prevProcessCpu = BuildCpuBaselineMap(procs);
                _prevProcessTimestamp = now;
            }

            return (_cachedPerCoreLoads, topCpu, procCount, threadCount, justInit);
        }
    }

    /// <summary>
    /// 纯逻辑进程 CPU 占比换算：优先按硬件 CycleTime 占比乘以权威 CPU 总占用（与任务管理器口径一致），
    /// 无 CycleTime 时自动回落传统 100ns 滴答差分；独立暴露供单元测试。
    /// </summary>
    internal static List<(int Pid, string Name, double Metric)> ComputeProcessCpuPercentages(
        IReadOnlyList<(int Pid, string Name, ulong DeltaCycles, long DeltaTime100Ns)> deltas,
        ulong idleDeltaCycles,
        float? authoritativeTotalCpuPct,
        double elapsedSeconds,
        int logicalCoreCount)
    {
        var result = new List<(int Pid, string Name, double Metric)>(deltas.Count);
        if (deltas.Count == 0) return result;

        ulong activeCyclesSum = 0;
        foreach (var d in deltas) activeCyclesSum += d.DeltaCycles;

        if (activeCyclesSum > 0)
        {
            double totalScalePct = authoritativeTotalCpuPct.HasValue
                ? Math.Clamp((double)authoritativeTotalCpuPct.Value, 0.0, 100.0)
                : (idleDeltaCycles > 0
                    ? Math.Clamp(activeCyclesSum * 100.0 / (activeCyclesSum + idleDeltaCycles), 0.0, 100.0)
                    : 100.0);

            foreach (var d in deltas)
            {
                if (d.DeltaCycles == 0) continue;
                double pct = Math.Clamp((d.DeltaCycles / (double)activeCyclesSum) * totalScalePct, 0.0, 100.0);
                if (pct >= 0.05)
                {
                    result.Add((d.Pid, d.Name, pct));
                }
            }
            return result;
        }

        double capacity100Ns = Math.Max(0.05, elapsedSeconds) * 10_000_000.0 * Math.Max(1, logicalCoreCount);
        foreach (var d in deltas)
        {
            if (d.DeltaTime100Ns <= 0) continue;
            double pct = Math.Clamp(d.DeltaTime100Ns * 100.0 / capacity100Ns, 0.0, 100.0);
            if (pct >= 0.05)
            {
                result.Add((d.Pid, d.Name, pct));
            }
        }

        return result;
    }

    /// <summary>
    /// 按专用工作集（WorkingSetPrivateSize）一次性采样内存 Top 5 进程，口径与任务管理器一致，无需差分预热
    /// </summary>
    public static IReadOnlyList<ProcessUsageEntry> SampleTopMemoryProcesses(long physicalTotalBytes, int maxTopProcesses = 5)
    {
        var procs = QueryAllProcessesRaw();
        if (procs.Count == 0) return [];

        var rawMetrics = new List<(int Pid, string Name, double Metric)>(procs.Count);
        foreach (var p in procs)
        {
            if (p.Pid == 0 || p.WorkingSetPrivateBytes <= 0) continue;
            rawMetrics.Add((p.Pid, p.Name, p.WorkingSetPrivateBytes));
        }

        double totalRef = physicalTotalBytes > 0 ? physicalTotalBytes : 1.0;
        return AggregateTopProcesses(
            rawMetrics,
            maxTopProcesses,
            totalReference: totalRef,
            formatter: val => HardwareFormatter.FormatBytesReadable((long)Math.Round(val)));
    }

    /// <summary>
    /// 采集活跃 TCP（ESTABLISHED）连接数 Top 5 进程（通过 iphlpapi 快照，零 ETW 抓包开销）
    /// </summary>
    public static IReadOnlyList<ProcessUsageEntry> SampleTopTcpProcesses(int maxTopProcesses = 5)
    {
        var pidCounts = new Dictionary<int, int>();
        AccumulateTcpConnectionsV4(pidCounts);
        AccumulateTcpConnectionsV6(pidCounts);
        if (pidCounts.Count == 0) return [];

        var pidNames = BuildPidNameMap();
        var rawMetrics = new List<(int Pid, string Name, double Metric)>(pidCounts.Count);
        int totalConnections = 0;

        foreach (var (pid, count) in pidCounts)
        {
            if (count <= 0) continue;
            totalConnections += count;
            string name = pidNames.TryGetValue(pid, out var resolved) ? resolved : $"PID {pid}";
            rawMetrics.Add((pid, name, count));
        }

        if (rawMetrics.Count == 0) return [];
        double refTotal = Math.Max(1, totalConnections);
        return AggregateTopProcesses(
            rawMetrics,
            maxTopProcesses,
            totalReference: refTotal,
            formatter: val => $"{(int)Math.Round(val)} 连接");
    }

    /// <summary>
    /// 按单张活跃物理显卡的 PnP InstanceId 解析其 GUID_DISPLAY_DEVICE_ARRIVAL 接口路径并直连 D3DKMTOpenAdapterFromDeviceName 获取 LUID：
    /// 只打开当前这一张活跃卡并立即关闭，绝不枚举触碰同机处于 D3 休眠的核显或独显，同时兼容无直连显示器的 Optimus Render-Only 独显。
    /// </summary>
    internal static Luid? TryFindAdapterLuidByDeviceInstanceId(string? pnpInstanceId)
    {
        if (string.IsNullOrWhiteSpace(pnpInstanceId)) return null;

        try
        {
            Guid classGuid = GuidDisplayDeviceArrival;
            if (CM_Get_Device_Interface_List_SizeW(out uint len, ref classGuid, pnpInstanceId, 0) != 0 || len <= 1)
            {
                return null;
            }

            char[] buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref classGuid, pnpInstanceId, buf, len, 0) != 0)
            {
                return null;
            }

            int nul = Array.IndexOf(buf, '\0');
            string deviceInterfacePath = nul > 0 ? new string(buf, 0, nul) : string.Empty;
            if (string.IsNullOrWhiteSpace(deviceInterfacePath)) return null;

            var open = new D3dkmtOpenAdapterFromDeviceName { PDeviceName = deviceInterfacePath };
            if (D3DKMTOpenAdapterFromDeviceName(ref open) != 0 || open.HAdapter == 0)
            {
                return null;
            }

            try
            {
                return open.AdapterLuid;
            }
            finally
            {
                var close = new D3dkmtCloseAdapter { HAdapter = open.HAdapter };
                _ = D3DKMTCloseAdapter(ref close);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 通过 WDDM 内核 D3DKMTQueryStatistics(PROCESS_SEGMENT_GROUP, Local) 批量读取指定 PID 列表在目标显卡上的精确驻留显存（字节）。
    /// Windows WDDM 下 NVML 进程显存统一返回 NVML_VALUE_NOT_AVAILABLE，此处走任务管理器同源接口补全精确数值。
    /// </summary>
    internal static Dictionary<int, long> QueryProcessDedicatedVramBatch(Luid adapterLuid, IEnumerable<int> pids)
    {
        var result = new Dictionary<int, long>();
        // D3DKMT_QUERYSTATISTICS x64 完整结构约 824 字节，按 2048 字节清零分配防止越界；
        // 输入参数 QueryProcessSegmentGroup 紧跟 QueryResult，清零即代表 SegmentGroup=0 (Local 专用显存), PhysicalAdapterIndex=0
        const int bufSize = 2048;
        IntPtr qBuf = Marshal.AllocHGlobal(bufSize);
        try
        {
            foreach (int pid in pids)
            {
                if (pid <= 0 || result.ContainsKey(pid)) continue;

                IntPtr hProc = OpenProcess(ProcessQueryInformation, bInheritHandle: false, unchecked((uint)pid));
                if (hProc == IntPtr.Zero) continue;

                try
                {
                    for (int k = 0; k < bufSize; k += 8) Marshal.WriteInt64(qBuf, k, 0);
                    Marshal.WriteInt32(qBuf, 0, D3dkmtQueryProcessSegmentGroup);
                    Marshal.WriteInt32(qBuf, 4, unchecked((int)adapterLuid.LowPart));
                    Marshal.WriteInt32(qBuf, 8, adapterLuid.HighPart);
                    Marshal.WriteIntPtr(qBuf, 16, hProc);

                    if (D3DKMTQueryStatistics(qBuf) == 0)
                    {
                        var segInfo = Marshal.PtrToStructure<D3dkmtProcessSegmentGroupInfo>(IntPtr.Add(qBuf, D3dkmtQueryResultOffset));
                        ulong usage = segInfo.Usage;
                        if (usage > 0)
                        {
                            result[pid] = usage > long.MaxValue ? long.MaxValue : (long)usage;
                        }
                    }
                }
                finally
                {
                    _ = CloseHandle(hProc);
                }
            }
        }
        catch
        {
            // 忽略单次查询异常
        }
        finally
        {
            Marshal.FreeHGlobal(qBuf);
        }

        return result;
    }

    /// <summary>
    /// 一次性通过内核进程快照构建 PID 到展示名称的映射（避免对每个进程单独 OpenProcess 触发权限拒绝）
    /// </summary>
    public static Dictionary<int, string> BuildPidNameMap()
    {
        var procs = QueryAllProcessesRaw();
        var map = new Dictionary<int, string>(procs.Count);
        foreach (var p in procs)
        {
            map[p.Pid] = p.Name;
        }
        return map;
    }

    /// <summary>
    /// 纯逻辑聚合函数：按规范化进程名合并多实例应用（如浏览器多标签进程）、降序排序并输出 Top N，便于单元测试
    /// </summary>
    internal static IReadOnlyList<ProcessUsageEntry> AggregateTopProcesses(
        IEnumerable<(int Pid, string Name, double Metric)> entries,
        int maxCount,
        double totalReference,
        Func<double, string> formatter)
    {
        var grouped = new Dictionary<string, (int PrimaryPid, string DisplayName, double Sum, double PeakSingle, int Count)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var (pid, rawName, metric) in entries)
        {
            if (metric <= 0) continue;
            string displayName = HardwareFormatter.NormalizeProcessDisplayName(rawName);
            if (grouped.TryGetValue(displayName, out var existing))
            {
                bool isNewPeak = metric > existing.PeakSingle;
                grouped[displayName] = (
                    PrimaryPid: isNewPeak ? pid : existing.PrimaryPid,
                    DisplayName: existing.DisplayName,
                    Sum: existing.Sum + metric,
                    PeakSingle: isNewPeak ? metric : existing.PeakSingle,
                    Count: existing.Count + 1);
            }
            else
            {
                grouped[displayName] = (pid, displayName, metric, metric, 1);
            }
        }

        if (grouped.Count == 0) return [];

        double denom = totalReference > 0 ? totalReference : 1.0;
        return grouped.Values
            .OrderByDescending(x => x.Sum)
            .Take(maxCount)
            .Select(x => new ProcessUsageEntry(
                Pid: x.PrimaryPid,
                Name: x.DisplayName,
                MetricValue: x.Sum,
                FormattedValue: formatter(x.Sum),
                SharePercent: Math.Clamp(x.Sum * 100.0 / denom, 0.0, 100.0),
                InstanceCount: x.Count))
            .ToList();
    }

    private static Dictionary<int, ProcessCpuBaseline> BuildCpuBaselineMap(List<RawProcessRecord> procs)
    {
        var map = new Dictionary<int, ProcessCpuBaseline>(procs.Count);
        foreach (var p in procs)
        {
            map[p.Pid] = new ProcessCpuBaseline(p.CreateTime, p.CycleTime, p.TotalCpuTime100Ns);
        }
        return map;
    }

    private static ProcessorPerfSample[]? QueryProcessorPerformanceRaw()
    {
        int structSize = Marshal.SizeOf<ProcessorPerfSample>();
        int countEstimate = Math.Max(Environment.ProcessorCount, 64);
        int bufferSize = countEstimate * structSize;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            int status = NtQuerySystemInformation(SystemProcessorPerformanceInformationClass, buffer, bufferSize, out int retLen);
            if (status == StatusInfoLengthMismatch && retLen > bufferSize && retLen <= 4 * 1024 * 1024)
            {
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                bufferSize = retLen;
                buffer = Marshal.AllocHGlobal(bufferSize);
                status = NtQuerySystemInformation(SystemProcessorPerformanceInformationClass, buffer, bufferSize, out retLen);
            }

            if (status != 0 || retLen < structSize) return null;

            int validBytes = Math.Min(retLen, bufferSize);
            int actualCount = validBytes / structSize;
            var result = new ProcessorPerfSample[actualCount];
            for (int i = 0; i < actualCount; i++)
            {
                result[i] = Marshal.PtrToStructure<ProcessorPerfSample>(IntPtr.Add(buffer, i * structSize));
            }
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static List<RawProcessRecord> QueryAllProcessesRaw()
    {
        const int maxBufferBytes = 64 * 1024 * 1024;
        int bufferSize = 512 * 1024;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                buffer = Marshal.AllocHGlobal(bufferSize);
                int status = NtQuerySystemInformation(SystemProcessInformationClass, buffer, bufferSize, out int retLen);
                if (status == 0)
                {
                    int validBytes = Math.Clamp(retLen, 0, bufferSize);
                    return ParseProcessInformationBuffer(buffer, validBytes);
                }

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;

                if (status != StatusInfoLengthMismatch)
                {
                    return [];
                }

                long nextSize = Math.Max((long)retLen + 65536L, (long)bufferSize * 2L);
                if (nextSize <= 0 || nextSize > maxBufferBytes)
                {
                    return [];
                }
                bufferSize = (int)nextSize;
            }
            return [];
        }
        catch
        {
            return [];
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static List<RawProcessRecord> ParseProcessInformationBuffer(IntPtr buffer, int totalBytes)
    {
        var list = new List<RawProcessRecord>(256);
        long bufStart = buffer.ToInt64();
        long bufEnd = bufStart + totalBytes;
        long offset = 0;

        while (offset >= 0 && offset + MinProcessStructSize <= totalBytes)
        {
            IntPtr entry = new(bufStart + offset);
            int nextOffset = Marshal.ReadInt32(entry, OffNextEntryOffset);
            int threadCount = Marshal.ReadInt32(entry, OffNumberOfThreads);
            long wsPrivate = Marshal.ReadInt64(entry, OffWorkingSetPrivateSize);
            ulong cycleTime = unchecked((ulong)Marshal.ReadInt64(entry, OffCycleTime));
            long createTime = Marshal.ReadInt64(entry, OffCreateTime);
            long userTime = Marshal.ReadInt64(entry, OffUserTime);
            long kernelTime = Marshal.ReadInt64(entry, OffKernelTime);
            int pid = unchecked((int)Marshal.ReadIntPtr(entry, OffUniqueProcessId).ToInt64());

            ushort nameByteLen = unchecked((ushort)Marshal.ReadInt16(entry, OffImageNameLength));
            IntPtr namePtr = Marshal.ReadIntPtr(entry, OffImageNameBuffer);
            string name;
            long nameAddr = namePtr.ToInt64();
            if (nameByteLen > 0 && namePtr != IntPtr.Zero && nameAddr >= bufStart && nameAddr + nameByteLen <= bufEnd)
            {
                name = Marshal.PtrToStringUni(namePtr, nameByteLen / 2);
            }
            else
            {
                name = pid == 0 ? "System Idle Process" : "System";
            }

            list.Add(new RawProcessRecord(
                Pid: pid,
                Name: name,
                CreateTime: createTime,
                CycleTime: cycleTime,
                TotalCpuTime100Ns: userTime + kernelTime,
                WorkingSetPrivateBytes: wsPrivate,
                ThreadCount: threadCount));

            if (nextOffset <= 0 || nextOffset > totalBytes - offset) break;
            offset += nextOffset;
        }

        return list;
    }

    private static void AccumulateTcpConnectionsV4(Dictionary<int, int> pidCounts)
    {
        int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
        AccumulateTcpConnectionsCore(AfInet, rowSize, pidCounts, static (rowPtr, counts) =>
        {
            var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
            if (row.State == MibTcpStateEstab && row.OwningPid != 0)
            {
                int pid = unchecked((int)row.OwningPid);
                counts[pid] = counts.TryGetValue(pid, out int c) ? c + 1 : 1;
            }
        });
    }

    private static void AccumulateTcpConnectionsV6(Dictionary<int, int> pidCounts)
    {
        // MIB_TCP6ROW_OWNER_PID 固定 56 字节：LocalAddr[16]+ScopeId(4)+Port(4)+RemoteAddr[16]+ScopeId(4)+Port(4)+State(4@48)+OwningPid(4@52)
        const int tcp6RowSize = 56;
        const int offState = 48;
        const int offOwningPid = 52;

        AccumulateTcpConnectionsCore(AfInet6, tcp6RowSize, pidCounts, static (rowPtr, counts) =>
        {
            uint state = unchecked((uint)Marshal.ReadInt32(rowPtr, offState));
            uint owningPid = unchecked((uint)Marshal.ReadInt32(rowPtr, offOwningPid));
            if (state == MibTcpStateEstab && owningPid != 0)
            {
                int pid = unchecked((int)owningPid);
                counts[pid] = counts.TryGetValue(pid, out int c) ? c + 1 : 1;
            }
        });
    }

    private static void AccumulateTcpConnectionsCore(
        int addressFamily,
        int rowSize,
        Dictionary<int, int> pidCounts,
        Action<IntPtr, Dictionary<int, int>> processRow)
    {
        const int maxTableBytes = 16 * 1024 * 1024;
        int size = 0;
        uint rc = GetExtendedTcpTable(IntPtr.Zero, ref size, bOrder: false, addressFamily, TcpTableOwnerPidConnections, 0);
        if (rc != ErrorInsufficientBuffer || size <= 4 || size > maxTableBytes) return;

        // 活跃网络下载期间 TCP 表持续增长，预留 4KB 余量并支持最多 4 次重试，防止 TOCTOU 返回 122 静默丢弃整张表
        int allocatedSize = Math.Min(maxTableBytes, size + 4096);
        IntPtr buffer = IntPtr.Zero;
        try
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                buffer = Marshal.AllocHGlobal(allocatedSize);
                int querySize = allocatedSize;
                rc = GetExtendedTcpTable(buffer, ref querySize, bOrder: false, addressFamily, TcpTableOwnerPidConnections, 0);
                if (rc == 0)
                {
                    int numEntries = Marshal.ReadInt32(buffer);
                    if (numEntries <= 0 || 4L + (long)numEntries * rowSize > allocatedSize) return;

                    IntPtr rowPtr = IntPtr.Add(buffer, 4);
                    for (int i = 0; i < numEntries; i++)
                    {
                        processRow(rowPtr, pidCounts);
                        rowPtr = IntPtr.Add(rowPtr, rowSize);
                    }
                    return;
                }

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;

                if (rc != ErrorInsufficientBuffer) return;

                long nextAlloc = Math.Max((long)querySize + 4096L, (long)allocatedSize * 2L);
                if (nextAlloc <= 4 || nextAlloc > maxTableBytes) return;
                allocatedSize = (int)nextAlloc;
            }
        }
        catch
        {
            // 忽略单次网络表枚举异常
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
