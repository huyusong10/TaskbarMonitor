using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Ipc;

internal sealed record SensorPipeCommand(
    string Cmd,
    int? IntervalMs = null,
    bool? DetailOpen = null,
    DetailSectionKind? DetailScope = null,
    string? DetailDeviceId = null,
    bool? StartupEnable = null);

internal sealed record SensorPipeMessage(
    string Type,
    HardwareSnapshot? Snapshot = null,
    string? DiagnosticSummary = null,
    bool? StartupEnabled = null,
    bool? StartupOk = null,
    string? StartupError = null,
    bool? IsElevatedAgent = null);

/// <summary>
/// 双进程命名管道协议与安全句柄构造：
/// 采用按行分隔 JSON（NDJSON），高权限 --sensor 服务端创建带 Medium IL SACL 的命名管道，
/// 保证同用户普通权限 UI 进程可安全双向通信，且隔离其他账户与低权限沙箱。
/// </summary>
internal static class SensorPipeProtocol
{
    public const string PipeName = "TaskbarMonitor_SensorPipe_v2";
    private const string FullPipePath = @"\\.\pipe\" + PipeName;

    private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint PIPE_TYPE_BYTE = 0x00000000;
    private const uint PIPE_READMODE_BYTE = 0x00000000;
    private const uint PIPE_WAIT = 0x00000000;
    private const uint SDDL_REVISION_1 = 1;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out IntPtr securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    public static NamedPipeServerStream CreateSecuredServerStream()
    {
        string sddl = ProcessElevationHelper.BuildCurrentUserMediumPipeSddl();
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out IntPtr pSd, out _))
        {
            throw new IOException($"构建命名管道安全描述符失败 (err={Marshal.GetLastWin32Error()})");
        }

        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = pSd,
                bInheritHandle = false
            };

            SafePipeHandle handle = CreateNamedPipeW(
                FullPipePath,
                PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                nMaxInstances: 4,
                nOutBufferSize: 65536,
                nInBufferSize: 16384,
                nDefaultTimeOut: 0,
                ref sa);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException($"创建命名管道失败 (err={err})");
            }

            return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally
        {
            _ = LocalFree(pSd);
        }
    }

    public static string SerializeCommand(SensorPipeCommand cmd) => JsonSerializer.Serialize(cmd, JsonOptions);
    public static SensorPipeCommand? DeserializeCommand(string line) => JsonSerializer.Deserialize<SensorPipeCommand>(line, JsonOptions);
    public static string SerializeMessage(SensorPipeMessage msg) => JsonSerializer.Serialize(msg, JsonOptions);
    public static SensorPipeMessage? DeserializeMessage(string line) => JsonSerializer.Deserialize<SensorPipeMessage>(line, JsonOptions);
}
