using System.Runtime.InteropServices;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 笔记本电池状态采集器：通过纯 Win32 GetSystemPowerStatus 纳秒级读取电量与电源状态，
/// 台式机无电池时直接返回 null 零额外开销；不走慢速同步 WMI 查询，避免在 80ms 详情首帧锁内拉起 WmiPrvSE 造成卡顿。
/// </summary>
internal static class BatterySensorProvider
{
    private const byte BatteryFlagNoSystemBattery = 128;
    private const byte BatteryFlagCharging = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    public static BatteryMetrics? Sample()
    {
        if (!GetSystemPowerStatus(out var st))
        {
            return null;
        }

        // 无系统电池（台式机）或未知（255）直接返回 null，界面自动隐藏电池区
        if ((st.BatteryFlag & BatteryFlagNoSystemBattery) != 0 || st.BatteryLifePercent > 100)
        {
            return null;
        }

        bool isAcOnline = st.ACLineStatus == 1;
        bool isCharging = (st.BatteryFlag & BatteryFlagCharging) != 0;
        int? remainingSec = st.BatteryLifeTime > 0 ? st.BatteryLifeTime : null;

        return new BatteryMetrics(
            ChargePercent: st.BatteryLifePercent,
            IsAcOnline: isAcOnline,
            IsCharging: isCharging,
            RemainingSeconds: remainingSec,
            PowerRateW: null);
    }
}
