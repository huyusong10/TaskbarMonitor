using System.Management;
using System.Runtime.InteropServices;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 笔记本电池状态采集器：通过 Win32 GetSystemPowerStatus 快速判定是否存在电池，
/// 台式机无电池时直接返回 null 零额外开销；笔记本在详情面板展开时补充 WMI 实时充放电功率（W）。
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

    public static BatteryMetrics? Sample(bool includePowerRate)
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
        float? powerW = includePowerRate ? TryReadBatteryPowerWatts() : null;

        return new BatteryMetrics(
            ChargePercent: st.BatteryLifePercent,
            IsAcOnline: isAcOnline,
            IsCharging: isCharging,
            RemainingSeconds: remainingSec,
            PowerRateW: powerW);
    }

    private static float? TryReadBatteryPowerWatts()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT ChargeRate, DischargeRate FROM BatteryStatus");
            using var results = searcher.Get();
            foreach (var obj in results)
            {
                using (obj)
                {
                    uint chargeMw = Convert.ToUInt32(obj["ChargeRate"], System.Globalization.CultureInfo.InvariantCulture);
                    uint dischargeMw = Convert.ToUInt32(obj["DischargeRate"], System.Globalization.CultureInfo.InvariantCulture);
                    if (chargeMw is > 0 and < 500_000) return chargeMw / 1000f;
                    if (dischargeMw is > 0 and < 500_000) return -(dischargeMw / 1000f);
                }
            }
        }
        catch
        {
            // 部分精简系统或 BIOS 不提供 BatteryStatus WMI 类时静默降级
        }

        return null;
    }
}
