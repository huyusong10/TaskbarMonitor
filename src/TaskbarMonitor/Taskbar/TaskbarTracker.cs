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
    private IntPtr _explorerHook;
    private uint _hookedExplorerPid;
    private long _lastExplorerSignalTickMs;
    private NativeMethods.WinEventDelegate? _foregroundCallback;
    private NativeMethods.WinEventDelegate? _explorerCallback;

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

        EnsureExplorerHookAttached();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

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
        if (idObject != NativeMethods.OBJID_WINDOW || hwnd == IntPtr.Zero) return;

        // 仅放行任务栏与任务栏浮层相关类名，过滤资源管理器文件窗口与桌面图标的大量无关事件风暴
        string cls = NativeMethods.GetWindowClassName(hwnd);
        if (cls is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "TaskListThumbnailWnd" or "Xaml_WindowedPopupClass" or "Windows.UI.Core.CoreWindow"))
        {
            return;
        }

        // 80ms 节流，避免连续动画帧阻塞 UI 线程鼠标输入
        long now = Environment.TickCount64;
        if (now - _lastExplorerSignalTickMs < 80) return;
        _lastExplorerSignalTickMs = now;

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

    public static void EnsureAboveTaskbar(IntPtr overlayHwnd, IntPtr taskbarHwnd)
    {
        if (overlayHwnd == IntPtr.Zero || taskbarHwnd == IntPtr.Zero) return;
        if (!IsWindowAbove(taskbarHwnd, overlayHwnd)) return;

        IntPtr prevOfTaskbar = NativeMethods.GetWindow(taskbarHwnd, NativeMethods.GW_HWNDPREV);
        IntPtr insertAfter = (prevOfTaskbar != IntPtr.Zero && prevOfTaskbar != overlayHwnd)
            ? prevOfTaskbar
            : NativeMethods.HWND_TOPMOST;

        NativeMethods.SetWindowPos(
            overlayHwnd,
            insertAfter,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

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
