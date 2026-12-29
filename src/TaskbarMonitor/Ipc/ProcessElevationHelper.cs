using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using TaskbarMonitor.Infrastructure;

namespace TaskbarMonitor.Ipc;

internal sealed record LaunchedProcessInfo(int Pid, SafeProcessHandle ProcessHandle);

/// <summary>
/// 管理双进程权限边界：
/// - 计划任务或管理员终端以 High IL 启动时，借用 explorer.exe 的普通用户令牌降权拉起 Medium IL UI 进程；
/// - 用户双击普通权限启动时，按需以 runas 提权拉起无头 --sensor 采集代理；
/// - 为 High IL 命名管道生成仅限当前用户 SID 且允许 Medium IL 读写的 SDDL 安全描述符。
/// </summary>
internal static class ProcessElevationHelper
{
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_DEFAULT = 0x0080;
    private const uint TOKEN_ADJUST_SESSIONID = 0x0100;
    private const int TokenUserClass = 1;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(
        IntPtr hToken,
        uint dwLogonFlags,
        string? lpApplicationName,
        [In, Out] char[] lpCommandLine,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        [Out] char[] lpExeName,
        ref uint lpdwSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr pSid, out IntPtr ptrSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 获取当前登录用户 SID；无法识别时拒绝继续，防止降级放宽命名管道 ACL。
    /// </summary>
    internal static string GetCurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string? sid = identity.User?.Value;
        if (string.IsNullOrWhiteSpace(sid))
        {
            throw new InvalidOperationException("无法获取当前用户 SID，拒绝构建未隔离命名管道");
        }
        return sid;
    }

    /// <summary>
    /// 构造最小权限命名管道 SDDL：
    /// - SY（SYSTEM）与 BA（Administrators）保留完全控制（GA）；
    /// - 目标用户 SID 仅授予读写（GRGW），严禁授予 WRITE_DAC/WRITE_OWNER 等完全控制权；
    /// - 附加 Medium 强制完整性标签（ML;;NW;;;ME），允许同用户 Medium IL UI 通信同时阻断 Low IL 沙箱。
    /// </summary>
    internal static string BuildCurrentUserMediumPipeSddl(string? explicitUserSid = null)
    {
        string sid = !string.IsNullOrWhiteSpace(explicitUserSid) ? explicitUserSid : GetCurrentUserSid();
        return $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;{sid})S:(ML;;NW;;;ME)";
    }

    /// <summary>
    /// 读取指定 PID 的完整可执行镜像路径，用于命名管道客户端身份校验与父进程防 PID 复用校验。
    /// </summary>
    internal static string? TryGetProcessImagePath(uint pid)
    {
        if (pid == 0) return null;
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;

        try
        {
            char[] buf = new char[1024];
            uint cap = (uint)buf.Length;
            return QueryFullProcessImageNameW(hProc, 0, buf, ref cap) ? new string(buf, 0, (int)cap) : null;
        }
        finally
        {
            _ = CloseHandle(hProc);
        }
    }

    /// <summary>
    /// 读取指定进程主令牌的用户 SID：用于标准用户通过管理员凭据跨账号 UAC 拉起 --sensor 时，
    /// 由采集代理按真实 UI 用户 SID 构造会话管道名与最小 ACL，避免跨账号连管失败。
    /// </summary>
    internal static string? TryGetProcessUserSid(uint pid)
    {
        if (pid == 0) return null;
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;

        try
        {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out IntPtr hToken)) return null;
            try
            {
                _ = GetTokenInformation(hToken, TokenUserClass, IntPtr.Zero, 0, out uint needed);
                if (needed == 0 || needed > 4096) return null;

                IntPtr buf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!GetTokenInformation(hToken, TokenUserClass, buf, needed, out _)) return null;
                    IntPtr pSid = Marshal.ReadIntPtr(buf, 0); // TOKEN_USER.User.Sid
                    if (pSid == IntPtr.Zero || !ConvertSidToStringSidW(pSid, out IntPtr pStrSid)) return null;
                    try
                    {
                        return Marshal.PtrToStringUni(pStrSid);
                    }
                    finally
                    {
                        _ = LocalFree(pStrSid);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                _ = CloseHandle(hToken);
            }
        }
        finally
        {
            _ = CloseHandle(hProc);
        }
    }

    internal static bool IsSameExecutablePath(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(pathA), Path.GetFullPath(pathB), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 在高权限进程内借用桌面 Shell（explorer.exe）的普通用户令牌降权启动 UI 进程（无 UAC 弹窗）。
    /// 冷开机时 explorer.exe 可能尚未建出 Shell 窗口，因此在上限时间内轮询等待并保留进程句柄防止 PID 复用竞态。
    /// </summary>
    public static LaunchedProcessInfo? LaunchUnelevated(string exePath, string arguments, int waitForShellTimeoutMs = 15_000)
    {
        long deadline = Environment.TickCount64 + Math.Max(0, waitForShellTimeoutMs);
        IntPtr shellWnd = GetShellWindow();
        while (shellWnd == IntPtr.Zero && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(250);
            shellWnd = GetShellWindow();
        }

        if (shellWnd == IntPtr.Zero)
        {
            AppLogger.Warn($"等待 {waitForShellTimeoutMs}ms 仍未找到桌面 Shell 窗口，无法降权拉起普通权限 UI 进程");
            return null;
        }

        _ = GetWindowThreadProcessId(shellWnd, out uint explorerPid);
        if (explorerPid == 0) return null;

        IntPtr hProc = OpenProcess(PROCESS_QUERY_INFORMATION, false, explorerPid);
        if (hProc == IntPtr.Zero)
        {
            AppLogger.Warn($"打开 explorer.exe 进程失败 (err={Marshal.GetLastWin32Error()})");
            return null;
        }

        try
        {
            if (!OpenProcessToken(hProc, TOKEN_DUPLICATE, out IntPtr hToken))
            {
                AppLogger.Warn($"读取 explorer.exe 令牌失败 (err={Marshal.GetLastWin32Error()})");
                return null;
            }

            try
            {
                const uint dupAccess = TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID;
                if (!DuplicateTokenEx(hToken, dupAccess, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out IntPtr hDupToken))
                {
                    AppLogger.Warn($"复制普通用户主令牌失败 (err={Marshal.GetLastWin32Error()})");
                    return null;
                }

                try
                {
                    var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
                    // Win32 CreateProcessWithTokenW 要求 lpCommandLine 为可原地修改且以 '\0' 结尾的字符缓冲，显式传 lpApplicationName 防路径歧义
                    string cmdStr = string.IsNullOrWhiteSpace(arguments) ? $"\"{exePath}\"" : $"\"{exePath}\" {arguments}";
                    char[] cmdLine = new char[cmdStr.Length + 1];
                    cmdStr.CopyTo(0, cmdLine, 0, cmdStr.Length);
                    string? workDir = Path.GetDirectoryName(exePath);

                    if (!CreateProcessWithTokenW(
                            hDupToken,
                            0,
                            exePath,
                            cmdLine,
                            CREATE_UNICODE_ENVIRONMENT,
                            IntPtr.Zero,
                            workDir,
                            ref si,
                            out var pi))
                    {
                        AppLogger.Warn($"CreateProcessWithTokenW 降权启动失败 (err={Marshal.GetLastWin32Error()})");
                        return null;
                    }

                    int pid = pi.dwProcessId;
                    _ = CloseHandle(pi.hThread);
                    var procHandle = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
                    AppLogger.Info($"已通过 Explorer 普通用户令牌降权启动 UI 进程 (PID={pid})");
                    return new LaunchedProcessInfo(pid, procHandle);
                }
                finally
                {
                    _ = CloseHandle(hDupToken);
                }
            }
            finally
            {
                _ = CloseHandle(hToken);
            }
        }
        finally
        {
            _ = CloseHandle(hProc);
        }
    }

    /// <summary>
    /// 在普通权限 UI 进程内按需提权启动无头 --sensor 采集代理；用户取消 UAC 时返回 null 触发优雅降级
    /// </summary>
    public static Process? LaunchElevatedSensorAgent(string exePath, int uiParentPid)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--sensor --parent-pid {uiParentPid}",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            return Process.Start(psi);
        }
        catch (Exception ex)
        {
            // 用户在 UAC 对话框点“否”会抛 Win32Exception (ERROR_CANCELLED = 1223)，静默降级即可
            AppLogger.Info($"未能拉起高权限采集代理，将使用普通权限降级模式运行: {ex.Message}");
            return null;
        }
    }
}
