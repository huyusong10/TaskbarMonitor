using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 追踪 Windows 11 任务栏位置、DPI、深浅色主题、全屏遮挡状态与 Z-order，
/// 让透明无边框窗口以非侵入方式稳定贴合在任务栏左下角。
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
    private NativeMethods.WinEventDelegate? _hookCallback;

    public event Action? EnvironmentChanged;

    public void StartTracking()
    {
        if (_foregroundHook == IntPtr.Zero)
        {
            // 保持委托字段引用防止被 GC 回收导致原生回调崩溃
            _hookCallback = OnWinEvent;
            _foregroundHook = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _hookCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        }

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void OnWinEvent(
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

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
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

        // 任务栏开启自动隐藏且几乎完全收起到屏幕外（露出高度不足 12px）时视为折叠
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
    /// 精准维护层级：仅当任务栏窗口确实跑到本窗口上方时才补一次不抢焦点的置顶，
    /// 避免在开始菜单/系统通知面板展开时与之争抢层级。
    /// </summary>
    public static void EnsureAboveTaskbar(IntPtr overlayHwnd, IntPtr taskbarHwnd)
    {
        if (overlayHwnd == IntPtr.Zero || taskbarHwnd == IntPtr.Zero) return;

        bool taskbarIsAboveUs = false;
        IntPtr cursor = NativeMethods.GetWindow(overlayHwnd, NativeMethods.GW_HWNDPREV);
        int guard = 0;
        while (cursor != IntPtr.Zero && guard++ < 64)
        {
            if (cursor == taskbarHwnd)
            {
                taskbarIsAboveUs = true;
                break;
            }
            cursor = NativeMethods.GetWindow(cursor, NativeMethods.GW_HWNDPREV);
        }

        if (taskbarIsAboveUs)
        {
            NativeMethods.SetWindowPos(
                overlayHwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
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

        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
            _hookCallback = null;
        }
    }
}
