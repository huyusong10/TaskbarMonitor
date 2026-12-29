using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Ipc;

internal sealed record SensorPipeCommand(
    string Cmd,
    int? IntervalMs = null,
    bool? DetailOpen = null,
    DetailSectionKind? DetailScope = null,
    string? DetailDeviceId = null,
    bool? StartupEnable = null,
    int? RequestId = null);

internal sealed record SensorPipeMessage(
    string Type,
    HardwareSnapshot? Snapshot = null,
    string? DiagnosticSummary = null,
    bool? StartupEnabled = null,
    bool? StartupOk = null,
    string? StartupError = null,
    bool? IsElevatedAgent = null,
    int? RequestId = null);

/// <summary>
/// 双进程命名管道协议与安全句柄构造：
/// - 管道名按 Windows Session ID 与 UI 用户 SID 摘要隔离，支持同账号与跨账号 UAC 且杜绝多用户冲突；
/// - 服务端强制 FILE_FLAG_FIRST_PIPE_INSTANCE、PIPE_REJECT_REMOTE_CLIENTS 与 nMaxInstances=1，
///   仅赋予目标用户 GRGW（无 WRITE_DAC/WRITE_OWNER），并在连接后以 GetNamedPipeClientProcessId 鉴权对端身份；
/// - 按行分隔 JSON（NDJSON），单行格式损坏容错忽略不中断整条连接。
/// </summary>
internal static class SensorPipeProtocol
{
    public static string PipeName => GetPipeName();

    public static string GetPipeName(string? explicitUserSid = null)
    {
        int sessionId = Process.GetCurrentProcess().SessionId;
        string userSid = !string.IsNullOrWhiteSpace(explicitUserSid)
            ? explicitUserSid
            : ProcessElevationHelper.GetCurrentUserSid();
        return BuildSessionScopedPipeName(sessionId, userSid);
    }

    private const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    private const uint FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint PIPE_TYPE_BYTE = 0x00000000;
    private const uint PIPE_READMODE_BYTE = 0x00000000;
    private const uint PIPE_WAIT = 0x00000000;
    private const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;
    private const uint SDDL_REVISION_1 = 1;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// 按登录会话号与用户 SID 摘要生成确定性管道名：同会话同用户的普通权限 UI 与高权限代理算出同一名称，跨用户/跨会话互不干扰。
    /// </summary>
    internal static string BuildSessionScopedPipeName(int sessionId, string userSid)
    {
        string sidHex = ComputeSidHashHex(userSid);
        return $"TaskbarMonitor_SensorPipe_v3_s{sessionId}_{sidHex}";
    }

    internal static string ComputeSidHashHex(string userSid)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(userSid));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    public static bool TryGetConnectedClientPid(NamedPipeServerStream server, out uint clientPid)
    {
        clientPid = 0;
        try
        {
            return GetNamedPipeClientProcessId(server.SafePipeHandle, out clientPid) && clientPid != 0;
        }
        catch
        {
            return false;
        }
    }

    public static NamedPipeServerStream CreateSecuredServerStream(string? targetClientUserSid = null)
    {
        string sddl = ProcessElevationHelper.BuildCurrentUserMediumPipeSddl(targetClientUserSid);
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

            const int errorAccessDenied = 5;
            const int errorPipeBusy = 231;
            string fullPipePath = @"\\.\pipe\" + GetPipeName(targetClientUserSid);

            // 快速重启时旧代理的内核管道句柄可能尚有数十毫秒延迟回收，对瞬态占用短重试最多 2 秒避免新代理异常退出
            long deadline = Environment.TickCount64 + 2000;
            while (true)
            {
                SafePipeHandle handle = CreateNamedPipeW(
                    fullPipePath,
                    PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
                    PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                    nMaxInstances: 1,
                    nOutBufferSize: 65536,
                    nInBufferSize: 16384,
                    nDefaultTimeOut: 0,
                    ref sa);

                if (!handle.IsInvalid)
                {
                    return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
                }

                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                if ((err == errorAccessDenied || err == errorPipeBusy) && Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(100);
                    continue;
                }

                throw new IOException($"创建独占命名管道失败 (err={err})");
            }
        }
        finally
        {
            _ = LocalFree(pSd);
        }
    }

    public static string SerializeCommand(SensorPipeCommand cmd) => JsonSerializer.Serialize(cmd, JsonOptions);

    public static SensorPipeCommand? DeserializeCommand(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<SensorPipeCommand>(line, JsonOptions);
        }
        catch (JsonException ex)
        {
            AppLogger.Warn("忽略格式异常的管道指令行", ex);
            return null;
        }
    }

    public static string SerializeMessage(SensorPipeMessage msg) => JsonSerializer.Serialize(msg, JsonOptions);

    public static SensorPipeMessage? DeserializeMessage(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<SensorPipeMessage>(line, JsonOptions);
        }
        catch (JsonException ex)
        {
            AppLogger.Warn("忽略格式异常的管道消息行", ex);
            return null;
        }
    }
}
