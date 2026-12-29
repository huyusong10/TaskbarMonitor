using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using TaskbarMonitor.Taskbar;

namespace TaskbarMonitor.UI;

/// <summary>
/// iStat Menus 风格单区精准图形化详情面板：
/// - 窄列垂直信息流（344 DIP 外框），锚定于被点击任务栏槽位的正上方；
/// - 点击不同槽位原地无闪烁切换视图与锚点，支持 ← / → 方向键相邻切区；
/// - 分别提供 CPU（240° 仪表 + 60s 曲线 + 每核负载柱阵 + Top 5 进程）、
///   GPU（活跃单卡仪表 + 显存/引擎 + 显存 Top 5 进程；D3 休眠卡零唤醒极简状态卡）、
///   RAM（三段堆叠条 + 60s 曲线 + 提交页/内核池 + 专用内存 Top 5 进程）、
///   NET（60s 大尺寸镜像双向波形 + 会话累计流量 + 活动物理网卡 + 活跃 TCP 连接 Top 5）；
/// - 弹窗收起期间零绘制与零额外采样。
/// </summary>
public partial class DetailPopoverWindow : Window
{
    private const double WindowWidthDip = 364.0;
    private const double InnerContentWidthDip = 320.0;
    private const double ChartInnerWidthDip = 296.0;

    private readonly AppConfig _config;
    private readonly Action<NativeMethods.POINT> _openSettingsMenu;
    private readonly Func<bool> _isPointerClickingOnBar;
    private readonly Action<BarSlotHitRegion?> _onActiveSlotChanged;
    private readonly Action<int> _onSwitchAdjacentSlot;

    private IntPtr _hwnd;
    private bool _hasShownOnce;
    private DashboardThemeKey? _lastThemeKey;
    private BarSlotHitRegion? _activeSlot;
    private int _lastPosX = int.MinValue;
    private int _lastPosY = int.MinValue;
    private long _lastActivatedTickMs;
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
        Brush ButtonBg,
        Brush ButtonBorder,
        Brush TextMain,
        Brush TextSub,
        Brush TextMuted,
        Brush TrackBg,
        Brush GridLine,
        Brush WarnBg,
        Brush WarnBorder,
        Brush WarnText,
        Brush DangerText,
        Brush BadgeSolidFg,
        Brush CpuColor,
        Color CpuAreaColor,
        Brush KernelColor,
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
            PillBg: B(0x10, 0x0F, 0x17, 0x2A),
            ButtonBg: B(0xE8, 0xFF, 0xFF, 0xFF),
            ButtonBorder: B(0x22, 0x0F, 0x17, 0x2A),
            TextMain: B(0xFF, 0x0F, 0x17, 0x2A),
            TextSub: B(0xFF, 0x33, 0x41, 0x55),
            TextMuted: B(0xFF, 0x64, 0x74, 0x8B),
            TrackBg: B(0x1A, 0x0F, 0x17, 0x2A),
            GridLine: B(0x12, 0x0F, 0x17, 0x2A),
            WarnBg: B(0x22, 0xD9, 0x77, 0x06),
            WarnBorder: B(0x45, 0xD9, 0x77, 0x06),
            WarnText: B(0xFF, 0xD9, 0x53, 0x00),
            DangerText: B(0xFF, 0xDC, 0x26, 0x26),
            BadgeSolidFg: B(0xFF, 0xFF, 0xFF, 0xFF),
            CpuColor: B(0xFF, 0x1D, 0x4E, 0xD8),
            CpuAreaColor: Color.FromRgb(0x1D, 0x4E, 0xD8),
            KernelColor: B(0xFF, 0xEA, 0x58, 0x0C),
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
            PillBg: B(0x14, 0xFF, 0xFF, 0xFF),
            ButtonBg: B(0x16, 0xFF, 0xFF, 0xFF),
            ButtonBorder: B(0x26, 0xFF, 0xFF, 0xFF),
            TextMain: B(0xFF, 0xF8, 0xFA, 0xFC),
            TextSub: B(0xFF, 0xCB, 0xD5, 0xE1),
            TextMuted: B(0xFF, 0x88, 0x99, 0xB0),
            TrackBg: B(0x20, 0xFF, 0xFF, 0xFF),
            GridLine: B(0x14, 0xFF, 0xFF, 0xFF),
            WarnBg: B(0x24, 0xFB, 0xBF, 0x24),
            WarnBorder: B(0x45, 0xFB, 0xBF, 0x24),
            WarnText: B(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: B(0xFF, 0xFB, 0x71, 0x85),
            BadgeSolidFg: B(0xFF, 0xFF, 0xFF, 0xFF),
            CpuColor: B(0xFF, 0x3B, 0x82, 0xF6),
            CpuAreaColor: Color.FromRgb(0x3B, 0x82, 0xF6),
            KernelColor: B(0xFF, 0xFB, 0x92, 0x3C),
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
            PillBg: B(0x1A, 0x2D, 0xD4, 0xBF),
            ButtonBg: B(0x16, 0x2D, 0xD4, 0xBF),
            ButtonBorder: B(0x38, 0x2D, 0xD4, 0xBF),
            TextMain: B(0xFF, 0xEC, 0xFE, 0xFF),
            TextSub: B(0xFF, 0xA5, 0xF3, 0xFC),
            TextMuted: B(0xFF, 0x64, 0x8B, 0x96),
            TrackBg: B(0x29, 0x2D, 0xD4, 0xBF),
            GridLine: B(0x1C, 0x2D, 0xD4, 0xBF),
            WarnBg: B(0x24, 0xFB, 0xBF, 0x24),
            WarnBorder: B(0x45, 0xFB, 0xBF, 0x24),
            WarnText: B(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: B(0xFF, 0xFB, 0x71, 0x85),
            BadgeSolidFg: B(0xFF, 0x06, 0x20, 0x28),
            CpuColor: B(0xFF, 0x22, 0xD3, 0xEE),
            CpuAreaColor: Color.FromRgb(0x22, 0xD3, 0xEE),
            KernelColor: B(0xFF, 0xFB, 0xBF, 0x24),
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
        Action<NativeMethods.POINT> openSettingsMenu,
        Func<bool> isPointerClickingOnBar,
        Action<BarSlotHitRegion?> onActiveSlotChanged,
        Action<int> onSwitchAdjacentSlot)
    {
        _config = config;
        _openSettingsMenu = openSettingsMenu;
        _isPointerClickingOnBar = isPointerClickingOnBar;
        _onActiveSlotChanged = onActiveSlotChanged;
        _onSwitchAdjacentSlot = onSwitchAdjacentSlot;
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        nint exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        exStyle |= (nint)NativeMethods.WS_EX_TOOLWINDOW;
        _ = NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!IsOpen) return;

        // 刚打开或切区重激活的 150ms 内忽略系统瞬态焦点波动
        if ((Environment.TickCount64 - _lastActivatedTickMs) < 150)
        {
            return;
        }

        // 若鼠标此刻正按在任务栏常驻条内，把关闭/切区决策权交给 TaskbarChildHost 的 WM_LBUTTONUP，
        // 避免点击另一槽位时先隐藏再重开产生闪烁
        if (_isPointerClickingOnBar())
        {
            return;
        }

        HidePopover();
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

    private void TaskMgrButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            HidePopover();
            Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Warn("启动任务管理器失败", ex);
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var pt = NativeMethods.GetCursorScreenPosition();
        HidePopover();
        _openSettingsMenu(pt);
    }

    /// <summary>
    /// 展开或原地切换至目标槽位：已开启状态下不 Hide/Show，直接替换内容并平滑移动锚点，确保零闪烁
    /// </summary>
    internal void ShowOrSwitchToSlot(BarSlotHitRegion targetSlot, TaskbarChildHost host, HardwareSnapshot? snapshot)
    {
        bool wasOpen = IsOpen;
        bool slotChanged = !string.Equals(_activeSlot?.SlotKey, targetSlot.SlotKey, StringComparison.OrdinalIgnoreCase);

        _activeSlot = targetSlot;
        ApplyTheme(TaskbarTracker.IsSystemTaskbarLightTheme());
        RenderSection(snapshot, targetSlot);

        _lastActivatedTickMs = Environment.TickCount64;
        if (!wasOpen)
        {
            _lastPosX = int.MinValue;
            _lastPosY = int.MinValue;
            Show();
            _hasShownOnce = true;
        }

        UpdateLayout();
        PositionAboveSlot(host, targetSlot, forceReposition: !wasOpen || slotChanged);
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

    internal void UpdateIfOpen(HardwareSnapshot snapshot, TaskbarChildHost host, BarSlotHitRegion? refreshedSlot)
    {
        if (!IsOpen) return;

        if (refreshedSlot is not null)
        {
            _activeSlot = refreshedSlot;
        }

        if (_activeSlot is null)
        {
            HidePopover();
            return;
        }

        ApplyTheme(TaskbarTracker.IsSystemTaskbarLightTheme());
        RenderSection(snapshot, _activeSlot);
        UpdateLayout();
        PositionAboveSlot(host, _activeSlot, forceReposition: false);
    }

    private void PositionAboveSlot(TaskbarChildHost host, BarSlotHitRegion slot, bool forceReposition)
    {
        if (_hwnd == IntPtr.Zero) return;
        var tb = host.CurrentTaskbar;
        if (tb is null) return;

        var barRect = host.GetScreenBoundsPx();
        if (barRect.Width <= 0 || barRect.Height <= 0) return;

        double scale = Math.Max(1.0, tb.Scale);
        OuterShell.Measure(new Size(344.0, double.PositiveInfinity));
        double desiredHeightDip = Math.Max(160.0, OuterShell.DesiredSize.Height + 20.0);

        int popW = (int)Math.Round(WindowWidthDip * scale);
        int popH = (int)Math.Round(desiredHeightDip * scale);
        int gapPx = (int)Math.Round(6 * scale);
        int edgeMarginPx = (int)Math.Round(6 * scale);

        // 水平居中对齐到被点击的槽位视觉中心，屏幕边缘自动内收防越界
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

        if (!forceReposition && Math.Abs(targetX - _lastPosX) <= 1 && Math.Abs(targetY - _lastPosY) <= 1)
        {
            _ = NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                targetX, targetY, popW, popH,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE);
            return;
        }

        _lastPosX = targetX;
        _lastPosY = targetY;

        _ = NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            targetX, targetY, popW, popH,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private void ApplyTheme(bool isSystemLight)
    {
        var key = _config.ColorTheme switch
        {
            TaskbarColorTheme.Obsidian => DashboardThemeKey.Obsidian,
            TaskbarColorTheme.CyberCyan => DashboardThemeKey.CyberCyan,
            _ => isSystemLight ? DashboardThemeKey.Light : DashboardThemeKey.Obsidian
        };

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
        ApplyButtonStyle(TaskMgrButton);
        ApplyButtonStyle(SettingsButton);
    }

    private void ApplyButtonStyle(Button btn)
    {
        btn.Background = _palette.ButtonBg;
        btn.BorderBrush = _palette.ButtonBorder;
        btn.Foreground = _palette.TextSub;
    }

    private void SetHeader(string badgeText, Brush badgeBg, string titleText)
    {
        HeaderBadge.Background = badgeBg;
        HeaderBadgeText.Text = badgeText;
        HeaderBadgeText.Foreground = _palette.BadgeSolidFg;
        HeaderTitleText.Text = titleText;
    }

    private void RenderSection(HardwareSnapshot? snapshot, BarSlotHitRegion slot)
    {
        ContentHost.Children.Clear();

        if (snapshot is null)
        {
            SetHeader(slot.Label, _palette.CpuColor, "正在初始化传感器");
            ContentHost.Children.Add(BuildNoticeCard("正在读取硬件传感器数据，请稍候..."));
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
    // 1. CPU 单区详情视图
    // =========================================================================

    private void RenderCpuSection(HardwareSnapshot snapshot)
    {
        var cpu = snapshot.Cpu;
        if (cpu is null)
        {
            SetHeader("CPU", _palette.CpuColor, "处理器");
            ContentHost.Children.Add(BuildNoticeCard("暂未检测到 CPU 传感器数据"));
            return;
        }

        SetHeader("CPU", _palette.CpuColor, CleanCpuModelName(cpu.FullName));

        // ① 顶部英雄卡：左侧 240° 温度/功耗环 + 右侧总占用与 P/E 核频率条
        ContentHost.Children.Add(BuildCpuHeroCard(cpu));

        // ② 60 秒负载与温度趋势图
        ContentHost.Children.Add(BuildCpuHistoryCard(snapshot, cpu));

        // ③ 每核心实时负载柱阵（用户态 + 内核态堆叠柱）
        ContentHost.Children.Add(BuildPerCoreLoadCard(cpu.CpuDetail));

        // ④ CPU 占用 Top 5 进程排行
        ContentHost.Children.Add(BuildTopProcessCard(
            title: "CPU 占用排行",
            rightHint: "按应用聚合",
            entries: cpu.CpuDetail?.TopProcesses,
            barBrush: _palette.CpuColor,
            emptyHint: snapshot.DetailScope == DetailSectionKind.Cpu ? "当前系统处于低负载空载状态" : "正在采样进程占用..."));

        // ⑤ 底部轻量状态行（进程数、线程数、开机时长，笔记本附带电池胶囊）
        ContentHost.Children.Add(BuildCpuFooterStrip(cpu.CpuDetail, snapshot.Memory, snapshot.Battery));

        if (!snapshot.IsPawnIoInstalled || (cpu.CpuDetail?.IsFallbackMode == true && !cpu.TemperatureC.HasValue))
        {
            ContentHost.Children.Add(BuildWarningBanner("未检测到 PawnIO 驱动，CPU 温度与功耗已降级，频率与核心负载保持实时采集。"));
        }
    }

    private Border BuildCpuHeroCard(DeviceMetrics cpu)
    {
        var card = CreateCard(bottomMargin: 8);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        double arcProgress = cpu.TemperatureC.HasValue
            ? Math.Clamp((cpu.TemperatureC.Value - 20.0) / 80.0, 0.05, 1.0)
            : Math.Clamp((cpu.LoadPercent ?? 0) / 100.0, 0.04, 1.0);
        Brush arcBrush = ResolveTempAccent(cpu.TemperatureC, _palette.CpuColor);

        var ring = BuildArcGauge(
            size: 86,
            progress: arcProgress,
            arcBrush: arcBrush,
            primaryText: cpu.TemperatureC.HasValue
                ? HardwareFormatter.FormatTemperature(cpu.TemperatureC)
                : HardwareFormatter.FormatLoad(cpu.LoadPercent),
            primaryBrush: ResolveTempTextBrush(cpu.TemperatureC),
            secondaryText: cpu.PowerW.HasValue
                ? HardwareFormatter.FormatPower(cpu.PowerW)
                : HardwareFormatter.FormatClock(cpu.ClockMHz));
        Grid.SetColumn(ring, 0);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(right, 2);

        // 总占用率行
        right.Children.Add(CreateSplitRow(
            CreateText("CPU 总占用", 10.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Bottom),
            CreateText(HardwareFormatter.FormatLoad(cpu.LoadPercent), 18, FontWeights.Bold, _palette.TextMain, hAlign: HorizontalAlignment.Right),
            bottomMargin: 7));

        var detail = cpu.CpuDetail;
        if (detail is { PCoreAvgMHz: not null } || detail is { ECoreAvgMHz: not null })
        {
            if (detail.PCoreAvgMHz.HasValue)
            {
                right.Children.Add(BuildMiniMeterRow("P核", detail.PCoreAvgMHz.Value / 6200.0,
                    HardwareFormatter.FormatClock(detail.PCoreAvgMHz), _palette.CpuColor, bottomMargin: 4));
            }
            if (detail.ECoreAvgMHz.HasValue)
            {
                right.Children.Add(BuildMiniMeterRow("E核", detail.ECoreAvgMHz.Value / 4800.0,
                    HardwareFormatter.FormatClock(detail.ECoreAvgMHz), _palette.IntelColor, bottomMargin: 4));
            }
        }
        else
        {
            right.Children.Add(BuildMiniMeterRow("主频", (cpu.ClockMHz ?? 0) / 6000.0,
                HardwareFormatter.FormatClock(cpu.ClockMHz), _palette.CpuColor, bottomMargin: 4));
        }

        // 附加细分读数行（核心功耗 / 核心最高温）
        var metaItems = new List<string>(2);
        if (detail?.CorePowerW is float cpw) metaItems.Add($"核心 {HardwareFormatter.FormatPower(cpw)}");
        if (detail?.CoreMaxTempC is float cmt) metaItems.Add($"峰值 {HardwareFormatter.FormatTemperature(cmt)}");
        if (metaItems.Count > 0)
        {
            right.Children.Add(CreateText(string.Join("  ", metaItems), 10, FontWeights.Medium, _palette.TextMuted, margin: new Thickness(0, 2, 0, 0)));
        }

        grid.Children.Add(ring);
        grid.Children.Add(right);
        card.Child = grid;
        return card;
    }

    private Border BuildCpuHistoryCard(HardwareSnapshot snapshot, DeviceMetrics cpu)
    {
        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var legend = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        legend.Children.Add(CreateText("60秒 趋势", 11, FontWeights.SemiBold, _palette.TextMain, margin: new Thickness(0, 0, 8, 0)));
        legend.Children.Add(BuildLegendChip(_palette.CpuColor, $"占用 {HardwareFormatter.FormatLoad(cpu.LoadPercent)}"));
        if (cpu.TemperatureC.HasValue)
        {
            legend.Children.Add(BuildLegendChip(_palette.PowerColor, $"温度 {HardwareFormatter.FormatTemperature(cpu.TemperatureC)}"));
        }
        header.Children.Add(legend);
        stack.Children.Add(header);

        var loadSeries = snapshot.History.Select(h => h.CpuLoadPercent).ToList();
        var tempSeries = snapshot.History.Select(h => h.CpuTempC).ToList();
        bool hasTemp = tempSeries.Any(v => v.HasValue);

        var chart = BuildDualSparkline(
            width: ChartInnerWidthDip,
            height: 50,
            primaryValues: loadSeries,
            primaryMin: 0,
            primaryMax: 100,
            primaryBrush: _palette.CpuColor,
            primaryAreaColor: _palette.CpuAreaColor,
            secondaryValues: hasTemp ? tempSeries : null,
            secondaryMin: 25,
            secondaryMax: 100,
            secondaryBrush: _palette.PowerColor);

        stack.Children.Add(chart);
        card.Child = stack;
        return card;
    }

    private Border BuildPerCoreLoadCard(CpuDetailInfo? detail)
    {
        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();

        var loads = detail?.PerCoreLoads;
        int coreCount = loads is { Count: > 0 } ? loads.Count : (detail?.LogicalCoreCount ?? Environment.ProcessorCount);

        var legend = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        legend.Children.Add(BuildDotLegend(_palette.CpuColor, "用户", rightMargin: 7));
        legend.Children.Add(BuildDotLegend(_palette.KernelColor, "内核", rightMargin: 0));
        stack.Children.Add(CreateSplitRow(
            CreateText($"每核负载（{coreCount} 线程）", 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            legend,
            bottomMargin: 6));

        if (loads is null || loads.Count == 0)
        {
            var placeholder = new Border
            {
                Height = 36,
                CornerRadius = new CornerRadius(5),
                Background = _palette.PillBg,
                Child = CreateText("正在采样各核心负载...", 10.5, FontWeights.Medium, _palette.TextMuted,
                    hAlign: HorizontalAlignment.Center, vAlign: VerticalAlignment.Center)
            };
            stack.Children.Add(placeholder);
            card.Child = stack;
            return card;
        }

        // 超过 32 线程自动拆成两排，保证每根核心柱清晰可辨；32 线程以内单排全宽自适应
        if (loads.Count > 32)
        {
            int split = (loads.Count + 1) / 2;
            stack.Children.Add(BuildCoreBarStrip(loads.Take(split).ToList(), ChartInnerWidthDip, 24));
            var secondRow = BuildCoreBarStrip(loads.Skip(split).ToList(), ChartInnerWidthDip, 24);
            secondRow.Margin = new Thickness(0, 4, 0, 0);
            stack.Children.Add(secondRow);
        }
        else
        {
            stack.Children.Add(BuildCoreBarStrip(loads, ChartInnerWidthDip, 38));
        }

        card.Child = stack;
        return card;
    }

    private Canvas BuildCoreBarStrip(IReadOnlyList<CoreLoadSample> loads, double width, double height)
    {
        var canvas = new Canvas
        {
            Width = width,
            Height = height,
            ClipToBounds = true
        };

        int n = loads.Count;
        if (n == 0) return canvas;

        double gap = n >= 24 ? 1.5 : 2.5;
        double barW = Math.Max(3.0, (width - gap * (n - 1)) / n);
        double radius = Math.Min(2.0, barW / 2.2);

        for (int i = 0; i < n; i++)
        {
            double x = i * (barW + gap);

            // 底槽轨道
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

            float kernelPct = Math.Clamp(loads[i].KernelPercent, 0f, 100f);
            float userPct = Math.Clamp(loads[i].UserPercent, 0f, 100f - kernelPct);
            double kernelH = height * (kernelPct / 100.0);
            double userH = height * (userPct / 100.0);

            if (kernelH >= 0.8)
            {
                double kh = Math.Max(1.5, kernelH);
                var kRect = new Border
                {
                    Width = barW,
                    Height = kh,
                    CornerRadius = new CornerRadius(userH >= 0.8 ? 0 : radius, userH >= 0.8 ? 0 : radius, radius, radius),
                    Background = _palette.KernelColor
                };
                Canvas.SetLeft(kRect, x);
                Canvas.SetTop(kRect, height - kh);
                canvas.Children.Add(kRect);
            }

            if (userH >= 0.8)
            {
                double uh = Math.Max(1.5, userH);
                double bottomOffset = kernelH >= 0.8 ? Math.Max(1.5, kernelH) : 0;
                double topY = Math.Max(0, height - bottomOffset - uh);
                double actualUh = Math.Max(1.0, height - bottomOffset - topY);
                var uRect = new Border
                {
                    Width = barW,
                    Height = actualUh,
                    CornerRadius = new CornerRadius(radius, radius, bottomOffset > 0 ? 0 : radius, bottomOffset > 0 ? 0 : radius),
                    Background = _palette.CpuColor
                };
                Canvas.SetLeft(uRect, x);
                Canvas.SetTop(uRect, topY);
                canvas.Children.Add(uRect);
            }
        }

        return canvas;
    }

    private Grid BuildCpuFooterStrip(CpuDetailInfo? detail, MemoryMetrics? mem, BatteryMetrics? battery)
    {
        int? procCount = detail?.ProcessCount ?? mem?.ProcessCount;
        int? threadCount = detail?.ThreadCount ?? mem?.ThreadCount;
        long? uptime = detail?.UptimeSeconds;

        var parts = new List<string>(3);
        if (procCount.HasValue && procCount.Value > 0) parts.Add($"进程 {procCount.Value}");
        if (threadCount.HasValue && threadCount.Value > 0) parts.Add($"线程 {threadCount.Value}");
        if (uptime.HasValue) parts.Add($"运行 {HardwareFormatter.FormatUptime(uptime.Value)}");

        var leftText = CreateText(
            parts.Count > 0 ? string.Join("  ", parts) : "实时硬件采样中",
            10,
            FontWeights.Medium,
            _palette.TextMuted,
            vAlign: VerticalAlignment.Center);

        var row = CreateSplitRow(leftText, battery is not null ? BuildBatteryMiniPill(battery) : null, topMargin: 2);
        row.Margin = new Thickness(2, 2, 2, 0);
        return row;
    }

    private Border BuildBatteryMiniPill(BatteryMetrics battery)
    {
        var pill = new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center
        };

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

        string text = battery.IsCharging
            ? $"{battery.ChargePercent}% 充"
            : battery.PowerRateW.HasValue
                ? $"{battery.ChargePercent}% {HardwareFormatter.FormatPower(battery.PowerRateW)}"
                : $"{battery.ChargePercent}%";
        row.Children.Add(CreateText(text, 10, FontWeights.SemiBold, _palette.TextSub, margin: new Thickness(4, 0, 0, 0)));

        pill.Child = row;
        return pill;
    }

    // =========================================================================
    // 2. GPU 单区详情视图（区分 D0 活跃卡与 D3 深度休眠卡）
    // =========================================================================

    private void RenderGpuSection(HardwareSnapshot snapshot, BarSlotHitRegion slot)
    {
        var gpu = snapshot.Gpus.FirstOrDefault(g =>
                      !string.IsNullOrEmpty(slot.DeviceId) &&
                      string.Equals(g.Id, slot.DeviceId, StringComparison.OrdinalIgnoreCase))
                  ?? (snapshot.Gpus.Count > 0 ? snapshot.Gpus[0] : null);

        if (gpu is null)
        {
            SetHeader(slot.Label, _palette.GpuColor, "图形处理器");
            ContentHost.Children.Add(BuildNoticeCard("暂未检测到对应物理显卡"));
            return;
        }

        var accentKind = HardwareFormatter.GetAccentKind(gpu);
        Brush gpuBrush = accentKind == DeviceAccentKind.IntelGpu ? _palette.IntelColor : _palette.GpuColor;
        Color gpuAreaColor = accentKind == DeviceAccentKind.IntelGpu ? _palette.IntelAreaColor : _palette.GpuAreaColor;

        if (gpu.IsSleeping)
        {
            SetHeader(gpu.ShortName, _palette.TextMuted, CleanGpuModelName(gpu.FullName));
            ContentHost.Children.Add(BuildSleepingGpuCard(gpu));
            return;
        }

        SetHeader(gpu.ShortName, gpuBrush, CleanGpuModelName(gpu.FullName));

        // ① 顶部英雄卡：左侧 240° 温度/功耗环 + 右侧负载、功耗墙、核心与显存频率
        ContentHost.Children.Add(BuildGpuHeroCard(gpu, gpuBrush));

        // ② 60 秒专属 GPU 负载与温度趋势图
        ContentHost.Children.Add(BuildGpuHistoryCard(snapshot, gpu, gpuBrush, gpuAreaColor));

        // ③ 显存与引擎/风扇细分卡
        var detailCard = BuildGpuDetailCard(gpu, gpuBrush);
        if (detailCard is not null)
        {
            ContentHost.Children.Add(detailCard);
        }

        // ④ Top 5 显存占用进程（NVIDIA NVML 原生采集；核显/无数据时优雅收起或提示）
        if (gpu.GpuDetail?.TopProcesses is { Count: > 0 } gpuProcs)
        {
            ContentHost.Children.Add(BuildTopProcessCard(
                title: "显存占用排行",
                rightHint: "按应用聚合",
                entries: gpuProcs,
                barBrush: gpuBrush,
                emptyHint: string.Empty));
        }
        else if (gpu.SourceNote?.Contains("NVML", StringComparison.OrdinalIgnoreCase) == true)
        {
            ContentHost.Children.Add(BuildTopProcessCard(
                title: "显存占用排行",
                rightHint: "按应用聚合",
                entries: null,
                barBrush: gpuBrush,
                emptyHint: snapshot.DetailScope == DetailSectionKind.Gpu ? "当前无活动图形或计算进程" : "正在读取显存进程..."));
        }
    }

    private Border BuildSleepingGpuCard(DeviceMetrics gpu)
    {
        var card = CreateCard(bottomMargin: 0);
        var stack = new StackPanel();

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        statusRow.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = _palette.TextMuted,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        statusRow.Children.Add(CreateText("D3 深度休眠", 13.5, FontWeights.Bold, _palette.TextMain));

        var wattPill = new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 2.5, 8, 2.5),
            Child = CreateText("0W", 12, FontWeights.Bold, _palette.TextSub)
        };
        stack.Children.Add(CreateSplitRow(statusRow, wattPill, topMargin: 2, bottomMargin: 10));

        var desc = new TextBlock
        {
            Text = "当前无图形负载，已跳过底层硬件轮询以保持低功耗休眠。应用唤醒该显卡后将自动恢复温度与频率采集。",
            FontFamily = UiFont,
            FontSize = 11,
            Foreground = _palette.TextSub,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            Margin = new Thickness(0, 0, 0, 10)
        };
        stack.Children.Add(desc);

        var metaBox = new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 6, 8, 6),
            Child = CreateText($"状态来源：{gpu.SourceNote ?? "设备电源管理 D3"}", 10, FontWeights.Medium, _palette.TextMuted)
        };
        stack.Children.Add(metaBox);

        card.Child = stack;
        return card;
    }

    private Border BuildGpuHeroCard(DeviceMetrics gpu, Brush gpuBrush)
    {
        var card = CreateCard(bottomMargin: 8);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        double arcProgress = gpu.TemperatureC.HasValue
            ? Math.Clamp((gpu.TemperatureC.Value - 20.0) / 75.0, 0.05, 1.0)
            : Math.Clamp((gpu.LoadPercent ?? 0) / 100.0, 0.04, 1.0);

        var ring = BuildArcGauge(
            size: 86,
            progress: arcProgress,
            arcBrush: ResolveTempAccent(gpu.TemperatureC, gpuBrush),
            primaryText: gpu.TemperatureC.HasValue
                ? HardwareFormatter.FormatTemperature(gpu.TemperatureC)
                : HardwareFormatter.FormatLoad(gpu.LoadPercent),
            primaryBrush: ResolveTempTextBrush(gpu.TemperatureC),
            secondaryText: gpu.PowerW.HasValue
                ? HardwareFormatter.FormatPower(gpu.PowerW)
                : HardwareFormatter.FormatClock(gpu.ClockMHz));
        Grid.SetColumn(ring, 0);

        var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(right, 2);

        right.Children.Add(CreateSplitRow(
            CreateText("GPU 负载", 10.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Bottom),
            CreateText(HardwareFormatter.FormatLoad(gpu.LoadPercent), 18, FontWeights.Bold, _palette.TextMain, hAlign: HorizontalAlignment.Right),
            bottomMargin: 7));

        var d = gpu.GpuDetail;
        if (d?.PowerLimitW is float pl && pl > 0 && gpu.PowerW.HasValue)
        {
            right.Children.Add(BuildMiniMeterRow(
                "功耗",
                gpu.PowerW.Value / pl,
                $"{HardwareFormatter.FormatPowerValue(gpu.PowerW)}/{pl:0}W",
                _palette.PowerColor,
                bottomMargin: 5));
        }

        // 核心频率 / 显存频率或风扇两列紧排
        FrameworkElement? rightInfo = d?.FanSpeedPercent is int fan
            ? CreateLabelValueInline("风扇 ", $"{fan}%")
            : d?.MemoryClockMHz is float mclk
                ? CreateLabelValueInline("显存 ", HardwareFormatter.FormatClock(mclk))
                : null;
        right.Children.Add(CreateSplitRow(
            CreateLabelValueInline("核心 ", HardwareFormatter.FormatClock(gpu.ClockMHz)),
            rightInfo,
            topMargin: 2));

        if (d?.FanSpeedPercent is not null && d?.MemoryClockMHz is float memClkSecond)
        {
            right.Children.Add(CreateLabelValueInline("显存频率 ", $"{memClkSecond:0} MHz", topMargin: 3));
        }

        grid.Children.Add(ring);
        grid.Children.Add(right);
        card.Child = grid;
        return card;
    }

    private Border BuildGpuHistoryCard(HardwareSnapshot snapshot, DeviceMetrics gpu, Brush gpuBrush, Color gpuAreaColor)
    {
        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var legend = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        legend.Children.Add(CreateText("60秒 趋势", 11, FontWeights.SemiBold, _palette.TextMain, margin: new Thickness(0, 0, 8, 0)));
        legend.Children.Add(BuildLegendChip(gpuBrush, $"负载 {HardwareFormatter.FormatLoad(gpu.LoadPercent)}"));
        if (gpu.TemperatureC.HasValue)
        {
            legend.Children.Add(BuildLegendChip(_palette.PowerColor, $"温度 {HardwareFormatter.FormatTemperature(gpu.TemperatureC)}"));
        }
        header.Children.Add(legend);
        stack.Children.Add(header);

        List<float?> loadSeries;
        List<float?> tempSeries;
        if (snapshot.SelectedGpuHistory is { Count: > 0 } gpuHist)
        {
            loadSeries = gpuHist.Select(h => h.LoadPercent).ToList();
            tempSeries = gpuHist.Select(h => h.TempC).ToList();
        }
        else
        {
            loadSeries = snapshot.History.Select(h => h.PrimaryGpuLoadPercent).ToList();
            tempSeries = snapshot.History.Select(h => h.PrimaryGpuTempC).ToList();
        }

        bool hasTemp = tempSeries.Any(v => v.HasValue);
        stack.Children.Add(BuildDualSparkline(
            width: ChartInnerWidthDip,
            height: 48,
            primaryValues: loadSeries,
            primaryMin: 0,
            primaryMax: 100,
            primaryBrush: gpuBrush,
            primaryAreaColor: gpuAreaColor,
            secondaryValues: hasTemp ? tempSeries : null,
            secondaryMin: 25,
            secondaryMax: 95,
            secondaryBrush: _palette.PowerColor));

        card.Child = stack;
        return card;
    }

    private Border? BuildGpuDetailCard(DeviceMetrics gpu, Brush gpuBrush)
    {
        var d = gpu.GpuDetail;
        if (d is null) return null;

        var rows = new List<FrameworkElement>(4);

        // 显存条
        if (d.VramUsedBytes.HasValue && d.VramTotalBytes is > 0)
        {
            double pct = Math.Clamp(d.VramUsedBytes.Value * 100.0 / d.VramTotalBytes.Value, 0, 100);
            var vramBlock = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
            string vramText = $"{HardwareFormatter.FormatGigabytesCompactValue(d.VramUsedBytes.Value)} / {HardwareFormatter.FormatGigabytesCompactValue(d.VramTotalBytes.Value)} GB ({pct:0}%)";
            vramBlock.Children.Add(CreateSplitRow(
                CreateText("显存占用", 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
                CreateText(vramText, 10.5, FontWeights.SemiBold, _palette.TextSub, vAlign: VerticalAlignment.Center),
                bottomMargin: 4));
            vramBlock.Children.Add(BuildFullProgressBar(pct / 100.0, gpuBrush, height: 6));
            rows.Add(vramBlock);
        }
        else if (d.VramUsedBytes.HasValue)
        {
            rows.Add(CreateKeyValueRow("共享显存已用", HardwareFormatter.FormatBytesReadable(d.VramUsedBytes.Value), bottomMargin: 5));
        }

        // 引擎进度条（仅展示当前显卡支持的引擎）
        if (d.D3d3dPercent.HasValue)
        {
            rows.Add(BuildMiniMeterRow("3D 引擎", d.D3d3dPercent.Value / 100.0, $"{d.D3d3dPercent.Value:0}%", gpuBrush, bottomMargin: 4, labelWidth: 54));
        }
        if (d.VideoEncodePercent.HasValue)
        {
            rows.Add(BuildMiniMeterRow("视频编码", d.VideoEncodePercent.Value / 100.0, $"{d.VideoEncodePercent.Value:0}%", _palette.CpuColor, bottomMargin: 4, labelWidth: 54));
        }
        if (d.VideoDecodePercent.HasValue)
        {
            rows.Add(BuildMiniMeterRow("视频解码", d.VideoDecodePercent.Value / 100.0, $"{d.VideoDecodePercent.Value:0}%", _palette.RamCacheColor, bottomMargin: 4, labelWidth: 54));
        }
        if (d.D3dVideoProcessPercent.HasValue)
        {
            rows.Add(BuildMiniMeterRow("视频处理", d.D3dVideoProcessPercent.Value / 100.0, $"{d.D3dVideoProcessPercent.Value:0}%", _palette.RamColor, bottomMargin: 0, labelWidth: 54));
        }

        if (rows.Count == 0) return null;

        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();
        foreach (var r in rows) stack.Children.Add(r);
        card.Child = stack;
        return card;
    }

    // =========================================================================
    // 3. RAM 内存单区详情视图
    // =========================================================================

    private void RenderMemorySection(HardwareSnapshot snapshot)
    {
        var mem = snapshot.Memory;
        SetHeader("RAM", _palette.RamColor, "内存与提交页");

        if (mem is null)
        {
            ContentHost.Children.Add(BuildNoticeCard("暂未检测到内存传感器数据"));
            return;
        }

        // ① 顶部堆叠构成卡 + 2x2 关键指标格
        ContentHost.Children.Add(BuildMemoryOverviewCard(mem));

        // ② 60 秒物理内存占用率面积曲线
        ContentHost.Children.Add(BuildMemoryHistoryCard(snapshot, mem));

        // ③ Top 5 内存进程（按专用工作集排序）
        ContentHost.Children.Add(BuildTopProcessCard(
            title: "专用内存排行",
            rightHint: $"进程 {mem.ProcessCount}",
            entries: mem.TopProcesses,
            barBrush: _palette.RamColor,
            emptyHint: "正在读取进程内存占用..."));
    }

    private Border BuildMemoryOverviewCard(MemoryMetrics mem)
    {
        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();

        // 标题行：已用 / 总量 + 大字百分比
        string ratio = $"{HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalUsedBytes)} / {HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalTotalBytes)} GB";
        Brush pctBrush = mem.PhysicalUsedPercent >= 90 ? _palette.DangerText
            : mem.PhysicalUsedPercent >= 80 ? _palette.WarnText
            : _palette.RamColor;
        stack.Children.Add(CreateSplitRow(
            CreateText(ratio, 15, FontWeights.Bold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            CreateText($"{mem.PhysicalUsedPercent:0}%", 15, FontWeights.Bold, pctBrush, vAlign: VerticalAlignment.Center),
            bottomMargin: 7));

        // 三段堆叠构成条：物理实占（紫）+ 系统缓存（青）+ 空闲可用（灰）
        long total = Math.Max(1, mem.PhysicalTotalBytes);
        double usedRatio = Math.Clamp((double)mem.PhysicalUsedBytes / total, 0, 1);
        double cacheRatio = Math.Clamp((double)mem.SystemCacheBytes / total, 0, Math.Max(0, 1 - usedRatio));
        double freeRatio = Math.Max(0, 1 - usedRatio - cacheRatio);

        var barGrid = new Grid { Height = 9 };
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, usedRatio), GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, cacheRatio), GridUnitType.Star) });
        barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, freeRatio), GridUnitType.Star) });

        var usedSeg = new Border { Background = _palette.RamColor, Margin = new Thickness(0, 0, cacheRatio > 0.01 ? 1.5 : 0, 0) };
        Grid.SetColumn(usedSeg, 0);
        var cacheSeg = new Border { Background = _palette.RamCacheColor };
        Grid.SetColumn(cacheSeg, 1);
        barGrid.Children.Add(usedSeg);
        barGrid.Children.Add(cacheSeg);

        var track = new Border
        {
            Height = 9,
            CornerRadius = new CornerRadius(4.5),
            Background = _palette.TrackBg,
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 9),
            Child = barGrid
        };
        stack.Children.Add(track);

        // 2x2 精炼指标格
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var activeCell = BuildMetricStatTile("物理实占", HardwareFormatter.FormatBytesReadable(mem.PhysicalUsedBytes), _palette.RamColor);
        Grid.SetRow(activeCell, 0); Grid.SetColumn(activeCell, 0);

        var cacheCell = BuildMetricStatTile("系统缓存", HardwareFormatter.FormatBytesReadable(mem.SystemCacheBytes), _palette.RamCacheColor);
        Grid.SetRow(cacheCell, 0); Grid.SetColumn(cacheCell, 2);

        Brush commitBrush = mem.CommitPercent >= 92 ? _palette.DangerText
            : mem.CommitPercent >= 80 ? _palette.WarnText
            : _palette.TextMain;
        string commitVal = $"{HardwareFormatter.FormatGigabytesCompactValue(mem.CommitTotalBytes)}/{HardwareFormatter.FormatGigabytesCompactValue(mem.CommitLimitBytes)}G ({mem.CommitPercent:0}%)";
        var commitCell = BuildMetricStatTile("已提交页", commitVal, null, valueBrushOverride: commitBrush);
        Grid.SetRow(commitCell, 2); Grid.SetColumn(commitCell, 0);

        string poolVal = $"{HardwareFormatter.FormatBytesReadable(mem.KernelPagedBytes)} / {HardwareFormatter.FormatBytesReadable(mem.KernelNonPagedBytes)}";
        var poolCell = BuildMetricStatTile("内核分页 / 非分页", poolVal, null);
        Grid.SetRow(poolCell, 2); Grid.SetColumn(poolCell, 2);

        grid.Children.Add(activeCell);
        grid.Children.Add(cacheCell);
        grid.Children.Add(commitCell);
        grid.Children.Add(poolCell);
        stack.Children.Add(grid);

        // 可用内存与提交峰值底行
        stack.Children.Add(CreateSplitRow(
            CreateText($"可用 {HardwareFormatter.FormatBytesReadable(mem.PhysicalAvailableBytes)}", 10, FontWeights.Medium, _palette.TextMuted),
            CreateText($"提交峰值 {HardwareFormatter.FormatBytesReadable(mem.CommitPeakBytes)}", 10, FontWeights.Medium, _palette.TextMuted),
            topMargin: 7));

        card.Child = stack;
        return card;
    }

    private Border BuildMemoryHistoryCard(HardwareSnapshot snapshot, MemoryMetrics mem)
    {
        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();

        stack.Children.Add(CreateSplitRow(
            CreateText("60秒 物理内存占用", 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            CreateText($"{mem.PhysicalUsedPercent:0.0}%", 10.5, FontWeights.SemiBold, _palette.RamColor, vAlign: VerticalAlignment.Center),
            bottomMargin: 6));

        var memSeries = snapshot.History.Select(h => h.MemoryUsedPercent).ToList();
        stack.Children.Add(BuildDualSparkline(
            width: ChartInnerWidthDip,
            height: 44,
            primaryValues: memSeries,
            primaryMin: 0,
            primaryMax: 100,
            primaryBrush: _palette.RamColor,
            primaryAreaColor: _palette.RamAreaColor,
            secondaryValues: null,
            secondaryMin: 0,
            secondaryMax: 100,
            secondaryBrush: _palette.RamCacheColor));

        card.Child = stack;
        return card;
    }

    // =========================================================================
    // 4. NET 网络单区详情视图（方案 A：大双向波形 + 累计流量 + 物理网卡 + 活跃 TCP 连接排行）
    // =========================================================================

    private void RenderNetworkSection(HardwareSnapshot snapshot)
    {
        var net = snapshot.Network;
        string headerTitle = net?.PrimaryAdapter is { } adp
            ? $"{adp.Name}  {HardwareFormatter.FormatLinkSpeed(adp.LinkSpeedBitsPerSec)}"
            : (net?.ActiveAdapterSummary ?? "网络监控");
        SetHeader("NET", _palette.NetDownColor, headerTitle);

        if (net is null)
        {
            ContentHost.Children.Add(BuildNoticeCard("暂未检测到活动网络接口"));
            return;
        }

        // ① 实时上下行大字 + 60 秒大尺寸镜像双向柱状图 + 会话累计流量
        ContentHost.Children.Add(BuildNetworkTrafficCard(snapshot, net));

        // ② 活动物理网卡详情卡
        if (net.PrimaryAdapter is not null)
        {
            ContentHost.Children.Add(BuildNetworkAdapterCard(net.PrimaryAdapter, net.IsFallbackVirtual));
        }

        // ③ 活跃 TCP 连接排行（ESTABLISHED 快照，零 ETW 抓包开销）
        ContentHost.Children.Add(BuildTopProcessCard(
            title: "活跃 TCP 连接排行",
            rightHint: "ESTABLISHED",
            entries: net.TopTcpProcesses,
            barBrush: _palette.NetDownColor,
            emptyHint: snapshot.DetailScope == DetailSectionKind.Network ? "当前无活跃 TCP 连接" : "正在统计网络连接..."));
    }

    private Border BuildNetworkTrafficCard(HardwareSnapshot snapshot, NetworkMetrics net)
    {
        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();

        // 实时上下行速率两列
        var rateGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        rateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rateGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var downPanel = new StackPanel();
        downPanel.Children.Add(CreateText("下载速率", 10, FontWeights.Medium, _palette.TextMuted));
        downPanel.Children.Add(CreateText($"↓ {HardwareFormatter.FormatNetworkSpeed(net.DownloadBytesPerSec)}", 16, FontWeights.Bold, _palette.NetDownColor, margin: new Thickness(0, 1, 0, 0)));
        Grid.SetColumn(downPanel, 0);

        var upPanel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
        upPanel.Children.Add(CreateText("上传速率", 10, FontWeights.Medium, _palette.TextMuted, hAlign: HorizontalAlignment.Right));
        upPanel.Children.Add(CreateText($"↑ {HardwareFormatter.FormatNetworkSpeed(net.UploadBytesPerSec)}", 16, FontWeights.Bold, _palette.NetUpColor, hAlign: HorizontalAlignment.Right, margin: new Thickness(0, 1, 0, 0)));
        Grid.SetColumn(upPanel, 1);

        rateGrid.Children.Add(downPanel);
        rateGrid.Children.Add(upPanel);
        stack.Children.Add(rateGrid);

        // 60 秒 30 柱大尺寸双向镜像柱状图 + 峰值标尺
        var (histogram, peakBytesPerSec) = BuildBidirectionalNetworkChart(snapshot.History, ChartInnerWidthDip, 64, barCount: 30);
        stack.Children.Add(histogram);

        stack.Children.Add(CreateSplitRow(
            CreateText("最近 60 秒双向吞吐", 9.5, FontWeights.Medium, _palette.TextMuted),
            CreateText($"峰值 {HardwareFormatter.FormatNetworkSpeed(peakBytesPerSec)}", 9.5, FontWeights.Medium, _palette.TextMuted),
            topMargin: 4,
            bottomMargin: 8));

        // 本次会话累计流量条
        var totalGrid = new Grid();
        totalGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        totalGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        totalGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rxTile = BuildMetricStatTile("本次累计下载", HardwareFormatter.FormatSessionTraffic(net.SessionDownloadBytes), _palette.NetDownColor);
        Grid.SetColumn(rxTile, 0);
        var txTile = BuildMetricStatTile("本次累计上传", HardwareFormatter.FormatSessionTraffic(net.SessionUploadBytes), _palette.NetUpColor);
        Grid.SetColumn(txTile, 2);

        totalGrid.Children.Add(rxTile);
        totalGrid.Children.Add(txTile);
        stack.Children.Add(totalGrid);

        card.Child = stack;
        return card;
    }

    private Border BuildNetworkAdapterCard(NetworkAdapterDetail adapter, bool isFallbackVirtual)
    {
        var card = CreateCard(bottomMargin: 8);
        var stack = new StackPanel();

        var leftGroup = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftGroup.Children.Add(new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Margin = new Thickness(0, 0, 6, 0),
            Child = CreateText(adapter.InterfaceTypeLabel, 9.5, FontWeights.SemiBold, _palette.TextSub)
        });
        leftGroup.Children.Add(CreateText(adapter.Name, 11.5, FontWeights.SemiBold, _palette.TextMain));
        stack.Children.Add(CreateSplitRow(
            leftGroup,
            CreateText(HardwareFormatter.FormatLinkSpeed(adapter.LinkSpeedBitsPerSec), 11, FontWeights.SemiBold, _palette.NetDownColor, vAlign: VerticalAlignment.Center),
            bottomMargin: 6));

        var ipGrid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        ipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        ipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var ipTile = BuildMetricStatTile("IPv4 地址", adapter.IPv4Address ?? "--", null);
        Grid.SetColumn(ipTile, 0);
        var gwTile = BuildMetricStatTile("默认网关", adapter.GatewayAddress ?? "--", null);
        Grid.SetColumn(gwTile, 2);
        ipGrid.Children.Add(ipTile);
        ipGrid.Children.Add(gwTile);
        stack.Children.Add(ipGrid);

        string descText = isFallbackVirtual
            ? $"{adapter.Description}（回退接口）"
            : adapter.Description;
        stack.Children.Add(CreateText(descText, 10, FontWeights.Normal, _palette.TextMuted, trim: true));

        card.Child = stack;
        return card;
    }

    // =========================================================================
    // 5. 通用图形组件（240° 圆弧表、渐变面积双曲线、镜像网速柱图、Top 5 进程卡）
    // =========================================================================

    private Border BuildTopProcessCard(
        string title,
        string rightHint,
        IReadOnlyList<ProcessUsageEntry>? entries,
        Brush barBrush,
        string emptyHint)
    {
        var card = CreateCard(bottomMargin: 6);
        var stack = new StackPanel();

        stack.Children.Add(CreateSplitRow(
            CreateText(title, 11, FontWeights.SemiBold, _palette.TextMain, vAlign: VerticalAlignment.Center),
            !string.IsNullOrEmpty(rightHint)
                ? CreateText(rightHint, 9.5, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center)
                : null,
            bottomMargin: 6));

        if (entries is null || entries.Count == 0)
        {
            stack.Children.Add(CreateText(emptyHint, 10.5, FontWeights.Normal, _palette.TextMuted, margin: new Thickness(0, 2, 0, 2)));
            card.Child = stack;
            return card;
        }

        double peakMetric = Math.Max(0.001, entries[0].MetricValue);

        for (int i = 0; i < entries.Count; i++)
        {
            var item = entries[i];
            var row = new Grid { Margin = new Thickness(0, i == 0 ? 0 : 4, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });

            // 左侧：进程名 + 多实例数量徽标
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

            // 中段：相对占比微条（按 Top 1 归一化，避免小值全贴 0 看不出梯度）
            double relRatio = Math.Clamp(item.MetricValue / peakMetric, 0.06, 1.0);
            var bar = BuildFullProgressBar(relRatio, barBrush, height: 4.5);
            bar.VerticalAlignment = VerticalAlignment.Center;
            bar.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(bar, 1);

            // 右侧：等宽数值
            var valText = CreateText(item.FormattedValue, 11, FontWeights.SemiBold, _palette.TextSub,
                hAlign: HorizontalAlignment.Right, vAlign: VerticalAlignment.Center);
            Grid.SetColumn(valText, 2);

            row.Children.Add(nameRow);
            row.Children.Add(bar);
            row.Children.Add(valText);
            stack.Children.Add(row);
        }

        card.Child = stack;
        return card;
    }

    private Grid BuildArcGauge(
        double size,
        double progress,
        Brush arcBrush,
        string primaryText,
        Brush primaryBrush,
        string secondaryText)
    {
        var container = new Grid
        {
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        double cx = size / 2.0;
        double cy = size / 2.0;
        double radius = (size / 2.0) - 6.0;
        const double startDeg = 150.0;
        const double sweepDeg = 240.0;

        container.Children.Add(CreateArcPath(cx, cy, radius, startDeg, sweepDeg, _palette.TrackBg, 6.5));

        double clamped = Math.Clamp(progress, 0.0, 1.0);
        if (clamped > 0.01)
        {
            container.Children.Add(CreateArcPath(cx, cy, radius, startDeg, sweepDeg * clamped, arcBrush, 6.5));
        }

        var center = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0)
        };
        center.Children.Add(CreateText(primaryText, 17, FontWeights.Bold, primaryBrush, hAlign: HorizontalAlignment.Center));
        center.Children.Add(CreateText(secondaryText, 10.5, FontWeights.SemiBold, _palette.TextMuted, hAlign: HorizontalAlignment.Center, margin: new Thickness(0, 1, 0, 0)));
        container.Children.Add(center);

        return container;
    }

    private static Path CreateArcPath(double cx, double cy, double radius, double startDeg, double sweepDeg, Brush stroke, double thickness)
    {
        double clampedSweep = Math.Clamp(sweepDeg, 0.5, 359.5);
        double startRad = startDeg * Math.PI / 180.0;
        double endRad = (startDeg + clampedSweep) * Math.PI / 180.0;

        var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

        var figure = new PathFigure { StartPoint = startPt, IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(radius, radius),
            IsLargeArc = clampedSweep > 180.0,
            SweepDirection = SweepDirection.Clockwise
        });

        var geo = new PathGeometry();
        geo.Figures.Add(figure);
        geo.Freeze();

        return new Path
        {
            Data = geo,
            Stroke = stroke,
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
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

        // 两条参考水平虚线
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
            var hint = CreateText("正在积累 60 秒走势...", 10, FontWeights.Normal, _palette.TextMuted);
            Canvas.SetLeft(hint, 0);
            Canvas.SetTop(hint, (height - 14) / 2);
            canvas.Children.Add(hint);
            return canvas;
        }

        var primaryPts = BuildSeriesPoints(primaryValues, width, height, primaryMin, primaryMax);
        if (primaryPts.Count >= 2)
        {
            // 渐变填充面积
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

            var lineGeo = BuildPolylineGeometry(primaryPts);
            canvas.Children.Add(new Path
            {
                Data = lineGeo,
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
            if (!values[i].HasValue) continue;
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
            double d = Math.Max(0, history[srcStart + i].NetDownBytesPerSec);
            double u = Math.Max(0, history[srcStart + i].NetUpBytesPerSec);
            downSamples[dstStart + i] = d;
            upSamples[dstStart + i] = u;
            if (d > maxSpeed) maxSpeed = d;
            if (u > maxSpeed) maxSpeed = u;
        }

        double scaleMax = Math.Max(64 * 1024.0, maxSpeed); // 至少 64 KB/s 满格，避免极微弱心跳占满全高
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
    // 6. 原子样式辅助方法
    // =========================================================================

    private Border CreateCard(double bottomMargin) => new()
    {
        Width = InnerContentWidthDip,
        Background = _palette.CardBg,
        BorderBrush = _palette.CardBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(11, 9, 11, 9),
        Margin = new Thickness(0, 0, 0, bottomMargin)
    };

    private Border BuildNoticeCard(string message)
    {
        var card = CreateCard(bottomMargin: 0);
        card.Child = CreateText(message, 11, FontWeights.Normal, _palette.TextSub);
        return card;
    }

    private Border BuildWarningBanner(string message) => new()
    {
        Width = InnerContentWidthDip,
        Background = _palette.WarnBg,
        BorderBrush = _palette.WarnBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(7),
        Padding = new Thickness(9, 6, 9, 6),
        Margin = new Thickness(0, 6, 0, 0),
        Child = new TextBlock
        {
            Text = message,
            FontFamily = UiFont,
            FontSize = 10,
            Foreground = _palette.WarnText,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 14.5
        }
    };

    private Border BuildMetricStatTile(string label, string value, Brush? dotBrush, Brush? valueBrushOverride = null)
    {
        var tile = new Border
        {
            Background = _palette.PillBg,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5, 8, 5)
        };
        var stack = new StackPanel();
        var top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (dotBrush is not null)
        {
            top.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = dotBrush,
                Margin = new Thickness(0, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        top.Children.Add(CreateText(label, 9.5, FontWeights.Medium, _palette.TextMuted));
        stack.Children.Add(top);
        stack.Children.Add(CreateText(value, 11.5, FontWeights.SemiBold, valueBrushOverride ?? _palette.TextMain,
            margin: new Thickness(0, 2, 0, 0), trim: true));
        tile.Child = stack;
        return tile;
    }

    private Grid BuildMiniMeterRow(string label, double ratio, string valueText, Brush fillBrush, double bottomMargin, double labelWidth = 30)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, bottomMargin) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lbl = CreateText(label, 10, FontWeights.Medium, _palette.TextMuted, vAlign: VerticalAlignment.Center);
        Grid.SetColumn(lbl, 0);

        var bar = BuildFullProgressBar(ratio, fillBrush, height: 5);
        bar.VerticalAlignment = VerticalAlignment.Center;
        bar.Margin = new Thickness(4, 0, 7, 0);
        Grid.SetColumn(bar, 1);

        var val = CreateText(valueText, 10.5, FontWeights.SemiBold, _palette.TextSub, vAlign: VerticalAlignment.Center);
        Grid.SetColumn(val, 2);

        row.Children.Add(lbl);
        row.Children.Add(bar);
        row.Children.Add(val);
        return row;
    }

    private Border BuildFullProgressBar(double ratio, Brush fillBrush, double height)
    {
        double clamped = Math.Clamp(ratio, 0.0, 1.0);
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

    private Grid CreateKeyValueRow(string label, string value, double bottomMargin) =>
        CreateSplitRow(
            CreateText(label, 10.5, FontWeights.Medium, _palette.TextMuted),
            CreateText(value, 10.5, FontWeights.SemiBold, _palette.TextMain),
            bottomMargin: bottomMargin);

    private TextBlock CreateLabelValueInline(string label, string value, double topMargin = 0)
    {
        var tb = new TextBlock
        {
            FontFamily = UiFont,
            FontSize = 10.5,
            Margin = new Thickness(0, topMargin, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        tb.Inlines.Add(new Run(label) { Foreground = _palette.TextMuted });
        tb.Inlines.Add(new Run(value) { Foreground = _palette.TextMain, FontWeight = FontWeights.SemiBold });
        return tb;
    }

    private static StackPanel BuildLegendChip(Brush colorBrush, string text)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 9, 0)
        };
        sp.Children.Add(new Border
        {
            Width = 8,
            Height = 2.5,
            CornerRadius = new CornerRadius(1.2),
            Background = colorBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        });
        sp.Children.Add(new TextBlock
        {
            Text = text,
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = colorBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        return sp;
    }

    private StackPanel BuildDotLegend(Brush dotBrush, string label, double rightMargin)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, rightMargin, 0)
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

    private Brush ResolveTempAccent(float? tempC, Brush normalBrush) =>
        HardwareFormatter.GetTemperatureAlertLevel(tempC, _config.HighTempThresholdC) switch
        {
            TemperatureAlertLevel.Danger => _palette.DangerText,
            TemperatureAlertLevel.Warning => _palette.WarnText,
            _ => normalBrush
        };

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
