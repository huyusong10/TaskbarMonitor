using System.Runtime.InteropServices;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 零驱动、免管理员权限的 Win32 CPU 降级采集源：
/// 当目标机未安装 PawnIO 驱动或受安全策略限制时，接管 CPU 总占用率（GetSystemTimes）与频率（CallNtPowerInformation），
/// 确保 CPU 频率、占用率与实时负载条仍可正常工作。
/// </summary>
internal sealed class Win32CpuFallback
{
    private const int ProcessorInformationLevel = 11;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public ulong ToUInt64() => ((ulong)HighDateTime << 32) | LowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(
        int informationLevel,
        IntPtr inputBuffer,
        uint inputBufferLength,
        [Out] ProcessorPowerInformation[] outputBuffer,
        uint outputBufferLength);

    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private bool _hasBaseline;

    public float? SampleCpuLoadPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            return null;
        }

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        float? result = null;
        if (_hasBaseline)
        {
            ulong idleDelta = idle - _lastIdle;
            ulong kernelDelta = kernel - _lastKernel;
            ulong userDelta = user - _lastUser;
            // GetSystemTimes 中 kernelTime 已包含 idleTime
            ulong total = kernelDelta + userDelta;
            if (total > 0 && total >= idleDelta)
            {
                result = (float)((total - idleDelta) * 100.0 / total);
            }
        }

        _lastIdle = idle;
        _lastKernel = kernel;
        _lastUser = user;
        _hasBaseline = true;
        return result;
    }

    public static float? SampleMaxClockMHz()
    {
        try
        {
            int count = Math.Max(1, Environment.ProcessorCount);
            var infos = new ProcessorPowerInformation[count];
            uint bufSize = (uint)(Marshal.SizeOf<ProcessorPowerInformation>() * count);
            if (CallNtPowerInformation(ProcessorInformationLevel, IntPtr.Zero, 0, infos, bufSize) != 0)
            {
                return null;
            }

            uint maxMhz = 0;
            foreach (var info in infos)
            {
                uint mhz = info.CurrentMhz > 0 ? info.CurrentMhz : info.MaxMhz;
                if (mhz > maxMhz) maxMhz = mhz;
            }

            return maxMhz > 0 ? maxMhz : null;
        }
        catch
        {
            return null;
        }
    }
}
