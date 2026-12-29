using System.Runtime.InteropServices;
using System.Text;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 通过 Windows Configuration Manager (cfgmgr32.dll) 读取物理显示设备的电源状态（D0/D3）。
/// 该查询仅读取内核缓存的设备电源状态，不会向硬件发送指令，因此不会唤醒处于 D3 休眠的笔记本独显（如 RTX 4050）。
/// </summary>
public sealed class DevicePowerMonitor
{
    public enum DevicePowerState : uint
    {
        Unspecified = 0,
        D0 = 1, // 活跃供电
        D1 = 2,
        D2 = 3,
        D3 = 4  // 深度休眠 / 断电
    }

    public sealed record DisplayAdapterPowerInfo(
        string InstanceId,
        string FriendlyName,
        uint? PciBus,
        uint? PciDevice,
        DevicePowerState PowerState)
    {
        public bool IsSleeping => PowerState >= DevicePowerState.D3;
        public bool IsIntel => InstanceId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase);
        public bool IsNvidia => InstanceId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase);
        public bool IsAmd => InstanceId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase);
    }

    // GUID_DEVCLASS_DISPLAY = {4d36e968-e325-11ce-bfc1-08002be10318}
    private const string DisplayClassGuidString = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    // 来自 WDK devpkey.h：DEVPKEY_Device_PowerData = {a45c254e-df1c-4efd-8020-67d146a850e0}, 32
    private static readonly DevPropKey DEVPKEY_Device_PowerData = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 32);

    // DEVPKEY_Device_FriendlyName = {a45c254e-df1c-4efd-8020-67d146a850e0}, 14
    private static readonly DevPropKey DEVPKEY_Device_FriendlyName = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    // DEVPKEY_Device_DeviceDesc = {a45c254e-df1c-4efd-8020-67d146a850e0}, 2
    private static readonly DevPropKey DEVPKEY_Device_DeviceDesc = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);

    // DEVPKEY_Device_BusNumber = {a45c254e-df1c-4efd-8020-67d146a850e0}, 23
    private static readonly DevPropKey DEVPKEY_Device_BusNumber = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 23);

    // DEVPKEY_Device_Address = {a45c254e-df1c-4efd-8020-67d146a850e0}, 30
    private static readonly DevPropKey DEVPKEY_Device_Address = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 30);

    private const uint CM_GETIDLIST_FILTER_CLASS = 0x00000200;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
    private const int CR_SUCCESS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct DevPropKey(Guid fmtid, uint pid)
    {
        public readonly Guid Fmtid = fmtid;
        public readonly uint Pid = pid;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string? pszFilter, char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        in DevPropKey propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    /// <summary>
    /// 枚举当前所有在位物理 PCI 显示适配器及其最新电源状态（自动跳过 ROOT\DISPLAY 虚拟显卡）
    /// </summary>
    public static List<DisplayAdapterPowerInfo> GetPhysicalDisplayAdapters()
    {
        var result = new List<DisplayAdapterPowerInfo>();

        uint flags = CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT;
        if (CM_Get_Device_ID_List_SizeW(out uint listLen, DisplayClassGuidString, flags) != CR_SUCCESS || listLen <= 1)
        {
            return result;
        }

        char[] buffer = new char[listLen];
        if (CM_Get_Device_ID_ListW(DisplayClassGuidString, buffer, listLen, flags) != CR_SUCCESS)
        {
            return result;
        }

        // 多字符串列表以单个 \0 分隔，以双 \0 结尾
        int start = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != '\0') continue;
            if (i == start) break;

            string instanceId = new(buffer, start, i - start);
            start = i + 1;

            // 仅保留物理 PCI 显卡，过滤 ToDesk / USB 虚拟显示器等 ROOT\DISPLAY 设备
            if (!instanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != CR_SUCCESS)
            {
                continue;
            }

            string name = GetStringProperty(devInst, DEVPKEY_Device_FriendlyName)
                          ?? GetStringProperty(devInst, DEVPKEY_Device_DeviceDesc)
                          ?? instanceId;
            uint? bus = GetUInt32Property(devInst, DEVPKEY_Device_BusNumber);
            // PCI 设备地址高 16 位为设备号（Device），低 16 位为功能号（Function）
            uint? addr = GetUInt32Property(devInst, DEVPKEY_Device_Address);
            uint? pciDev = addr.HasValue ? (addr.Value >> 16) & 0xFFFF : null;
            DevicePowerState state = GetPowerState(devInst);

            result.Add(new DisplayAdapterPowerInfo(instanceId, name, bus, pciDev, state));
        }

        return result;
    }

    private static DevicePowerState GetPowerState(uint devInst)
    {
        // CM_POWER_DATA 结构体在 64 位 Windows 上固定为 56 字节，偏移 4 处为 PD_MostRecentPowerState (uint)
        byte[] buf = new byte[128];
        uint size = (uint)buf.Length;
        if (CM_Get_DevNode_PropertyW(devInst, in DEVPKEY_Device_PowerData, out _, buf, ref size, 0) == CR_SUCCESS
            && size >= 8)
        {
            uint raw = BitConverter.ToUInt32(buf, 4);
            if (raw <= 4)
            {
                return (DevicePowerState)raw;
            }
        }

        return DevicePowerState.Unspecified;
    }

    private static uint? GetUInt32Property(uint devInst, DevPropKey key)
    {
        byte[] buf = new byte[4];
        uint size = 4;
        if (CM_Get_DevNode_PropertyW(devInst, in key, out _, buf, ref size, 0) == CR_SUCCESS && size == 4)
        {
            return BitConverter.ToUInt32(buf, 0);
        }
        return null;
    }

    private static string? GetStringProperty(uint devInst, DevPropKey key)
    {
        uint size = 0;
        _ = CM_Get_DevNode_PropertyW(devInst, in key, out _, null, ref size, 0);
        if (size < 2 || size > 4096) return null;

        byte[] buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, in key, out _, buf, ref size, 0) != CR_SUCCESS)
        {
            return null;
        }

        return Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
    }
}
