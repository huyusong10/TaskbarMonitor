using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 追踪 Windows 11 任务栏句柄、位置、右侧托盘左缘（TrayNotifyWnd）、多屏 DPI 与系统深浅主题。
/// 采用方案 C（同权限原生 WS_CHILD 嵌入 Shell_TrayWnd）后，切窗口、悬浮与全屏避让均由 Windows 任务栏原生承接，
/// 彻底省去易引发闪烁的 Z-order 抢夺钩子与轮询。
/// </summary>
internal sealed class TaskbarTracker : IDisposable
{
    public sealed record MonitorTaskbarInfo(
        string DeviceName,
        bool IsPrimary,
        IntPtr MonitorHandle,
        IntPtr TaskbarHandle,
        NativeMethods.RECT MonitorRectPx,
        NativeMethods.RECT MonitorWorkAreaPx,
        NativeMethods.RECT TaskbarRectPx,
        int? TrayAreaLeftPx,
        uint Dpi)
    {
        public double Scale => Math.Max(1.0, Dpi / 96.0);
        public string DisplayLabel => IsPrimary ? $"{DeviceName} (主显示器)" : DeviceName;
    }

    public event Action? EnvironmentChanged;

    public void StartTracking()
    {
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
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

        IntPtr primaryTaskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
        if (primaryTaskbar != IntPtr.Zero)
        {
            var info = BuildInfo(primaryTaskbar, isPrimary: true);
            if (info is not null) list.Add(info);
        }

        IntPtr sec = IntPtr.Zero;
        while ((sec = NativeMethods.FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            var info = BuildInfo(sec, isPrimary: false);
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

    private static MonitorTaskbarInfo? BuildInfo(IntPtr taskbarHwnd, bool isPrimary)
    {
        // 关闭多屏任务栏后 Shell_SecondaryTrayWnd 常被设为不可见而非销毁，副屏必须校验可见性防挂载到隐藏父窗失联
        if (!isPrimary && !NativeMethods.IsWindowVisible(taskbarHwnd))
        {
            return null;
        }

        if (!NativeMethods.GetWindowRect(taskbarHwnd, out var tbRect) || tbRect.Width <= 0 || tbRect.Height <= 0)
        {
            return null;
        }

        IntPtr hMon = NativeMethods.MonitorFromWindow(taskbarHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var monInfo = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>() };
        if (hMon == IntPtr.Zero || !NativeMethods.GetMonitorInfo(hMon, ref monInfo))
        {
            return null;
        }

        uint dpi = NativeMethods.GetEffectiveWindowDpi(taskbarHwnd, hMon);
        int? trayLeftPx = FindTrayAreaLeftPx(taskbarHwnd, tbRect, isPrimary);

        return new MonitorTaskbarInfo(
            DeviceName: monInfo.szDevice,
            IsPrimary: isPrimary,
            MonitorHandle: hMon,
            TaskbarHandle: taskbarHwnd,
            MonitorRectPx: monInfo.rcMonitor,
            MonitorWorkAreaPx: monInfo.rcWork,
            TaskbarRectPx: tbRect,
            TrayAreaLeftPx: trayLeftPx,
            Dpi: dpi);
    }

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

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }
}
