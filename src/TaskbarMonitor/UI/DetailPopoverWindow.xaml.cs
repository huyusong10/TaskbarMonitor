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
/// 方案 1（双环精密仪表座舱）图形化详情面板：
/// 顶部双 240° 仪表圆弧（CPU + 活跃主显卡）、中段 60 秒渐变面积走势图、多段堆叠内存构成条、
/// 休眠显卡极简单行胶囊与 22 柱实时双向网速波形；零外部图表依赖，收起期间零绘制开销。
/// </summary>
public partial class DetailPopoverWindow : Window
{
    private const double WindowWidthDip = 436.0;
    private const double InnerContentWidthDip = 388.0;

    private readonly AppConfig _config;
    private readonly Action<NativeMethods.POINT> _openSettingsMenu;
    private readonly Action<bool> _onVisibilityChanged;

    private IntPtr _hwnd;
    private bool _hasShownOnce;
    private DashboardThemeKey? _lastThemeKey;
    private int _lastPosX = int.MinValue;
    private int _lastPosY = int.MinValue;
    private long _lastOpenedTickMs;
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
        Brush GpuColor,
        Brush IntelColor,
        Brush RamColor,
        Brush RamCacheColor,
        Brush PowerColor,
        Brush NetDownColor,
        Brush NetUpColor)
    {
        public static readonly DashboardPalette Light = new(
            ShellBg: GradV(0xFA, 0xFA, 0xFB, 0xFD, 0xFA, 0xF1, 0xF5, 0xFA),
            ShellBorder: B(0x26, 0x0F, 0x17, 0x2A),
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
            GpuColor: B(0xFF, 0x15, 0x80, 0x3D),
            IntelColor: B(0xFF, 0x03, 0x69, 0xA1),
            RamColor: B(0xFF, 0x6D, 0x28, 0xD9),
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
            GpuColor: B(0xFF, 0x22, 0xC5, 0x5E),
            IntelColor: B(0xFF, 0x0E, 0xA5, 0xE9),
            RamColor: B(0xFF, 0xA8, 0x55, 0xF7),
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
            GpuColor: B(0xFF, 0x34, 0xD3, 0x99),
            IntelColor: B(0xFF, 0x38, 0xBD, 0xF8),
            RamColor: B(0xFF, 0x2D, 0xD4, 0xBF),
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

    // 收起后 150ms 窄防抖：既防止点击常驻条关闭瞬间因 Deactivated 抢先触发而重开，也不吞掉用户的正常快速连点
    public bool WasJustClosed => (Environment.TickCount64 - _lastDeactivatedTickMs) < 150;

    internal DetailPopoverWindow(
        AppConfig config,
        Action<NativeMethods.POINT> openSettingsMenu,
        Action<bool> onVisibilityChanged)
    {
        _config = config;
        _openSettingsMenu = openSettingsMenu;
        _onVisibilityChanged = onVisibilityChanged;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            nint ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
            ex |= NativeMethods.WS_EX_TOOLWINDOW;
            ex &= ~NativeMethods.WS_EX_APPWINDOW;
            NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, ex);
        };

        Deactivated += (_, _) =>
        {
            if (Visibility == Visibility.Visible && (Environment.TickCount64 - _lastOpenedTickMs) > 180)
            {
                _lastDeactivatedTickMs = Environment.TickCount64;
                HidePopover();
            }
        };
    }

    private DashboardThemeKey ResolveThemeKey()
    {
        if (_config.ColorTheme == TaskbarColorTheme.CyberCyan) return DashboardThemeKey.CyberCyan;
        if (_config.ColorTheme == TaskbarColorTheme.Obsidian) return DashboardThemeKey.Obsidian;
        return TaskbarTracker.IsSystemTaskbarLightTheme() ? DashboardThemeKey.Light : DashboardThemeKey.Obsidian;
    }

    internal void ShowAnchoredTo(TaskbarChildHost host, HardwareSnapshot? snapshot)
    {
        ApplyTheme(ResolveThemeKey());
        if (snapshot is not null)
        {
            RenderSnapshot(snapshot);
        }

        _lastOpenedTickMs = Environment.TickCount64;
        _lastPosX = int.MinValue;
        _lastPosY = int.MinValue;

        if (!_hasShownOnce)
        {
            _hasShownOnce = true;
            Show();
        }
        else
        {
            Visibility = Visibility.Visible;
        }

        UpdateLayout();
        PositionAboveAnchor(host);
        if (_hwnd != IntPtr.Zero)
        {
            _ = NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
            _ = NativeMethods.SetForegroundWindow(_hwnd);
        }
        Activate();
        _onVisibilityChanged(true);
    }

    public void HidePopover()
    {
        if (Visibility != Visibility.Visible) return;
        // 使用 Hide()（Hidden）保留透明无边框窗布局缓存，避免 PerMonitorV2 下二次展开塌缩
        Hide();
        _onVisibilityChanged(false);
    }

    internal void UpdateIfOpen(HardwareSnapshot snapshot, TaskbarChildHost host)
    {
        if (!IsOpen) return;
        ApplyTheme(ResolveThemeKey());
        RenderSnapshot(snapshot);
        UpdateLayout();
        PositionAboveAnchor(host);
    }

    private void PositionAboveAnchor(TaskbarChildHost host)
    {
        var tb = host.CurrentTaskbar;
        if (tb is null || _hwnd == IntPtr.Zero) return;

        var barRect = host.GetScreenBoundsPx();
        double scale = tb.Scale;

        int popW = (int)Math.Round(Math.Max(ActualWidth, WindowWidthDip) * scale);
        int popH = (int)Math.Round((ActualHeight > 0 ? ActualHeight : 370) * scale);
        int gapPx = (int)Math.Round(2 * scale);

        int xPx = _config.DockAlignment == TaskbarDockAlignment.Right
            ? barRect.Right - popW + (int)Math.Round(10 * scale)
            : barRect.Left - (int)Math.Round(10 * scale);

        int minX = tb.MonitorRectPx.Left + (int)Math.Round(4 * scale);
        int maxX = Math.Max(minX, tb.MonitorRectPx.Right - popW - (int)Math.Round(4 * scale));
        xPx = Math.Clamp(xPx, minX, maxX);

        int yPx = Math.Max(tb.MonitorRectPx.Top + 4, tb.TaskbarRectPx.Top - popH + (int)Math.Round(8 * scale) - gapPx);

        if (xPx == _lastPosX && yPx == _lastPosY) return;
        _lastPosX = xPx;
        _lastPosY = yPx;

        _ = NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            xPx,
            yPx,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOCOPYBITS);
    }

    private void ApplyTheme(DashboardThemeKey key)
    {
        if (_lastThemeKey == key) return;
        _lastThemeKey = key;
        _palette = key switch
        {
            DashboardThemeKey.CyberCyan => DashboardPalette.CyberCyan,
            DashboardThemeKey.Obsidian => DashboardPalette.Obsidian,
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

        HeaderTitle.Foreground = _palette.TextMain;
        StatusDot.Fill = _palette.CpuColor;
        BatteryPill.Background = _palette.PillBg;
        BatteryIconBorder.BorderBrush = _palette.GpuColor;
        BatteryIconFill.Background = _palette.GpuColor;
        BatteryPillText.Foreground = _palette.TextSub;

        StyleHeaderButton(TaskMgrButton);
        StyleHeaderButton(SettingsButton);

        PawnIoBanner.Background = _palette.WarnBg;
        PawnIoBanner.BorderBrush = _palette.WarnBorder;
        PawnIoBannerText.Foreground = _palette.WarnText;
    }

    private void StyleHeaderButton(Button btn)
    {
        btn.Background = _palette.ButtonBg;
        btn.BorderBrush = _palette.ButtonBorder;
        btn.Foreground = _palette.TextSub;
        btn.FontFamily = UiFont;
    }

    private void RenderSnapshot(HardwareSnapshot snapshot)
    {
        PawnIoBanner.Visibility = snapshot.IsPawnIoInstalled ? Visibility.Collapsed : Visibility.Visible;
        UpdateBatteryPill(snapshot.Battery);

        DashboardHost.Children.Clear();

        // 选择主活跃显卡（优先活跃独显，其次活跃核显）；其余休眠显卡折叠为底部极简单行胶囊
        var activeGpus = snapshot.Gpus.Where(g => !g.IsSleeping).ToList();
        var sleepingGpus = snapshot.Gpus.Where(g => g.IsSleeping).ToList();
        DeviceMetrics? primaryGpu = activeGpus.LastOrDefault() ?? sleepingGpus.LastOrDefault();
        var extraPills = snapshot.Gpus.Where(g => !ReferenceEquals(g, primaryGpu)).ToList();

        // 第一排：CPU + 主显卡 双 240° 仪表圆弧座舱
        DashboardHost.Children.Add(BuildDualGaugeRow(snapshot.Cpu, primaryGpu));

        // 第二排：60 秒 CPU 温度 + 功耗渐变面积走势图
        if (snapshot.Cpu is not null)
        {
            DashboardHost.Children.Add(BuildTrendCard(snapshot.Cpu, snapshot.History));
        }

        // 第三排：RAM 多段堆叠构成条（实占 | 缓存 | 可用 + 提交页摘要）
        if (snapshot.Memory is not null)
        {
            DashboardHost.Children.Add(BuildMemoryStackedCard(snapshot.Memory));
        }

        // 第四排：休眠/副显卡极简胶囊 + 实时 22 柱双向网速波形
        DashboardHost.Children.Add(BuildBottomNetworkRow(extraPills, snapshot.Network, snapshot.History));
    }

    private void UpdateBatteryPill(BatteryMetrics? battery)
    {
        if (battery is null)
        {
            BatteryPill.Visibility = Visibility.Collapsed;
            return;
        }

        BatteryPill.Visibility = Visibility.Visible;
        int pct = Math.Clamp(battery.ChargePercent, 0, 100);
        BatteryIconFill.Width = Math.Max(1.0, Math.Round(10.0 * (pct / 100.0)));
        Brush batBrush = pct <= 20 && !battery.IsCharging ? _palette.DangerText : _palette.GpuColor;
        BatteryIconBorder.BorderBrush = batBrush;
        BatteryIconFill.Background = batBrush;

        string rateText = battery.PowerRateW.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $" {(battery.PowerRateW.Value >= 0 ? "+" : "")}{battery.PowerRateW.Value:0}W")
            : (battery.IsCharging ? " 充电" : string.Empty);
        BatteryPillText.Text = $"{pct}%{rateText}";
    }

    private Grid BuildDualGaugeRow(DeviceMetrics? cpu, DeviceMetrics? primaryGpu)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 9) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (primaryGpu is not null)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        if (cpu is not null)
        {
            var cpuCard = BuildCpuGaugeCard(cpu);
            Grid.SetColumn(cpuCard, 0);
            grid.Children.Add(cpuCard);
        }

        if (primaryGpu is not null)
        {
            var gpuCard = BuildGpuGaugeCard(primaryGpu);
            Grid.SetColumn(gpuCard, 2);
            grid.Children.Add(gpuCard);
        }

        return grid;
    }

    private Border BuildCpuGaugeCard(DeviceMetrics cpu)
    {
        var stack = new StackPanel();
        var alert = HardwareFormatter.GetTemperatureAlertLevel(cpu.TemperatureC, _config.HighTempThresholdC);
        Brush gaugeCol = alert switch
        {
            TemperatureAlertLevel.Danger => _palette.DangerText,
            TemperatureAlertLevel.Warning => _palette.WarnText,
            _ => _palette.CpuColor
        };

        // 卡片顶行：CPU 实心标 + 占用率
        stack.Children.Add(BuildGaugeCardHeader("CPU", _palette.CpuColor, $"{HardwareFormatter.FormatLoad(cpu.LoadPercent)} 占用"));

        // 240° 圆弧仪表：优先映射温度/占用中更直观的进度
        double loadPct = cpu.LoadPercent ?? 0;
        double tempPct = cpu.TemperatureC.HasValue ? Math.Clamp((cpu.TemperatureC.Value - 20.0) / 80.0 * 100.0, 4, 100) : 0;
        double arcPct = Math.Max(loadPct, tempPct);

        string centerMain = cpu.TemperatureC.HasValue
            ? HardwareFormatter.FormatTemperature(cpu.TemperatureC)
            : HardwareFormatter.FormatLoad(cpu.LoadPercent);
        string centerSub = cpu.PowerW.HasValue
            ? HardwareFormatter.FormatPower(cpu.PowerW)
            : HardwareFormatter.FormatClock(cpu.ClockMHz);

        stack.Children.Add(BuildArcGauge(arcPct, gaugeCol, centerMain, centerSub));

        // 底部精简频率条（异构 CPU 显 P 核 + E 核条，普通 CPU 显主频条）
        var d = cpu.CpuDetail;
        var meters = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        if (d?.PCoreMaxMHz is float pMax)
        {
            meters.Children.Add(BuildMiniMeterRow("P核", pMax / 6000.0, _palette.CpuColor, HardwareFormatter.FormatClock(pMax)));
            if (d.ECoreMaxMHz is float eMax)
            {
                meters.Children.Add(BuildMiniMeterRow("E核", eMax / 4500.0, _palette.IntelColor, HardwareFormatter.FormatClock(eMax), topMargin: 4));
            }
        }
        else
        {
            double ratio = cpu.ClockMHz.HasValue ? cpu.ClockMHz.Value / 6000.0 : 0;
            meters.Children.Add(BuildMiniMeterRow("主频", ratio, _palette.CpuColor, HardwareFormatter.FormatClock(cpu.ClockMHz)));
            meters.Children.Add(BuildTwoColStatRow("核心", $"{Environment.ProcessorCount} 线程", string.Empty, string.Empty, topMargin: 4));
        }

        stack.Children.Add(meters);
        return WrapCard(stack);
    }

    private Border BuildGpuGaugeCard(DeviceMetrics gpu)
    {
        var stack = new StackPanel();
        bool isIntel = HardwareFormatter.GetAccentKind(gpu) == DeviceAccentKind.IntelGpu;
        var alert = HardwareFormatter.GetTemperatureAlertLevel(gpu.TemperatureC, _config.HighTempThresholdC);
        Brush baseCol = gpu.IsSleeping ? _palette.TextMuted : (isIntel ? _palette.IntelColor : _palette.GpuColor);
        Brush gaugeCol = gpu.IsSleeping
            ? _palette.TextMuted
            : alert switch
            {
                TemperatureAlertLevel.Danger => _palette.DangerText,
                TemperatureAlertLevel.Warning => _palette.WarnText,
                _ => baseCol
            };

        string rightHint = gpu.IsSleeping ? "D3 休眠" : $"{HardwareFormatter.FormatLoad(gpu.LoadPercent)} 负载";
        stack.Children.Add(BuildGaugeCardHeader(gpu.ShortName, baseCol, rightHint));

        double arcPct = gpu.IsSleeping ? 0 : Math.Clamp(gpu.LoadPercent ?? 0, 0, 100);
        string centerMain = gpu.IsSleeping
            ? "休眠"
            : (gpu.TemperatureC.HasValue ? HardwareFormatter.FormatTemperature(gpu.TemperatureC) : HardwareFormatter.FormatLoad(gpu.LoadPercent));
        string centerSub = gpu.IsSleeping ? "0W" : HardwareFormatter.FormatPower(gpu.PowerW);

        stack.Children.Add(BuildArcGauge(arcPct, gaugeCol, centerMain, centerSub));

        var meters = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var d = gpu.GpuDetail;
        if (!gpu.IsSleeping && d?.VramUsedBytes is long vUsed && d.VramTotalBytes is long vTot && vTot > 0)
        {
            double ratio = vUsed / (double)vTot;
            string vText = $"{HardwareFormatter.FormatGigabytesCompactValue(vUsed)}/{HardwareFormatter.FormatGigabytesCompactValue(vTot)}G";
            meters.Children.Add(BuildMiniMeterRow("显存", ratio, baseCol, vText));
        }
        else if (!gpu.IsSleeping && d?.VramUsedBytes is long sharedUsed)
        {
            meters.Children.Add(BuildMiniMeterRow("显存", Math.Clamp(sharedUsed / (8.0 * 1024 * 1024 * 1024), 0.05, 1.0), baseCol, HardwareFormatter.FormatGigabytesCompactValue(sharedUsed) + "G"));
        }
        else
        {
            meters.Children.Add(BuildMiniMeterRow("负载", arcPct / 100.0, baseCol, HardwareFormatter.FormatLoad(gpu.LoadPercent)));
        }

        string rightLabel = d?.FanSpeedPercent is int fan
            ? "风扇"
            : d?.VideoEncodePercent is float enc && enc > 0.5f ? "编码" : "功耗限";
        string rightVal = d?.FanSpeedPercent is int fanVal
            ? $"{fanVal}%"
            : d?.VideoEncodePercent is float encVal && encVal > 0.5f
                ? $"{MathF.Round(encVal):0}%"
                : (d?.PowerLimitW is float lim ? HardwareFormatter.FormatPower(lim) : "--");

        meters.Children.Add(BuildTwoColStatRow("频率", HardwareFormatter.FormatClock(gpu.ClockMHz), rightLabel, rightVal, topMargin: 4));
        stack.Children.Add(meters);

        return WrapCard(stack);
    }

    private Grid BuildGaugeCardHeader(string badge, Brush badgeBg, string rightText)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var tag = new Border
        {
            Background = badgeBg,
            CornerRadius = new CornerRadius(3.5),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Child = new TextBlock
            {
                Text = badge,
                FontFamily = UiFont,
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = _palette.BadgeSolidFg
            }
        };
        Grid.SetColumn(tag, 0);

        var right = new TextBlock
        {
            Text = rightText,
            FontFamily = UiFont,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextMuted,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(right, FontNumeralAlignment.Tabular);
        Grid.SetColumn(right, 1);

        row.Children.Add(tag);
        row.Children.Add(right);
        return row;
    }

    /// <summary>
    /// 纯 WPF Path 绘制 240° 精密圆弧表盘（起始 145°，跨度 250°）
    /// </summary>
    private Grid BuildArcGauge(double percent, Brush activeBrush, string centerMain, string centerSub)
    {
        const double size = 104.0;
        const double strokeW = 8.0;
        const double startDeg = 145.0;
        const double sweepDeg = 250.0;

        double radius = (size - strokeW) / 2.0;
        double cx = size / 2.0;
        double cy = size / 2.0;

        var host = new Grid
        {
            Width = size,
            Height = size - 14,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var canvas = new Canvas { Width = size, Height = size - 14 };
        canvas.Children.Add(CreateArcPath(cx, cy, radius, startDeg, sweepDeg, _palette.TrackBg, strokeW));

        double clamped = Math.Clamp(percent, 0, 100);
        if (clamped > 0.5)
        {
            double activeSweep = Math.Max(6.0, sweepDeg * (clamped / 100.0));
            canvas.Children.Add(CreateArcPath(cx, cy, radius, startDeg, activeSweep, activeBrush, strokeW));
        }

        host.Children.Add(canvas);

        var centerText = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var mainTb = new TextBlock
        {
            Text = centerMain,
            FontFamily = UiFont,
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            Foreground = _palette.TextMain,
            TextAlignment = TextAlignment.Center
        };
        Typography.SetNumeralAlignment(mainTb, FontNumeralAlignment.Tabular);

        var subTb = new TextBlock
        {
            Text = centerSub,
            FontFamily = UiFont,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextMuted,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 1, 0, 0)
        };
        Typography.SetNumeralAlignment(subTb, FontNumeralAlignment.Tabular);

        centerText.Children.Add(mainTb);
        centerText.Children.Add(subTb);
        host.Children.Add(centerText);
        return host;
    }

    private static Path CreateArcPath(double cx, double cy, double radius, double startDeg, double sweepDeg, Brush stroke, double thickness)
    {
        double startRad = startDeg * Math.PI / 180.0;
        double endRad = (startDeg + sweepDeg) * Math.PI / 180.0;

        var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

        var figure = new PathFigure { StartPoint = startPt, IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(radius, radius),
            IsLargeArc = sweepDeg > 180.0,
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

    private Grid BuildMiniMeterRow(string label, double ratio, Brush fillBrush, string valueText, double topMargin = 0)
    {
        var row = new Grid { Margin = new Thickness(0, topMargin, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = label,
            FontFamily = UiFont,
            FontSize = 10,
            Foreground = _palette.TextMuted,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(lbl, 0);

        double clamped = Math.Clamp(ratio, 0, 1);
        var track = new Grid
        {
            Height = 5,
            Margin = new Thickness(2, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = _palette.TrackBg });
        if (clamped > 0.01)
        {
            var barGrid = new Grid();
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(clamped, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1.0 - clamped), GridUnitType.Star) });
            var fill = new Border { CornerRadius = new CornerRadius(2.5), Background = fillBrush };
            Grid.SetColumn(fill, 0);
            barGrid.Children.Add(fill);
            track.Children.Add(barGrid);
        }
        Grid.SetColumn(track, 1);

        var val = new TextBlock
        {
            Text = valueText,
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.TextMain,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(val, FontNumeralAlignment.Tabular);
        Grid.SetColumn(val, 2);

        row.Children.Add(lbl);
        row.Children.Add(track);
        row.Children.Add(val);
        return row;
    }

    private Grid BuildTwoColStatRow(string l1, string v1, string l2, string v2, double topMargin = 0)
    {
        var row = new Grid { Margin = new Thickness(0, topMargin, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(new TextBlock { Text = l1 + " ", FontFamily = UiFont, FontSize = 10, Foreground = _palette.TextMuted });
        var v1Tb = new TextBlock { Text = v1, FontFamily = UiFont, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = _palette.TextMain };
        Typography.SetNumeralAlignment(v1Tb, FontNumeralAlignment.Tabular);
        left.Children.Add(v1Tb);
        Grid.SetColumn(left, 0);
        row.Children.Add(left);

        if (!string.IsNullOrEmpty(l2))
        {
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(new TextBlock { Text = l2 + " ", FontFamily = UiFont, FontSize = 10, Foreground = _palette.TextMuted });
            var v2Tb = new TextBlock { Text = v2, FontFamily = UiFont, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = _palette.TextMain };
            Typography.SetNumeralAlignment(v2Tb, FontNumeralAlignment.Tabular);
            right.Children.Add(v2Tb);
            Grid.SetColumn(right, 1);
            row.Children.Add(right);
        }

        return row;
    }

    private Border BuildTrendCard(DeviceMetrics cpu, IReadOnlyList<TelemetryHistoryPoint> history)
    {
        const double chartW = 366.0;
        const double chartH = 48.0;

        var stack = new StackPanel();

        // 标题图例行
        var header = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftLegend = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftLegend.Children.Add(new TextBlock
        {
            Text = "60秒 趋势",
            FontFamily = UiFont,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Foreground = _palette.TextMain,
            Margin = new Thickness(0, 0, 10, 0)
        });
        leftLegend.Children.Add(BuildLegendChip(_palette.CpuColor, $"温度 {HardwareFormatter.FormatTemperature(cpu.TemperatureC)}"));
        leftLegend.Children.Add(BuildLegendChip(_palette.PowerColor, $"功耗 {HardwareFormatter.FormatPower(cpu.PowerW)}", leftMargin: 8));
        Grid.SetColumn(leftLegend, 0);

        var modelTb = new TextBlock
        {
            Text = ShortenCpuModel(cpu.FullName),
            FontFamily = UiFont,
            FontSize = 10,
            Foreground = _palette.TextMuted,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(modelTb, 1);

        header.Children.Add(leftLegend);
        header.Children.Add(modelTb);
        stack.Children.Add(header);

        var canvas = new Canvas { Width = chartW, Height = chartH, ClipToBounds = true };
        for (int g = 1; g <= 2; g++)
        {
            double gy = chartH * g / 3.0;
            canvas.Children.Add(new Line { X1 = 0, X2 = chartW, Y1 = gy, Y2 = gy, Stroke = _palette.GridLine, StrokeThickness = 1 });
        }

        // 若历史缓冲不足 2 点（刚启动瞬间），补当前实时点形成可见水平基线，避免空白图表
        var points = history.Count > 0
            ? history
            : [new TelemetryHistoryPoint(cpu.TemperatureC, cpu.PowerW, null, null)];

        float maxPower = 60f;
        foreach (var h in points)
        {
            if (h.CpuPowerW is float pw && pw > maxPower) maxPower = pw;
        }
        maxPower = MathF.Ceiling(maxPower / 20f) * 20f;

        int count = points.Count;
        double stepX = count > 1 ? chartW / Math.Max(29, count - 1) : 0;
        double startX = chartW - Math.Max(0, count - 1) * stepX;

        var tempPts = new PointCollection();
        var powerPts = new PointCollection();
        Point? lastTempPt = null;
        Point? lastPowerPt = null;

        for (int i = 0; i < count; i++)
        {
            double x = startX + i * stepX;
            if (points[i].CpuTempC is float t)
            {
                double norm = Math.Clamp((t - 20.0) / 85.0, 0.0, 1.0);
                var pt = new Point(x, chartH - 4 - norm * (chartH - 8));
                tempPts.Add(pt);
                lastTempPt = pt;
            }
            if (points[i].CpuPowerW is float p)
            {
                double norm = Math.Clamp(p / maxPower, 0.0, 1.0);
                var pt = new Point(x, chartH - 4 - norm * (chartH - 8));
                powerPts.Add(pt);
                lastPowerPt = pt;
            }
        }

        // 温度渐变填充面积
        if (tempPts.Count >= 2)
        {
            var areaPts = new PointCollection(tempPts.Count + 2) { new Point(tempPts[0].X, chartH) };
            foreach (var pt in tempPts) areaPts.Add(pt);
            areaPts.Add(new Point(tempPts[^1].X, chartH));

            var areaGrad = new LinearGradientBrush(
                Color.FromArgb(0x4A, _palette.CpuAreaColor.R, _palette.CpuAreaColor.G, _palette.CpuAreaColor.B),
                Color.FromArgb(0x05, _palette.CpuAreaColor.R, _palette.CpuAreaColor.G, _palette.CpuAreaColor.B),
                new Point(0, 0),
                new Point(0, 1));
            areaGrad.Freeze();

            canvas.Children.Add(new Polygon { Points = areaPts, Fill = areaGrad });
            canvas.Children.Add(new Polyline
            {
                Points = tempPts,
                Stroke = _palette.CpuColor,
                StrokeThickness = 2.0,
                StrokeLineJoin = PenLineJoin.Round
            });
        }

        if (powerPts.Count >= 2)
        {
            canvas.Children.Add(new Polyline
            {
                Points = powerPts,
                Stroke = _palette.PowerColor,
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round,
                Opacity = 0.9
            });
        }

        if (lastPowerPt is Point lp)
        {
            AddDot(canvas, lp, _palette.PowerColor, 5.5);
        }
        if (lastTempPt is Point lt)
        {
            AddDot(canvas, lt, _palette.CpuColor, 6.0);
        }

        stack.Children.Add(canvas);
        return WrapCard(stack, bottomMargin: 9);
    }

    private Border BuildMemoryStackedCard(MemoryMetrics mem)
    {
        var stack = new StackPanel();
        double physRatio = mem.PhysicalTotalBytes > 0 ? Math.Clamp(mem.PhysicalUsedBytes / (double)mem.PhysicalTotalBytes, 0, 1) : 0;
        double cacheRatio = mem.PhysicalTotalBytes > 0 ? Math.Clamp(mem.SystemCacheBytes / (double)mem.PhysicalTotalBytes, 0, Math.Max(0, 1.0 - physRatio)) : 0;
        double freeRatio = Math.Max(0.0001, 1.0 - physRatio - cacheRatio);
        float physPct = Math.Clamp(mem.PhysicalUsedPercent, 0f, 100f);
        float commitPct = Math.Clamp(mem.CommitPercent, 0f, 100f);

        Brush physBrush = physPct >= 90f ? _palette.DangerText : physPct >= 80f ? _palette.WarnText : _palette.RamColor;

        // 顶行：RAM 标 + 容量 + 百分比
        var top = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tag = new Border
        {
            Background = _palette.RamColor,
            CornerRadius = new CornerRadius(3.5),
            Padding = new Thickness(5, 1.5, 5, 1.5),
            Margin = new Thickness(0, 0, 7, 0),
            Child = new TextBlock { Text = "RAM", FontFamily = UiFont, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = _palette.BadgeSolidFg }
        };
        Grid.SetColumn(tag, 0);

        var capTb = new TextBlock
        {
            Text = $"{HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalUsedBytes)} / {HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalTotalBytes)} GB",
            FontFamily = UiFont,
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = _palette.TextMain,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(capTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(capTb, 1);

        var pctTb = new TextBlock
        {
            Text = HardwareFormatter.FormatLoad(physPct),
            FontFamily = UiFont,
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = physBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(pctTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(pctTb, 2);

        top.Children.Add(tag);
        top.Children.Add(capTb);
        top.Children.Add(pctTb);
        stack.Children.Add(top);

        // 10px 粗圆角三段堆叠构成条（实占 | 缓存 | 可用）
        var barHost = new Border
        {
            Height = 9,
            CornerRadius = new CornerRadius(4.5),
            Background = _palette.TrackBg,
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var segGrid = new Grid();
        segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, physRatio), GridUnitType.Star) });
        segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, cacheRatio), GridUnitType.Star) });
        segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(freeRatio, GridUnitType.Star) });

        var physSeg = new Border { Background = physBrush, Margin = new Thickness(0, 0, 1.5, 0) };
        Grid.SetColumn(physSeg, 0);
        var cacheSeg = new Border { Background = _palette.RamCacheColor, Opacity = 0.78 };
        Grid.SetColumn(cacheSeg, 1);
        segGrid.Children.Add(physSeg);
        segGrid.Children.Add(cacheSeg);
        barHost.Child = segGrid;
        stack.Children.Add(barHost);

        // 精简图例 + 已提交页摘要
        var foot = new Grid();
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftDots = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftDots.Children.Add(BuildDotLabel(physBrush, $"实占 {HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalUsedBytes)}G"));
        leftDots.Children.Add(BuildDotLabel(_palette.RamCacheColor, $"缓存 {HardwareFormatter.FormatGigabytesCompactValue(mem.SystemCacheBytes)}G", leftMargin: 10));
        Grid.SetColumn(leftDots, 0);

        var commitTb = new TextBlock
        {
            Text = $"已提交 {HardwareFormatter.FormatGigabytesCompactValue(mem.CommitTotalBytes)}/{HardwareFormatter.FormatGigabytesCompactValue(mem.CommitLimitBytes)}G ({MathF.Round(commitPct):0}%)",
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = commitPct >= 85f ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = commitPct >= 90f ? _palette.DangerText : commitPct >= 85f ? _palette.WarnText : _palette.TextMuted,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(commitTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(commitTb, 1);

        foot.Children.Add(leftDots);
        foot.Children.Add(commitTb);
        stack.Children.Add(foot);

        return WrapCard(stack, bottomMargin: 9);
    }

    private Grid BuildBottomNetworkRow(
        List<DeviceMetrics> extraGpus,
        NetworkMetrics? net,
        IReadOnlyList<TelemetryHistoryPoint> history)
    {
        var row = new Grid();
        bool hasExtra = extraGpus.Count > 0;
        if (hasExtra)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        }
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (hasExtra)
        {
            var g = extraGpus[0];
            var pillStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            pillStack.Children.Add(new Border
            {
                Background = _palette.PillBg,
                CornerRadius = new CornerRadius(3.5),
                Padding = new Thickness(5, 1.5, 5, 1.5),
                Margin = new Thickness(0, 0, 6, 0),
                Child = new TextBlock
                {
                    Text = g.ShortName,
                    FontFamily = UiFont,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = _palette.TextMuted
                }
            });
            string stateStr = g.IsSleeping
                ? "D3 休眠 0W"
                : $"{HardwareFormatter.FormatLoad(g.LoadPercent)} {HardwareFormatter.FormatPower(g.PowerW)}";
            pillStack.Children.Add(new TextBlock
            {
                Text = stateStr,
                FontFamily = UiFont,
                FontSize = 10.5,
                FontWeight = FontWeights.Medium,
                Foreground = _palette.TextMuted,
                VerticalAlignment = VerticalAlignment.Center
            });
            var gpuPillCard = WrapCard(pillStack, bottomMargin: 0, padX: 9, padY: 7);
            Grid.SetColumn(gpuPillCard, 0);
            row.Children.Add(gpuPillCard);
        }

        // 实时 22 柱双向网速波形卡
        var netGrid = new Grid();
        netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        netGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        double waveW = hasExtra ? 152.0 : 268.0;
        var waveCanvas = BuildNetworkHistogram(history, net, waveW, 26.0);
        waveCanvas.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(waveCanvas, 0);

        var speedStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        var downTb = new TextBlock
        {
            Text = $"↓ {HardwareFormatter.FormatNetworkSpeed(net?.DownloadBytesPerSec ?? 0)}",
            FontFamily = UiFont,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Foreground = _palette.NetDownColor,
            TextAlignment = TextAlignment.Right
        };
        var upTb = new TextBlock
        {
            Text = $"↑ {HardwareFormatter.FormatNetworkSpeed(net?.UploadBytesPerSec ?? 0)}",
            FontFamily = UiFont,
            FontSize = 10.5,
            FontWeight = FontWeights.Bold,
            Foreground = _palette.NetUpColor,
            TextAlignment = TextAlignment.Right
        };
        Typography.SetNumeralAlignment(downTb, FontNumeralAlignment.Tabular);
        Typography.SetNumeralAlignment(upTb, FontNumeralAlignment.Tabular);
        speedStack.Children.Add(downTb);
        speedStack.Children.Add(upTb);
        Grid.SetColumn(speedStack, 1);

        netGrid.Children.Add(waveCanvas);
        netGrid.Children.Add(speedStack);

        var netCard = WrapCard(netGrid, bottomMargin: 0, padX: 9, padY: 6);
        Grid.SetColumn(netCard, hasExtra ? 2 : 0);
        row.Children.Add(netCard);
        return row;
    }

    private Canvas BuildNetworkHistogram(IReadOnlyList<TelemetryHistoryPoint> history, NetworkMetrics? current, double width, double height)
    {
        const int barCount = 22;
        var canvas = new Canvas { Width = width, Height = height, VerticalAlignment = VerticalAlignment.Center };
        double mid = height / 2.0;

        canvas.Children.Add(new Line { X1 = 0, X2 = width, Y1 = mid, Y2 = mid, Stroke = _palette.GridLine, StrokeThickness = 1 });

        double[] downs = new double[barCount];
        double[] ups = new double[barCount];
        int copyCount = Math.Min(barCount, history.Count);
        int offset = barCount - copyCount;
        for (int i = 0; i < copyCount; i++)
        {
            var pt = history[history.Count - copyCount + i];
            downs[offset + i] = pt.NetDownBytesPerSec;
            ups[offset + i] = pt.NetUpBytesPerSec;
        }
        if (copyCount == 0 && current is not null)
        {
            downs[^1] = current.DownloadBytesPerSec;
            ups[^1] = current.UploadBytesPerSec;
        }

        double maxBps = 64 * 1024.0; // 64 KB/s 最低量程防纯背景噪声满屏乱跳
        for (int i = 0; i < barCount; i++)
        {
            if (downs[i] > maxBps) maxBps = downs[i];
            if (ups[i] > maxBps) maxBps = ups[i];
        }

        double step = width / barCount;
        double barW = Math.Max(2.0, Math.Floor(step) - 2.0);
        for (int i = 0; i < barCount; i++)
        {
            double x = i * step + 1.0;
            double opacity = 0.35 + 0.65 * (i / (double)(barCount - 1));

            double dh = downs[i] >= 512 ? Math.Max(2.0, (downs[i] / maxBps) * (mid - 2.0)) : 1.5;
            var dRect = new Rectangle
            {
                Width = barW,
                Height = dh,
                RadiusX = 1,
                RadiusY = 1,
                Fill = _palette.NetDownColor,
                Opacity = downs[i] >= 512 ? opacity : 0.22
            };
            Canvas.SetLeft(dRect, x);
            Canvas.SetTop(dRect, mid - dh - 1.0);
            canvas.Children.Add(dRect);

            double uh = ups[i] >= 512 ? Math.Max(2.0, (ups[i] / maxBps) * (mid - 2.0)) : 1.5;
            var uRect = new Rectangle
            {
                Width = barW,
                Height = uh,
                RadiusX = 1,
                RadiusY = 1,
                Fill = _palette.NetUpColor,
                Opacity = ups[i] >= 512 ? opacity : 0.22
            };
            Canvas.SetLeft(uRect, x);
            Canvas.SetTop(uRect, mid + 1.0);
            canvas.Children.Add(uRect);
        }

        return canvas;
    }

    private static StackPanel BuildLegendChip(Brush color, string text, double leftMargin = 0)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(leftMargin, 0, 0, 0) };
        sp.Children.Add(new Border { Width = 8, Height = 2.5, CornerRadius = new CornerRadius(1.2), Background = color, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        var tb = new TextBlock { Text = text, FontFamily = UiFont, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = color };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        sp.Children.Add(tb);
        return sp;
    }

    private StackPanel BuildDotLabel(Brush color, string text, double leftMargin = 0)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(leftMargin, 0, 0, 0) };
        sp.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = color, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
        var tb = new TextBlock { Text = text, FontFamily = UiFont, FontSize = 10, Foreground = _palette.TextSub };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        sp.Children.Add(tb);
        return sp;
    }

    private static void AddDot(Canvas canvas, Point pt, Brush fill, double diameter)
    {
        var dot = new Ellipse { Width = diameter, Height = diameter, Fill = fill };
        Canvas.SetLeft(dot, pt.X - diameter / 2.0);
        Canvas.SetTop(dot, pt.Y - diameter / 2.0);
        canvas.Children.Add(dot);
    }

    private static string ShortenCpuModel(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "CPU";
        return fullName
            .Replace("Intel(R) ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Processor", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    private Border WrapCard(UIElement child, double bottomMargin = 0, double padX = 10, double padY = 8)
    {
        return new Border
        {
            Background = _palette.CardBg,
            BorderBrush = _palette.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(padX, padY, padX, padY),
            Margin = new Thickness(0, 0, 0, bottomMargin),
            Child = child
        };
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HidePopover();
        }
    }

    private void TaskMgrButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
            HidePopover();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("打开任务管理器失败", ex);
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var pos = NativeMethods.GetCursorScreenPosition();
        HidePopover();
        _openSettingsMenu(pos);
    }
}
