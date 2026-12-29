using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 追踪 Windows 11 任务栏位置、DPI、深浅色主题、全屏遮挡状态与 Z-order。
/// 关键机制：除监听前台切换外，专门针对 explorer.exe 订阅 EVENT_OBJECT_SHOW..REORDER，
/// 当鼠标悬浮任务栏图标弹出预览缩略图并抬升 Shell_TrayWnd 时，毫秒级将常驻条夹回“预览窗下方、任务栏正上方”。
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
        uint Dpi,
        bool IsAutoHideCollapsed)
    {
        public double Scale => Dpi / 96.0;
        public string DisplayLabel => IsPrimary ? $"{DeviceName} (主显示器)" : DeviceName;
    }

    private IntPtr _foregroundHook;
    private IntPtr _explorerHook;
    private uint _hookedExplorerPid;
    private NativeMethods.WinEventDelegate? _foregroundCallback;
    private NativeMethods.WinEventDelegate? _explorerCallback;

    public event Action? EnvironmentChanged;
    public event Action? TaskbarZOrderPossiblyChanged;

    public void StartTracking()
    {
        if (_foregroundHook == IntPtr.Zero)
        {
            // 保持委托字段引用防止被 GC 回收导致原生回调崩溃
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

        EnsureExplorerHookAttached();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    /// <summary>
    /// 绑定或重绑 explorer.exe 窗口显示/重排事件钩子（Explorer 重启后 PID 会变，需自动重挂）
    /// </summary>
    public void EnsureExplorerHookAttached()
    {
        IntPtr primaryTaskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (primaryTaskbar == IntPtr.Zero) return;

        _ = NativeMethods.GetWindowThreadProcessId(primaryTaskbar, out uint explorerPid);
        if (explorerPid == 0 || (explorerPid == _hookedExplorerPid && _explorerHook != IntPtr.Zero))
        {
            return;
        }

        if (_explorerHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_explorerHook);
            _explorerHook = IntPtr.Zero;
        }

        _explorerCallback = OnExplorerWindowEvent;
        _explorerHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_SHOW,
            NativeMethods.EVENT_OBJECT_REORDER,
            IntPtr.Zero,
            _explorerCallback,
            explorerPid,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        _hookedExplorerPid = _explorerHook != IntPtr.Zero ? explorerPid : 0;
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
        EnvironmentChanged?.Invoke();
    }

    private void OnExplorerWindowEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        // 只关注顶层窗口显示、隐藏或 Z-order 重排（例如 TaskListThumbnailWnd 悬浮预览弹窗出现/消失）
        if (idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;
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
            Dpi: dpi,
            IsAutoHideCollapsed: collapsed);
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

    public static bool IsFullscreenAppActiveOnMonitor(MonitorTaskbarInfo target, IntPtr selfHwnd)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == selfHwnd || !NativeMethods.IsWindowVisible(fg) || NativeMethods.IsIconic(fg))
        {
            return false;
        }

        string className = NativeMethods.GetWindowClassName(fg);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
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

    /// <summary>
    /// 将常驻条精准维持在任务栏正上方（同时位于缩略图预览窗、开始菜单等系统浮层下方）。
    /// 仅当检测到任务栏已跑到本窗口前面时才调整 Z-order，避免平时无谓重排。
    /// </summary>
    public static void EnsureAboveTaskbar(IntPtr overlayHwnd, IntPtr taskbarHwnd)
    {
        if (overlayHwnd == IntPtr.Zero || taskbarHwnd == IntPtr.Zero) return;
        if (!IsWindowAbove(taskbarHwnd, overlayHwnd)) return;

        // 先尝试插到“紧贴任务栏正上方”的位置（即任务栏前驱窗口的正后方），不遮挡预览窗与开始菜单
        IntPtr prevOfTaskbar = NativeMethods.GetWindow(taskbarHwnd, NativeMethods.GW_HWNDPREV);
        IntPtr insertAfter = (prevOfTaskbar != IntPtr.Zero && prevOfTaskbar != overlayHwnd)
            ? prevOfTaskbar
            : NativeMethods.HWND_TOPMOST;

        NativeMethods.SetWindowPos(
            overlayHwnd,
            insertAfter,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        // 若因跨 Z-order band 导致定向插入未越过任务栏，则回退 HWND_TOPMOST 兜底确保不消失
        if (IsWindowAbove(taskbarHwnd, overlayHwnd))
        {
            NativeMethods.SetWindowPos(
                overlayHwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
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

        if (_explorerHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_explorerHook);
            _explorerHook = IntPtr.Zero;
            _explorerCallback = null;
            _hookedExplorerPid = 0;
        }

        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
            _foregroundCallback = null;
        }
    }
}
