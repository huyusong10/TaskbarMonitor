using System.IO;
using System.Runtime.InteropServices;

namespace TaskbarMonitor.Sensors;

/// <summary>
/// 直接调用随 NVIDIA 驱动安装的 nvml.dll，原生支持 RTX 40/50 系显卡且无需内核驱动。
/// 通过自定义 DllImportResolver 仅允许从 System32 或 Program Files\NVIDIA Corporation\NVSMI 加载，阻断便携目录 DLL 劫持。
/// </summary>
internal static class NvmlNative
{
    private const string NvmlDll = "nvml.dll";

    static NvmlNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(NvmlNative).Assembly, static (libraryName, _, _) =>
        {
            if (!libraryName.Equals(NvmlDll, StringComparison.OrdinalIgnoreCase))
            {
                return IntPtr.Zero;
            }

            string sysPath = Path.Combine(Environment.SystemDirectory, NvmlDll);
            if (File.Exists(sysPath) && NativeLibrary.TryLoad(sysPath, out IntPtr sysHandle))
            {
                return sysHandle;
            }

            string nvsmiPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "NVIDIA Corporation",
                "NVSMI",
                NvmlDll);
            if (File.Exists(nvsmiPath) && NativeLibrary.TryLoad(nvsmiPath, out IntPtr nvsmiHandle))
            {
                return nvsmiHandle;
            }

            return IntPtr.Zero;
        });
    }

    public const int NVML_SUCCESS = 0;
    public const int NVML_ERROR_UNINITIALIZED = 1;
    public const int NVML_ERROR_INSUFFICIENT_SIZE = 7;
    public const int NVML_ERROR_GPU_IS_LOST = 15;
    public const int NVML_ERROR_RESET_REQUIRED = 26;
    public const int NVML_TEMPERATURE_GPU = 0;
    public const int NVML_CLOCK_GRAPHICS = 0;
    public const int NVML_CLOCK_SM = 1;
    public const int NVML_CLOCK_MEM = 2;

    // NVML 在 WDDM 下对个别系统/受保护进程无法读取显存时会返回该哨兵值
    public const ulong NVML_VALUE_NOT_AVAILABLE = ulong.MaxValue;

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlProcessInfoV2
    {
        public uint Pid;
        public ulong UsedGpuMemory;
        public uint GpuInstanceId;
        public uint ComputeInstanceId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct NvmlPciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
        public string BusIdLegacy;
        public uint Domain;
        public uint Bus;
        public uint Device;
        public uint PciDeviceId;
        public uint PciSubSystemId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string BusId;
    }

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlInit_v2")]
    public static extern int Init();

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlShutdown")]
    public static extern int Shutdown();

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetCount_v2")]
    public static extern int DeviceGetCount(out uint deviceCount);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    public static extern int DeviceGetHandleByIndex(uint index, out IntPtr device);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetName")]
    public static extern int DeviceGetName(IntPtr device, [Out] byte[] name, uint length);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetPciInfo_v3")]
    public static extern int DeviceGetPciInfo(IntPtr device, out NvmlPciInfo pci);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetTemperature")]
    public static extern int DeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetPowerUsage")]
    public static extern int DeviceGetPowerUsage(IntPtr device, out uint powerMilliwatts);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetPowerManagementLimit")]
    public static extern int DeviceGetPowerManagementLimit(IntPtr device, out uint limitMilliwatts);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetClockInfo")]
    public static extern int DeviceGetClockInfo(IntPtr device, int clockType, out uint clockMHz);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetUtilizationRates")]
    public static extern int DeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetMemoryInfo")]
    public static extern int DeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetFanSpeed")]
    public static extern int DeviceGetFanSpeed(IntPtr device, out uint speedPercent);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetEncoderUtilization")]
    public static extern int DeviceGetEncoderUtilization(IntPtr device, out uint utilization, out uint samplingPeriodUs);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetDecoderUtilization")]
    public static extern int DeviceGetDecoderUtilization(IntPtr device, out uint utilization, out uint samplingPeriodUs);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetGraphicsRunningProcesses_v2")]
    public static extern int DeviceGetGraphicsRunningProcesses(IntPtr device, ref uint infoCount, [Out] NvmlProcessInfoV2[]? infos);

    [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "nvmlDeviceGetComputeRunningProcesses_v2")]
    public static extern int DeviceGetComputeRunningProcesses(IntPtr device, ref uint infoCount, [Out] NvmlProcessInfoV2[]? infos);
}
