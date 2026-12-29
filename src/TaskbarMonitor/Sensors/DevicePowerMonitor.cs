using System.Runtime.InteropServices;
using System.Text;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 通过 Windows Configuration Manager (cfgmgr32.dll) 读取物理显示设备的电源状态（D0/D3）。
/// 缓存物理显卡静态元信息（InstanceId、名称、PCI Bus/Dev、devInst 句柄），默认每 10 个采样周期重扫一次设备列表，
/// 平时每秒快路径仅读取 56 字节 DEVPKEY_Device_PowerData 内核缓存，零字符串分配、零硬件唤醒。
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

    private sealed record CachedAdapter(
        uint DevInst,
        string InstanceId,
        string FriendlyName,
        uint? PciBus,
        uint? PciDevice);

    private const string DisplayClassGuidString = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    // 来自 WDK devpkey.h：DEVPKEY_Device_PowerData = {a45c254e-df1c-4efd-8020-67d146a850e0}, 32
    private static readonly DevPropKey DEVPKEY_Device_PowerData = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 32);

    private static readonly DevPropKey DEVPKEY_Device_FriendlyName = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);

    private static readonly DevPropKey DEVPKEY_Device_DeviceDesc = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2);

    private static readonly DevPropKey DEVPKEY_Device_BusNumber = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 23);

    private static readonly DevPropKey DEVPKEY_Device_Address = new(
        new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 30);

    private const uint CM_GETIDLIST_FILTER_CLASS = 0x00000200;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
    private const int CR_SUCCESS = 0;
    private const int CR_BUFFER_SMALL = 0x0000001A;

    private readonly byte[] _powerBuf = new byte[128];
    private readonly Dictionary<string, DevicePowerState> _lastPowerStates = new(StringComparer.OrdinalIgnoreCase);
    private List<CachedAdapter> _cachedAdapters = [];
    private bool _hasScanned;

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
    /// 读取所有在位物理 PCI 显示适配器及其最新电源状态；仅在首次、forceRescan 或缓存句柄失效时重新枚举
    /// </summary>
    public List<DisplayAdapterPowerInfo> GetPhysicalDisplayAdapters(bool forceRescan = false)
    {
        bool rescanned = false;
        if (!_hasScanned || forceRescan)
        {
            if (TryScanPhysicalAdapters(out var scanned))
            {
                _cachedAdapters = scanned;
                _hasScanned = true;
                rescanned = true;
            }
            else if (!_hasScanned)
            {
                _hasScanned = true;
            }
        }

        var result = new List<DisplayAdapterPowerInfo>(_cachedAdapters.Count);
        bool anyHandleFailed = false;
        foreach (var item in _cachedAdapters)
        {
            var state = ReadPowerStateWithFallback(item.DevInst, item.InstanceId, out bool ok);
            if (!ok) anyHandleFailed = true;
            result.Add(new DisplayAdapterPowerInfo(
                item.InstanceId,
                item.FriendlyName,
                item.PciBus,
                item.PciDevice,
                state));
        }

        // 显卡驱动重置或外接显卡热插拔会使旧 devInst 失效，检测到读取失败时立即自愈重扫一次
        if (anyHandleFailed && !rescanned && TryScanPhysicalAdapters(out var refreshed))
        {
            _cachedAdapters = refreshed;
            result.Clear();
            foreach (var item in _cachedAdapters)
            {
                var state = ReadPowerStateWithFallback(item.DevInst, item.InstanceId, out _);
                result.Add(new DisplayAdapterPowerInfo(
                    item.InstanceId,
                    item.FriendlyName,
                    item.PciBus,
                    item.PciDevice,
                    state));
            }
        }

        return result;
    }

    private static bool TryScanPhysicalAdapters(out List<CachedAdapter> list)
    {
        list = [];
        uint flags = CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT;
        char[]? buffer = null;

        // 热插拔期间设备列表长度可能瞬态增长返回 CR_BUFFER_SMALL，最多重试 3 次，失败时保留旧缓存不清空显卡列表
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out uint listLen, DisplayClassGuidString, flags) != CR_SUCCESS)
            {
                return false;
            }
            if (listLen <= 1)
            {
                return true;
            }

            buffer = new char[listLen];
            int rc = CM_Get_Device_ID_ListW(DisplayClassGuidString, buffer, listLen, flags);
            if (rc == CR_SUCCESS) break;
            if (rc != CR_BUFFER_SMALL) return false;
            buffer = null;
        }

        if (buffer is null) return false;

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
            uint? addr = GetUInt32Property(devInst, DEVPKEY_Device_Address);
            uint? pciDev = addr.HasValue ? (addr.Value >> 16) & 0xFFFF : null;

            list.Add(new CachedAdapter(devInst, instanceId, name, bus, pciDev));
        }

        return true;
    }

    private DevicePowerState ReadPowerStateWithFallback(uint devInst, string instanceId, out bool succeeded)
    {
        uint size = (uint)_powerBuf.Length;
        if (CM_Get_DevNode_PropertyW(devInst, in DEVPKEY_Device_PowerData, out _, _powerBuf, ref size, 0) == CR_SUCCESS
            && size >= 8)
        {
            succeeded = true;
            uint raw = BitConverter.ToUInt32(_powerBuf, 4);
            var parsed = raw <= 4 ? (DevicePowerState)raw : DevicePowerState.Unspecified;
            if (parsed != DevicePowerState.Unspecified)
            {
                _lastPowerStates[instanceId] = parsed;
            }
            return parsed;
        }

        succeeded = false;
        // 若该显卡此前已知处于 D3 休眠态，瞬态读取失败时保守维持 D3 判定，绝不误判为活跃态触发 NVML/LHM 唤醒
        return _lastPowerStates.TryGetValue(instanceId, out var prev) && prev >= DevicePowerState.D3
            ? prev
            : DevicePowerState.Unspecified;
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
