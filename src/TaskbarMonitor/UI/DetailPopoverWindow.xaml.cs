using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;

namespace TaskbarMonitor.UI;

internal enum ProcessMenuOutcome
{
    Cancelled,
    Copied,
    LaunchedExternal
}

/// <summary>
/// 统一四段定高 iStat Menus 风格单区详情面板：
/// - 全部活跃分区（CPU / 活跃 GPU / RAM / NET）严格锁定相同外框尺寸（344x444 DIP，总窗 364x464 DIP）与三卡片纵向网格：
///   卡片 1（116 DIP）：主读数 + 60 秒图形趋势；
///   卡片 2（120 DIP）：硬件专属核心细分仪表；
///   卡片 3（138 DIP）：锁定 5 行槽位的 Top 应用排行（不足 5 行安静留白，杜绝高度抖动，支持右键进程操作）。
/// - D3 休眠显卡采用精简定高小卡（344x148 DIP，总窗 364x168 DIP），零唤醒硬件。
/// - 顶部标题栏支持滚轮切换相邻硬件槽位，点击右侧图钉可固定悬浮并拖动到任意位置（仅当次生效，关闭自动复位）。
/// </summary>
public partial class DetailPopoverWindow : Window
{
    private const double WindowWidthDip = 364.0;
    private const double ShellWidthDip = 344.0;
    private const double InnerContentWidthDip = 320.0;
    private const double ChartInnerWidthDip = 296.0;

    // 活跃四区统一锁定外框高度：Header(32) + Card1(124) + Card2(128) + Card3(138) + Padding(20) + Border(2) = 444 DIP
    private const double ActiveShellHeightDip = 444.0;
    private const double ActiveWindowHeightDip = 464.0;

    // D3 休眠卡精简定高：Header(32) + SleepCard(94) + Padding(20) + Border(2) = 148 DIP
    private const double SleepShellHeightDip = 148.0;
    private const double SleepWindowHeightDip = 168.0;

    private const double Card1HeightDip = 116.0;
    private const double Card2HeightDip = 120.0;
    private const double Card3HeightDip = 138.0;

    private readonly AppConfig _config;
    private readonly Func<bool> _isPointerClickingOnBar;
    private readonly Action<BarSlotHitRegion?> _onActiveSlotChanged;
    private readonly Action<int> _onSwitchAdjacentSlot;
    private readonly Func<NativeMethods.POINT, ProcessUsageEntry, ProcessMenuOutcome>? _onProcessRowRightClick;

    private IntPtr _hwnd;
    private bool _hasShownOnce;
    private bool _allowClose;
    private bool _isPinned;
    private bool _hasCustomDragPos;
    private bool _suppressDeactivateForContextMenu;
    private Brush _activeAccentBrush = DashboardPalette.Light.CpuColor;
    private DashboardThemeKey? _lastThemeKey;
    private BarSlotHitRegion? _activeSlot;
    private TaskbarChildHost? _lastHost;
    private double _currentWindowHeightDip = ActiveWindowHeightDip;
    private double _currentFitScale = 1.0;
    private uint _lastAppliedDpi;
    private int _lastPosX = int.MinValue;
    private int _lastPosY = int.MinValue;
    private int _lastPosW = int.MinValue;
    private int _lastPosH = int.MinValue;
    private long _lastDeactivatedTickMs;
    private DashboardPalette _palette = DashboardPalette.Light;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Small, Segoe UI, Microsoft YaHei UI");

    private enum DashboardThemeKey
    {
        Light,
        Obsidian,
        CyberCyan
    }

    private readonly record struct DashboardPalette(
        Brush ShellBg,
        Brush ShellBorder,
        Brush? TopAccent,
        Brush CardBg,
        Brush CardBorder,
        Brush PillBg,
        Brush TextMain,
        Brush TextSub,
        Brush TextMuted,
        Brush TrackBg,
        Brush GridLine,
        Brush WarnText,
        Brush DangerText,
        Brush BadgeSolidFg,
        Brush CpuColor,
        Color CpuAreaColor,
        Brush GpuColor,
        Color GpuAreaColor,
        Brush IntelColor,
        Color IntelAreaColor,
        Brush RamColor,
        Color RamAreaColor,
        Brush RamCacheColor,
        Brush PowerColor,
        Brush NetDownColor,
        Brush NetUpColor)
    {
        public static readonly DashboardPalette Light = new(
            ShellBg: GradV(0xFA, 0xFA, 0xFB, 0xFD, 0xFA, 0xF1, 0xF5, 0xFA),
            ShellBorder: B(0x28, 0x0F, 0x17, 0x2A),
            TopAccent: null,
            CardBg: B(0xFF, 0xFF, 0xFF, 0xFF),
            CardBorder: B(0x18, 0x0F, 0x17, 0x2A),
            PillBg: B(0x0E, 0x0F, 0x17, 0x2A),
            TextMain: B(0xFF, 0x0F, 0x17, 0x2A),
            TextSub: B(0xFF, 0x33, 0x41, 0x55),
            TextMuted: B(0xFF, 0x64, 0x74, 0x8B),
            TrackBg: B(0x1A, 0x0F, 0x17, 0x2A),
            GridLine: B(0x12, 0x0F, 0x17, 0x2A),
            WarnText: B(0xFF, 0xD9, 0x53, 0x00),
            DangerText: B(0xFF, 0xDC, 0x26, 0x26),
            BadgeSolidFg: B(0xFF, 0xFF, 0xFF, 0xFF),
            CpuColor: B(0xFF, 0x1D, 0x4E, 0xD8),
            CpuAreaColor: Color.FromRgb(0x1D, 0x4E, 0xD8),
            GpuColor: B(0xFF, 0x15, 0x80, 0x3D),
            GpuAreaColor: Color.FromRgb(0x15, 0x80, 0x3D),
            IntelColor: B(0xFF, 0x03, 0x69, 0xA1),
            IntelAreaColor: Color.FromRgb(0x03, 0x69, 0xA1),
            RamColor: B(0xFF, 0x6D, 0x28, 0xD9),
            RamAreaColor: Color.FromRgb(0x6D, 0x28, 0xD9),
            RamCacheColor: B(0xFF, 0x02, 0x84, 0xC7),
            PowerColor: B(0xFF, 0xEA, 0x58, 0x0C),
            NetDownColor: B(0xFF, 0x0F, 0x76, 0x6E),
            NetUpColor: B(0xFF, 0xC2, 0x41, 0x0C));

        public static readonly DashboardPalette Obsidian = new(
            ShellBg: GradV(0xFA, 0x1A, 0x21, 0x2C, 0xFA, 0x12, 0x17, 0x20),
            ShellBorder: B(0x3D, 0x94, 0xA3, 0xB8),
            TopAccent: null,
            CardBg: B(0x0E, 0xFF, 0xFF, 0xFF),
            CardBorder: B(0x18, 0xFF, 0xFF, 0xFF),
            PillBg: B(0x12, 0xFF, 0xFF, 0xFF),
            TextMain: B(0xFF, 0xF8, 0xFA, 0xFC),
            TextSub: B(0xFF, 0xCB, 0xD5, 0xE1),
            TextMuted: B(0xFF, 0x88, 0x99, 0xB0),
            TrackBg: B(0x20, 0xFF, 0xFF, 0xFF),
            GridLine: B(0x14, 0xFF, 0xFF, 0xFF),
            WarnText: B(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: B(0xFF, 0xFB, 0x71, 0x85),
            BadgeSolidFg: B(0xFF, 0xFF, 0xFF, 0xFF),
            CpuColor: B(0xFF, 0x3B, 0x82, 0xF6),
            CpuAreaColor: Color.FromRgb(0x3B, 0x82, 0xF6),
            GpuColor: B(0xFF, 0x22, 0xC5, 0x5E),
            GpuAreaColor: Color.FromRgb(0x22, 0xC5, 0x5E),
            IntelColor: B(0xFF, 0x0E, 0xA5, 0xE9),
            IntelAreaColor: Color.FromRgb(0x0E, 0xA5, 0xE9),
            RamColor: B(0xFF, 0xA8, 0x55, 0xF7),
            RamAreaColor: Color.FromRgb(0xA8, 0x55, 0xF7),
            RamCacheColor: B(0xFF, 0x38, 0xBD, 0xF8),
            PowerColor: B(0xFF, 0xFB, 0x92, 0x3C),
            NetDownColor: B(0xFF, 0x34, 0xD3, 0x99),
            NetUpColor: B(0xFF, 0xFB, 0x92, 0x3C));

        public static readonly DashboardPalette CyberCyan = new(
            ShellBg: GradV(0xFA, 0x0D, 0x16, 0x22, 0xFA, 0x08, 0x0F, 0x18),
            ShellBorder: B(0x5E, 0x2D, 0xD4, 0xBF),
            TopAccent: GradH3(Color.FromRgb(0x06, 0xB6, 0xD4), Color.FromRgb(0x2D, 0xD4, 0xBF), Color.FromRgb(0x34, 0xD3, 0x99)),
            CardBg: B(0x0E, 0x2D, 0xD4, 0xBF),
            CardBorder: B(0x28, 0x2D, 0xD4, 0xBF),
            PillBg: B(0x18, 0x2D, 0xD4, 0xBF),
            TextMain: B(0xFF, 0xEC, 0xFE, 0xFF),
            TextSub: B(0xFF, 0xA5, 0xF3, 0xFC),
            TextMuted: B(0xFF, 0x64, 0x8B, 0x96),
            TrackBg: B(0x29, 0x2D, 0xD4, 0xBF),
            GridLine: B(0x1C, 0x2D, 0xD4, 0xBF),
            WarnText: B(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: B(0xFF, 0xFB, 0x71, 0x85),
            BadgeSolidFg: B(0xFF, 0x06, 0x20, 0x28),
            CpuColor: B(0xFF, 0x22, 0xD3, 0xEE),
            CpuAreaColor: Color.FromRgb(0x22, 0xD3, 0xEE),
            GpuColor: B(0xFF, 0x34, 0xD3, 0x99),
            GpuAreaColor: Color.FromRgb(0x34, 0xD3, 0x99),
            IntelColor: B(0xFF, 0x38, 0xBD, 0xF8),
            IntelAreaColor: Color.FromRgb(0x38, 0xBD, 0xF8),
            RamColor: B(0xFF, 0x2D, 0xD4, 0xBF),
            RamAreaColor: Color.FromRgb(0x2D, 0xD4, 0xBF),
            RamCacheColor: B(0xFF, 0x38, 0xBD, 0xF8),
            PowerColor: B(0xFF, 0xFB, 0xBF, 0x24),
            NetDownColor: B(0xFF, 0x2D, 0xD4, 0xBF),
            NetUpColor: B(0xFF, 0xFB, 0x92, 0x3C));

        private static SolidColorBrush B(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        private static LinearGradientBrush GradV(byte a1, byte r1, byte g1, byte b1, byte a2, byte r2, byte g2, byte b2)
        {
            var br = new LinearGradientBrush(Color.FromArgb(a1, r1, g1, b1), Color.FromArgb(a2, r2, g2, b2), new Point(0, 0), new Point(0, 1));
            br.Freeze();
            return br;
        }

        private static LinearGradientBrush GradH3(Color c1, Color c2, Color c3)
        {
            var br = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops = [new GradientStop(c1, 0), new GradientStop(c2, 0.5), new GradientStop(c3, 1)]
            };
            br.Freeze();
            return br;
        }
    }

    public IntPtr WindowHandle => _hwnd;
    public bool IsOpen => Visibility == Visibility.Visible;
    public BarSlotHitRegion? ActiveSlot => _activeSlot;
    public bool WasJustClosed => (Environment.TickCount64 - _lastDeactivatedTickMs) < 150;

    internal DetailPopoverWindow(
        AppConfig config,
        Func<bool> isPointerClickingOnBar,
        Action<BarSlotHitRegion?> onActiveSlotChanged,
        Action<int> onSwitchAdjacentSlot,
        Func<NativeMethods.POINT, ProcessUsageEntry, ProcessMenuOutcome>? onProcessRowRightClick = null)
    {
        _config = config;
        _isPointerClickingOnBar = isPointerClickingOnBar;
        _onActiveSlotChanged = onActiveSlotChanged;
        _onSwitchAdjacentSlot = onSwitchAdjacentSlot;
        _onProcessRowRightClick = onProcessRowRightClick;
        InitializeComponent();
        UpdatePinButtonVisual();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        nint exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle |= (nint)NativeMethods.WS_EX_TOOLWINDOW;
        _ = NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle);
    }

    internal void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            // 拦截 Alt+F4 / 系统关闭，转为安全隐藏而非销毁可复用窗口，防止详情面板永久报废或泄露后台详采
            e.Cancel = true;
            HidePopover();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!IsOpen || _isPinned || _suppressDeactivateForContextMenu) return;

        // 仅在窗口仍为前景或用户明确正在点击任务栏常驻条时保留开启；切往其他应用/Win/Alt+Tab 立即收起
        if (_hwnd != IntPtr.Zero && NativeMethods.GetForegroundWindow() == _hwnd)
        {
            return;
        }

        if (_isPointerClickingOnBar())
        {
            return;
        }

        HidePopover();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        if (!_isPinned)
        {
            _hasCustomDragPos = false;
            if (_activeSlot is not null && _lastHost is not null)
            {
                PositionAboveSlot(_lastHost, _activeSlot, forceReposition: true);
            }
        }
        UpdatePinButtonVisual();
    }

    private void PinButton_MouseHoverChanged(object sender, MouseEventArgs e)
    {
        UpdatePinButtonVisual();
    }

    private void HeaderDragBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isPinned || e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject dep && IsDescendantOf(dep, PinButton))
        {
            return;
        }

        try
        {
            DragMove();
            _hasCustomDragPos = true;
        }
        catch (InvalidOperationException)
        {
            // 鼠标已抬起导致 DragMove 无法启动时静默忽略
        }
    }

    private void HeaderDragBar_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0) return;
        _onSwitchAdjacentSlot(e.Delta > 0 ? -1 : +1);
        e.Handled = true;
    }

    private void UpdatePinButtonVisual()
    {
        if (PinButton is null || PinButtonChrome is null || PinIconPath is null || PinIconRotate is null)
        {
            return;
        }

        PinIconRotate.Angle = _isPinned ? 0 : 45;
        PinButton.ToolTip = _isPinned
            ? "取消固定（恢复自动收起并回到槽位上方）"
            : "固定悬浮（切窗口不收起，可拖动）";
        HeaderDragBar.Cursor = _isPinned ? Cursors.SizeAll : Cursors.Arrow;

        if (_isPinned)
        {
            PinButtonChrome.Background = _activeAccentBrush;
            PinIconPath.Fill = _palette.BadgeSolidFg;
        }
        else if (PinButton.IsMouseOver)
        {
            PinButtonChrome.Background = _palette.PillBg;
            PinIconPath.Fill = _palette.TextMain;
        }
        else
        {
            PinButtonChrome.Background = Brushes.Transparent;
            PinIconPath.Fill = _palette.TextMuted;
        }
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        var current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                HidePopover();
                e.Handled = true;
                break;

            case Key.Left:
                _onSwitchAdjacentSlot(-1);
                e.Handled = true;
                break;

            case Key.Right:
                _onSwitchAdjacentSlot(+1);
                e.Handled = true;
                break;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        uint dpi = (uint)Math.Max(96, Math.Round(newDpi.PixelsPerInchX));
        ApplyDpiTextMode(dpi);

        // 跨不同缩放显示器（如 175% 笔记本内屏 <-> 100% 外接屏）触发 WM_DPICHANGED 后，
        // 立刻按新 DPI 重新锚定尺寸与坐标，避免 Windows 默认建议矩形覆盖我们的定高布局
        if (IsOpen && _activeSlot is not null && _lastHost is not null)
        {
            PositionAboveSlot(_lastHost, _activeSlot, forceReposition: true);
        }
    }

    private void ApplyDpiTextMode(uint dpi)
    {
        if (dpi == _lastAppliedDpi) return;
        _lastAppliedDpi = dpi;
        TextOptions.SetTextFormattingMode(this, dpi <= 108 ? TextFormattingMode.Display : TextFormattingMode.Ideal);
    }

    /// <summary>
    /// 计算极端小逻辑屏（如 1366x768 @ 150%）下的等比防裁切缩放系数；主流 1080p/2.5K/2.8K/4K 屏恒返回 1.0 无缩放畸变
    /// </summary>
    internal static double ComputePopoverFitScale(double availableWorkHeightDip, double targetWindowHeightDip)
    {
        if (availableWorkHeightDip <= 0 || targetWindowHeightDip <= 0) return 1.0;
        if (availableWorkHeightDip >= targetWindowHeightDip + 8.0) return 1.0;
        return Math.Clamp((availableWorkHeightDip - 8.0) / targetWindowHeightDip, 0.72, 1.0);
    }

    /// <summary>
    /// 展开或原地切换至目标槽位：
    /// 首次打开前先 EnsureHandle 并在目标屏按目标 DPI 预定位后再 Show，彻底消除异 DPI 副屏跨屏首开跳动；
    /// 已开启状态下不经过 Hide/Show，直接替换三卡片内容并平移至新槽位正上方。
    /// </summary>
    internal void ShowOrSwitchToSlot(BarSlotHitRegion targetSlot, TaskbarChildHost host, HardwareSnapshot? snapshot, bool isSystemLight)
    {
        bool wasOpen = IsOpen;
        bool slotChanged = !string.Equals(_activeSlot?.SlotKey, targetSlot.SlotKey, StringComparison.OrdinalIgnoreCase);

        _activeSlot = targetSlot;
        _lastHost = host;
        if (host.CurrentTaskbar is not null)
        {
            ApplyDpiTextMode(host.CurrentTaskbar.Dpi);
        }
        ApplyTheme(isSystemLight);
        RenderSection(snapshot, targetSlot);

        if (!wasOpen)
        {
            _lastPosX = int.MinValue;
            _lastPosY = int.MinValue;
            _lastPosW = int.MinValue;
            _lastPosH = int.MinValue;

            if (_hwnd == IntPtr.Zero)
            {
                _ = new WindowInteropHelper(this).EnsureHandle();
            }

            UpdateLayout();
            uint dpiBeforeMove = _hwnd != IntPtr.Zero ? NativeMethods.GetDpiForWindow(_hwnd) : 0;
            PositionAboveSlot(host, targetSlot, forceReposition: true, showWindow: false);

            // 异 DPI 副屏首次弹出时，上方跨屏 SetWindowPos 会触发 WM_DPICHANGED 并按系统建议矩形改写坐标，
            // 此时窗口尚未 Show（IsOpen=false），必须按新 DPI 再锚定一次后再 Show 彻底消除跨屏跳闪
            if (_hwnd != IntPtr.Zero && NativeMethods.GetDpiForWindow(_hwnd) != dpiBeforeMove)
            {
                UpdateLayout();
                PositionAboveSlot(host, targetSlot, forceReposition: true, showWindow: false);
            }

            Show();
            _hasShownOnce = true;
        }

        UpdateLayout();
        PositionAboveSlot(host, targetSlot, forceReposition: !wasOpen || slotChanged, showWindow: true);
        Activate();
        if (_hwnd != IntPtr.Zero)
        {
            _ = NativeMethods.SetForegroundWindow(_hwnd);
        }

        if (!wasOpen || slotChanged)
        {
            _onActiveSlotChanged(targetSlot);
        }
    }

    internal void HidePopover()
    {
        bool wasOpen = IsOpen;
        BarSlotHitRegion? prevSlot = _activeSlot;
        _activeSlot = null;
        _isPinned = false;
        _hasCustomDragPos = false;
        UpdatePinButtonVisual();

        if (wasOpen)
        {
            _lastDeactivatedTickMs = Environment.TickCount64;
            if (_hasShownOnce)
            {
                Hide();
            }
            else
            {
                Visibility = Visibility.Collapsed;
            }
        }

        if (wasOpen || prevSlot is not null)
        {
            _onActiveSlotChanged(null);
        }
    }

    /// <summary>
    /// 校验周期快照的详情作用域是否匹配当前打开槽位，过滤跨区切换或刚开窗时在途到达的旧作用域快照，
    /// 防止已渲染的 60s 曲线与 Top 5 排行被旧区或 None 作用域的常规帧瞬间冲刷回空白。
    /// </summary>
    internal static bool IsSnapshotCompatibleWithSlot(HardwareSnapshot snapshot, BarSlotHitRegion slot)
    {
        if (snapshot.DetailScope != slot.Kind)
        {
            return false;
        }

        if (slot.Kind == DetailSectionKind.Gpu
            && !string.IsNullOrEmpty(snapshot.DetailDeviceId)
            && !string.IsNullOrEmpty(slot.DeviceId)
            && !string.Equals(snapshot.DetailDeviceId, slot.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    internal void UpdateIfOpen(HardwareSnapshot snapshot, TaskbarChildHost host, BarSlotHitRegion? refreshedSlot, bool isSystemLight)
    {
        if (!IsOpen || _suppressDeactivateForContextMenu) return;

        if (refreshedSlot is not null)
        {
            _activeSlot = refreshedSlot;
        }

        if (_activeSlot is null)
        {
            HidePopover();
            return;
        }

        if (!IsSnapshotCompatibleWithSlot(snapshot, _activeSlot))
        {
            return;
        }

        _lastHost = host;
        if (host.CurrentTaskbar is not null)
        {
            ApplyDpiTextMode(host.CurrentTaskbar.Dpi);
        }
        ApplyTheme(isSystemLight);
        RenderSection(snapshot, _activeSlot);
        UpdateLayout();
        PositionAboveSlot(host, _activeSlot, forceReposition: false);
    }

    internal void RepositionForDpiChange(TaskbarChildHost host, BarSlotHitRegion? refreshedSlot)
    {
        if (!IsOpen) return;
        _lastHost = host;
        if (refreshedSlot is not null) _activeSlot = refreshedSlot;
        if (_activeSlot is null) return;
        if (host.CurrentTaskbar is not null) ApplyDpiTextMode(host.CurrentTaskbar.Dpi);
        PositionAboveSlot(host, _activeSlot, forceReposition: true);
    }

    private void ApplyFixedShellGeometry(bool isSleepingCompact)
    {
        double shellH = isSleepingCompact ? SleepShellHeightDip : ActiveShellHeightDip;
        double winH = isSleepingCompact ? SleepWindowHeightDip : ActiveWindowHeightDip;
        _currentWindowHeightDip = winH;

        if (Math.Abs(OuterShell.Height - shellH) > 0.1) OuterShell.Height = shellH;
        if (Math.Abs(OuterShell.Width - ShellWidthDip) > 0.1) OuterShell.Width = ShellWidthDip;
        if (Math.Abs(ShellShadowBackdrop.Height - shellH) > 0.1) ShellShadowBackdrop.Height = shellH;
        if (Math.Abs(ShellShadowBackdrop.Width - ShellWidthDip) > 0.1) ShellShadowBackdrop.Width = ShellWidthDip;
        ApplyScaledWindowSize();
    }

    private void ApplyScaledWindowSize()
    {
        double scaledW = Math.Ceiling(WindowWidthDip * _currentFitScale);
        double scaledH = Math.Ceiling(_currentWindowHeightDip * _currentFitScale);
        if (Math.Abs(Width - scaledW) > 0.1) Width = scaledW;
        if (Math.Abs(Height - scaledH) > 0.1) Height = scaledH;

        if (Math.Abs(_currentFitScale - 1.0) > 0.005)
        {
            if (RootShellGrid.LayoutTransform is not ScaleTransform st || Math.Abs(st.ScaleX - _currentFitScale) > 0.005)
            {
                RootShellGrid.LayoutTransform = new ScaleTransform(_currentFitScale, _currentFitScale);
            }
        }
        else if (RootShellGrid.LayoutTransform != Transform.Identity)
        {
            RootShellGrid.LayoutTransform = Transform.Identity;
        }
    }

    private void PositionAboveSlot(TaskbarChildHost host, BarSlotHitRegion slot, bool forceReposition, bool showWindow = true)
    {
        if (_hwnd == IntPtr.Zero) return;
        // 固定悬浮且用户手动拖动后保留当前屏幕位置，不再被 1Hz 刷新或切槽位拉回任务栏上方
        if (_isPinned && _hasCustomDragPos) return;
        var tb = host.CurrentTaskbar;
        if (tb is null) return;

        var barRect = host.GetScreenBoundsPx();
        if (barRect.Width <= 0 || barRect.Height <= 0) return;

        double scale = Math.Max(1.0, tb.Scale);
        ApplyDpiTextMode(tb.Dpi);

        // 根据目标屏幕可用工作区高度计算自适应缩放系数（绝大多数屏幕恒为 1.0，极端小逻辑高度屏平滑收缩防顶边裁切）
        int availPx = tb.MonitorWorkAreaPx.Height > 0
            ? tb.MonitorWorkAreaPx.Height
            : Math.Max(1, tb.MonitorRectPx.Height - tb.TaskbarRectPx.Height);
        double fitScale = ComputePopoverFitScale(availPx / scale, _currentWindowHeightDip);
        if (Math.Abs(fitScale - _currentFitScale) > 0.005)
        {
            _currentFitScale = fitScale;
            ApplyScaledWindowSize();
            UpdateLayout();
        }

        int popW = (int)Math.Ceiling(WindowWidthDip * _currentFitScale * scale);
        int popH = (int)Math.Ceiling(_currentWindowHeightDip * _currentFitScale * scale);
        int gapPx = (int)Math.Round(6 * scale);
        int edgeMarginPx = (int)Math.Round(6 * scale);

        int slotCenterScreenX = barRect.Left + slot.AnchorCenterPx;
        int targetX = slotCenterScreenX - popW / 2;
        int minX = tb.MonitorRectPx.Left + edgeMarginPx;
        int maxX = Math.Max(minX, tb.MonitorRectPx.Right - popW - edgeMarginPx);
        targetX = Math.Clamp(targetX, minX, maxX);

        bool isTopTaskbar = tb.TaskbarRectPx.Top <= tb.MonitorRectPx.Top + 4;
        int targetY = isTopTaskbar
            ? barRect.Bottom + gapPx
            : tb.TaskbarRectPx.Top - popH - gapPx;

        int minY = tb.MonitorRectPx.Top + edgeMarginPx;
        int maxY = Math.Max(minY, tb.MonitorRectPx.Bottom - popH - edgeMarginPx);
        targetY = Math.Clamp(targetY, minY, maxY);

        if (!forceReposition && Math.Abs(targetX - _lastPosX) <= 1 && Math.Abs(targetY - _lastPosY) <= 1 && _lastPosW == popW && _lastPosH == popH)
        {
            return;
        }

        _lastPosX = targetX;
        _lastPosY = targetY;
        _lastPosW = popW;
        _lastPosH = popH;

        uint flags = NativeMethods.SWP_NOACTIVATE | (showWindow ? NativeMethods.SWP_SHOWWINDOW : 0u);
        _ = NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            targetX, targetY, popW, popH,
            flags);
    }

    private void ApplyTheme(bool isSystemLight)
    {
        var key = _config.ColorTheme == TaskbarColorTheme.CyberCyan
            ? DashboardThemeKey.CyberCyan
            : (BarThemePalette.PrefersDarkPopover(_config.ColorTheme) || !isSystemLight
                ? DashboardThemeKey.Obsidian
                : DashboardThemeKey.Light);

        if (_lastThemeKey == key) return;
        _lastThemeKey = key;

        _palette = key switch
        {
            DashboardThemeKey.Obsidian => DashboardPalette.Obsidian,
            DashboardThemeKey.CyberCyan => DashboardPalette.CyberCyan,
            _ => DashboardPalette.Light
        };

        OuterShell.Background = _palette.ShellBg;
        OuterShell.BorderBrush = _palette.ShellBorder;
        ShellShadowBackdrop.Background = _palette.ShellBg;
        if (_palette.TopAccent is not null)
        {
            TopAccentStrip.Background = _palette.TopAccent;
            TopAccentStrip.Visibility = Visibility.Visible;
        }
        else
        {
            TopAccentStrip.Visibility = Visibility.Collapsed;
        }

        HeaderTitleText.Foreground = _palette.TextMain;
        UpdatePinButtonVisual();
    }

    private void SetHeader(string badgeText, Brush badgeBg, string titleText, string? rightStatusText = null, Brush? rightStatusBrush = null, FrameworkElement? rightExtraElement = null)
    {
        _activeAccentBrush = badgeBg;
        HeaderBadge.Background = badgeBg;
        HeaderBadgeText.Text = badgeText;
        HeaderBadgeText.Foreground = _palette.BadgeSolidFg;
        HeaderTitleText.Text = titleText;
        UpdatePinButtonVisual();

        HeaderRightHost.Children.Clear();
        if (rightExtraElement is not null)
        {
            HeaderRightHost.Children.Add(rightExtraElement);
        }
        if (!string.IsNullOrEmpty(rightStatusText))
        {
            HeaderRightHost.Children.Add(CreateText(
                rightStatusText,
                10.5,
                FontWeights.Medium,
                rightStatusBrush ?? _palette.TextMuted,
                vAlign: VerticalAlignment.Center,
                margin: rightExtraElement is not null ? new Thickness(6, 0, 0, 0) : null));
        }
    }

    private void RenderSection(HardwareSnapshot? snapshot, BarSlotHitRegion slot)
    {
        ContentHost.Children.Clear();

        if (snapshot is null)
        {
            ApplyFixedShellGeometry(isSleepingCompact: false);
            SetHeader(slot.Label, _palette.CpuColor, "正在初始化传感器");
            ContentHost.Children.Add(CreateFixedCard(Card1HeightDip, bottomMargin: 8, CreateText("正在读取传感器...", 11, FontWeights.Normal, _palette.TextMuted, hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center)));
            ContentHost.Children.Add(CreateFixedCard(Card2HeightDip, bottomMargin: 8, new Grid()));
            ContentHost.Children.Add(CreateFixedCard(Card3HeightDip, bottomMargin: 0, new Grid()));
            return;
        }

        switch (slot.Kind)
        {
            case DetailSectionKind.Cpu:
                RenderCpuSection(snapshot);
                break;

            case DetailSectionKind.Gpu:
                RenderGpuSection(snapshot, slot);
                break;

            case DetailSectionKind.Memory:
                RenderMemorySection(snapshot);
                break;

            case DetailSectionKind.Network:
                RenderNetworkSection(snapshot);
                break;

            default:
                RenderCpuSection(snapshot);
                break;
        }
    }

    // =========================================================================
    // 1. CPU 单区（固定 444 DIP：主读数+60s趋势 / 每核柱阵+P-E频 / 固定 5 行排行）
    // =========================================================================

    private void RenderCpuSection(HardwareSnapshot snapshot)
    {
        ApplyFixedShellGeometry(isSleepingCompact: false);
        var cpu = snapshot.Cpu;
        if (cpu is null)
        {
            SetHeader("CPU", _palette.CpuColor, "处理器");
            ContentHost.Children.Add(CreateFixedCard(Card1HeightDip, 8, CreateText("暂未检测到 CPU 传感器", 11, FontWeights.Normal, _palette.TextMuted, hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center)));
            ContentHost.Children.Add(CreateFixedCard(Card2HeightDip, 8, new Grid()));
            ContentHost.Children.Add(BuildTopProcessCard("CPU 占用排行", string.Empty, null, _palette.CpuColor, "暂无进程数据"));
            return;
        }

        var detail = cpu.CpuDetail;
        string uptimeText = detail?.UptimeSeconds is long up
            ? $"运行 {HardwareFormatter.FormatUptime(up)}"
            : (!snapshot.IsPawnIoInstalled ? "无 PawnIO" : string.Empty);
        Brush rightBrush = (!snapshot.IsPawnIoInstalled && !(detail?.UptimeSeconds.HasValue ?? false))
            ? _palette.WarnText
            : _palette.TextMuted;
        FrameworkElement? batteryPill = snapshot.Battery is not null ? BuildBatteryMiniPill(snapshot.Battery) : null;

        SetHeader("CPU", _palette.CpuColor, CleanCpuModelName(cpu.FullName), uptimeText, rightBrush, batteryPill);

        // 卡片 1（116 DIP）：主占用大字 + 温度功耗 + 60 秒双曲线面积图
        ContentHost.Children.Add(BuildCpuTrendCard(snapshot, cpu));

        // 卡片 2（120 DIP）：每核实时负载柱阵 + P/E 核频率条
        ContentHost.Children.Add(BuildCpuBreakdownCard(cpu));

        // 卡片 3（138 DIP）：锁定 5 行槽位的 Top CPU 应用排行
        int? procCount = detail?.ProcessCount ?? snapshot.Memory?.ProcessCount;
        string procHint = procCount is > 0 ? $"{procCount} 进程" : "按应用聚合";
        string emptyHint = snapshot.DetailScope == DetailSectionKind.Cpu && detail?.TopProcesses is not null
            ? "当前低负载空载"
            : "正在统计进程占用...";
        ContentHost.Children.Add(BuildTopProcessCard("CPU 占用排行", procHint, detail?.TopProcesses, _palette.CpuColor, emptyHint));
    }

    private Border BuildCpuTrendCard(HardwareSnapshot snapshot, DeviceMetrics cpu)
    {
        var stack = new StackPanel();

        // 顶行（固定 30 DIP）：左大字总占用 + 右温度与功耗
        var leftBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        leftBlock.Children.Add(CreateText(HardwareFormatter.FormatLoad(cpu.LoadPercent), 20, FontWeights.Bold, _palette.TextMain, vAlign: VerticalAlignment.Bottom));
        leftBlock.Children.Add(BuildDotLegend(_palette.CpuColor, "总占用", rightMargin: 0, leftMargin: 7, bottomMargin: 3));

        var rightBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        if (cpu.TemperatureC.HasValue)
        {
            rightBlock.Children.Add(BuildDotLegend(_palette.PowerColor, "温度", rightMargin: 4, bottomMargin: 3));
            rightBlock.Children.Add(CreateText(HardwareFormatter.FormatTemperature(cpu.TemperatureC), 14, FontWeights.Bold, ResolveTempTextBrush(cpu.TemperatureC), vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 8, 1)));
        }
        else if (!snapshot.IsPawnIoInstalled)
        {
            rightBlock.Children.Add(CreateText("缺 PawnIO 降级", 10, FontWeights.SemiBold, _palette.WarnText, vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 6, 3)));
        }
        if (cpu.PowerW.HasValue)
        {
            rightBlock.Children.Add(CreateText(HardwareFormatter.FormatPower(cpu.PowerW), 13, FontWeights.SemiBold, _palette.TextSub, vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 0, 1)));
        }
        else
        {
            rightBlock.Children.Add(CreateText(HardwareFormatter.FormatClock(cpu.ClockMHz), 13, FontWeights.SemiBold, _palette.TextSub, vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 0, 1)));
        }

        var topRow = CreateSplitRow(leftBlock, rightBlock, bottomMargin: 6);
        topRow.Height = 30;
        stack.Children.Add(topRow);

        var loadSeries = snapshot.History.Select(h => h.CpuLoadPercent).ToList();
        var tempSeries = snapshot.History.Select(h => h.CpuTempC).ToList();
        bool hasTemp = tempSeries.Any(v => v.HasValue);

        stack.Children.Add(BuildDualSparkline(
            width: ChartInnerWidthDip,
            height: 60,
            primaryValues: loadSeries,
            primaryMin: 0,
            primaryMax: 100,
            primaryBrush: _palette.CpuColor,
            primaryAreaColor: _palette.CpuAreaColor,
            secondaryValues: hasTemp ? tempSeries : null,
            secondaryMin: 25,
            secondaryMax: 100,
            secondaryBrush: _palette.PowerColor));

        return CreateFixedCard(Card1HeightDip, bottomMargin: 8, stack);
    }

    private Border BuildCpuBreakdownCard(DeviceMetrics cpu)
    {
        var stack = new StackPanel();
        var detail = cpu.CpuDetail;
        var loads = detail?.PerCoreLoads;
        int coreCount = loads is { Count: > 0 } ? loads.Count : (detail?.LogicalCoreCount ?? Environment.ProcessorCount);
        var topology = CpuTopologyProvider.Current;
        bool useTopology = topology is not null && loads is not null && topology.DisplaySlots.Count == loads.Count;

        // 顶行（16 DIP + 5px 间距 = 21 DIP）：显示精确大小核/超线程拓扑与当前最忙单核峰值
        float peakCore = 0f;
        if (loads is { Count: > 0 })
        {
            foreach (var c in loads)
            {
                if (c.TotalPercent > peakCore) peakCore = c.TotalPercent;
            }
        }

        string titleText = topology is not null && (useTopology || topology.LogicalCoreCount == coreCount)
            ? $"每核负载（{topology.SummaryLabel}）"
            : $"每核负载（{coreCount} 线程）";

        var header = CreateSplitRow(
            CreateText(titleText, 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            CreateText(loads is { Count: > 0 } ? $"单核峰值 {peakCore:0}%" : string.Empty, 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center),
            bottomMargin: 5);
        header.Height = 16;
        stack.Children.Add(header);

        // 中段每核柱阵（固定 44 DIP + 7px 间距 = 51 DIP）
        FrameworkElement coreVisual;
        if (loads is null || loads.Count == 0)
        {
            coreVisual = new Border
            {
                Height = 44,
                CornerRadius = new CornerRadius(5),
                Background = _palette.PillBg,
                Child = CreateText("正在初始化每核基线...", 10, FontWeights.Medium, _palette.TextMuted,
                    hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center)
            };
        }
        else if (useTopology && topology is not null)
        {
            if (loads.Count > 32)
            {
                int rowCount = loads.Count > 128 ? 4 : (loads.Count > 64 ? 3 : 2);
                double rowGap = rowCount >= 3 ? 2.0 : 4.0;
                double rowHeight = Math.Max(8.0, Math.Floor((44.0 - rowGap * (rowCount - 1)) / rowCount));
                var rows = SplitSlotsIntoRows(topology.DisplaySlots, rowCount);

                var multiRows = new StackPanel { Height = 44 };
                for (int r = 0; r < rows.Count; r++)
                {
                    var strip = BuildTopologyCoreBarStrip(rows[r], loads, ChartInnerWidthDip, rowHeight);
                    if (r > 0) strip.Margin = new Thickness(0, rowGap, 0, 0);
                    multiRows.Children.Add(strip);
                }
                coreVisual = multiRows;
            }
            else
            {
                coreVisual = BuildTopologyCoreBarStrip(topology.DisplaySlots, loads, ChartInnerWidthDip, 44);
            }
        }
        else if (loads.Count > 32)
        {
            // 无拓扑元数据时按线程总数自适应拆分 2~4 行，兼容 64C/128T 与 96C/192T 等超多核工作站不裁切右侧核心
            int rowCount = loads.Count > 128 ? 4 : (loads.Count > 64 ? 3 : 2);
            double rowGap = rowCount >= 3 ? 2.0 : 4.0;
            double rowHeight = Math.Max(8.0, Math.Floor((44.0 - rowGap * (rowCount - 1)) / rowCount));
            int perRow = (loads.Count + rowCount - 1) / rowCount;

            var multiRows = new StackPanel { Height = 44 };
            for (int r = 0; r < rowCount; r++)
            {
                int start = r * perRow;
                if (start >= loads.Count) break;
                int take = Math.Min(perRow, loads.Count - start);
                var strip = BuildUniformCoreBarStrip(loads.Skip(start).Take(take).ToList(), ChartInnerWidthDip, rowHeight);
                if (r > 0) strip.Margin = new Thickness(0, rowGap, 0, 0);
                multiRows.Children.Add(strip);
            }
            coreVisual = multiRows;
        }
        else
        {
            coreVisual = BuildUniformCoreBarStrip(loads, ChartInnerWidthDip, 44);
        }
        coreVisual.Margin = new Thickness(0, 0, 0, 7);
        stack.Children.Add(coreVisual);

        // 底段两格紧凑频率/功耗小卡（固定 30 DIP）
        var bottomGrid = new Grid { Height = 30 };
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (detail is { PCoreAvgMHz: not null } || detail is { ECoreAvgMHz: not null })
        {
            var pTile = BuildCompactMeterTile(
                "P核",
                (detail.PCoreAvgMHz ?? 0) / 6200.0,
                HardwareFormatter.FormatClock(detail.PCoreAvgMHz),
                _palette.CpuColor);
            Grid.SetColumn(pTile, 0);

            var eTile = BuildCompactMeterTile(
                "E核",
                (detail.ECoreAvgMHz ?? 0) / 4800.0,
                HardwareFormatter.FormatClock(detail.ECoreAvgMHz),
                _palette.IntelColor);
            Grid.SetColumn(eTile, 2);

            bottomGrid.Children.Add(pTile);
            bottomGrid.Children.Add(eTile);
        }
        else
        {
            var clkTile = BuildCompactMeterTile("当前主频", (cpu.ClockMHz ?? 0) / 6000.0, HardwareFormatter.FormatClock(cpu.ClockMHz), _palette.CpuColor);
            Grid.SetColumn(clkTile, 0);

            string subVal = detail?.CorePowerW is float cpw
                ? HardwareFormatter.FormatPower(cpw)
                : (detail?.ThreadCount is int tc ? $"{tc} 线程" : "--");
            var subTile = BuildCompactStatTile(detail?.CorePowerW.HasValue == true ? "核心功耗" : "系统线程", subVal, null);
            Grid.SetColumn(subTile, 2);

            bottomGrid.Children.Add(clkTile);
            bottomGrid.Children.Add(subTile);
        }

        stack.Children.Add(bottomGrid);
        return CreateFixedCard(Card2HeightDip, bottomMargin: 8, stack);
    }

    // =========================================================================
    // 2. GPU 单区（活跃卡严格固定 444 DIP；D3 休眠卡精简定高 148 DIP 且零唤醒）
    // =========================================================================

    private void RenderGpuSection(HardwareSnapshot snapshot, BarSlotHitRegion slot)
    {
        var gpu = snapshot.Gpus.FirstOrDefault(g =>
                      !string.IsNullOrEmpty(slot.DeviceId) &&
                      string.Equals(g.Id, slot.DeviceId, StringComparison.OrdinalIgnoreCase))
                  ?? (snapshot.Gpus.Count > 0 ? snapshot.Gpus[0] : null);

        if (gpu is null)
        {
            ApplyFixedShellGeometry(isSleepingCompact: true);
            SetHeader(slot.Label, _palette.GpuColor, "图形处理器");
            ContentHost.Children.Add(CreateFixedCard(94, 0, CreateText("暂未检测到对应物理显卡", 11, FontWeights.Normal, _palette.TextMuted, hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center)));
            return;
        }

        var accentKind = HardwareFormatter.GetAccentKind(gpu);
        Brush gpuBrush = accentKind == DeviceAccentKind.IntelGpu ? _palette.IntelColor : _palette.GpuColor;
        Color gpuAreaColor = accentKind == DeviceAccentKind.IntelGpu ? _palette.IntelAreaColor : _palette.GpuAreaColor;

        if (gpu.IsSleeping)
        {
            ApplyFixedShellGeometry(isSleepingCompact: true);
            SetHeader(gpu.ShortName, _palette.TextMuted, CleanGpuModelName(gpu.FullName), "0W", _palette.TextSub);
            ContentHost.Children.Add(BuildSleepingGpuCard(gpu));
            return;
        }

        ApplyFixedShellGeometry(isSleepingCompact: false);
        SetHeader(gpu.ShortName, gpuBrush, CleanGpuModelName(gpu.FullName), gpu.SourceNote ?? "活跃");

        // 卡片 1（116 DIP）：主负载大字 + 温度功耗 + 60 秒专属 GPU 双曲线面积图
        ContentHost.Children.Add(BuildGpuTrendCard(snapshot, gpu, gpuBrush, gpuAreaColor));

        // 卡片 2（120 DIP）：显存占用条 + 2x2 关键指标格
        ContentHost.Children.Add(BuildGpuBreakdownCard(gpu, gpuBrush));

        // 卡片 3（138 DIP）：锁定 5 行槽位的 Top 显存应用排行
        bool isNvidia = gpu.SourceNote?.Contains("NVML", StringComparison.OrdinalIgnoreCase) == true;
        string emptyHint = !isNvidia
            ? "当前显卡暂不支持进程级显存统计"
            : (snapshot.DetailScope == DetailSectionKind.Gpu ? "当前无活动图形或计算进程" : "正在统计显存进程...");
        ContentHost.Children.Add(BuildTopProcessCard("显存占用排行", "按应用聚合", gpu.GpuDetail?.TopProcesses, gpuBrush, emptyHint));
    }

    private Border BuildSleepingGpuCard(DeviceMetrics gpu)
    {
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 7) };
        statusRow.Children.Add(new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = _palette.TextMuted,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        statusRow.Children.Add(CreateText("D3 深度休眠", 12.5, FontWeights.Bold, _palette.TextMain));
        stack.Children.Add(statusRow);

        stack.Children.Add(new TextBlock
        {
            Text = "当前无图形负载，已跳过底层硬件轮询以保持零耗电休眠，应用唤醒后自动恢复监测。",
            FontFamily = UiFont,
            FontSize = 10.5,
            Foreground = _palette.TextSub,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16,
            Margin = new Thickness(0, 0, 0, 6)
        });

        stack.Children.Add(CreateText($"状态源：{gpu.SourceNote ?? "设备电源管理 D3"}", 9.5, FontWeights.Medium, _palette.TextMuted, trim: true));
        return CreateFixedCard(94, bottomMargin: 0, stack);
    }

    private Border BuildGpuTrendCard(HardwareSnapshot snapshot, DeviceMetrics gpu, Brush gpuBrush, Color gpuAreaColor)
    {
        var stack = new StackPanel();

        var leftBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        leftBlock.Children.Add(CreateText(HardwareFormatter.FormatLoad(gpu.LoadPercent), 20, FontWeights.Bold, _palette.TextMain, vAlign: VerticalAlignment.Bottom));
        leftBlock.Children.Add(BuildDotLegend(gpuBrush, "负载", rightMargin: 0, leftMargin: 7, bottomMargin: 3));

        var rightBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        if (gpu.TemperatureC.HasValue)
        {
            rightBlock.Children.Add(BuildDotLegend(_palette.PowerColor, "温度", rightMargin: 4, bottomMargin: 3));
            rightBlock.Children.Add(CreateText(HardwareFormatter.FormatTemperature(gpu.TemperatureC), 14, FontWeights.Bold, ResolveTempTextBrush(gpu.TemperatureC), vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 8, 1)));
        }
        rightBlock.Children.Add(CreateText(
            gpu.PowerW.HasValue ? HardwareFormatter.FormatPower(gpu.PowerW) : HardwareFormatter.FormatClock(gpu.ClockMHz),
            13, FontWeights.SemiBold, _palette.TextSub, vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 0, 1)));

        var topRow = CreateSplitRow(leftBlock, rightBlock, bottomMargin: 6);
        topRow.Height = 30;
        stack.Children.Add(topRow);

        List<float?> loadSeries;
        List<float?> tempSeries;
        if (snapshot.SelectedGpuHistory is { Count: > 0 } gpuHist)
        {
            loadSeries = gpuHist.Select(h => h.LoadPercent).ToList();
            tempSeries = gpuHist.Select(h => h.TempC).ToList();
        }
        else if (snapshot.Gpus.Count <= 1)
        {
            loadSeries = snapshot.History.Select(h => h.PrimaryGpuLoadPercent).ToList();
            tempSeries = snapshot.History.Select(h => h.PrimaryGpuTempC).ToList();
        }
        else
        {
            // 多卡场景下若专属历史暂未就绪，绝不借用 PrimaryGpu 历史混画其他显卡曲线
            loadSeries = [];
            tempSeries = [];
        }

        bool hasTemp = tempSeries.Any(v => v.HasValue);
        stack.Children.Add(BuildDualSparkline(
            width: ChartInnerWidthDip,
            height: 60,
            primaryValues: loadSeries,
            primaryMin: 0,
            primaryMax: 100,
            primaryBrush: gpuBrush,
            primaryAreaColor: gpuAreaColor,
            secondaryValues: hasTemp ? tempSeries : null,
            secondaryMin: 25,
            secondaryMax: 95,
            secondaryBrush: _palette.PowerColor));

        return CreateFixedCard(Card1HeightDip, bottomMargin: 8, stack);
    }

    private Border BuildGpuBreakdownCard(DeviceMetrics gpu, Brush gpuBrush)
    {
        var stack = new StackPanel();
        var d = gpu.GpuDetail;

        // 顶段显存进度条（固定 28 DIP + 6px 间距 = 34 DIP）
        var vramBlock = new StackPanel { Height = 28, Margin = new Thickness(0, 0, 0, 6) };
        double vramRatio = 0;
        string vramLabel = "显存占用";
        string vramVal = "--";
        if (d?.VramUsedBytes is long vu && d.VramTotalBytes is > 0)
        {
            vramRatio = Math.Clamp((double)vu / d.VramTotalBytes.Value, 0, 1);
            vramVal = $"{HardwareFormatter.FormatGigabytesCompactValue(vu)} / {HardwareFormatter.FormatGigabytesCompactValue(d.VramTotalBytes.Value)} GB ({vramRatio * 100:0}%)";
        }
        else if (d?.VramUsedBytes is long sharedUsed)
        {
            vramLabel = "共享显存已用";
            vramVal = HardwareFormatter.FormatBytesReadable(sharedUsed);
            vramRatio = 0.25;
        }
        var vramRow = CreateSplitRow(
            CreateText(vramLabel, 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            CreateText(vramVal, 10.5, FontWeights.SemiBold, _palette.TextSub, vAlign: VerticalAlignment.Center),
            bottomMargin: 5);
        vramRow.Height = 15;
        vramBlock.Children.Add(vramRow);
        vramBlock.Children.Add(BuildFullProgressBar(vramRatio, gpuBrush, height: 8));
        stack.Children.Add(vramBlock);

        // 底段 2x2 精炼小格（固定 68 DIP）
        string powerText = d?.PowerLimitW is float pl && float.IsFinite(pl) && pl > 0 && gpu.PowerW.HasValue
            ? $"{HardwareFormatter.FormatPowerValue(gpu.PowerW)} / {pl:0}W"
            : HardwareFormatter.FormatPower(gpu.PowerW);
        string coreClkText = HardwareFormatter.FormatClock(gpu.ClockMHz);
        string memClkText = d?.MemoryClockMHz is float mc && float.IsFinite(mc)
            ? $"{mc:0} MHz"
            : (d?.D3d3dPercent is float d3d && float.IsFinite(d3d) ? $"3D {Math.Clamp(d3d, 0f, 100f):0}%" : "--");

        string fourthLabel;
        string fourthValue;
        if (d?.FanSpeedPercent is int fan)
        {
            fourthLabel = "风扇 / 编解码";
            float safeEnc = d.VideoEncodePercent is float ev && float.IsFinite(ev) ? Math.Clamp(ev, 0f, 100f) : 0f;
            float safeDec = d.VideoDecodePercent is float dv && float.IsFinite(dv) ? Math.Clamp(dv, 0f, 100f) : 0f;
            string encDec = d.VideoEncodePercent.HasValue || d.VideoDecodePercent.HasValue
                ? $"  {safeEnc:0}%/{safeDec:0}%"
                : string.Empty;
            fourthValue = $"{fan}%{encDec}";
        }
        else if (d?.VideoDecodePercent is float dec && float.IsFinite(dec))
        {
            fourthLabel = "视频解码";
            fourthValue = $"{Math.Clamp(dec, 0f, 100f):0}%";
        }
        else
        {
            fourthLabel = "视频编码 / 解码";
            fourthValue = "--";
        }

        stack.Children.Add(BuildStatGrid2x2(
            ("当前功耗 / 上限", powerText, _palette.PowerColor, null),
            ("核心频率", coreClkText, gpuBrush, null),
            (d?.MemoryClockMHz.HasValue == true ? "显存频率" : "3D 引擎", memClkText, null, null),
            (fourthLabel, fourthValue, null, null)));

        return CreateFixedCard(Card2HeightDip, bottomMargin: 8, stack);
    }

    // =========================================================================
    // 3. RAM 内存单区（固定 444 DIP：主读数+60s趋势 / 堆叠条+4格 / 固定 5 行排行）
    // =========================================================================

    private void RenderMemorySection(HardwareSnapshot snapshot)
    {
        ApplyFixedShellGeometry(isSleepingCompact: false);
        var mem = snapshot.Memory;
        string totalLabel = mem is not null ? $"{HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalTotalBytes)} GB" : string.Empty;
        SetHeader("RAM", _palette.RamColor, "物理与提交内存", totalLabel);

        if (mem is null)
        {
            ContentHost.Children.Add(CreateFixedCard(Card1HeightDip, 8, CreateText("暂未检测到内存传感器", 11, FontWeights.Normal, _palette.TextMuted, hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center)));
            ContentHost.Children.Add(CreateFixedCard(Card2HeightDip, 8, new Grid()));
            ContentHost.Children.Add(BuildTopProcessCard("专用内存排行", string.Empty, null, _palette.RamColor, "暂无进程数据"));
            return;
        }

        // 卡片 1（116 DIP）：主百分比 + 已用/总量 + 60 秒物理内存面积曲线
        ContentHost.Children.Add(BuildMemoryTrendCard(snapshot, mem));

        // 卡片 2（120 DIP）：三段堆叠内存条 + 2x2 精炼统计格
        ContentHost.Children.Add(BuildMemoryBreakdownCard(mem));

        // 卡片 3（138 DIP）：锁定 5 行槽位的 Top 专用内存应用排行
        string memEmptyHint = snapshot.DetailScope == DetailSectionKind.Memory && mem.TopProcesses is not null
            ? "暂无活跃进程数据"
            : "正在统计内存进程...";
        ContentHost.Children.Add(BuildTopProcessCard(
            "专用内存排行",
            $"{mem.ProcessCount} 进程",
            mem.TopProcesses,
            _palette.RamColor,
            memEmptyHint));
    }

    private Border BuildMemoryTrendCard(HardwareSnapshot snapshot, MemoryMetrics mem)
    {
        var stack = new StackPanel();

        Brush pctBrush = HardwareFormatter.GetMemoryPressureLevel(mem.PhysicalUsedPercent, mem.CommitPercent) switch
        {
            MemoryPressureLevel.Danger => _palette.DangerText,
            MemoryPressureLevel.Warning => _palette.WarnText,
            _ => _palette.TextMain
        };

        var leftBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        leftBlock.Children.Add(CreateText($"{mem.PhysicalUsedPercent:0}%", 20, FontWeights.Bold, pctBrush, vAlign: VerticalAlignment.Bottom));
        leftBlock.Children.Add(BuildDotLegend(_palette.RamColor, "物理占用", rightMargin: 0, leftMargin: 7, bottomMargin: 3));

        string ratio = $"{HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalUsedBytes)} / {HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalTotalBytes)} GB";
        var rightBlock = CreateText(ratio, 13.5, FontWeights.Bold, _palette.TextSub, vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 0, 1));

        var topRow = CreateSplitRow(leftBlock, rightBlock, bottomMargin: 6);
        topRow.Height = 30;
        stack.Children.Add(topRow);

        var memSeries = snapshot.History.Select(h => h.MemoryUsedPercent).ToList();
        stack.Children.Add(BuildDualSparkline(
            width: ChartInnerWidthDip,
            height: 60,
            primaryValues: memSeries,
            primaryMin: 0,
            primaryMax: 100,
            primaryBrush: _palette.RamColor,
            primaryAreaColor: _palette.RamAreaColor,
            secondaryValues: null,
            secondaryMin: 0,
            secondaryMax: 100,
            secondaryBrush: _palette.RamCacheColor));

        return CreateFixedCard(Card1HeightDip, bottomMargin: 8, stack);
    }

    private Border BuildMemoryBreakdownCard(MemoryMetrics mem)
    {
        var stack = new StackPanel();

        // 顶段三段堆叠内存条（固定 28 DIP + 6px 间距 = 34 DIP）
        var barSection = new StackPanel { Height = 28, Margin = new Thickness(0, 0, 0, 6) };
        var barHead = CreateSplitRow(
            CreateText("物理内存构成", 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            CreateText($"可用 {HardwareFormatter.FormatBytesReadable(mem.PhysicalAvailableBytes)}", 10.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center),
            bottomMargin: 5);
        barHead.Height = 15;
        barSection.Children.Add(barHead);

        long total = Math.Max(1, mem.PhysicalTotalBytes);
        double usedRatio = Math.Clamp((double)mem.PhysicalUsedBytes / total, 0, 1);
        double cacheRatio = Math.Clamp((double)mem.SystemCacheBytes / total, 0, Math.Max(0, 1 - usedRatio));
        double freeRatio = Math.Max(0, 1 - usedRatio - cacheRatio);

        var barGrid = new Grid { Height = 8 };
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, usedRatio), GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, cacheRatio), GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, freeRatio), GridUnitType.Star) });

        var usedSeg = new Border { Background = _palette.RamColor, Margin = new Thickness(0, 0, cacheRatio > 0.01 ? 1.5 : 0, 0) };
        Grid.SetColumn(usedSeg, 0);
        var cacheSeg = new Border { Background = _palette.RamCacheColor };
        Grid.SetColumn(cacheSeg, 1);
        barGrid.Children.Add(usedSeg);
        barGrid.Children.Add(cacheSeg);

        barSection.Children.Add(new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = _palette.TrackBg,
            ClipToBounds = true,
            Child = barGrid
        });
        stack.Children.Add(barSection);

        Brush commitBrush = mem.CommitPercent >= 95 ? _palette.DangerText
            : mem.CommitPercent >= 90 ? _palette.WarnText
            : _palette.TextMain;
        string commitVal = $"{HardwareFormatter.FormatGigabytesCompactValue(mem.CommitTotalBytes)}/{HardwareFormatter.FormatGigabytesCompactValue(mem.CommitLimitBytes)}G ({mem.CommitPercent:0}%)";
        string poolVal = $"{HardwareFormatter.FormatBytesReadable(mem.KernelPagedBytes)} / {HardwareFormatter.FormatBytesReadable(mem.KernelNonPagedBytes)}";

        stack.Children.Add(BuildStatGrid2x2(
            ("物理实占", HardwareFormatter.FormatBytesReadable(mem.PhysicalUsedBytes), _palette.RamColor, null),
            ("系统缓存", HardwareFormatter.FormatBytesReadable(mem.SystemCacheBytes), _palette.RamCacheColor, null),
            ("已提交页", commitVal, null, commitBrush),
            ("内核分页 / 非分页", poolVal, null, null)));

        return CreateFixedCard(Card2HeightDip, bottomMargin: 8, stack);
    }

    // =========================================================================
    // 4. NET 网络单区（固定 444 DIP：实时上下行+镜像波形 / 网卡+累计 / 固定 5 行 TCP）
    // =========================================================================

    private void RenderNetworkSection(HardwareSnapshot snapshot)
    {
        ApplyFixedShellGeometry(isSleepingCompact: false);
        var net = snapshot.Network;
        string adapterTitle = net?.PrimaryAdapter?.Name ?? net?.ActiveAdapterSummary ?? "网络监控";
        string linkSpeedText = net?.PrimaryAdapter is { } adp ? HardwareFormatter.FormatLinkSpeed(adp.LinkSpeedBitsPerSec) : string.Empty;
        SetHeader("NET", _palette.NetDownColor, adapterTitle, linkSpeedText, _palette.NetDownColor);

        if (net is null)
        {
            ContentHost.Children.Add(CreateFixedCard(Card1HeightDip, 8, CreateText("暂未检测到活动网络接口", 11, FontWeights.Normal, _palette.TextMuted, hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center)));
            ContentHost.Children.Add(CreateFixedCard(Card2HeightDip, 8, new Grid()));
            ContentHost.Children.Add(BuildTopProcessCard("活跃 TCP 连接排行", "ESTABLISHED", null, _palette.NetDownColor, "当前无活跃连接"));
            return;
        }

        // 卡片 1（116 DIP）：实时下载/上传大字 + 60 秒 30 柱上下镜像双向波形
        var (card1, peakBytesPerSec) = BuildNetworkTrendCard(snapshot, net);
        ContentHost.Children.Add(card1);

        // 卡片 2（120 DIP）：活动物理网卡 + IPv4/网关/累计上下行 2x2 格
        ContentHost.Children.Add(BuildNetworkBreakdownCard(net, peakBytesPerSec));

        // 卡片 3（138 DIP）：锁定 5 行槽位的活跃 TCP 连接 Top 5 应用排行
        string netEmptyHint = snapshot.DetailScope == DetailSectionKind.Network && net.TopTcpProcesses is not null
            ? "当前无活跃 TCP 连接"
            : "正在统计活跃连接...";
        ContentHost.Children.Add(BuildTopProcessCard(
            "活跃 TCP 连接排行",
            "ESTABLISHED",
            net.TopTcpProcesses,
            _palette.NetDownColor,
            netEmptyHint));
    }

    private (Border Card, double PeakBytesPerSec) BuildNetworkTrendCard(HardwareSnapshot snapshot, NetworkMetrics net)
    {
        var stack = new StackPanel();

        var downBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        downBlock.Children.Add(CreateText($"↓ {HardwareFormatter.FormatNetworkSpeed(net.DownloadBytesPerSec)}", 17.5, FontWeights.Bold, _palette.NetDownColor, vAlign: VerticalAlignment.Bottom));
        downBlock.Children.Add(CreateText("下载", 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Bottom, margin: new Thickness(5, 0, 0, 3)));

        var upBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom };
        upBlock.Children.Add(CreateText("上传", 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Bottom, margin: new Thickness(0, 0, 5, 3)));
        upBlock.Children.Add(CreateText($"↑ {HardwareFormatter.FormatNetworkSpeed(net.UploadBytesPerSec)}", 17.5, FontWeights.Bold, _palette.NetUpColor, vAlign: VerticalAlignment.Bottom));

        var topRow = CreateSplitRow(downBlock, upBlock, bottomMargin: 6);
        topRow.Height = 30;
        stack.Children.Add(topRow);

        var (histogram, peakBytesPerSec) = BuildBidirectionalNetworkChart(snapshot.History, ChartInnerWidthDip, 60, barCount: 30);
        stack.Children.Add(histogram);

        return (CreateFixedCard(Card1HeightDip, bottomMargin: 8, stack), peakBytesPerSec);
    }

    private Border BuildNetworkBreakdownCard(NetworkMetrics net, double peakBytesPerSec)
    {
        var stack = new StackPanel();
        var adp = net.PrimaryAdapter;

        // 顶段网卡摘要（固定 28 DIP + 6px 间距 = 34 DIP）
        var adpBlock = new StackPanel { Height = 28, Margin = new Thickness(0, 0, 0, 6) };
        // 用 DockPanel 替代水平 StackPanel，确保长网卡名触发 CharacterEllipsis 省略号而不被硬截断
        var leftGroup = new DockPanel { VerticalAlignment = VerticalAlignment.Center, LastChildFill = true };
        var typePill = new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(3.5),
            Padding = new Thickness(5, 1, 5, 1),
            Margin = new Thickness(0, 0, 6, 0),
            Child = CreateText(adp?.InterfaceTypeLabel ?? "网络", 9.5, FontWeights.SemiBold, _palette.TextSub)
        };
        DockPanel.SetDock(typePill, Dock.Left);
        leftGroup.Children.Add(typePill);
        leftGroup.Children.Add(CreateText(adp?.Name ?? net.ActiveAdapterSummary, 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center, trim: true));

        var headRow = CreateSplitRow(
            leftGroup,
            CreateText($"60s 峰值 {HardwareFormatter.FormatNetworkSpeed(peakBytesPerSec)}", 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center),
            bottomMargin: 2);
        headRow.Height = 15;
        adpBlock.Children.Add(headRow);

        string desc = adp is not null
            ? (net.IsFallbackVirtual ? $"{adp.Description}（回退接口）" : adp.Description)
            : net.ActiveAdapterSummary;
        adpBlock.Children.Add(CreateText(desc, 9.5, FontWeights.Normal, _palette.TextMuted, trim: true));
        stack.Children.Add(adpBlock);

        // 底段 2x2 精炼小格（固定 68 DIP）：IPv4、网关、累计下载、累计上传
        stack.Children.Add(BuildStatGrid2x2(
            ("IPv4 地址", adp?.IPv4Address ?? "--", null, null),
            ("默认网关", adp?.GatewayAddress ?? "--", null, null),
            ("本次累计下载", HardwareFormatter.FormatSessionTraffic(net.SessionDownloadBytes), _palette.NetDownColor, null),
            ("本次累计上传", HardwareFormatter.FormatSessionTraffic(net.SessionUploadBytes), _palette.NetUpColor, null)));

        return CreateFixedCard(Card2HeightDip, bottomMargin: 8, stack);
    }

    // =========================================================================
    // 5. 统一通用图形组件（固定 5 行排行卡、2x2 统计格、双曲线面积图、镜像网速柱图）
    // =========================================================================

    private Border BuildTopProcessCard(
        string title,
        string rightHint,
        IReadOnlyList<ProcessUsageEntry>? entries,
        Brush barBrush,
        string emptyHint)
    {
        var stack = new StackPanel();

        var header = CreateSplitRow(
            CreateText(title, 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            !string.IsNullOrEmpty(rightHint)
                ? CreateText(rightHint, 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center)
                : null,
            bottomMargin: 4);
        header.Height = 16;
        stack.Children.Add(header);

        // 严格锁死 100 DIP（5 行 x 20 DIP），无论当前条目是 0 条、2 条还是 5 条，卡片高度永不变动
        if (entries is null || entries.Count == 0)
        {
            var emptyHost = new Grid { Height = 100 };
            emptyHost.Children.Add(CreateText(emptyHint, 10.5, FontWeights.Normal, _palette.TextMuted,
                hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center));
            stack.Children.Add(emptyHost);
            return CreateFixedCard(Card3HeightDip, bottomMargin: 0, stack);
        }

        var listHost = new StackPanel { Height = 100 };
        double peakMetric = Math.Max(0.001, entries[0].MetricValue);
        int count = Math.Min(5, entries.Count);

        for (int i = 0; i < count; i++)
        {
            var item = entries[i];
            var row = new Grid
            {
                Height = 20,
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                ToolTip = item.InstanceCount > 1
                    ? $"{item.Name}（{item.InstanceCount} 个实例，主 PID {item.Pid}）右键查看操作"
                    : $"{item.Name}（PID {item.Pid}）右键查看操作"
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            row.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                HandleProcessRowRightClick(item);
            };

            var nameRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            if (item.InstanceCount > 1)
            {
                var countBadge = new Border
                {
                    Background = _palette.PillBg,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0.5, 4, 0.5),
                    Margin = new Thickness(5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = CreateText($"x{item.InstanceCount}", 9, FontWeights.SemiBold, _palette.TextMuted)
                };
                DockPanel.SetDock(countBadge, Dock.Right);
                nameRow.Children.Add(countBadge);
            }
            nameRow.Children.Add(CreateText(item.Name, 11, FontWeights.Medium, _palette.TextMain, vAlign: VerticalAlignment.Center, trim: true));
            Grid.SetColumn(nameRow, 0);

            double relRatio = Math.Clamp(item.MetricValue / peakMetric, 0.06, 1.0);
            var bar = BuildFullProgressBar(relRatio, barBrush, height: 4.5);
            bar.VerticalAlignment = VerticalAlignment.Center;
            bar.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(bar, 1);

            var valText = CreateText(item.FormattedValue, 11, FontWeights.SemiBold, _palette.TextSub,
                hAlign: HorizontalAlignment.Right, vAlign: VerticalAlignment.Center);
            Grid.SetColumn(valText, 2);

            row.Children.Add(nameRow);
            row.Children.Add(bar);
            row.Children.Add(valText);
            listHost.Children.Add(row);
        }

        stack.Children.Add(listHost);
        return CreateFixedCard(Card3HeightDip, bottomMargin: 0, stack);
    }

    private void HandleProcessRowRightClick(ProcessUsageEntry item)
    {
        if (_onProcessRowRightClick is null || !IsOpen) return;

        var screenPoint = NativeMethods.GetCursorScreenPosition();
        ProcessMenuOutcome outcome;
        _suppressDeactivateForContextMenu = true;
        try
        {
            outcome = _onProcessRowRightClick(screenPoint, item);
        }
        finally
        {
            _suppressDeactivateForContextMenu = false;
        }

        if (!IsOpen) return;

        switch (outcome)
        {
            case ProcessMenuOutcome.LaunchedExternal:
                if (!_isPinned) HidePopover();
                break;

            case ProcessMenuOutcome.Copied:
                Activate();
                if (_hwnd != IntPtr.Zero) _ = NativeMethods.SetForegroundWindow(_hwnd);
                break;

            default:
                // 菜单取消后：若鼠标仍在详情面板内则恢复前景焦点使后续点外部可正常自动收起，否则非固定态直接收起
                if (!_isPinned && _hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out var rect))
                {
                    var pt = NativeMethods.GetCursorScreenPosition();
                    bool inside = pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
                    if (!inside && NativeMethods.GetForegroundWindow() != _hwnd)
                    {
                        HidePopover();
                        break;
                    }
                }
                Activate();
                if (_hwnd != IntPtr.Zero) _ = NativeMethods.SetForegroundWindow(_hwnd);
                break;
        }
    }

    internal readonly record struct CoreBarPlacement(
        LogicalCoreSlot Slot,
        double LeftX,
        double Width);

    internal readonly record struct SmtBracketSpan(
        double LeftX,
        double RightX,
        CpuCoreKind Kind);

    internal sealed record TopologyBarStripLayout(
        IReadOnlyList<CoreBarPlacement> Bars,
        IReadOnlyList<double> GroupDividerXs,
        IReadOnlyList<SmtBracketSpan> SmtBrackets);

    /// <summary>
    /// 按物理核边界将超多核（>32 线程）拆分为多行，确保同一物理核的 SMT 超线程对绝不被拆断到上下两行
    /// </summary>
    internal static List<List<LogicalCoreSlot>> SplitSlotsIntoRows(IReadOnlyList<LogicalCoreSlot> slots, int targetRows)
    {
        var rows = new List<List<LogicalCoreSlot>>();
        if (slots.Count == 0) return rows;
        int rowCount = Math.Max(1, targetRows);

        var physGroups = new List<List<LogicalCoreSlot>>();
        for (int i = 0; i < slots.Count; i++)
        {
            if (physGroups.Count == 0 || physGroups[^1][0].PhysicalCoreOrdinal != slots[i].PhysicalCoreOrdinal)
            {
                physGroups.Add([slots[i]]);
            }
            else
            {
                physGroups[^1].Add(slots[i]);
            }
        }

        int perRowTarget = (slots.Count + rowCount - 1) / rowCount;
        var current = new List<LogicalCoreSlot>();
        foreach (var g in physGroups)
        {
            if (current.Count > 0 && current.Count + g.Count > perRowTarget && rows.Count < rowCount - 1)
            {
                rows.Add(current);
                current = [];
            }
            current.AddRange(g);
        }
        if (current.Count > 0) rows.Add(current);
        return rows;
    }

    /// <summary>
    /// 计算拓扑感知每核柱阵的精确水平布局（P/E/LP-E 分区竖线、SMT 组内紧贴间距、物理核间留白与底部配对线范围），独立暴露供单测检验不溢宽
    /// </summary>
    internal static TopologyBarStripLayout ComputeTopologyBarLayout(IReadOnlyList<LogicalCoreSlot> slots, double width)
    {
        int n = slots.Count;
        if (n == 0 || width <= 0) return new TopologyBarStripLayout([], [], []);

        bool dense = n > 32;
        double[] gapsBefore = new double[n];
        double totalGap = 0;

        for (int i = 1; i < n; i++)
        {
            var prev = slots[i - 1];
            var cur = slots[i];
            double g;
            if (cur.Kind != prev.Kind)
            {
                g = dense ? 5.0 : 8.0;
            }
            else if (cur.PhysicalCoreOrdinal == prev.PhysicalCoreOrdinal)
            {
                g = dense ? 0.5 : 0.8;
            }
            else if (cur.HasSmt || prev.HasSmt)
            {
                g = dense ? 1.4 : 2.6;
            }
            else
            {
                g = dense ? 1.0 : (n >= 24 ? 1.6 : 2.4);
            }
            gapsBefore[i] = g;
            totalGap += g;
        }

        // 极端多核单行保护：若总间距压缩到使柱宽不足 1 DIP，按比例收敛间距保证整体严格不超 width
        double maxAllowedGap = Math.Max(0, width - n * 1.0);
        if (totalGap > maxAllowedGap && totalGap > 0)
        {
            double gapScale = maxAllowedGap / totalGap;
            totalGap = 0;
            for (int i = 1; i < n; i++)
            {
                gapsBefore[i] *= gapScale;
                totalGap += gapsBefore[i];
            }
        }

        double barW = Math.Max(1.0, (width - totalGap) / n);
        var bars = new List<CoreBarPlacement>(n);
        var dividers = new List<double>(2);
        var brackets = new List<SmtBracketSpan>();

        double x = 0;
        for (int i = 0; i < n; i++)
        {
            if (i > 0)
            {
                double gap = gapsBefore[i];
                if (slots[i].Kind != slots[i - 1].Kind && gap >= 3.0)
                {
                    dividers.Add(x + gap / 2.0);
                }
                x += gap;
            }

            bars.Add(new CoreBarPlacement(slots[i], x, barW));
            x += barW;
        }

        // 收集同一物理核的 SMT 配对水平起止范围，用于绘制底部配对连线
        int bStart = 0;
        while (bStart < bars.Count)
        {
            int phys = bars[bStart].Slot.PhysicalCoreOrdinal;
            int bEnd = bStart;
            while (bEnd + 1 < bars.Count && bars[bEnd + 1].Slot.PhysicalCoreOrdinal == phys)
            {
                bEnd++;
            }
            if (bEnd > bStart && bars[bStart].Slot.HasSmt)
            {
                brackets.Add(new SmtBracketSpan(
                    bars[bStart].LeftX,
                    bars[bEnd].LeftX + bars[bEnd].Width,
                    bars[bStart].Slot.Kind));
            }
            bStart = bEnd + 1;
        }

        return new TopologyBarStripLayout(bars, dividers, brackets);
    }

    internal static string FormatCoreTooltip(LogicalCoreSlot slot, float totalPct)
    {
        string kindLabel = slot.Kind switch
        {
            CpuCoreKind.Performance => $"P核 {slot.KindCoreOrdinal}",
            CpuCoreKind.Efficiency => $"E核 {slot.KindCoreOrdinal}",
            CpuCoreKind.LowPowerEfficiency => $"LP-E核 {slot.KindCoreOrdinal}",
            _ => $"核心 {slot.KindCoreOrdinal}"
        };

        if (slot.HasSmt)
        {
            string threadLabel = slot.SmtThreadIndex == 0 ? "主线程" : "超线程";
            return $"{kindLabel} {threadLabel}：{totalPct:0}%";
        }

        return $"{kindLabel}：{totalPct:0}%";
    }

    private Brush ResolveCoreKindBaseBrush(CpuCoreKind kind) =>
        kind switch
        {
            CpuCoreKind.Efficiency => _palette.IntelColor,
            CpuCoreKind.LowPowerEfficiency => _palette.NetDownColor,
            _ => _palette.CpuColor
        };

    private Canvas BuildTopologyCoreBarStrip(
        IReadOnlyList<LogicalCoreSlot> slots,
        IReadOnlyList<CoreLoadSample> loads,
        double width,
        double height)
    {
        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            ClipToBounds = true
        };

        var layout = ComputeTopologyBarLayout(slots, width);
        if (layout.Bars.Count == 0) return canvas;

        bool drawSmtBrackets = layout.SmtBrackets.Count > 0 && height >= 24.0;
        double barAreaH = drawSmtBrackets ? height - 3.5 : height;

        // 1. 绘制 P 核 / E 核 / LP-E 核之间的竖向分隔细线
        foreach (double divX in layout.GroupDividerXs)
        {
            double snappedX = Math.Round(divX) + 0.5;
            canvas.Children.Add(new Line
            {
                X1 = snappedX,
                X2 = snappedX,
                Y1 = 2.0,
                Y2 = Math.Max(4.0, barAreaH - 2.0),
                Stroke = _palette.ShellBorder,
                StrokeThickness = 1.0,
                Opacity = 0.75,
                IsHitTestVisible = false
            });
        }

        // 2. 绘制各逻辑线程柱体（P 核蓝 / E 核青蓝与下方频率条呼应，超线程副线程半透明区分）
        for (int i = 0; i < layout.Bars.Count; i++)
        {
            var bar = layout.Bars[i];
            var slot = bar.Slot;
            float totalPct = slot.LogicalIndex >= 0 && slot.LogicalIndex < loads.Count
                ? Math.Clamp(loads[slot.LogicalIndex].TotalPercent, 0f, 100f)
                : 0f;

            double radius = Math.Min(2.0, bar.Width / 2.2);
            bool isSmtSibling = slot.HasSmt && slot.SmtThreadIndex > 0;

            var track = new Border
            {
                Width = bar.Width,
                Height = barAreaH,
                CornerRadius = new CornerRadius(radius),
                Background = _palette.TrackBg,
                Opacity = isSmtSibling ? 0.68 : 1.0,
                ToolTip = FormatCoreTooltip(slot, totalPct)
            };
            ToolTipService.SetInitialShowDelay(track, 120);
            Canvas.SetLeft(track, bar.LeftX);
            Canvas.SetTop(track, 0);
            canvas.Children.Add(track);

            double barH = barAreaH * (totalPct / 100.0);
            if (barH >= 0.8)
            {
                double h = Math.Max(2.0, barH);
                Brush fill = totalPct >= 90f ? _palette.DangerText
                    : totalPct >= 75f ? _palette.WarnText
                    : ResolveCoreKindBaseBrush(slot.Kind);
                var rect = new Border
                {
                    Width = bar.Width,
                    Height = h,
                    CornerRadius = new CornerRadius(radius),
                    Background = fill,
                    Opacity = isSmtSibling ? 0.58 : 1.0,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rect, bar.LeftX);
                Canvas.SetTop(rect, barAreaH - h);
                canvas.Children.Add(rect);
            }
        }

        // 3. 在每对 SMT 超线程底部绘制极细核分组连线，直观标识同属一颗物理核心
        if (drawSmtBrackets)
        {
            foreach (var bracket in layout.SmtBrackets)
            {
                var line = new Border
                {
                    Width = Math.Max(2.0, bracket.RightX - bracket.LeftX),
                    Height = 1.5,
                    CornerRadius = new CornerRadius(0.75),
                    Background = ResolveCoreKindBaseBrush(bracket.Kind),
                    Opacity = 0.42,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(line, bracket.LeftX);
                Canvas.SetTop(line, height - 1.5);
                canvas.Children.Add(line);
            }
        }

        return canvas;
    }

    private Canvas BuildUniformCoreBarStrip(IReadOnlyList<CoreLoadSample> loads, double width, double height)
    {
        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            ClipToBounds = true
        };

        int n = loads.Count;
        if (n == 0) return canvas;

        double gap = n >= 48 ? 1.0 : (n >= 24 ? 1.5 : 2.5);
        double barW = Math.Max(1.0, (width - gap * (n - 1)) / n);
        double radius = Math.Min(2.0, barW / 2.2);

        for (int i = 0; i < n; i++)
        {
            double x = i * (barW + gap);

            var track = new Border
            {
                Width = barW,
                Height = height,
                CornerRadius = new CornerRadius(radius),
                Background = _palette.TrackBg
            };
            Canvas.SetLeft(track, x);
            Canvas.SetTop(track, 0);
            canvas.Children.Add(track);

            float totalPct = Math.Clamp(loads[i].TotalPercent, 0f, 100f);
            double barH = height * (totalPct / 100.0);
            if (barH >= 0.8)
            {
                double h = Math.Max(2.0, barH);
                Brush fill = totalPct >= 90f ? _palette.DangerText
                    : totalPct >= 75f ? _palette.WarnText
                    : _palette.CpuColor;
                var rect = new Border
                {
                    Width = barW,
                    Height = h,
                    CornerRadius = new CornerRadius(radius),
                    Background = fill,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, height - h);
                canvas.Children.Add(rect);
            }
        }

        return canvas;
    }

    private Canvas BuildDualSparkline(
        double width,
        double height,
        List<float?> primaryValues,
        double primaryMin,
        double primaryMax,
        Brush primaryBrush,
        Color primaryAreaColor,
        List<float?>? secondaryValues,
        double secondaryMin,
        double secondaryMax,
        Brush secondaryBrush)
    {
        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            ClipToBounds = true
        };

        foreach (double ratio in (double[])[0.33, 0.67])
        {
            double y = Math.Round(height * ratio) + 0.5;
            canvas.Children.Add(new Line
            {
                X1 = 0,
                X2 = width,
                Y1 = y,
                Y2 = y,
                Stroke = _palette.GridLine,
                StrokeThickness = 1
            });
        }

        if (primaryValues.Count < 2)
        {
            var hint = CreateText("正在积累 60 秒趋势...", 10, FontWeights.Normal, _palette.TextMuted);
            Canvas.SetLeft(hint, 0);
            Canvas.SetTop(hint, (height - 14) / 2);
            canvas.Children.Add(hint);
            return canvas;
        }

        var primaryPts = BuildSeriesPoints(primaryValues, width, height, primaryMin, primaryMax);
        if (primaryPts.Count >= 2)
        {
            var areaFig = new PathFigure { StartPoint = new Point(primaryPts[0].X, height), IsClosed = true };
            foreach (var pt in primaryPts) areaFig.Segments.Add(new LineSegment(pt, true));
            areaFig.Segments.Add(new LineSegment(new Point(primaryPts[^1].X, height), true));
            var areaGeo = new PathGeometry();
            areaGeo.Figures.Add(areaFig);
            areaGeo.Freeze();

            var fillBrush = new LinearGradientBrush(
                Color.FromArgb(0x46, primaryAreaColor.R, primaryAreaColor.G, primaryAreaColor.B),
                Color.FromArgb(0x04, primaryAreaColor.R, primaryAreaColor.G, primaryAreaColor.B),
                new Point(0, 0),
                new Point(0, 1));
            fillBrush.Freeze();

            canvas.Children.Add(new Path { Data = areaGeo, Fill = fillBrush });

            canvas.Children.Add(new Path
            {
                Data = BuildPolylineGeometry(primaryPts),
                Stroke = primaryBrush,
                StrokeThickness = 1.75,
                StrokeLineJoin = PenLineJoin.Round
            });

            AddEndpointDot(canvas, primaryPts[^1], primaryBrush);
        }

        if (secondaryValues is { Count: >= 2 })
        {
            var secPts = BuildSeriesPoints(secondaryValues, width, height, secondaryMin, secondaryMax);
            if (secPts.Count >= 2)
            {
                canvas.Children.Add(new Path
                {
                    Data = BuildPolylineGeometry(secPts),
                    Stroke = secondaryBrush,
                    StrokeThickness = 1.35,
                    StrokeLineJoin = PenLineJoin.Round
                });
                AddEndpointDot(canvas, secPts[^1], secondaryBrush);
            }
        }

        return canvas;
    }

    private static List<Point> BuildSeriesPoints(List<float?> values, double width, double height, double minVal, double maxVal)
    {
        const double padY = 4.0;
        double span = Math.Max(1.0, maxVal - minVal);
        double usableH = Math.Max(6.0, height - padY * 2);
        int count = values.Count;
        var pts = new List<Point>(count);

        for (int i = 0; i < count; i++)
        {
            if (!values[i].HasValue || !float.IsFinite(values[i]!.Value)) continue;
            double x = count > 1 ? width * i / (count - 1) : width;
            double norm = Math.Clamp((values[i]!.Value - minVal) / span, 0.0, 1.0);
            double y = height - padY - norm * usableH;
            pts.Add(new Point(x, y));
        }

        return pts;
    }

    private static PathGeometry BuildPolylineGeometry(List<Point> pts)
    {
        var fig = new PathFigure { StartPoint = pts[0], IsClosed = false };
        for (int i = 1; i < pts.Count; i++) fig.Segments.Add(new LineSegment(pts[i], true));
        var geo = new PathGeometry();
        geo.Figures.Add(fig);
        geo.Freeze();
        return geo;
    }

    private static void AddEndpointDot(Canvas canvas, Point pt, Brush fill)
    {
        var dot = new Ellipse { Width = 5, Height = 5, Fill = fill };
        Canvas.SetLeft(dot, pt.X - 2.5);
        Canvas.SetTop(dot, pt.Y - 2.5);
        canvas.Children.Add(dot);
    }

    private (Canvas Chart, double PeakBytesPerSec) BuildBidirectionalNetworkChart(
        IReadOnlyList<TelemetryHistoryPoint> history,
        double width,
        double height,
        int barCount)
    {
        var canvas = new Canvas { Width = width, Height = height, ClipToBounds = true };
        double midY = Math.Floor(height / 2.0);

        canvas.Children.Add(new Line
        {
            X1 = 0,
            X2 = width,
            Y1 = midY + 0.5,
            Y2 = midY + 0.5,
            Stroke = _palette.GridLine,
            StrokeThickness = 1
        });

        var downSamples = new double[barCount];
        var upSamples = new double[barCount];
        int copyCount = Math.Min(barCount, history.Count);
        int srcStart = history.Count - copyCount;
        int dstStart = barCount - copyCount;

        double maxSpeed = 0;
        for (int i = 0; i < copyCount; i++)
        {
            double rawD = history[srcStart + i].NetDownBytesPerSec;
            double rawU = history[srcStart + i].NetUpBytesPerSec;
            double d = double.IsFinite(rawD) ? Math.Max(0, rawD) : 0;
            double u = double.IsFinite(rawU) ? Math.Max(0, rawU) : 0;
            downSamples[dstStart + i] = d;
            upSamples[dstStart + i] = u;
            if (d > maxSpeed) maxSpeed = d;
            if (u > maxSpeed) maxSpeed = u;
        }

        double scaleMax = Math.Max(64 * 1024.0, maxSpeed);
        double gap = 2.5;
        double barW = Math.Max(4.0, (width - gap * (barCount - 1)) / barCount);
        double maxHalfH = midY - 3.0;

        for (int i = 0; i < barCount; i++)
        {
            double x = i * (barW + gap);
            double downH = Math.Max(2.0, Math.Clamp(downSamples[i] / scaleMax, 0, 1) * maxHalfH);
            double upH = Math.Max(2.0, Math.Clamp(upSamples[i] / scaleMax, 0, 1) * maxHalfH);
            double opacity = i == barCount - 1 ? 1.0 : (0.52 + 0.44 * (i / (double)barCount));

            var downRect = new Border
            {
                Width = barW,
                Height = downH,
                CornerRadius = new CornerRadius(1.5, 1.5, 0.5, 0.5),
                Background = _palette.NetDownColor,
                Opacity = downSamples[i] > 512 ? opacity : 0.22
            };
            Canvas.SetLeft(downRect, x);
            Canvas.SetTop(downRect, midY - downH - 1.0);
            canvas.Children.Add(downRect);

            var upRect = new Border
            {
                Width = barW,
                Height = upH,
                CornerRadius = new CornerRadius(0.5, 0.5, 1.5, 1.5),
                Background = _palette.NetUpColor,
                Opacity = upSamples[i] > 512 ? opacity : 0.22
            };
            Canvas.SetLeft(upRect, x);
            Canvas.SetTop(upRect, midY + 2.0);
            canvas.Children.Add(upRect);
        }

        return (canvas, maxSpeed);
    }

    // =========================================================================
    // 6. 原子定高布局辅助方法
    // =========================================================================

    private Border CreateFixedCard(double heightDip, double bottomMargin, UIElement child) => new()
    {
        Width = InnerContentWidthDip,
        Height = heightDip,
        Background = _palette.CardBg,
        BorderBrush = _palette.CardBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(11, 8, 11, 8),
        Margin = new Thickness(0, 0, 0, bottomMargin),
        Child = child
    };

    private Grid BuildStatGrid2x2(
        (string Label, string Value, Brush? Dot, Brush? ValBrush) tl,
        (string Label, string Value, Brush? Dot, Brush? ValBrush) tr,
        (string Label, string Value, Brush? Dot, Brush? ValBrush) bl,
        (string Label, string Value, Brush? Dot, Brush? ValBrush) br)
    {
        var grid = new Grid { Height = 68 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(31) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(31) });

        var c00 = BuildCompactStatTile(tl.Label, tl.Value, tl.Dot, tl.ValBrush);
        Grid.SetRow(c00, 0); Grid.SetColumn(c00, 0);

        var c02 = BuildCompactStatTile(tr.Label, tr.Value, tr.Dot, tr.ValBrush);
        Grid.SetRow(c02, 0); Grid.SetColumn(c02, 2);

        var c20 = BuildCompactStatTile(bl.Label, bl.Value, bl.Dot, bl.ValBrush);
        Grid.SetRow(c20, 2); Grid.SetColumn(c20, 0);

        var c22 = BuildCompactStatTile(br.Label, br.Value, br.Dot, br.ValBrush);
        Grid.SetRow(c22, 2); Grid.SetColumn(c22, 2);

        grid.Children.Add(c00);
        grid.Children.Add(c02);
        grid.Children.Add(c20);
        grid.Children.Add(c22);
        return grid;
    }

    private Border BuildCompactStatTile(string label, string value, Brush? dotBrush, Brush? valueBrushOverride = null)
    {
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (dotBrush is not null)
        {
            top.Children.Add(new Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Fill = dotBrush,
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        top.Children.Add(CreateText(label, 9, FontWeights.Medium, _palette.TextMuted, trim: true));
        stack.Children.Add(top);
        stack.Children.Add(CreateText(value, 11, FontWeights.SemiBold, valueBrushOverride ?? _palette.TextMain,
            margin: new Thickness(0, 1, 0, 0), trim: true));

        return new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            Child = stack
        };
    }

    private Border BuildCompactMeterTile(string label, double ratio, string valueText, Brush fillBrush)
    {
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var top = CreateSplitRow(
            CreateText(label, 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center),
            CreateText(valueText, 10.5, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            bottomMargin: 3);
        stack.Children.Add(top);
        stack.Children.Add(BuildFullProgressBar(ratio, fillBrush, height: 4.5));

        return new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 3, 7, 3),
            Child = stack
        };
    }

    private Border BuildBatteryMiniPill(BatteryMetrics battery)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var body = new Border
        {
            Width = 14,
            Height = 8,
            CornerRadius = new CornerRadius(1.5),
            BorderThickness = new Thickness(1),
            BorderBrush = _palette.TextSub,
            Padding = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Border
            {
                Width = Math.Clamp(battery.ChargePercent / 100.0 * 10.0, 1.0, 10.0),
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(0.5),
                Background = battery.ChargePercent <= 20 && !battery.IsAcOnline ? _palette.DangerText : _palette.GpuColor
            }
        };
        row.Children.Add(body);
        row.Children.Add(CreateText(
            battery.IsCharging ? $"{battery.ChargePercent}% 充" : $"{battery.ChargePercent}%",
            9.5, FontWeights.SemiBold, _palette.TextSub, margin: new Thickness(4, 0, 0, 0)));

        return new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = row
        };
    }

    private Border BuildFullProgressBar(double ratio, Brush fillBrush, double height)
    {
        double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0;
        var grid = new Grid { Height = height };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, clamped), GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1.0 - clamped), GridUnitType.Star) });

        if (clamped > 0.005)
        {
            var fill = new Border
            {
                Background = fillBrush,
                CornerRadius = new CornerRadius(height / 2.0)
            };
            Grid.SetColumn(fill, 0);
            grid.Children.Add(fill);
        }

        return new Border
        {
            Height = height,
            CornerRadius = new CornerRadius(height / 2.0),
            Background = _palette.TrackBg,
            ClipToBounds = true,
            Child = grid
        };
    }

    private static Grid CreateSplitRow(FrameworkElement left, FrameworkElement? right, double topMargin = 0, double bottomMargin = 0)
    {
        var grid = new Grid { Margin = new Thickness(0, topMargin, 0, bottomMargin) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        if (right is not null)
        {
            right.HorizontalAlignment = HorizontalAlignment.Right;
            right.Margin = new Thickness(Math.Max(8, right.Margin.Left), right.Margin.Top, right.Margin.Right, right.Margin.Bottom);
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);
        }

        return grid;
    }

    private StackPanel BuildDotLegend(Brush dotBrush, string label, double rightMargin, double leftMargin = 0, double bottomMargin = 0)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(leftMargin, 0, rightMargin, bottomMargin)
        };
        sp.Children.Add(new Border
        {
            Width = 6,
            Height = 6,
            CornerRadius = new CornerRadius(1.5),
            Background = dotBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 3.5, 0)
        });
        sp.Children.Add(CreateText(label, 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center));
        return sp;
    }

    private static TextBlock CreateText(
        string text,
        double size,
        FontWeight weight,
        Brush foreground,
        HorizontalAlignment hAlign = HorizontalAlignment.Left,
        VerticalAlignment vAlign = VerticalAlignment.Top,
        Thickness? margin = null,
        bool trim = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontFamily = UiFont,
            FontSize = size,
            FontWeight = weight,
            Foreground = foreground,
            HorizontalAlignment = hAlign,
            VerticalAlignment = vAlign,
            Margin = margin ?? new Thickness(0)
        };
        if (trim) tb.TextTrimming = TextTrimming.CharacterEllipsis;
        return tb;
    }

    private Brush ResolveTempTextBrush(float? tempC) =>
        HardwareFormatter.GetTemperatureAlertLevel(tempC, _config.HighTempThresholdC) switch
        {
            TemperatureAlertLevel.Danger => _palette.DangerText,
            TemperatureAlertLevel.Warning => _palette.WarnText,
            _ => _palette.TextMain
        };

    private static string CleanCpuModelName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "处理器";
        return fullName
            .Replace("Intel(R) ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Core(TM) ", "Core ", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Processor", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private static string CleanGpuModelName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "图形处理器";
        return fullName
            .Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel(R) ", "Intel ", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }
}
