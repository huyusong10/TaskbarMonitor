using System.Runtime.InteropServices;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 物理核心能效类别（源自 Windows 内核 SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX.EfficiencyClass）
/// </summary>
public enum CpuCoreKind
{
    Standard = 0,
    Performance = 1,
    Efficiency = 2,
    LowPowerEfficiency = 3
}

/// <summary>
/// 单个逻辑处理器在前端每核柱阵中的静态拓扑映射元数据
/// </summary>
public sealed record LogicalCoreSlot(
    int LogicalIndex,
    int PhysicalCoreOrdinal,
    int KindCoreOrdinal,
    CpuCoreKind Kind,
    bool HasSmt,
    int SmtThreadIndex);

/// <summary>
/// 本机 CPU 静态核心拓扑快照（启动后只读取一次，零常驻开销，无需管理员权限与内核驱动）
/// </summary>
public sealed record CpuTopologyInfo(
    IReadOnlyList<LogicalCoreSlot> DisplaySlots,
    int PhysicalCoreCount,
    int LogicalCoreCount,
    bool IsHybrid,
    bool HasSmt,
    string SummaryLabel);

/// <summary>
/// 通过纯 Win32 GetLogicalProcessorInformationEx(RelationProcessorCore) 识别物理核超线程（SMT）配对与大小核等级。
/// - 14900K 输出：8P16T + 16E（8 颗开启超线程的 P 核 + 16 颗单线程 E 核）；
/// - 125H（Meteor Lake）自动识别 P / E / LP-E（按系统上报的 EfficiencyClass 档位自适应）；
/// - 均质多核 CPU（AMD Ryzen / 传统 Intel）自动识别核数与是否开启超线程，不强行拆分大小核。
/// </summary>
internal static class CpuTopologyProvider
{
    private const int RelationProcessorCore = 0;
    private const int ErrorInsufficientBuffer = 122;
    private const byte LtpPcSmt = 0x01;
    private const int MaxBufferBytes = 16 * 1024 * 1024;

    private static readonly Lazy<CpuTopologyInfo?> CachedTopology = new(QueryCurrentTopology);

    public static CpuTopologyInfo? Current => CachedTopology.Value;

    internal sealed record RawPhysicalCore(
        byte EfficiencyClass,
        bool HasSmt,
        IReadOnlyList<(ushort Group, int CoreIndex)> LogicalMembers);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    private static CpuTopologyInfo? QueryCurrentTopology()
    {
        try
        {
            uint requiredBytes = 0;
            _ = GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref requiredBytes);
            int err = Marshal.GetLastWin32Error();
            if (err != ErrorInsufficientBuffer || requiredBytes == 0 || requiredBytes > MaxBufferBytes)
            {
                return null;
            }

            IntPtr buffer = IntPtr.Zero;
            try
            {
                uint allocatedBytes = requiredBytes;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    buffer = Marshal.AllocHGlobal((int)allocatedBytes);
                    uint len = allocatedBytes;
                    if (GetLogicalProcessorInformationEx(RelationProcessorCore, buffer, ref len))
                    {
                        uint validBytes = Math.Min(len, allocatedBytes);
                        var rawCores = ParseCoreBuffer(buffer, validBytes);
                        return rawCores.Count > 0 ? BuildTopology(rawCores) : null;
                    }

                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;

                    if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || len == 0 || len > MaxBufferBytes)
                    {
                        return null;
                    }
                    allocatedBytes = len;
                }
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch
        {
            // 极端受限环境静默回退均质线程条
        }

        return null;
    }

    private static List<RawPhysicalCore> ParseCoreBuffer(IntPtr buffer, uint totalBytes)
    {
        // x64 SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX (RelationProcessorCore = 0):
        // +0 Relationship(4), +4 Size(4), +8 Flags(1), +9 EfficiencyClass(1), +10..29 Reserved(20),
        // +30 GroupCount(2), +32 GROUP_AFFINITY[GroupCount] (每项 16 字节：+0 Mask(8), +8 Group(2), +10 Reserved(6))
        const int minRecordSize = 48;
        const int groupMaskOffset = 32;
        const int groupAffinitySize = 16;

        var result = new List<RawPhysicalCore>(32);
        long offset = 0;
        long total = totalBytes;

        while (offset + minRecordSize <= total)
        {
            IntPtr record = IntPtr.Add(buffer, (int)offset);
            int relationship = Marshal.ReadInt32(record, 0);
            int recordSize = Marshal.ReadInt32(record, 4);
            if (recordSize < minRecordSize || offset + recordSize > total)
            {
                break;
            }

            if (relationship == RelationProcessorCore)
            {
                byte flags = Marshal.ReadByte(record, 8);
                byte efficiencyClass = Marshal.ReadByte(record, 9);
                ushort groupCount = unchecked((ushort)Marshal.ReadInt16(record, 30));

                if (groupCount > 0 && groupMaskOffset + (long)groupCount * groupAffinitySize <= recordSize)
                {
                    var members = new List<(ushort Group, int CoreIndex)>(2);
                    for (int g = 0; g < groupCount; g++)
                    {
                        int gmOff = groupMaskOffset + g * groupAffinitySize;
                        ulong mask = unchecked((ulong)Marshal.ReadInt64(record, gmOff));
                        ushort group = unchecked((ushort)Marshal.ReadInt16(record, gmOff + 8));

                        for (int bit = 0; bit < 64; bit++)
                        {
                            if (((mask >> bit) & 1UL) != 0)
                            {
                                members.Add((group, bit));
                            }
                        }
                    }

                    if (members.Count > 0)
                    {
                        bool hasSmt = (flags & LtpPcSmt) != 0 || members.Count > 1;
                        result.Add(new RawPhysicalCore(efficiencyClass, hasSmt, members));
                    }
                }
            }

            offset += recordSize;
        }

        return result;
    }

    /// <summary>
    /// 纯逻辑拓扑归类、展示排序与摘要文案生成（独立暴露供单元测试覆盖 14900K、125H 与均质多核）
    /// </summary>
    internal static CpuTopologyInfo BuildTopology(IReadOnlyList<RawPhysicalCore> rawCores)
    {
        // 与 PdhCpuUtilitySampler 保持严格一致的 (Group, CoreIndex) 升序逻辑索引映射
        var allLogicalKeys = rawCores
            .SelectMany(c => c.LogicalMembers)
            .Distinct()
            .OrderBy(k => k.Group)
            .ThenBy(k => k.CoreIndex)
            .ToList();

        var keyToLogicalIdx = new Dictionary<(ushort Group, int CoreIndex), int>(allLogicalKeys.Count);
        for (int i = 0; i < allLogicalKeys.Count; i++)
        {
            keyToLogicalIdx[allLogicalKeys[i]] = i;
        }

        var distinctClasses = rawCores
            .Select(c => c.EfficiencyClass)
            .Distinct()
            .OrderByDescending(x => x)
            .ToList();

        bool isHybrid = distinctClasses.Count >= 2;
        byte maxEff = distinctClasses[0];
        byte minEff = distinctClasses[^1];

        CpuCoreKind ResolveKind(byte eff)
        {
            if (!isHybrid) return CpuCoreKind.Standard;
            if (eff == maxEff) return CpuCoreKind.Performance;
            if (distinctClasses.Count >= 3 && eff == minEff) return CpuCoreKind.LowPowerEfficiency;
            return CpuCoreKind.Efficiency;
        }

        // 展示序：高能效等级优先（P 核 -> E 核 -> LP-E 核），同类按首个逻辑核序号升序，保证左右分区天然规整
        var orderedCores = rawCores
            .Select(c => new
            {
                Core = c,
                Kind = ResolveKind(c.EfficiencyClass),
                SortedLogical = c.LogicalMembers
                    .Distinct()
                    .OrderBy(k => k.Group)
                    .ThenBy(k => k.CoreIndex)
                    .ToList()
            })
            .Where(x => x.SortedLogical.Count > 0)
            .OrderByDescending(x => x.Core.EfficiencyClass)
            .ThenBy(x => x.SortedLogical[0].Group)
            .ThenBy(x => x.SortedLogical[0].CoreIndex)
            .ToList();

        var slots = new List<LogicalCoreSlot>(allLogicalKeys.Count);
        var kindCounters = new Dictionary<CpuCoreKind, int>();
        bool anySmt = false;

        int pPhys = 0, pThreads = 0;
        int ePhys = 0, eThreads = 0;
        int lpePhys = 0, lpeThreads = 0;

        for (int physOrd = 0; physOrd < orderedCores.Count; physOrd++)
        {
            var item = orderedCores[physOrd];
            int kindOrd = kindCounters.TryGetValue(item.Kind, out int cur) ? cur : 0;
            kindCounters[item.Kind] = kindOrd + 1;

            bool coreHasSmt = item.Core.HasSmt && item.SortedLogical.Count > 1;
            if (coreHasSmt) anySmt = true;

            switch (item.Kind)
            {
                case CpuCoreKind.Performance:
                    pPhys++;
                    pThreads += item.SortedLogical.Count;
                    break;
                case CpuCoreKind.Efficiency:
                    ePhys++;
                    eThreads += item.SortedLogical.Count;
                    break;
                case CpuCoreKind.LowPowerEfficiency:
                    lpePhys++;
                    lpeThreads += item.SortedLogical.Count;
                    break;
            }

            for (int t = 0; t < item.SortedLogical.Count; t++)
            {
                int logicalIdx = keyToLogicalIdx[item.SortedLogical[t]];
                slots.Add(new LogicalCoreSlot(
                    LogicalIndex: logicalIdx,
                    PhysicalCoreOrdinal: physOrd,
                    KindCoreOrdinal: kindOrd,
                    Kind: item.Kind,
                    HasSmt: coreHasSmt,
                    SmtThreadIndex: t));
            }
        }

        string summary = FormatSummaryLabel(isHybrid, orderedCores.Count, allLogicalKeys.Count, pPhys, pThreads, ePhys, eThreads, lpePhys, lpeThreads);
        return new CpuTopologyInfo(
            DisplaySlots: slots,
            PhysicalCoreCount: orderedCores.Count,
            LogicalCoreCount: allLogicalKeys.Count,
            IsHybrid: isHybrid,
            HasSmt: anySmt,
            SummaryLabel: summary);
    }

    private static string FormatSummaryLabel(
        bool isHybrid,
        int physCount,
        int logicalCount,
        int pPhys,
        int pThreads,
        int ePhys,
        int eThreads,
        int lpePhys,
        int lpeThreads)
    {
        if (!isHybrid)
        {
            return logicalCount > physCount
                ? $"{physCount}核 {logicalCount}线程"
                : $"{physCount}核";
        }

        var parts = new List<string>(3);
        if (pPhys > 0) parts.Add(pThreads > pPhys ? $"{pPhys}P{pThreads}T" : $"{pPhys}P");
        if (ePhys > 0) parts.Add(eThreads > ePhys ? $"{ePhys}E{eThreads}T" : $"{ePhys}E");
        if (lpePhys > 0) parts.Add(lpeThreads > lpePhys ? $"{lpePhys}LPE{lpeThreads}T" : $"{lpePhys}LPE");
        return string.Join(" + ", parts);
    }
}
