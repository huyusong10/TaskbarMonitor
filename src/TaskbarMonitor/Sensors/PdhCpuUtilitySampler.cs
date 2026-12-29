using System.Globalization;
using System.Runtime.InteropServices;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 基于 Windows 原生 pdh.dll 硬件性能计数器的全核负载采集器（任务管理器同源口径）：
/// 读取语言无关英文路径 \Processor Information(*)\% Processor Utility。
/// 为什么不用 NtQuerySystemInformation(8) 的 Kernel/User 字段或 % Privileged Utility：
/// 在 Windows 11 启用 VBS/Hyper-V/动态时钟的异构多核处理器（如 14900K）上，传统时钟滴答仅在 Core 0 记账导致 1..31 核误报 0%，
/// 且 % Privileged Utility 会把大部分用户态周期误算进内核态；单一 % Processor Utility 基于硬件 APERF/MPERF 周期，
/// 全部逻辑核与总占用均与任务管理器完全一致。初始化一次性约 ~300ms（后台线程），稳态每次全核采集仅 ~0.3ms。
/// </summary>
internal sealed class PdhCpuUtilitySampler : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhCstatusValidData = 0x00000000;
    private const uint PdhCstatusNewData = 0x00000001;
    private const int MaxConsecutiveFailures = 3;
    private const long ReinitCooldownMs = 30_000;

    private readonly object _lock = new();
    private IntPtr _queryHandle;
    private IntPtr _totalUtilCounter;
    private IntPtr _readBuffer;
    private uint _readBufferBytes;
    private bool _initialized;
    private bool _hasBaseline;
    private bool _disposed;
    private int _consecutiveFailures;
    private long _nextReinitTickMs;
    private string? _lastLoggedFailure;

    private float? _cachedTotalUtility;
    private IReadOnlyList<CoreLoadSample> _cachedPerCoreLoads = [];

    public bool IsReady => _initialized;
    public string StatusNote { get; private set; } = "未初始化";

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr SzName;
        public PdhFmtCounterValue FmtValue;
    }

    [DllImport("pdh.dll")]
    private static extern uint PdhOpenQueryW(IntPtr szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        ref uint lpdwItemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    public void Initialize()
    {
        lock (_lock)
        {
            if (_disposed || _initialized) return;

            try
            {
                uint rc = PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _queryHandle);
                if (rc != 0 || _queryHandle == IntPtr.Zero)
                {
                    RecordInitFailure($"PDH 打开失败 (0x{rc:X})");
                    return;
                }

                rc = PdhAddEnglishCounterW(_queryHandle, @"\Processor Information(*)\% Processor Utility", IntPtr.Zero, out _totalUtilCounter);
                if (rc != 0 || _totalUtilCounter == IntPtr.Zero)
                {
                    CloseQueryInternal();
                    RecordInitFailure($"PDH 订阅 Processor Utility 失败 (0x{rc:X})");
                    return;
                }

                // 首次采样建立基线，下一次主节拍即可输出精确全核读数
                if (PdhCollectQueryData(_queryHandle) == 0)
                {
                    _hasBaseline = true;
                }

                _initialized = true;
                _consecutiveFailures = 0;
                _nextReinitTickMs = 0;
                _lastLoggedFailure = null;
                StatusNote = "PDH Processor Utility 就绪（任务管理器同源）";
                AppLogger.Info(StatusNote);
            }
            catch (Exception ex)
            {
                CloseQueryInternal();
                RecordInitFailure($"PDH 初始化异常：{ex.Message}", ex);
            }
        }
    }

    private void RecordInitFailure(string message, Exception? ex = null)
    {
        _nextReinitTickMs = Environment.TickCount64 + ReinitCooldownMs;
        StatusNote = message;
        if (!string.Equals(_lastLoggedFailure, message, StringComparison.Ordinal))
        {
            _lastLoggedFailure = message;
            AppLogger.Warn(message, ex);
        }
    }

    /// <summary>
    /// 若初始化或运行期因系统休眠唤醒/性能计数器异常导致 PDH 失效，冷却结束后自动重建句柄自愈
    /// </summary>
    public void TryRecoverIfNeeded()
    {
        lock (_lock)
        {
            if (_disposed || _initialized) return;
            if (Environment.TickCount64 < _nextReinitTickMs) return;
        }
        Initialize();
    }

    /// <summary>
    /// 每主节拍刷新一次全核负载与总负载（稳态约 ~0.4ms）
    /// </summary>
    public void UpdateTick()
    {
        lock (_lock)
        {
            if (_disposed || !_initialized || _queryHandle == IntPtr.Zero) return;

            try
            {
                if (PdhCollectQueryData(_queryHandle) != 0)
                {
                    RecordRuntimeFailure("PdhCollectQueryData 返回非零错误");
                    return;
                }

                if (!_hasBaseline)
                {
                    _hasBaseline = true;
                    _consecutiveFailures = 0;
                    return;
                }

                var totalMap = ReadCounterArray(_totalUtilCounter);
                if (totalMap.Count == 0)
                {
                    RecordRuntimeFailure("PDH 计数器实例为空");
                    return;
                }

                var (totalPct, cores) = BuildCoreSamples(totalMap);
                if (totalPct.HasValue)
                {
                    _cachedTotalUtility = totalPct;
                }
                if (cores.Count > 0)
                {
                    _cachedPerCoreLoads = cores;
                }
                _consecutiveFailures = 0;
            }
            catch
            {
                RecordRuntimeFailure("PDH 采集异常");
            }
        }
    }

    private void RecordRuntimeFailure(string reason)
    {
        if (++_consecutiveFailures < MaxConsecutiveFailures) return;

        // 连续失败达阈值时清空旧缓存并释放查询句柄，立刻交由 LHM/墙钟差分接管，防止界面永久冻结在故障前数值
        CloseQueryInternal();
        _cachedTotalUtility = null;
        _cachedPerCoreLoads = [];
        _consecutiveFailures = 0;
        _nextReinitTickMs = Environment.TickCount64 + ReinitCooldownMs;
        StatusNote = $"PDH 运行期失效（{reason}），已临时回退并等待自愈";
        AppLogger.Warn(StatusNote);
    }

    public (float? TotalCpuLoadPercent, IReadOnlyList<CoreLoadSample> PerCoreLoads) GetCachedSnapshot()
    {
        lock (_lock)
        {
            return (_cachedTotalUtility, _cachedPerCoreLoads);
        }
    }

    /// <summary>
    /// 纯逻辑解析与按 (ProcessorGroup, CoreIndex) 数值序排列全核采样，供单元测试直接验证
    /// </summary>
    internal static (float? TotalLoadPercent, IReadOnlyList<CoreLoadSample> PerCoreLoads) BuildCoreSamples(
        IReadOnlyDictionary<string, double> totalUtilityByInstance)
    {
        float? totalPct = null;
        if (totalUtilityByInstance.TryGetValue("_Total", out double rawTotal))
        {
            totalPct = Math.Clamp((float)rawTotal, 0f, 100f);
        }

        var parsedCores = new List<(int Group, int Index, CoreLoadSample Sample)>(totalUtilityByInstance.Count);
        foreach (var (instanceName, rawVal) in totalUtilityByInstance)
        {
            if (!TryParseCoreInstance(instanceName, out int group, out int index)) continue;

            // 睿频期间 % Processor Utility 可能略超 100%，与任务管理器一致钳位到 [0, 100]
            float clampedTotal = Math.Clamp((float)rawVal, 0f, 100f);
            parsedCores.Add((group, index, new CoreLoadSample(clampedTotal, 0f)));
        }

        parsedCores.Sort(static (a, b) =>
        {
            int g = a.Group.CompareTo(b.Group);
            return g != 0 ? g : a.Index.CompareTo(b.Index);
        });

        var result = new List<CoreLoadSample>(parsedCores.Count);
        foreach (var item in parsedCores)
        {
            result.Add(item.Sample);
        }

        if (!totalPct.HasValue && result.Count > 0)
        {
            float sum = 0f;
            foreach (var c in result) sum += c.TotalPercent;
            totalPct = Math.Clamp(sum / result.Count, 0f, 100f);
        }

        return (totalPct, result);
    }

    /// <summary>
    /// 解析 PDH Processor Information 实例名（形如 "0,0"、"0,31"、"1,4"），过滤 "_Total" 与 "0,_Total"
    /// </summary>
    internal static bool TryParseCoreInstance(string? instanceName, out int group, out int coreIndex)
    {
        group = 0;
        coreIndex = 0;
        if (string.IsNullOrWhiteSpace(instanceName)) return false;

        int comma = instanceName.IndexOf(',');
        if (comma <= 0 || comma >= instanceName.Length - 1) return false;

        ReadOnlySpan<char> span = instanceName.AsSpan();
        return int.TryParse(span[..comma], NumberStyles.Integer, CultureInfo.InvariantCulture, out group) &&
               int.TryParse(span[(comma + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out coreIndex) &&
               group >= 0 && coreIndex >= 0;
    }

    private Dictionary<string, double> ReadCounterArray(IntPtr counterHandle)
    {
        var map = new Dictionary<string, double>(40, StringComparer.OrdinalIgnoreCase);
        uint bufSize = _readBufferBytes;
        uint itemCount = 0;

        uint rc = PdhGetFormattedCounterArrayW(counterHandle, PdhFmtDouble, ref bufSize, ref itemCount, _readBuffer);
        if (rc == PdhMoreData && bufSize > 0)
        {
            EnsureReadBuffer(bufSize);
            itemCount = 0;
            rc = PdhGetFormattedCounterArrayW(counterHandle, PdhFmtDouble, ref bufSize, ref itemCount, _readBuffer);
        }

        if (rc != 0 || itemCount == 0 || _readBuffer == IntPtr.Zero) return map;

        int itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
        for (uint i = 0; i < itemCount; i++)
        {
            var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(IntPtr.Add(_readBuffer, (int)(i * itemSize)));
            if (item.FmtValue.CStatus is not PdhCstatusValidData and not PdhCstatusNewData) continue;
            if (item.SzName == IntPtr.Zero) continue;

            string? name = Marshal.PtrToStringUni(item.SzName);
            if (string.IsNullOrEmpty(name)) continue;

            double val = item.FmtValue.DoubleValue;
            if (double.IsNaN(val) || double.IsInfinity(val)) continue;
            map[name] = Math.Max(0.0, val);
        }

        return map;
    }

    private void EnsureReadBuffer(uint requiredBytes)
    {
        if (_readBuffer != IntPtr.Zero && _readBufferBytes >= requiredBytes) return;
        if (_readBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_readBuffer);
            _readBuffer = IntPtr.Zero;
            _readBufferBytes = 0;
        }

        uint alloc = Math.Max(requiredBytes, 2048u);
        _readBuffer = Marshal.AllocHGlobal((int)alloc);
        _readBufferBytes = alloc;
    }

    private void CloseQueryInternal()
    {
        if (_queryHandle != IntPtr.Zero)
        {
            try { _ = PdhCloseQuery(_queryHandle); } catch { }
            _queryHandle = IntPtr.Zero;
        }
        _totalUtilCounter = IntPtr.Zero;
        _initialized = false;
        _hasBaseline = false;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            CloseQueryInternal();
            if (_readBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_readBuffer);
                _readBuffer = IntPtr.Zero;
                _readBufferBytes = 0;
            }
        }
    }
}
