using System.Runtime.InteropServices;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 基于 Win32 GetPerformanceInfo 零驱动读取完整内存指标：
/// 物理实际占用、已提交页（Commit Charge）、提交上限/峰值、系统缓存与内核分页/非分页池。
/// </summary>
internal sealed class MemorySensorProvider
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Cb;
        public IntPtr CommitTotal;
        public IntPtr CommitLimit;
        public IntPtr CommitPeak;
        public IntPtr PhysicalTotal;
        public IntPtr PhysicalAvailable;
        public IntPtr SystemCache;
        public IntPtr KernelTotal;
        public IntPtr KernelPaged;
        public IntPtr KernelNonPaged;
        public IntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation info, uint size);

    public static MemoryMetrics? Sample()
    {
        uint size = (uint)Marshal.SizeOf<PerformanceInformation>();
        if (!GetPerformanceInfo(out var info, size))
        {
            return null;
        }

        long pageSize = info.PageSize.ToInt64();
        if (pageSize <= 0) return null;

        long physTotal = info.PhysicalTotal.ToInt64() * pageSize;
        long physAvail = info.PhysicalAvailable.ToInt64() * pageSize;
        long physUsed = Math.Max(0, physTotal - physAvail);

        long commitTotal = info.CommitTotal.ToInt64() * pageSize;
        long commitLimit = info.CommitLimit.ToInt64() * pageSize;
        long commitPeak = info.CommitPeak.ToInt64() * pageSize;

        long sysCache = info.SystemCache.ToInt64() * pageSize;
        long kernelPaged = info.KernelPaged.ToInt64() * pageSize;
        long kernelNonPaged = info.KernelNonPaged.ToInt64() * pageSize;

        return new MemoryMetrics(
            PhysicalTotalBytes: physTotal,
            PhysicalUsedBytes: physUsed,
            PhysicalAvailableBytes: physAvail,
            SystemCacheBytes: sysCache,
            CommitTotalBytes: commitTotal,
            CommitLimitBytes: commitLimit,
            CommitPeakBytes: commitPeak,
            KernelPagedBytes: kernelPaged,
            KernelNonPagedBytes: kernelNonPaged,
            ProcessCount: (int)info.ProcessCount,
            ThreadCount: (int)info.ThreadCount);
    }
}
