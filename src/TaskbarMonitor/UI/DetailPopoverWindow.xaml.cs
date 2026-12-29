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
/// 点击任务栏常驻条向上展开的 Win11 风格详尽监测面板：
/// 覆盖 CPU 大小核与 60 秒双线走势、内存深度解剖、动态物理 GPU 卡片、实时网速与笔记本电池态。
/// 面板收起期间不渲染任何详情控件，保持极低常驻开销。
/// </summary>
public partial class DetailPopoverWindow : Window
{
    private readonly AppConfig _config;
    private readonly Action<NativeMethods.POINT> _openSettingsMenu;
    private readonly Action<bool> _onVisibilityChanged;

    private IntPtr _hwnd;
    private bool _hasShownOnce;
    private bool? _lastLightTheme;
    private int _lastPosX = int.MinValue;
    private int _lastPosY = int.MinValue;
    private long _lastOpenedTickMs;
    private long _lastDeactivatedTickMs;
    private PopoverPalette _palette = PopoverPalette.Light;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Small, Segoe UI, Microsoft YaHei UI");

    private readonly record struct PopoverPalette(
        Brush ShellBg,
        Brush ShellBorder,
        Brush CardBg,
        Brush CardBorder,
        Brush ButtonBg,
        Brush ButtonBorder,
        Brush PrimaryText,
        Brush SecondaryText,
        Brush MutedText,
        Brush TrackBg,
        Brush GridLine,
        Brush WarnBg,
        Brush WarnBorder,
        Brush WarnText,
        Brush DangerText,
        Brush CpuColor,
        Brush CpuTagBg,
        Brush RamColor,
        Brush RamSubtle,
        Brush RamTagBg,
        Brush IntelColor,
        Brush IntelTagBg,
        Brush DiscreteColor,
        Brush DiscreteTagBg,
        Brush NetDownColor,
        Brush NetUpColor,
        Brush PowerLineColor)
    {
        public static readonly PopoverPalette Light = new(
            ShellBg: B(0xFA, 0xF5, 0xF8, 0xFC),
            ShellBorder: B(0x22, 0x0F, 0x17, 0x2A),
            CardBg: B(0xEE, 0xFF, 0xFF, 0xFF),
            CardBorder: B(0x14, 0x0F, 0x17, 0x2A),
            ButtonBg: B(0xD8, 0xFF, 0xFF, 0xFF),
            ButtonBorder: B(0x1E, 0x0F, 0x17, 0x2A),
            PrimaryText: B(0xFF, 0x0F, 0x17, 0x2A),
            SecondaryText: B(0xFF, 0x47, 0x55, 0x69),
            MutedText: B(0xFF, 0x6B, 0x79, 0x8E),
            TrackBg: B(0x18, 0x0F, 0x17, 0x2A),
            GridLine: B(0x12, 0x0F, 0x17, 0x2A),
            WarnBg: B(0x22, 0xD9, 0x77, 0x06),
            WarnBorder: B(0x45, 0xD9, 0x77, 0x06),
            WarnText: B(0xFF, 0xB4, 0x53, 0x09),
            DangerText: B(0xFF, 0xCC, 0x1C, 0x24),
            CpuColor: B(0xFF, 0x1D, 0x4E, 0xD8),
            CpuTagBg: B(0x1A, 0x25, 0x63, 0xEB),
            RamColor: B(0xFF, 0x6D, 0x28, 0xD9),
            RamSubtle: B(0x52, 0x7C, 0x3A, 0xED),
            RamTagBg: B(0x1A, 0x7C, 0x3A, 0xED),
            IntelColor: B(0xFF, 0x03, 0x69, 0xA1),
            IntelTagBg: B(0x1A, 0x02, 0x84, 0xC7),
            DiscreteColor: B(0xFF, 0x15, 0x80, 0x3D),
            DiscreteTagBg: B(0x1A, 0x16, 0xA3, 0x4A),
            NetDownColor: B(0xFF, 0x0E, 0x8A, 0x45),
            NetUpColor: B(0xFF, 0xC8, 0x62, 0x0A),
            PowerLineColor: B(0xFF, 0xEA, 0x58, 0x0C));

        public static readonly PopoverPalette Dark = new(
            ShellBg: B(0xF6, 0x1C, 0x22, 0x2B),
            ShellBorder: B(0x24, 0xFF, 0xFF, 0xFF),
            CardBg: B(0x12, 0xFF, 0xFF, 0xFF),
            CardBorder: B(0x18, 0xFF, 0xFF, 0xFF),
            ButtonBg: B(0x16, 0xFF, 0xFF, 0xFF),
            ButtonBorder: B(0x24, 0xFF, 0xFF, 0xFF),
            PrimaryText: B(0xFF, 0xF8, 0xFA, 0xFC),
            SecondaryText: B(0xFF, 0xB4, 0xC2, 0xD6),
            MutedText: B(0xFF, 0x84, 0x94, 0xAC),
            TrackBg: B(0x1E, 0xFF, 0xFF, 0xFF),
            GridLine: B(0x14, 0xFF, 0xFF, 0xFF),
            WarnBg: B(0x24, 0xFB, 0xBF, 0x24),
            WarnBorder: B(0x45, 0xFB, 0xBF, 0x24),
            WarnText: B(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: B(0xFF, 0xFF, 0x6B, 0x6B),
            CpuColor: B(0xFF, 0x60, 0xA5, 0xFA),
            CpuTagBg: B(0x2C, 0x3B, 0x82, 0xF6),
            RamColor: B(0xFF, 0xA7, 0x8B, 0xFA),
            RamSubtle: B(0x55, 0xA7, 0x8B, 0xFA),
            RamTagBg: B(0x2C, 0x8B, 0x5C, 0xF6),
            IntelColor: B(0xFF, 0x38, 0xBD, 0xF8),
            IntelTagBg: B(0x2C, 0x0E, 0xA5, 0xE9),
            DiscreteColor: B(0xFF, 0x4A, 0xDE, 0x80),
            DiscreteTagBg: B(0x2C, 0x22, 0xC5, 0x5E),
            NetDownColor: B(0xFF, 0x4A, 0xDE, 0x80),
            NetUpColor: B(0xFF, 0xFB, 0xBF, 0x24),
            PowerLineColor: B(0xFF, 0xFB, 0x92, 0x3C));

        private static SolidColorBrush B(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }
    }

    public IntPtr WindowHandle => _hwnd;
    public bool IsOpen => Visibility == Visibility.Visible;

    /// <summary>
    /// 若刚刚在 240ms 内因点击外部收起，用于抑制“点击常驻条关闭却又瞬间重开”的闪烁问题
    /// </summary>
    public bool WasJustClosed => (Environment.TickCount64 - _lastDeactivatedTickMs) < 240;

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
            // 设为工具窗不在 Alt+Tab 出现，但不加 WS_EX_NOACTIVATE，以正常接收 Deactivated 点击外部收起
            nint ex = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
            ex |= NativeMethods.WS_EX_TOOLWINDOW;
            ex &= ~NativeMethods.WS_EX_APPWINDOW;
            NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, ex);
        };

        Deactivated += (_, _) =>
        {
            if (Visibility == Visibility.Visible && (Environment.TickCount64 - _lastOpenedTickMs) > 280)
            {
                _lastDeactivatedTickMs = Environment.TickCount64;
                HidePopover();
            }
        };
    }

    private bool ShouldUseLightPopover() =>
        TaskbarTracker.IsSystemTaskbarLightTheme() &&
        !BarThemePalette.PrefersDarkPopover(_config.ColorTheme);

    public void ShowAnchoredTo(OverlayBarWindow anchor, HardwareSnapshot? snapshot)
    {
        ApplyTheme(ShouldUseLightPopover(), force: false);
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
        PositionAboveAnchor(anchor);
        if (_hwnd != IntPtr.Zero)
        {
            // 使用 SWP_SHOWWINDOW 强制置顶展现，即便前台锁限制 SetForegroundWindow 也能确保面板可见
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | 0x0040 /* SWP_SHOWWINDOW */);
            _ = NativeMethods.SetForegroundWindow(_hwnd);
        }
        Activate();
        _onVisibilityChanged(true);
    }

    public void HidePopover()
    {
        if (Visibility != Visibility.Visible) return;
        // 使用 Hide()（Hidden）而非 Collapsed，避免 WPF 重建窗口尺寸测量时将透明层宽度清零
        Hide();
        _onVisibilityChanged(false);
    }

    public void UpdateIfOpen(HardwareSnapshot snapshot, OverlayBarWindow anchor)
    {
        if (!IsOpen) return;
        ApplyTheme(ShouldUseLightPopover(), force: false);
        RenderSnapshot(snapshot);
        UpdateLayout();
        PositionAboveAnchor(anchor);
    }

    private void PositionAboveAnchor(OverlayBarWindow anchor)
    {
        var tb = anchor.CurrentTaskbar;
        if (tb is null || _hwnd == IntPtr.Zero) return;

        var barRect = anchor.GetBoundsPx();
        double scale = tb.Scale;

        int popW = (int)Math.Round(Math.Max(ActualWidth, 406.0) * scale);
        int popH = (int)Math.Round((ActualHeight > 0 ? ActualHeight : 420) * scale);
        int gapPx = (int)Math.Round(2 * scale);

        int xPx = _config.DockAlignment == TaskbarDockAlignment.Right
            ? barRect.Right - popW + (int)Math.Round(10 * scale)
            : barRect.Left - (int)Math.Round(10 * scale);

        int minX = tb.MonitorRectPx.Left + (int)Math.Round(4 * scale);
        int maxX = Math.Max(minX, tb.MonitorRectPx.Right - popW - (int)Math.Round(4 * scale));
        xPx = Math.Clamp(xPx, minX, maxX);

        int yPx = Math.Max(tb.MonitorRectPx.Top + 4, tb.TaskbarRectPx.Top - popH + (int)Math.Round(8 * scale) - gapPx);

        // 位置未变化时跳过 SetWindowPos，避免每秒刷新抖动
        if (xPx == _lastPosX && yPx == _lastPosY) return;
        _lastPosX = xPx;
        _lastPosY = yPx;

        NativeMethods.SetWindowPos(
            _hwnd,
            NativeMethods.HWND_TOPMOST,
            xPx,
            yPx,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOCOPYBITS);
    }

    private void ApplyTheme(bool isLight, bool force)
    {
        if (!force && _lastLightTheme == isLight) return;
        _lastLightTheme = isLight;
        _palette = isLight ? PopoverPalette.Light : PopoverPalette.Dark;

        OuterShell.Background = _palette.ShellBg;
        OuterShell.BorderBrush = _palette.ShellBorder;
        HeaderTitle.Foreground = _palette.PrimaryText;
        HeaderTimestamp.Foreground = _palette.MutedText;
        StatusDot.Fill = _palette.CpuColor;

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
        btn.Foreground = _palette.SecondaryText;
        btn.FontFamily = UiFont;
    }

    private void RenderSnapshot(HardwareSnapshot snapshot)
    {
        HeaderTimestamp.Text = snapshot.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        PawnIoBanner.Visibility = snapshot.IsPawnIoInstalled ? Visibility.Collapsed : Visibility.Visible;

        CardsHost.Children.Clear();

        if (snapshot.Cpu is not null)
        {
            CardsHost.Children.Add(BuildCpuCard(snapshot.Cpu, snapshot.History));
        }

        if (snapshot.Memory is not null)
        {
            CardsHost.Children.Add(BuildMemoryCard(snapshot.Memory));
        }

        foreach (var gpu in snapshot.Gpus)
        {
            CardsHost.Children.Add(BuildGpuCard(gpu));
        }

        CardsHost.Children.Add(BuildFooterCard(snapshot.Network, snapshot.Battery));
    }

    private Border BuildCpuCard(DeviceMetrics cpu, IReadOnlyList<TelemetryHistoryPoint> history)
    {
        var stack = new StackPanel();

        // 标题行
        var headline = $"{HardwareFormatter.FormatTemperature(cpu.TemperatureC)}   {HardwareFormatter.FormatPower(cpu.PowerW)}   {HardwareFormatter.FormatLoad(cpu.LoadPercent)}";
        stack.Children.Add(BuildCardHeader("CPU", _palette.CpuTagBg, _palette.CpuColor, cpu.FullName, headline));

        // 细项键值对
        var kvItems = new List<(string Label, string Value)>();
        var d = cpu.CpuDetail;

        if (d?.CoreMaxTempC is float cMax)
        {
            kvItems.Add(("核心最高温", HardwareFormatter.FormatTemperature(cMax)));
        }
        if (d?.CorePowerW is float cPwr)
        {
            kvItems.Add(("核心功耗", HardwareFormatter.FormatPower(cPwr)));
        }

        if (d?.PCoreMaxMHz is float pMax)
        {
            string pAvg = d.PCoreAvgMHz.HasValue ? $" / 均 {HardwareFormatter.FormatClock(d.PCoreAvgMHz)}" : string.Empty;
            kvItems.Add(("P 核频率", $"最高 {HardwareFormatter.FormatClock(pMax)}{pAvg}"));
        }
        else
        {
            kvItems.Add(("最高核心频率", HardwareFormatter.FormatClock(cpu.ClockMHz)));
        }

        if (d?.ECoreMaxMHz is float eMax)
        {
            string eAvg = d.ECoreAvgMHz.HasValue ? $" / 均 {HardwareFormatter.FormatClock(d.ECoreAvgMHz)}" : string.Empty;
            kvItems.Add(("E 核频率", $"最高 {HardwareFormatter.FormatClock(eMax)}{eAvg}"));
        }
        else if (d is not null)
        {
            kvItems.Add(("逻辑处理器", $"{d.LogicalCoreCount} 线程"));
        }

        if (kvItems.Count > 0)
        {
            stack.Children.Add(BuildKeyValueGrid(kvItems, columns: 2));
        }

        // 60 秒温度 + 功耗迷你走势图（仅当已有有效温度或功耗数据时绘制）
        if (history.Any(h => h.CpuTempC.HasValue || h.CpuPowerW.HasValue))
        {
            stack.Children.Add(BuildSparklineChart(history));
        }

        return WrapCard(stack);
    }

    private Border BuildMemoryCard(MemoryMetrics mem)
    {
        var stack = new StackPanel();
        string title = $"{HardwareFormatter.FormatBytesReadable(mem.PhysicalUsedBytes)} / {HardwareFormatter.FormatBytesReadable(mem.PhysicalTotalBytes)}";
        string right = $"实占 {HardwareFormatter.FormatLoad(mem.PhysicalUsedPercent)}";
        stack.Children.Add(BuildCardHeader("RAM", _palette.RamTagBg, _palette.RamColor, title, right));

        // 6px 高双层进度条（实紫物理占用 + 浅紫提交占比）
        double trackWidth = 342.0;
        float physPct = Math.Clamp(mem.PhysicalUsedPercent, 0f, 100f);
        float commitPct = Math.Clamp(mem.CommitPercent, 0f, 100f);
        Brush physBrush = physPct >= 90f ? _palette.DangerText : physPct >= 80f ? _palette.WarnText : _palette.RamColor;

        var barGrid = new Grid();
        barGrid.Children.Add(new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Round(trackWidth * (commitPct / 100.0)),
            Background = commitPct >= 90f ? _palette.DangerText : _palette.RamSubtle
        });
        barGrid.Children.Add(new Border
        {
            Height = 6,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Round(trackWidth * (physPct / 100.0)),
            Background = physBrush
        });

        var track = new Border
        {
            Height = 6,
            Margin = new Thickness(0, 6, 0, 8),
            CornerRadius = new CornerRadius(3),
            Background = _palette.TrackBg,
            ClipToBounds = true,
            Child = barGrid
        };
        stack.Children.Add(track);

        var items = new List<(string Label, string Value)>
        {
            ("可用物理内存", HardwareFormatter.FormatBytesReadable(mem.PhysicalAvailableBytes)),
            ("系统缓存", HardwareFormatter.FormatBytesReadable(mem.SystemCacheBytes)),
            ("已提交页", $"{HardwareFormatter.FormatBytesReadable(mem.CommitTotalBytes)} / {HardwareFormatter.FormatBytesReadable(mem.CommitLimitBytes)} ({MathF.Round(commitPct):0}%)"),
            ("提交峰值 / 页文件", $"{HardwareFormatter.FormatBytesReadable(mem.CommitPeakBytes)} / {HardwareFormatter.FormatBytesReadable(mem.PagefileTotalBytes)}"),
            ("内核分页 / 非分页池", $"{HardwareFormatter.FormatBytesReadable(mem.KernelPagedBytes)} / {HardwareFormatter.FormatBytesReadable(mem.KernelNonPagedBytes)}"),
            ("进程 / 线程", $"{mem.ProcessCount} / {mem.ThreadCount}")
        };
        stack.Children.Add(BuildKeyValueGrid(items, columns: 2));

        return WrapCard(stack);
    }

    private Border BuildGpuCard(DeviceMetrics gpu)
    {
        var stack = new StackPanel();
        var kind = HardwareFormatter.GetAccentKind(gpu);
        Brush tagBg = gpu.IsSleeping ? _palette.TrackBg : (kind == DeviceAccentKind.IntelGpu ? _palette.IntelTagBg : _palette.DiscreteTagBg);
        Brush tagFg = gpu.IsSleeping ? _palette.MutedText : (kind == DeviceAccentKind.IntelGpu ? _palette.IntelColor : _palette.DiscreteColor);

        if (gpu.IsSleeping)
        {
            stack.Children.Add(BuildCardHeader(gpu.ShortName, tagBg, tagFg, gpu.FullName, "D3 休眠 0W"));
            stack.Children.Add(new TextBlock
            {
                Text = "当前处于 D3 深度断电休眠态，已跳过传感器轮询以避免唤醒耗电。",
                FontFamily = UiFont,
                FontSize = 10,
                Foreground = _palette.MutedText,
                Margin = new Thickness(0, 4, 0, 0)
            });
            return WrapCard(stack);
        }

        string headline = $"{HardwareFormatter.FormatTemperature(gpu.TemperatureC)}   {HardwareFormatter.FormatPower(gpu.PowerW)}   {HardwareFormatter.FormatLoad(gpu.LoadPercent)}";
        stack.Children.Add(BuildCardHeader(gpu.ShortName, tagBg, tagFg, gpu.FullName, headline));

        // 优雅降级：仅添加当前硬件真实读到的有效字段，不堆一排无意义的 --
        var items = new List<(string Label, string Value)>();
        var d = gpu.GpuDetail;

        if (d?.VramUsedBytes is long vUsed)
        {
            string vramVal = d.VramTotalBytes is long vTot && vTot > 0
                ? $"{HardwareFormatter.FormatBytesReadable(vUsed)} / {HardwareFormatter.FormatBytesReadable(vTot)}"
                : HardwareFormatter.FormatBytesReadable(vUsed);
            items.Add((d.VramTotalBytes.HasValue ? "显存占用" : "共享显存", vramVal));
        }

        if (gpu.ClockMHz is > 10f)
        {
            string clkVal = d?.MemoryClockMHz is > 10f
                ? $"{HardwareFormatter.FormatClock(gpu.ClockMHz)} / 显存 {HardwareFormatter.FormatClock(d.MemoryClockMHz)}"
                : HardwareFormatter.FormatClock(gpu.ClockMHz);
            items.Add(("核心频率", clkVal));
        }

        if (d?.PowerLimitW is > 0f && gpu.PowerW.HasValue)
        {
            items.Add(("功耗 / 上限", $"{HardwareFormatter.FormatPower(gpu.PowerW)} / {HardwareFormatter.FormatPower(d.PowerLimitW)}"));
        }

        if (d?.FanSpeedPercent is int fan)
        {
            items.Add(("风扇转速", $"{fan}%"));
        }

        if (d?.VideoEncodePercent.HasValue == true || d?.VideoDecodePercent.HasValue == true)
        {
            string enc = d.VideoEncodePercent.HasValue ? $"编 {MathF.Round(d.VideoEncodePercent.Value):0}%" : string.Empty;
            string dec = d.VideoDecodePercent.HasValue ? $"解 {MathF.Round(d.VideoDecodePercent.Value):0}%" : string.Empty;
            string joined = string.Join(" / ", new[] { enc, dec }.Where(s => !string.IsNullOrEmpty(s)));
            if (!string.IsNullOrEmpty(joined))
            {
                items.Add(("视频引擎", joined));
            }
        }

        if (d?.D3d3dPercent.HasValue == true || d?.D3dVideoProcessPercent.HasValue == true)
        {
            string p3d = d.D3d3dPercent.HasValue ? $"3D {MathF.Round(d.D3d3dPercent.Value):0}%" : string.Empty;
            string pvp = d.D3dVideoProcessPercent.HasValue ? $"视频处理 {MathF.Round(d.D3dVideoProcessPercent.Value):0}%" : string.Empty;
            string joined = string.Join(" / ", new[] { p3d, pvp }.Where(s => !string.IsNullOrEmpty(s)));
            if (!string.IsNullOrEmpty(joined))
            {
                items.Add(("D3D 引擎", joined));
            }
        }

        if (items.Count > 0)
        {
            stack.Children.Add(BuildKeyValueGrid(items, columns: 2));
        }

        return WrapCard(stack);
    }

    private Border BuildFooterCard(NetworkMetrics? net, BatteryMetrics? battery)
    {
        var stack = new StackPanel();

        if (net is not null)
        {
            var netRow = new Grid();
            netRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            netRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new TextBlock
            {
                Text = $"网络：{net.ActiveAdapterSummary}",
                FontFamily = UiFont,
                FontSize = 10.5,
                Foreground = _palette.SecondaryText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(left, 0);

            var right = new TextBlock
            {
                FontFamily = UiFont,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(right, FontNumeralAlignment.Tabular);
            right.Inlines.Add(new Run("↓ ") { Foreground = _palette.NetDownColor });
            right.Inlines.Add(new Run(HardwareFormatter.FormatNetworkSpeed(net.DownloadBytesPerSec)) { Foreground = _palette.PrimaryText });
            right.Inlines.Add(new Run("   ↑ ") { Foreground = _palette.NetUpColor });
            right.Inlines.Add(new Run(HardwareFormatter.FormatNetworkSpeed(net.UploadBytesPerSec)) { Foreground = _palette.PrimaryText });
            Grid.SetColumn(right, 1);

            netRow.Children.Add(left);
            netRow.Children.Add(right);
            stack.Children.Add(netRow);
        }

        if (battery is not null)
        {
            if (net is not null)
            {
                stack.Children.Add(new Rectangle
                {
                    Height = 1,
                    Margin = new Thickness(0, 7, 0, 7),
                    Fill = _palette.CardBorder
                });
            }

            string stateText = battery.IsCharging ? "充电中" : battery.IsAcOnline ? "已接电源" : "电池供电";
            string powerText = battery.PowerRateW.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"，{(battery.PowerRateW.Value >= 0 ? "+" : "")}{battery.PowerRateW.Value:0.0}W")
                : string.Empty;
            string timeText = (!battery.IsAcOnline && battery.RemainingSeconds.HasValue)
                ? $"，预计剩余 {HardwareFormatter.FormatRemainingTime(battery.RemainingSeconds)}"
                : string.Empty;

            stack.Children.Add(new TextBlock
            {
                Text = $"电池：{battery.ChargePercent}%（{stateText}{powerText}{timeText}）",
                FontFamily = UiFont,
                FontSize = 10.5,
                Foreground = _palette.SecondaryText
            });
        }

        return WrapCard(stack, isLast: true);
    }

    private Grid BuildCardHeader(string badge, Brush tagBg, Brush tagFg, string subtitle, string rightMetrics)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tag = new Border
        {
            Background = tagBg,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = badge,
                FontFamily = UiFont,
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = tagFg
            }
        };
        Grid.SetColumn(tag, 0);

        var titleBlock = new TextBlock
        {
            Text = subtitle,
            FontFamily = UiFont,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = _palette.SecondaryText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(titleBlock, 1);

        var metricsBlock = new TextBlock
        {
            Text = rightMetrics,
            FontFamily = UiFont,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _palette.PrimaryText,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(metricsBlock, FontNumeralAlignment.Tabular);
        Grid.SetColumn(metricsBlock, 2);

        row.Children.Add(tag);
        row.Children.Add(titleBlock);
        row.Children.Add(metricsBlock);
        return row;
    }

    private Grid BuildKeyValueGrid(List<(string Label, string Value)> items, int columns)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        for (int c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        int rows = (items.Count + columns - 1) / columns;
        for (int r = 0; r < rows; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (int i = 0; i < items.Count; i++)
        {
            int r = i / columns;
            int c = i % columns;
            var cell = new StackPanel
            {
                Margin = new Thickness(c > 0 ? 10 : 0, r > 0 ? 5 : 0, 0, 0)
            };
            cell.Children.Add(new TextBlock
            {
                Text = items[i].Label,
                FontFamily = UiFont,
                FontSize = 9.5,
                Foreground = _palette.MutedText
            });
            var valTb = new TextBlock
            {
                Text = items[i].Value,
                FontFamily = UiFont,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = _palette.PrimaryText,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Typography.SetNumeralAlignment(valTb, FontNumeralAlignment.Tabular);
            cell.Children.Add(valTb);

            Grid.SetRow(cell, r);
            Grid.SetColumn(cell, c);
            grid.Children.Add(cell);
        }

        return grid;
    }

    private Border BuildSparklineChart(IReadOnlyList<TelemetryHistoryPoint> history)
    {
        const double chartW = 330.0;
        const double chartH = 44.0;

        var canvas = new Canvas
        {
            Width = chartW,
            Height = chartH,
            ClipToBounds = true
        };

        // 两条淡背景横基线
        for (int g = 1; g <= 2; g++)
        {
            double y = chartH * g / 3.0;
            canvas.Children.Add(new Line
            {
                X1 = 0,
                X2 = chartW,
                Y1 = y,
                Y2 = y,
                Stroke = _palette.GridLine,
                StrokeThickness = 1
            });
        }

        int count = history.Count;
        double stepX = count > 1 ? chartW / 59.0 : 0;
        double startX = chartW - Math.Max(0, count - 1) * stepX;

        // 温度折线（固定 20~105°C 刻度，避免微小波动看起来像剧烈起伏）
        var tempPoints = new PointCollection();
        float maxPower = 60f;
        foreach (var h in history)
        {
            if (h.CpuPowerW is float pw && pw > maxPower) maxPower = pw;
        }
        maxPower = MathF.Ceiling(maxPower / 20f) * 20f;
        var powerPoints = new PointCollection();

        for (int i = 0; i < count; i++)
        {
            double x = startX + i * stepX;
            if (history[i].CpuTempC is float t)
            {
                double normT = Math.Clamp((t - 20.0) / 85.0, 0.0, 1.0);
                tempPoints.Add(new Point(x, chartH - 3 - normT * (chartH - 6)));
            }
            if (history[i].CpuPowerW is float p)
            {
                double normP = Math.Clamp(p / maxPower, 0.0, 1.0);
                powerPoints.Add(new Point(x, chartH - 3 - normP * (chartH - 6)));
            }
        }

        if (powerPoints.Count >= 2)
        {
            canvas.Children.Add(new Polyline
            {
                Points = powerPoints,
                Stroke = _palette.PowerLineColor,
                StrokeThickness = 1.4,
                StrokeLineJoin = PenLineJoin.Round,
                Opacity = 0.85
            });
        }

        if (tempPoints.Count >= 2)
        {
            canvas.Children.Add(new Polyline
            {
                Points = tempPoints,
                Stroke = _palette.CpuColor,
                StrokeThickness = 1.8,
                StrokeLineJoin = PenLineJoin.Round
            });
        }

        var legend = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 3)
        };
        legend.Children.Add(new TextBlock
        {
            Text = "最近 60 秒走势",
            FontFamily = UiFont,
            FontSize = 9.5,
            Foreground = _palette.MutedText,
            Margin = new Thickness(0, 0, 10, 0)
        });
        legend.Children.Add(new TextBlock
        {
            Text = "— 温度",
            FontFamily = UiFont,
            FontSize = 9.5,
            FontWeight = FontWeights.Medium,
            Foreground = _palette.CpuColor,
            Margin = new Thickness(0, 0, 8, 0)
        });
        legend.Children.Add(new TextBlock
        {
            Text = $"— 功耗（上限 {maxPower:0}W）",
            FontFamily = UiFont,
            FontSize = 9.5,
            FontWeight = FontWeights.Medium,
            Foreground = _palette.PowerLineColor
        });

        var wrapper = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        wrapper.Children.Add(legend);
        wrapper.Children.Add(canvas);

        return new Border
        {
            Background = Brushes.Transparent,
            Child = wrapper
        };
    }

    private Border WrapCard(UIElement child, bool isLast = false)
    {
        return new Border
        {
            Background = _palette.CardBg,
            BorderBrush = _palette.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, isLast ? 0 : 8),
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
