using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 追踪 Windows 11 任务栏位置、右侧托盘区边界（TrayNotifyWnd）、DPI、深浅色主题、全屏遮挡与 Z-order。
/// 针对 explorer.exe 订阅 EVENT_OBJECT_SHOW..REORDER，鼠标悬浮任务栏图标弹缩略图时毫秒级保持常驻条在任务栏正上方。
/// </summary>
internal sealed class TaskbarTracker : IDisposable
{
    public sealed record MonitorTaskbarInfo(
        string DeviceName,
        bool IsPrimary,
        IntPtr MonitorHandle,
        IntPtr TaskbarHandle,
        NativeMethods.RECT MonitorRectPx,
        NativeMethods.RECT TaskbarRectPx,
        int? TrayAreaLeftPx,
        uint Dpi,
        bool IsAutoHideCollapsed)
    {
        public double Scale => Dpi / 96.0;
        public string DisplayLabel => IsPrimary ? $"{DeviceName} (主显示器)" : DeviceName;
    }

    private IntPtr _foregroundHook;
    private IntPtr _switchMinimizeHook;
    private IntPtr _explorerCaptureHook;
    private IntPtr _explorerObjectHook;
    private uint _hookedExplorerPid;
    private NativeMethods.WinEventDelegate? _foregroundCallback;
    private NativeMethods.WinEventDelegate? _switchMinimizeCallback;
    private NativeMethods.WinEventDelegate? _explorerCaptureCallback;
    private NativeMethods.WinEventDelegate? _explorerObjectCallback;

    public event Action? EnvironmentChanged;
    public event Action? TaskbarZOrderPossiblyChanged;

    public void StartTracking()
    {
        if (_foregroundHook == IntPtr.Zero)
        {
            _foregroundCallback = OnForegroundEvent;
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _foregroundCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        }

        if (_switchMinimizeHook == IntPtr.Zero)
        {
            // 监听 Alt+Tab 切窗与点任务栏最小化/还原，覆盖不触发 foreground 变更的壳层切换路径
            _switchMinimizeCallback = OnSwitchOrMinimizeEvent;
            _switchMinimizeHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_SWITCHSTART,
                NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
                IntPtr.Zero,
                _switchMinimizeCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        }

        EnsureExplorerHookAttached();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    public void EnsureExplorerHookAttached()
    {
        IntPtr primaryTaskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (primaryTaskbar == IntPtr.Zero) return;

        _ = NativeMethods.GetWindowThreadProcessId(primaryTaskbar, out uint explorerPid);
        if (explorerPid == 0 || (explorerPid == _hookedExplorerPid && _explorerObjectHook != IntPtr.Zero && _explorerCaptureHook != IntPtr.Zero))
        {
            return;
        }

        UnhookExplorerHooks();

        // 订阅 explorer.exe 的鼠标捕获起止事件：点击任务栏应用图标切窗瞬间即可微秒级纠偏，不丢事件
        _explorerCaptureCallback = OnExplorerCaptureEvent;
        _explorerCaptureHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_CAPTURESTART,
            NativeMethods.EVENT_SYSTEM_CAPTUREEND,
            IntPtr.Zero,
            _explorerCaptureCallback,
            explorerPid,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

        _explorerObjectCallback = OnExplorerObjectEvent;
        _explorerObjectHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_SHOW,
            NativeMethods.EVENT_OBJECT_FOCUS,
            IntPtr.Zero,
            _explorerObjectCallback,
            explorerPid,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

        _hookedExplorerPid = (_explorerObjectHook != IntPtr.Zero || _explorerCaptureHook != IntPtr.Zero) ? explorerPid : 0;
    }

    private void UnhookExplorerHooks()
    {
        if (_explorerCaptureHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_explorerCaptureHook);
            _explorerCaptureHook = IntPtr.Zero;
            _explorerCaptureCallback = null;
        }
        if (_explorerObjectHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_explorerObjectHook);
            _explorerObjectHook = IntPtr.Zero;
            _explorerObjectCallback = null;
        }
        _hookedExplorerPid = 0;
    }

    private void OnForegroundEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        // WINEVENT_OUTOFCONTEXT 回调本身就在 UI 线程执行：先同步做微秒级 Z-order 纠偏，再异步合并环境检查
        TaskbarZOrderPossiblyChanged?.Invoke();
        EnvironmentChanged?.Invoke();
    }

    private void OnSwitchOrMinimizeEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        TaskbarZOrderPossiblyChanged?.Invoke();
        if (eventType is NativeMethods.EVENT_SYSTEM_SWITCHEND or NativeMethods.EVENT_SYSTEM_MINIMIZEEND)
        {
            EnvironmentChanged?.Invoke();
        }
    }

    private void OnExplorerCaptureEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        // EnsureAboveTaskbar 在未被压住时仅做一次 GetWindow 链巡检即返回，零 SetWindowPos 开销，无需 80ms 丢事件节流
        TaskbarZOrderPossiblyChanged?.Invoke();
    }

    private void OnExplorerObjectEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;

        // 仅放行任务栏与任务栏浮层相关类名，过滤文件资源管理器窗口与桌面图标事件风暴
        string cls = NativeMethods.GetWindowClassName(hwnd);
        if (cls is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TaskListThumbnailWnd"
            or "Xaml_WindowedPopupClass" or "Windows.UI.Core.CoreWindow"
            or "Windows.UI.Composition.DesktopWindowContentBridge" or "Shell_InputSwitchTopLevelWindow"))
        {
            return;
        }

        TaskbarZOrderPossiblyChanged?.Invoke();
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        NativeContextMenu.RefreshSystemTheme();
        EnvironmentChanged?.Invoke();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        EnvironmentChanged?.Invoke();
    }

    public static List<MonitorTaskbarInfo> EnumerateTaskbars()
    {
        var list = new List<MonitorTaskbarInfo>();
        bool isAutoHide = IsTaskbarAutoHideEnabled();

        IntPtr primaryTaskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (primaryTaskbar != IntPtr.Zero)
        {
            var info = BuildInfo(primaryTaskbar, isPrimary: true, isAutoHide);
            if (info is not null) list.Add(info);
        }

        IntPtr sec = IntPtr.Zero;
        while ((sec = NativeMethods.FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            var info = BuildInfo(sec, isPrimary: false, isAutoHide);
            if (info is not null && list.All(x => x.MonitorHandle != info.MonitorHandle))
            {
                list.Add(info);
            }
        }

        return list;
    }

    public static MonitorTaskbarInfo? GetTargetTaskbar(string? preferredDeviceName)
    {
        var all = EnumerateTaskbars();
        if (all.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(preferredDeviceName))
        {
            var matched = all.FirstOrDefault(x =>
                x.DeviceName.Equals(preferredDeviceName, StringComparison.OrdinalIgnoreCase));
            if (matched is not null) return matched;
        }

        return all.FirstOrDefault(x => x.IsPrimary) ?? all[0];
    }

    private static MonitorTaskbarInfo? BuildInfo(IntPtr taskbarHwnd, bool isPrimary, bool isAutoHide)
    {
        if (!NativeMethods.GetWindowRect(taskbarHwnd, out var tbRect))
        {
            return null;
        }

        IntPtr hMon = NativeMethods.MonitorFromWindow(taskbarHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var monInfo = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
        if (hMon == IntPtr.Zero || !NativeMethods.GetMonitorInfo(hMon, ref monInfo))
        {
            return null;
        }

        uint dpi = NativeMethods.GetMonitorDpi(hMon);
        int? trayLeftPx = FindTrayAreaLeftPx(taskbarHwnd, tbRect, isPrimary);

        int visibleTop = Math.Max(tbRect.Top, monInfo.rcMonitor.Top);
        int visibleBottom = Math.Min(tbRect.Bottom, monInfo.rcMonitor.Bottom);
        bool collapsed = isAutoHide && (visibleBottom - visibleTop < 12 || !NativeMethods.IsWindowVisible(taskbarHwnd));

        return new MonitorTaskbarInfo(
            DeviceName: monInfo.szDevice,
            IsPrimary: isPrimary,
            MonitorHandle: hMon,
            TaskbarHandle: taskbarHwnd,
            MonitorRectPx: monInfo.rcMonitor,
            TaskbarRectPx: tbRect,
            TrayAreaLeftPx: trayLeftPx,
            Dpi: dpi,
            IsAutoHideCollapsed: collapsed);
    }

    /// <summary>
    /// 读取系统托盘区左边缘物理坐标，供“靠右（托盘左侧）”停靠模式精准锚定且永不遮挡托盘与时钟
    /// </summary>
    private static int? FindTrayAreaLeftPx(IntPtr taskbarHwnd, NativeMethods.RECT tbRect, bool isPrimary)
    {
        if (isPrimary)
        {
            IntPtr trayWnd = NativeMethods.FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
            if (trayWnd != IntPtr.Zero && NativeMethods.GetWindowRect(trayWnd, out var trayRect))
            {
                if (trayRect.Width > 20 && trayRect.Left > tbRect.Left && trayRect.Left < tbRect.Right)
                {
                    return trayRect.Left;
                }
            }
        }
        else
        {
            // 副屏任务栏优先查时钟区，找不到时由调用方按 DPI 预留右侧时钟宽度
            IntPtr clockWnd = NativeMethods.FindWindowEx(taskbarHwnd, IntPtr.Zero, "ClockButton", null);
            if (clockWnd != IntPtr.Zero && NativeMethods.GetWindowRect(clockWnd, out var clockRect))
            {
                if (clockRect.Width > 20 && clockRect.Left > tbRect.Left && clockRect.Left < tbRect.Right)
                {
                    return clockRect.Left;
                }
            }
        }

        return null;
    }

    public static bool IsTaskbarAutoHideEnabled()
    {
        var data = new NativeMethods.APPBARDATA
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.APPBARDATA>()
        };
        uint state = NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETSTATE, ref data);
        return (state & NativeMethods.ABS_AUTOHIDE) != 0;
    }

    public static bool IsSystemTaskbarLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int val)
            {
                return val != 0;
            }
        }
        catch
        {
            // 读取失败默认按深色主题处理
        }
        return false;
    }

    public static bool IsFullscreenAppActiveOnMonitor(MonitorTaskbarInfo target, IntPtr selfHwnd, IntPtr popoverHwnd)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == selfHwnd || fg == popoverHwnd || !NativeMethods.IsWindowVisible(fg) || NativeMethods.IsIconic(fg))
        {
            return false;
        }

        string className = NativeMethods.GetWindowClassName(fg);
        // 排除桌面、任务栏、Alt+Tab 切换器、开始菜单、搜索与输入法覆盖层：
        // 这些 Win11 壳层窗口的矩形常占满全屏，不能误判为全屏游戏/视频，否则切窗口必闪
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "TaskSwitcherWnd"
            or "ForegroundStaging" or "Windows.UI.Core.CoreWindow"
            or "Shell_InputSwitchTopLevelWindow" or "NarratorHelperWindow")
        {
            return false;
        }

        // 排除工具窗与被 DWM 隐藏（Cloaked）的挂起窗口，避免辅助浮层或幽灵 UWP 窗触发误隐藏
        nint exStyle = NativeMethods.GetWindowLongPtr(fg, NativeMethods.GWL_EXSTYLE);
        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        if (NativeMethods.DwmGetWindowAttribute(fg, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return false;
        }

        IntPtr fgMon = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (fgMon != target.MonitorHandle)
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(fg, out var fgRect))
        {
            return false;
        }

        var mon = target.MonitorRectPx;
        const int tolerancePx = 2;
        bool coversMonitor = fgRect.Left <= mon.Left + tolerancePx &&
                             fgRect.Top <= mon.Top + tolerancePx &&
                             fgRect.Right >= mon.Right - tolerancePx &&
                             fgRect.Bottom >= mon.Bottom - tolerancePx;
        if (coversMonitor)
        {
            return true;
        }

        if (NativeMethods.SHQueryUserNotificationState(out var state) == 0 &&
            state is NativeMethods.QueryUserNotificationState.QUNS_RUNNING_D3D_FULL_SCREEN
                  or NativeMethods.QueryUserNotificationState.QUNS_PRESENTATION_MODE)
        {
            return true;
        }

        return false;
    }

    public static bool EnsureAboveTaskbar(IntPtr overlayHwnd, IntPtr taskbarHwnd)
    {
        if (overlayHwnd == IntPtr.Zero || taskbarHwnd == IntPtr.Zero) return false;
        if (!IsWindowAbove(taskbarHwnd, overlayHwnd)) return false;

        // 直接置顶到 ZBID_DESKTOP 的 HWND_TOPMOST，并用 SWP_NOCOPYBITS | SWP_NOSENDCHANGING 消除位图拷贝闪烁：
        // 不能插在 GetWindow(taskbar, GW_HWNDPREV) 后方，因为实测该句柄常是 Shell_TrayWnd 拥有的 tooltips/popup，
        // 把常驻条夹进 owner 组内部会导致 Win32 每次刷新任务栏时把 Shell_TrayWnd 重新顶回常驻条上方。
        // Win11 开始菜单/搜索/控制中心位于更高系统 Z-order band，不会被普通 HWND_TOPMOST 遮挡。
        NativeMethods.SetWindowPos(
            overlayHwnd,
            NativeMethods.HWND_TOPMOST,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE
            | NativeMethods.SWP_NOCOPYBITS | NativeMethods.SWP_NOSENDCHANGING);
        return true;
    }

    private static bool IsWindowAbove(IntPtr candidateAbove, IntPtr reference)
    {
        IntPtr cursor = NativeMethods.GetWindow(reference, NativeMethods.GW_HWNDPREV);
        int guard = 0;
        while (cursor != IntPtr.Zero && guard++ < 128)
        {
            if (cursor == candidateAbove) return true;
            cursor = NativeMethods.GetWindow(cursor, NativeMethods.GW_HWNDPREV);
        }
        return false;
    }

    public static void ApplyOverlayWindowStyles(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        nint exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        exStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, exStyle);
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        UnhookExplorerHooks();

        if (_switchMinimizeHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_switchMinimizeHook);
            _switchMinimizeHook = IntPtr.Zero;
            _switchMinimizeCallback = null;
        }

        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
            _foregroundCallback = null;
        }
    }
}
