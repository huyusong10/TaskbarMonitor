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
    private const uint KmtQaiTypeAdapterAddress = 6;
    private const int D3dkmtQueryProcessSegmentGroup = 9;

    // 超过 8 秒未刷新视为基线陈旧（弹窗关闭重开场景），避免跨超长间隔算平均把瞬时尖峰抹平
    private const double MaxFreshBaselineAgeSec = 8.0;

    private readonly object _lock = new();

    private ProcessorPerfSample[]? _prevCoreSamples;
    private long _prevCoreTimestamp;

    private Dictionary<int, ProcessCpuBaseline>? _prevProcessCpu;
    private long _prevProcessTimestamp;

    internal readonly record struct RawProcessRecord(
        int Pid,
        string Name,
        long CreateTime,
        long TotalCpuTime100Ns,
        long WorkingSetPrivateBytes,
        int ThreadCount);

    private readonly record struct ProcessCpuBaseline(
        long CreateTime,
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

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtAdapterInfo
    {
        public uint HAdapter;
        public Luid AdapterLuid;
        public uint NumOfSources;
        public int PresentMoveRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtEnumAdapters
    {
        public uint NumAdapters;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public D3dkmtAdapterInfo[] Adapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtQueryAdapterInfo
    {
        public uint HAdapter;
        public uint Type;
        public IntPtr PrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3dkmtAdapterAddress
    {
        public uint BusNumber;
        public uint DeviceNumber;
        public uint FunctionNumber;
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

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTEnumAdapters(ref D3dkmtEnumAdapters pData);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTQueryAdapterInfo(ref D3dkmtQueryAdapterInfo pData);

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
    /// 判断 CPU 每核与进程差分基线是否新鲜；若弹窗刚打开需先采基线再延迟 ~150ms 出首帧精确数据
    /// </summary>
    public bool NeedsCpuDeltaWarmup()
    {
        lock (_lock)
        {
            if (_prevCoreSamples is null || _prevProcessCpu is null) return true;
            double coreAge = (Stopwatch.GetTimestamp() - _prevCoreTimestamp) / (double)Stopwatch.Frequency;
            double procAge = (Stopwatch.GetTimestamp() - _prevProcessTimestamp) / (double)Stopwatch.Frequency;
            return coreAge > MaxFreshBaselineAgeSec || procAge > MaxFreshBaselineAgeSec;
        }
    }

    /// <summary>
    /// 仅记录一次初始基线（不阻塞调用方），配合调用方短暂异步延迟后采样即可立即得到精确首帧
    /// </summary>
    public void CaptureCpuBaseline()
    {
        lock (_lock)
        {
            var cores = QueryProcessorPerformanceRaw();
            if (cores is { Length: > 0 })
            {
                _prevCoreSamples = cores;
                _prevCoreTimestamp = Stopwatch.GetTimestamp();
            }

            var procs = QueryAllProcessesRaw();
            if (procs.Count > 0)
            {
                _prevProcessCpu = BuildCpuBaselineMap(procs);
                _prevProcessTimestamp = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// 清理差分基线（详情面板切走或关闭时释放，避免持留过期进程字典）
    /// </summary>
    public void ResetCpuBaseline()
    {
        lock (_lock)
        {
            _prevCoreSamples = null;
            _prevProcessCpu = null;
            _prevCoreTimestamp = 0;
            _prevProcessTimestamp = 0;
        }
    }

    /// <summary>
    /// 一次采样同时产出每逻辑核负载、Top 5 CPU 进程以及进程/线程总数（仅在 CPU 详情展开时调用）
    /// </summary>
    public (IReadOnlyList<CoreLoadSample> PerCoreLoads, IReadOnlyList<ProcessUsageEntry> TopCpuProcesses, int ProcessCount, int ThreadCount)
        SampleCpuDetails(int maxTopProcesses = 5)
    {
        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            var curCores = QueryProcessorPerformanceRaw();
            List<CoreLoadSample> coreLoads = [];

            if (curCores is { Length: > 0 })
            {
                double coreAge = _prevCoreTimestamp > 0 ? (now - _prevCoreTimestamp) / (double)Stopwatch.Frequency : double.MaxValue;
                if (_prevCoreSamples is not null && _prevCoreSamples.Length == curCores.Length && coreAge is >= 0.05 and <= MaxFreshBaselineAgeSec)
                {
                    coreLoads = new List<CoreLoadSample>(curCores.Length);
                    for (int i = 0; i < curCores.Length; i++)
                    {
                        long dIdle = curCores[i].IdleTime - _prevCoreSamples[i].IdleTime;
                        long dKernel = curCores[i].KernelTime - _prevCoreSamples[i].KernelTime;
                        long dUser = curCores[i].UserTime - _prevCoreSamples[i].UserTime;
                        long dTotal = dKernel + dUser;
                        if (dTotal <= 0)
                        {
                            coreLoads.Add(new CoreLoadSample(0f, 0f));
                            continue;
                        }

                        long dActiveKernel = Math.Max(0, dKernel - dIdle);
                        float userPct = Math.Clamp((float)(dUser * 100.0 / dTotal), 0f, 100f);
                        float kernelPct = Math.Clamp((float)(dActiveKernel * 100.0 / dTotal), 0f, 100f - userPct);
                        coreLoads.Add(new CoreLoadSample(userPct, kernelPct));
                    }
                }

                _prevCoreSamples = curCores;
                _prevCoreTimestamp = now;
            }

            var procs = QueryAllProcessesRaw();
            int procCount = 0;
            int threadCount = 0;
            foreach (var p in procs)
            {
                if (p.Pid != 0) procCount++;
                threadCount += p.ThreadCount;
            }

            IReadOnlyList<ProcessUsageEntry> topCpu = [];
            double procAge = _prevProcessTimestamp > 0 ? (now - _prevProcessTimestamp) / (double)Stopwatch.Frequency : double.MaxValue;
            if (_prevProcessCpu is not null && procAge is >= 0.05 and <= MaxFreshBaselineAgeSec && procs.Count > 0)
            {
                double capacity100Ns = procAge * 10_000_000.0 * Math.Max(1, Environment.ProcessorCount);
                var rawMetrics = new List<(int Pid, string Name, double Metric)>(procs.Count);
                foreach (var p in procs)
                {
                    if (p.Pid == 0) continue; // 排除 System Idle Process
                    if (_prevProcessCpu.TryGetValue(p.Pid, out var prev) && prev.CreateTime == p.CreateTime)
                    {
                        long delta = p.TotalCpuTime100Ns - prev.TotalCpuTime100Ns;
                        if (delta > 0)
                        {
                            double pct = Math.Clamp(delta * 100.0 / capacity100Ns, 0.0, 100.0);
                            if (pct >= 0.05)
                            {
                                rawMetrics.Add((p.Pid, p.Name, pct));
                            }
                        }
                    }
                }

                topCpu = AggregateTopProcesses(
                    rawMetrics,
                    maxTopProcesses,
                    totalReference: 100.0,
                    formatter: val => string.Create(CultureInfo.InvariantCulture, $"{val:F1}%"));
            }

            if (procs.Count > 0)
            {
                _prevProcessCpu = BuildCpuBaselineMap(procs);
                _prevProcessTimestamp = now;
            }

            return (coreLoads, topCpu, procCount, threadCount);
        }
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
    /// 按 PCI Bus/Device 精确定位活跃物理显卡对应的 WDDM Adapter LUID（仅在目标活跃 GPU 展开详情时调用，绝不枚举唤醒休眠卡）
    /// </summary>
    internal static Luid? TryFindAdapterLuidByPci(uint? pciBus, uint? pciDevice)
    {
        if (!pciBus.HasValue || !pciDevice.HasValue) return null;

        try
        {
            var ea = new D3dkmtEnumAdapters { Adapters = new D3dkmtAdapterInfo[16] };
            if (D3DKMTEnumAdapters(ref ea) != 0 || ea.NumAdapters == 0) return null;

            Luid? matched = null;
            int addrSize = Marshal.SizeOf<D3dkmtAdapterAddress>();
            IntPtr pAddr = Marshal.AllocHGlobal(addrSize);
            try
            {
                int count = (int)Math.Min(ea.NumAdapters, (uint)ea.Adapters.Length);
                for (int i = 0; i < count; i++)
                {
                    if (!matched.HasValue)
                    {
                        var q = new D3dkmtQueryAdapterInfo
                        {
                            HAdapter = ea.Adapters[i].HAdapter,
                            Type = KmtQaiTypeAdapterAddress,
                            PrivateDriverData = pAddr,
                            PrivateDriverDataSize = (uint)addrSize
                        };
                        if (D3DKMTQueryAdapterInfo(ref q) == 0)
                        {
                            var addr = Marshal.PtrToStructure<D3dkmtAdapterAddress>(pAddr);
                            if (addr.BusNumber == pciBus.Value && addr.DeviceNumber == pciDevice.Value)
                            {
                                matched = ea.Adapters[i].AdapterLuid;
                            }
                        }
                    }

                    var close = new D3dkmtCloseAdapter { HAdapter = ea.Adapters[i].HAdapter };
                    _ = D3DKMTCloseAdapter(ref close);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pAddr);
            }

            return matched;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 通过 WDDM 内核 D3DKMTQueryStatistics(PROCESS_SEGMENT_GROUP, Local) 批量读取指定 PID 列表在目标显卡上的精确专用显存（字节）。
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
                        // QueryResult 起始于偏移 24（0x18）：+0 Budget (ulong)，+8 CurrentUsage (ulong)
                        ulong usage = unchecked((ulong)Marshal.ReadInt64(qBuf, 32));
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
            if (p.Pid == 0) continue;
            map[p.Pid] = new ProcessCpuBaseline(p.CreateTime, p.TotalCpuTime100Ns);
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
            if (status == StatusInfoLengthMismatch && retLen > bufferSize)
            {
                Marshal.FreeHGlobal(buffer);
                bufferSize = retLen;
                buffer = Marshal.AllocHGlobal(bufferSize);
                status = NtQuerySystemInformation(SystemProcessorPerformanceInformationClass, buffer, bufferSize, out retLen);
            }

            if (status != 0 || retLen < structSize) return null;

            int actualCount = retLen / structSize;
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
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<RawProcessRecord> QueryAllProcessesRaw()
    {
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
                    return ParseProcessInformationBuffer(buffer, retLen);
                }

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;

                if (status != StatusInfoLengthMismatch)
                {
                    return [];
                }

                bufferSize = Math.Max(retLen + 65536, bufferSize * 2);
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
        int offset = 0;

        while (offset + MinProcessStructSize <= totalBytes)
        {
            IntPtr entry = IntPtr.Add(buffer, offset);
            int nextOffset = Marshal.ReadInt32(entry, OffNextEntryOffset);
            int threadCount = Marshal.ReadInt32(entry, OffNumberOfThreads);
            long wsPrivate = Marshal.ReadInt64(entry, OffWorkingSetPrivateSize);
            long createTime = Marshal.ReadInt64(entry, OffCreateTime);
            long userTime = Marshal.ReadInt64(entry, OffUserTime);
            long kernelTime = Marshal.ReadInt64(entry, OffKernelTime);
            int pid = unchecked((int)Marshal.ReadIntPtr(entry, OffUniqueProcessId).ToInt64());

            ushort nameByteLen = unchecked((ushort)Marshal.ReadInt16(entry, OffImageNameLength));
            IntPtr namePtr = Marshal.ReadIntPtr(entry, OffImageNameBuffer);
            string name = (nameByteLen > 0 && namePtr != IntPtr.Zero)
                ? Marshal.PtrToStringUni(namePtr, nameByteLen / 2)
                : (pid == 0 ? "System Idle Process" : "System");

            list.Add(new RawProcessRecord(
                Pid: pid,
                Name: name,
                CreateTime: createTime,
                TotalCpuTime100Ns: userTime + kernelTime,
                WorkingSetPrivateBytes: wsPrivate,
                ThreadCount: threadCount));

            if (nextOffset <= 0) break;
            offset += nextOffset;
        }

        return list;
    }

    private static void AccumulateTcpConnectionsV4(Dictionary<int, int> pidCounts)
    {
        int size = 0;
        uint rc = GetExtendedTcpTable(IntPtr.Zero, ref size, bOrder: false, AfInet, TcpTableOwnerPidConnections, 0);
        if (rc != ErrorInsufficientBuffer || size <= 4) return;

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            rc = GetExtendedTcpTable(buffer, ref size, bOrder: false, AfInet, TcpTableOwnerPidConnections, 0);
            if (rc != 0) return;

            int numEntries = Marshal.ReadInt32(buffer);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            IntPtr rowPtr = IntPtr.Add(buffer, 4);
            for (int i = 0; i < numEntries; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                if (row.State == MibTcpStateEstab && row.OwningPid != 0)
                {
                    int pid = unchecked((int)row.OwningPid);
                    pidCounts[pid] = pidCounts.TryGetValue(pid, out int c) ? c + 1 : 1;
                }
                rowPtr = IntPtr.Add(rowPtr, rowSize);
            }
        }
        catch
        {
            // 忽略单次网络表枚举异常
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void AccumulateTcpConnectionsV6(Dictionary<int, int> pidCounts)
    {
        int size = 0;
        uint rc = GetExtendedTcpTable(IntPtr.Zero, ref size, bOrder: false, AfInet6, TcpTableOwnerPidConnections, 0);
        if (rc != ErrorInsufficientBuffer || size <= 4) return;

        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            rc = GetExtendedTcpTable(buffer, ref size, bOrder: false, AfInet6, TcpTableOwnerPidConnections, 0);
            if (rc != 0) return;

            // MIB_TCP6ROW_OWNER_PID 固定 56 字节：LocalAddr[16]+ScopeId(4)+Port(4)+RemoteAddr[16]+ScopeId(4)+Port(4)+State(4@48)+OwningPid(4@52)
            const int tcp6RowSize = 56;
            const int offState = 48;
            const int offOwningPid = 52;

            int numEntries = Marshal.ReadInt32(buffer);
            IntPtr rowPtr = IntPtr.Add(buffer, 4);
            for (int i = 0; i < numEntries; i++)
            {
                uint state = unchecked((uint)Marshal.ReadInt32(rowPtr, offState));
                uint owningPid = unchecked((uint)Marshal.ReadInt32(rowPtr, offOwningPid));
                if (state == MibTcpStateEstab && owningPid != 0)
                {
                    int pid = unchecked((int)owningPid);
                    pidCounts[pid] = pidCounts.TryGetValue(pid, out int c) ? c + 1 : 1;
                }
                rowPtr = IntPtr.Add(rowPtr, tcp6RowSize);
            }
        }
        catch
        {
            // 忽略单次 IPv6 网络表枚举异常
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
