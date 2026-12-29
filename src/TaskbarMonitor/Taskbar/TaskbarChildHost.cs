using System.Runtime.InteropServices;
using System.Windows.Interop;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Taskbar;

/// <summary>
/// 纯 Win32 分层任务栏子窗宿主（方案 C 核心）：
/// 在普通权限 UI 进程中直接以 WS_CHILD | WS_CLIPSIBLINGS | WS_EX_LAYERED 创建为 Shell_TrayWnd 的子窗，
/// 置顶于 DesktopWindowContentBridge（Win11 XAML 任务栏层）上方，通过 UpdateLayeredWindow 贴 32 位透明位图。
/// 随任务栏内核级一体抬升：切窗口、Alt+Tab、悬浮任务栏图标绝对 0 闪烁，左键与右键消息 100% 直达。
/// </summary>
internal sealed class TaskbarChildHost : IDisposable
{
    private readonly AppConfig _config;
    private readonly Action<int> _onLeftClick;
    private readonly Action _onClickCancelled;
    private readonly Action<NativeMethods.POINT> _onRightClick;
    private readonly Action _onTaskbarRecreated;
    private readonly Action _onDpiChanged;

    private readonly string _windowClassName;
    private readonly IntPtr _hInstance;
    private readonly IntPtr _arrowCursor;
    private readonly NativeMethods.WndProcDelegate _wndProcDelegate;
    private readonly HwndSource _broadcastListener;
    private readonly uint _taskbarCreatedMsgId;

    private IntPtr _childHwnd;
    private IntPtr _parentTaskbarHwnd;
    private TaskbarTracker.MonitorTaskbarInfo? _currentTaskbar;

    // 复用的 32 位预乘 BGRA 离屏 DIB 缓冲，仅尺寸变更时重建，零 GDI 句柄泄漏
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _dibBits;
    private int _dibWidth;
    private int _dibHeight;

    private bool _leftButtonDown;
    private bool _hasDragged;
    private long _lastBarInteractionTickMs;
    private NativeMethods.POINT _dragStartCursor;
    private double _dragStartOffsetDip;
    private bool _disposed;

    public IntPtr ChildHandle => _childHwnd;
    public TaskbarTracker.MonitorTaskbarInfo? CurrentTaskbar => _currentTaskbar;

    public TaskbarChildHost(
        AppConfig config,
        Action<int> onLeftClick,
        Action onClickCancelled,
        Action<NativeMethods.POINT> onRightClick,
        Action onTaskbarRecreated,
        Action onDpiChanged)
    {
        _config = config;
        _onLeftClick = onLeftClick;
        _onClickCancelled = onClickCancelled;
        _onRightClick = onRightClick;
        _onTaskbarRecreated = onTaskbarRecreated;
        _onDpiChanged = onDpiChanged;

        _hInstance = NativeMethods.GetModuleHandleW(null);
        _arrowCursor = NativeMethods.LoadCursorW(IntPtr.Zero, new IntPtr(NativeMethods.IDC_ARROW));
        _windowClassName = $"TaskbarMonitorChildHost_{Environment.ProcessId}";
        _wndProcDelegate = ChildWndProc;

        var wc = new NativeMethods.WNDCLASSEX
        {
            CbSize = (uint)Marshal.SizeOf<NativeMethods.WNDCLASSEX>(),
            LpfnWndProc = _wndProcDelegate,
            HInstance = _hInstance,
            HCursor = _arrowCursor,
            LpszClassName = _windowClassName
        };
        if (NativeMethods.RegisterClassExW(ref wc) == 0)
        {
            AppLogger.Warn($"注册任务栏子窗类失败 (err={Marshal.GetLastWin32Error()})");
        }

        // 独立隐藏顶层消息窗专门接收 Explorer 重启广播 TaskbarCreated，不干扰任务栏子窗消息队列
        _taskbarCreatedMsgId = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        _broadcastListener = new HwndSource(new HwndSourceParameters("TaskbarMonitor_BroadcastListener")
        {
            PositionX = -32000,
            PositionY = -32000,
            Width = 0,
            Height = 0,
            WindowStyle = unchecked((int)0x80000000),
            ExtendedWindowStyle = (int)NativeMethods.WS_EX_TOOLWINDOW
        });
        _broadcastListener.AddHook(BroadcastWndProc);
    }

    private IntPtr BroadcastWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsgId != 0 && (uint)msg == _taskbarCreatedMsgId)
        {
            AppLogger.Info("收到 TaskbarCreated 广播，正在重新挂载任务栏子窗");
            DestroyChildWindow();
            _onTaskbarRecreated();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 确保纯 Win32 分层子窗已挂载到目标任务栏：
    /// 稳态每秒刷新（refreshGeometry=false）仅校验窗口句柄存活，零 FindWindow/MonitorFromWindow 全枚举；
    /// 仅首次挂载、切屏、DPI 变化、Explorer 重启或靠右定时校对托盘宽度时传 refreshGeometry=true 刷新任务栏几何。
    /// </summary>
    public bool EnsureAttachedToTaskbar(bool refreshGeometry = false)
    {
        bool existingValid = _childHwnd != IntPtr.Zero
                             && _parentTaskbarHwnd != IntPtr.Zero
                             && _currentTaskbar is not null
                             && NativeMethods.IsWindow(_childHwnd)
                             && NativeMethods.IsWindow(_parentTaskbarHwnd);

        if (existingValid && !refreshGeometry)
        {
            return true;
        }

        var tb = TaskbarTracker.GetTargetTaskbar(_config.TargetMonitorDeviceName);
        _currentTaskbar = tb;
        if (tb is null || tb.TaskbarHandle == IntPtr.Zero)
        {
            DestroyChildWindow();
            return false;
        }

        bool needRecreate = !existingValid || _parentTaskbarHwnd != tb.TaskbarHandle;
        if (!needRecreate)
        {
            return true;
        }

        DestroyChildWindow();

        int initW = Math.Max(120, _dibWidth);
        int initH = Math.Max(38, _dibHeight);
        const uint style = NativeMethods.WS_CHILD | NativeMethods.WS_CLIPSIBLINGS | NativeMethods.WS_VISIBLE;

        _childHwnd = NativeMethods.CreateWindowExW(
            NativeMethods.WS_EX_LAYERED,
            _windowClassName,
            "TaskbarMonitor",
            style,
            8,
            5,
            initW,
            initH,
            tb.TaskbarHandle,
            IntPtr.Zero,
            _hInstance,
            IntPtr.Zero);

        if (_childHwnd == IntPtr.Zero)
        {
            AppLogger.Error($"创建任务栏子窗失败 (parent=0x{tb.TaskbarHandle:X}, err={Marshal.GetLastWin32Error()})");
            return false;
        }

        _parentTaskbarHwnd = tb.TaskbarHandle;

        // 置顶于目标任务栏子窗 Z-order 最前方，稳定覆盖底层的 DesktopWindowContentBridge
        _ = NativeMethods.SetWindowPos(
            _childHwnd,
            NativeMethods.HWND_TOP,
            0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);

        // 新建 WS_EX_LAYERED 子窗在收到首次 UpdateLayeredWindow 前完全不可见；若已有有效离屏缓冲立即补贴一帧防隐身
        if (_dibWidth > 0 && _dibHeight > 0 && _dibBits != IntPtr.Zero && _memDc != IntPtr.Zero)
        {
            CommitLayeredFrame(tb, _dibWidth, _dibHeight);
        }

        AppLogger.Info($"已将纯 Win32 分层子窗挂载至任务栏 (child=0x{_childHwnd:X}, parent=0x{_parentTaskbarHwnd:X}, mon={tb.DeviceName})");
        return true;
    }

    /// <summary>
    /// 供靠右停靠定时校对系统托盘左缘宽度：仅在托盘左缘或任务栏尺寸实际变动时才复用 DIB 平移位置
    /// </summary>
    public void RefreshGeometryAndRepositionIfNeeded()
    {
        if (_disposed) return;
        int? prevTrayLeft = _currentTaskbar?.TrayAreaLeftPx;
        var prevRect = _currentTaskbar?.TaskbarRectPx ?? default;

        if (!EnsureAttachedToTaskbar(refreshGeometry: true) || _currentTaskbar is null) return;

        bool geometryChanged = prevTrayLeft != _currentTaskbar.TrayAreaLeftPx
                               || prevRect.Left != _currentTaskbar.TaskbarRectPx.Left
                               || prevRect.Width != _currentTaskbar.TaskbarRectPx.Width
                               || prevRect.Height != _currentTaskbar.TaskbarRectPx.Height;
        if (geometryChanged && _dibWidth > 0 && _dibHeight > 0 && _dibBits != IntPtr.Zero)
        {
            CommitLayeredFrame(_currentTaskbar, _dibWidth, _dibHeight);
        }
    }

    /// <summary>
    /// 将离屏光栅化好的 32 位预乘 BGRA 像素缓冲通过 UpdateLayeredWindow 原子提交到任务栏子窗
    /// </summary>
    public void Present(byte[] pbgraPixels, int widthPx, int heightPx)
    {
        if (_disposed || widthPx <= 0 || heightPx <= 0) return;
        if (!EnsureAttachedToTaskbar() || _currentTaskbar is null) return;

        EnsureDibSurface(widthPx, heightPx);
        if (_dibBits == IntPtr.Zero || _memDc == IntPtr.Zero) return;

        int expectedBytes = widthPx * heightPx * 4;
        if (pbgraPixels.Length < expectedBytes) return;

        Marshal.Copy(pbgraPixels, 0, _dibBits, expectedBytes);
        CommitLayeredFrame(_currentTaskbar, widthPx, heightPx);
    }

    /// <summary>
    /// 仅更新位置（如解锁横向拖动或靠右托盘宽度变化时），直接复用已绘制好的 DIB 表面零重绘
    /// </summary>
    public void RepositionOnly()
    {
        if (_disposed || _dibWidth <= 0 || _dibHeight <= 0 || _dibBits == IntPtr.Zero) return;
        if (!EnsureAttachedToTaskbar() || _currentTaskbar is null) return;
        CommitLayeredFrame(_currentTaskbar, _dibWidth, _dibHeight);
    }

    public NativeMethods.RECT GetScreenBoundsPx()
    {
        if (_childHwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_childHwnd, out var rect))
        {
            return rect;
        }
        return default;
    }

    /// <summary>
    /// 判断用户此刻或刚过去 220ms 内正在用逻辑主鼠标键点击任务栏常驻条。
    /// 不放行右键与中键（右键按下即刻关闭浮层），且兼容系统左右手鼠标交换（SM_SWAPBUTTON），
    /// 彻底杜绝右键按住移出常驻条松开后浮层陷入失活顶层僵尸死态。
    /// </summary>
    public bool IsPointerClickingOnBar()
    {
        var rect = GetScreenBoundsPx();
        if (rect.Width <= 0 || rect.Height <= 0) return false;

        var pt = NativeMethods.GetCursorScreenPosition();
        bool inRect = pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
        if (!inRect) return false;

        if (_leftButtonDown) return true;

        bool fgIsTaskbar = _parentTaskbarHwnd != IntPtr.Zero && NativeMethods.GetForegroundWindow() == _parentTaskbarHwnd;
        if ((Environment.TickCount64 - _lastBarInteractionTickMs) < 220 && fgIsTaskbar)
        {
            return true;
        }

        int primaryVk = NativeMethods.GetSystemMetrics(NativeMethods.SM_SWAPBUTTON) != 0
            ? NativeMethods.VK_RBUTTON
            : NativeMethods.VK_LBUTTON;
        return (NativeMethods.GetAsyncKeyState(primaryVk) & 0x8000) != 0;
    }

    public void ForceRevealAndReset()
    {
        _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
        _config.Save();
        if (EnsureAttachedToTaskbar(refreshGeometry: true) && _childHwnd != IntPtr.Zero)
        {
            _ = NativeMethods.ShowWindow(_childHwnd, NativeMethods.SW_SHOWNOACTIVATE);
            RepositionOnly();
        }
    }

    /// <summary>
    /// 计算当前停靠方向下允许的最大水平偏移像素（Right 模式下严格扣除系统托盘区宽度，防止拖拽累积死区）
    /// </summary>
    internal static int ComputeMaxOffsetPx(TaskbarTracker.MonitorTaskbarInfo tb, TaskbarDockAlignment alignment, int widthPx)
    {
        if (alignment == TaskbarDockAlignment.Right)
        {
            int trayRelLeft = tb.TrayAreaLeftPx.HasValue
                ? tb.TrayAreaLeftPx.Value - tb.TaskbarRectPx.Left
                : tb.TaskbarRectPx.Width - (int)Math.Round(84 * tb.Scale);
            return Math.Max(0, trayRelLeft - widthPx);
        }

        return Math.Max(0, tb.TaskbarRectPx.Width - widthPx);
    }

    private void CommitLayeredFrame(TaskbarTracker.MonitorTaskbarInfo tb, int widthPx, int heightPx)
    {
        int maxOffsetPx = ComputeMaxOffsetPx(tb, _config.DockAlignment, widthPx);
        int offsetPx = Math.Clamp((int)Math.Round(_config.HorizontalOffsetDip * tb.Scale), 0, maxOffsetPx);
        int xRel;
        if (_config.DockAlignment == TaskbarDockAlignment.Right)
        {
            int trayRelLeft = tb.TrayAreaLeftPx.HasValue
                ? tb.TrayAreaLeftPx.Value - tb.TaskbarRectPx.Left
                : tb.TaskbarRectPx.Width - (int)Math.Round(84 * tb.Scale);
            xRel = trayRelLeft - widthPx - offsetPx;
        }
        else
        {
            xRel = offsetPx;
        }

        int maxXRel = Math.Max(0, tb.TaskbarRectPx.Width - widthPx);
        xRel = Math.Clamp(xRel, 0, maxXRel);
        int yRel = Math.Max(0, (tb.TaskbarRectPx.Height - heightPx) / 2);

        // Win8+ WS_CHILD + WS_EX_LAYERED 的 UpdateLayeredWindow pptDst 使用父窗客户区相对坐标
        var ptDst = new NativeMethods.POINT { X = xRel, Y = yRel };
        var sz = new NativeMethods.SIZE { Cx = widthPx, Cy = heightPx };
        var ptSrc = new NativeMethods.POINT { X = 0, Y = 0 };
        var blend = new NativeMethods.BLENDFUNCTION
        {
            BlendOp = NativeMethods.AC_SRC_OVER,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = NativeMethods.AC_SRC_ALPHA
        };

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        try
        {
            _ = NativeMethods.UpdateLayeredWindow(
                _childHwnd,
                screenDc,
                ref ptDst,
                ref sz,
                _memDc,
                ref ptSrc,
                0,
                ref blend,
                NativeMethods.ULW_ALPHA);
        }
        finally
        {
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }

        // 若任务栏重建内部子窗把我们挤到下层，确保回到父窗最顶层（仍在 DesktopWindowContentBridge 之上）
        if (NativeMethods.GetWindow(_parentTaskbarHwnd, NativeMethods.GW_CHILD) != _childHwnd)
        {
            _ = NativeMethods.SetWindowPos(
                _childHwnd,
                NativeMethods.HWND_TOP,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
    }

    private void EnsureDibSurface(int widthPx, int heightPx)
    {
        if (_memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero && _dibWidth == widthPx && _dibHeight == heightPx)
        {
            return;
        }

        ReleaseDibSurface();

        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        try
        {
            _memDc = NativeMethods.CreateCompatibleDC(screenDc);
            var bmi = new NativeMethods.BITMAPINFOHEADER
            {
                BiSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                BiWidth = widthPx,
                BiHeight = -heightPx, // 负高度表示自上而下扫描行，与 WPF RenderTargetBitmap 像素序完全一致
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = 0
            };
            _hBitmap = NativeMethods.CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
            if (_hBitmap != IntPtr.Zero)
            {
                _oldBitmap = NativeMethods.SelectObject(_memDc, _hBitmap);
                _dibWidth = widthPx;
                _dibHeight = heightPx;
            }
        }
        finally
        {
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void ReleaseDibSurface()
    {
        if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero)
        {
            _ = NativeMethods.SelectObject(_memDc, _oldBitmap);
            _oldBitmap = IntPtr.Zero;
        }
        if (_hBitmap != IntPtr.Zero)
        {
            _ = NativeMethods.DeleteObject(_hBitmap);
            _hBitmap = IntPtr.Zero;
        }
        if (_memDc != IntPtr.Zero)
        {
            _ = NativeMethods.DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        _dibBits = IntPtr.Zero;
        _dibWidth = 0;
        _dibHeight = 0;
    }

    private IntPtr ChildWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case NativeMethods.WM_SETCURSOR:
                if (_arrowCursor != IntPtr.Zero)
                {
                    _ = NativeMethods.SetCursor(_arrowCursor);
                    return new IntPtr(1);
                }
                break;

            case NativeMethods.WM_LBUTTONDOWN:
                _leftButtonDown = true;
                _hasDragged = false;
                _lastBarInteractionTickMs = Environment.TickCount64;
                _dragStartCursor = NativeMethods.GetCursorScreenPosition();
                _dragStartOffsetDip = _config.HorizontalOffsetDip;
                _ = NativeMethods.SetCapture(hwnd);
                return IntPtr.Zero;

            case NativeMethods.WM_MOUSEMOVE:
                if (_leftButtonDown && !_config.LockPosition && _currentTaskbar is not null)
                {
                    var now = NativeMethods.GetCursorScreenPosition();
                    int dxPx = now.X - _dragStartCursor.X;
                    if (_hasDragged || Math.Abs(dxPx) >= 5)
                    {
                        if (!_hasDragged)
                        {
                            // 进入拖动立即收起已展开的详情浮层，避免释放拖动后浮层滞留在失活顶层死态
                            _hasDragged = true;
                            _onClickCancelled();
                        }
                        double deltaDip = dxPx / _currentTaskbar.Scale;
                        double signedDelta = _config.DockAlignment == TaskbarDockAlignment.Right ? -deltaDip : deltaDip;
                        double maxOffsetDip = ComputeMaxOffsetPx(_currentTaskbar, _config.DockAlignment, _dibWidth) / _currentTaskbar.Scale;
                        _config.HorizontalOffsetDip = Math.Clamp(Math.Round(_dragStartOffsetDip + signedDelta), 0, maxOffsetDip);
                        RepositionOnly();
                    }
                }
                return IntPtr.Zero;

            case NativeMethods.WM_LBUTTONUP:
                if (_leftButtonDown)
                {
                    _leftButtonDown = false;
                    _lastBarInteractionTickMs = Environment.TickCount64;
                    _ = NativeMethods.ReleaseCapture();
                    if (_hasDragged)
                    {
                        _hasDragged = false;
                        _config.Save();
                    }
                    else
                    {
                        // 从 lParam 直接取出客户区物理像素坐标，判断未滑出范围后同步栈帧路由至对应槽位
                        int clientX = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                        int clientY = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                        if (clientX >= -8 && clientX <= _dibWidth + 8 && clientY >= -8 && clientY <= _dibHeight + 8)
                        {
                            int clampedX = Math.Clamp(clientX, 0, Math.Max(0, _dibWidth - 1));
                            _onLeftClick(clampedX);
                        }
                        else
                        {
                            _onClickCancelled();
                        }
                    }
                }
                return IntPtr.Zero;

            case NativeMethods.WM_CAPTURECHANGED:
                if (_leftButtonDown)
                {
                    _leftButtonDown = false;
                    _hasDragged = false;
                    _onClickCancelled();
                }
                return IntPtr.Zero;

            case NativeMethods.WM_RBUTTONDOWN:
            case NativeMethods.WM_MBUTTONDOWN:
                // 右键/中键按下瞬间立即收起浮层并清除交互宽限时间戳，避免移出松开留下僵尸置顶窗口
                _lastBarInteractionTickMs = 0;
                _onClickCancelled();
                return IntPtr.Zero;

            case NativeMethods.WM_RBUTTONUP:
                _lastBarInteractionTickMs = Environment.TickCount64;
                _onRightClick(NativeMethods.GetCursorScreenPosition());
                return IntPtr.Zero;

            case NativeMethods.WM_DPICHANGED_AFTERPARENT:
                // Windows 设置中实时切换缩放比例（如 125% <-> 150% <-> 200%）或热插拔外接屏时由父任务栏立即通知，
                // 避免依赖 DisplaySettingsChanged 遗漏纯缩放变更导致模糊或尺寸错位
                _onDpiChanged();
                return IntPtr.Zero;
        }

        return NativeMethods.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void DestroyChildWindow()
    {
        if (_childHwnd != IntPtr.Zero)
        {
            if (NativeMethods.IsWindow(_childHwnd))
            {
                _ = NativeMethods.DestroyWindow(_childHwnd);
            }
            _childHwnd = IntPtr.Zero;
        }
        _parentTaskbarHwnd = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        DestroyChildWindow();
        ReleaseDibSurface();
        _broadcastListener.RemoveHook(BroadcastWndProc);
        _broadcastListener.Dispose();
        _ = NativeMethods.UnregisterClassW(_windowClassName, _hInstance);
    }
}
