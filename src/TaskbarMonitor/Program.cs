using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Ipc;

// 便携版高权限进程默认仅从 System32 加载系统 P/Invoke DLL，阻断从 Downloads 等可写目录劫持非 KnownDLL 系统库
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace TaskbarMonitor;

/// <summary>
/// 单可执行文件双进程入口（方案 C）：
/// 1. --sensor：以无头高权限模式运行硬件采集代理，将 WPF 启动隔离到独立不可内联方法，确保采集代理零 WPF 模块加载；
/// 2. 计划任务或管理员终端以高权限直接启动：借用 explorer.exe 令牌降权拉起 --ui 普通权限界面，自身原地切入 --sensor 代理；
/// 3. 普通用户双击启动（或带 --ui）：以普通权限运行 UI 进程，与 explorer.exe 同权限安全挂载任务栏分层子窗。
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool isSensorMode = HasFlag(args, "--sensor");
        bool isUiMode = HasFlag(args, "--ui");
        int? parentPid = ParseIntArg(args, "--parent-pid");

        if (isSensorMode)
        {
            AppLogger.ConfigureProcessLogFile("sensor-agent.log");
            return SensorAgentHost.Run(parentPid);
        }

        // 若由开机计划任务或管理员终端以高权限启动：自动降权派生普通权限 UI 进程，自身原地充当高权限采集代理
        if (!isUiMode && ProcessElevationHelper.IsCurrentProcessElevated())
        {
            // 若普通权限 UI 实例已在运行，直接唤出并复位，避免高权限入口重复派生进程
            if (TrySignalExistingUiWithoutWpf())
            {
                return 0;
            }

            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                // 提前切到采集代理独立日志，避免派生 --ui 后双进程并发写同一 app.log 互相锁文件
                AppLogger.ConfigureProcessLogFile("sensor-agent.log");
                var launched = ProcessElevationHelper.LaunchUnelevated(exePath, "--ui", waitForShellTimeoutMs: 15_000);
                if (launched is not null)
                {
                    using var uiProcessHandle = launched.ProcessHandle;
                    return SensorAgentHost.Run(parentPid: launched.Pid, parentProcessHandle: uiProcessHandle);
                }

                // 架构红线：绝不在高权限进程内强行启动 UI 并向普通权限 Shell_TrayWnd 执行 SetParent
                AppLogger.Error("等待桌面 Shell 超时且降权派生 UI 进程失败，按同权隔离约束中止启动");
                return 1;
            }
        }

        AppLogger.ConfigureProcessLogFile("app.log");
        return RunWpfUi(spawnedByElevatedParent: isUiMode);
    }

    // 在不触发 WPF 类型加载的前提下探测已有 UI 实例（先查 ActivateEvent，再查单实例互斥量兜底启动间隙）
    private static bool TrySignalExistingUiWithoutWpf()
    {
        if (TrySignalActivateEvent()) return true;

        try
        {
            if (Mutex.TryOpenExisting(@"Local\TaskbarMonitor_UI_SingleInstance_v2", out var existing))
            {
                existing.Dispose();
                // 已有 UI 正在启动窗口内，短等其注册 ActivateEvent 后唤出
                for (int i = 0; i < 10; i++)
                {
                    Thread.Sleep(50);
                    if (TrySignalActivateEvent()) break;
                }
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            // 忽略探测异常
        }

        return false;
    }

    private static bool TrySignalActivateEvent()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(@"Local\TaskbarMonitor_ActivateEvent_v1");
            ev.Set();
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 禁止内联：防止 JIT 编译 Main 时提前加载 PresentationFramework / PresentationCore，保证 --sensor 代理真正零 WPF 开销
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWpfUi(bool spawnedByElevatedParent)
    {
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new App(spawnedByElevatedParent);
        app.InitializeComponent();
        return app.Run();
    }

    private static bool HasFlag(string[] args, string flag)
    {
        foreach (string a in args)
        {
            if (a.Equals(flag, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static int? ParseIntArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int val) &&
                val > 0)
            {
                return val;
            }
        }
        return null;
    }
}
