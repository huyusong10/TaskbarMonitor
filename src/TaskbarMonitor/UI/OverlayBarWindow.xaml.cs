using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Models;
using TaskbarMonitor.Taskbar;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace TaskbarMonitor.UI;

public partial class OverlayBarWindow : Window
{
    // 单个设备槽严格锁定总宽 130 DIP（第一行 46+40+44=130，第二行 36+62+32=130），
    // 确保任意设备在活跃与休眠态切换时宽度 0 像素变化，整体排版完全稳定。
    private const double DeviceSlotWidthDip = 130.0;
    private const double LoadBarTrackWidthDip = 54.0;

    private readonly AppConfig _config;
    private readonly Action<System.Drawing.Point> _showContextMenu;
    private readonly Action _onTaskbarRecreated;

    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private uint _taskbarCreatedMsgId;
    private TaskbarTracker.MonitorTaskbarInfo? _currentTaskbar;
    private bool _isLightTheme;
    private bool _isMouseHovered;
    private bool _isDragging;
    private System.Drawing.Point _dragStartCursorPx;
    private double _dragStartOffsetDip;

    // 针对 Win11 任务栏缩略图 50ms 动画延迟抬升的防抖二次层级纠偏定时器
    private readonly DispatcherTimer _zOrderSettleTimer;

    private HardwareSnapshot? _latestSnapshot;

    // 复用视觉控件树，每秒刷新仅更新文本与进度条宽度，杜绝控件重建抖动
    private readonly List<DeviceSlotView> _slotViews = [];
    private string _lastLayoutSignature = string.Empty;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Small, Segoe UI, Microsoft YaHei UI");

    private ThemePalette _palette = ThemePalette.Dark;

    private readonly record struct AccentPair(Brush TagBg, Brush TagFg, Brush BarFill);

    private readonly record struct ThemePalette(
        Brush DockBackground,
        Brush DockHoverBackground,
        Brush DockBorderBrush,
        Brush DockHoverBorderBrush,
        Brush PrimaryText,
        Brush SecondaryText,
        Brush UnitText,
        Brush MutedText,
        Brush SeparatorBrush,
        Brush TrackBackground,
        Brush WarnText,
        Brush DangerText,
        AccentPair CpuAccent,
        AccentPair IntelGpuAccent,
        AccentPair DiscreteGpuAccent,
        AccentPair SleepAccent)
    {
        public static readonly ThemePalette Light = new(
            DockBackground: CreateVerticalGradient(0xC8, 0xFF, 0xFF, 0xFF, 0xD6, 0xEE, 0xF5, 0xFC),
            DockHoverBackground: CreateVerticalGradient(0xE6, 0xFF, 0xFF, 0xFF, 0xEA, 0xF2, 0xF8, 0xFE),
            DockBorderBrush: CreateBrush(0x1E, 0x0F, 0x17, 0x2A),
            DockHoverBorderBrush: CreateBrush(0x30, 0x0F, 0x17, 0x2A),
            PrimaryText: CreateBrush(0xFF, 0x0F, 0x17, 0x2A),
            SecondaryText: CreateBrush(0xFF, 0x47, 0x55, 0x69),
            UnitText: CreateBrush(0xFF, 0x64, 0x74, 0x8B),
            MutedText: CreateBrush(0xFF, 0x73, 0x80, 0x94),
            SeparatorBrush: CreateBrush(0x1C, 0x0F, 0x17, 0x2A),
            TrackBackground: CreateBrush(0x18, 0x0F, 0x17, 0x2A),
            WarnText: CreateBrush(0xFF, 0xC8, 0x5A, 0x00),
            DangerText: CreateBrush(0xFF, 0xCC, 0x1C, 0x24),
            CpuAccent: new AccentPair(
                CreateBrush(0x1C, 0x25, 0x63, 0xEB),
                CreateBrush(0xFF, 0x1D, 0x4E, 0xD8),
                CreateBrush(0xFF, 0x25, 0x63, 0xEB)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0x1C, 0x02, 0x84, 0xC7),
                CreateBrush(0xFF, 0x03, 0x69, 0xA1),
                CreateBrush(0xFF, 0x02, 0x84, 0xC7)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0x1C, 0x16, 0xA3, 0x4A),
                CreateBrush(0xFF, 0x15, 0x80, 0x3D),
                CreateBrush(0xFF, 0x16, 0xA3, 0x4A)),
            SleepAccent: new AccentPair(
                CreateBrush(0x12, 0x0F, 0x17, 0x2A),
                CreateBrush(0xFF, 0x64, 0x74, 0x8B),
                CreateBrush(0x00, 0x00, 0x00, 0x00)));

        public static readonly ThemePalette Dark = new(
            DockBackground: CreateVerticalGradient(0xCC, 0x13, 0x18, 0x20, 0xD8, 0x1D, 0x24, 0x30),
            DockHoverBackground: CreateVerticalGradient(0xDC, 0x19, 0x20, 0x2B, 0xE6, 0x24, 0x2D, 0x3B),
            DockBorderBrush: CreateBrush(0x1F, 0xFF, 0xFF, 0xFF),
            DockHoverBorderBrush: CreateBrush(0x34, 0xFF, 0xFF, 0xFF),
            PrimaryText: CreateBrush(0xFF, 0xF8, 0xFA, 0xFC),
            SecondaryText: CreateBrush(0xFF, 0xA3, 0xB1, 0xC6),
            UnitText: CreateBrush(0xFF, 0x7E, 0x8E, 0xA6),
            MutedText: CreateBrush(0xFF, 0x83, 0x91, 0xA5),
            SeparatorBrush: CreateBrush(0x1E, 0xFF, 0xFF, 0xFF),
            TrackBackground: CreateBrush(0x1C, 0xFF, 0xFF, 0xFF),
            WarnText: CreateBrush(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: CreateBrush(0xFF, 0xFF, 0x6B, 0x6B),
            CpuAccent: new AccentPair(
                CreateBrush(0x2E, 0x3B, 0x82, 0xF6),
                CreateBrush(0xFF, 0x60, 0xA5, 0xFA),
                CreateBrush(0xFF, 0x60, 0xA5, 0xFA)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0x2E, 0x0E, 0xA5, 0xE9),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0x2E, 0x22, 0xC5, 0x5E),
                CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
                CreateBrush(0xFF, 0x4A, 0xDE, 0x80)),
            SleepAccent: new AccentPair(
                CreateBrush(0x14, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x8C, 0x9A, 0xAE),
                CreateBrush(0x00, 0x00, 0x00, 0x00)));

        public AccentPair GetAccent(DeviceAccentKind kind, bool isSleeping)
        {
            if (isSleeping) return SleepAccent;
            return kind switch
            {
                DeviceAccentKind.Cpu => CpuAccent,
                DeviceAccentKind.IntelGpu => IntelGpuAccent,
                _ => DiscreteGpuAccent
            };
        }

        private static SolidColorBrush CreateBrush(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }

        private static LinearGradientBrush CreateVerticalGradient(
            byte a1, byte r1, byte g1, byte b1,
            byte a2, byte r2, byte g2, byte b2)
        {
            var brush = new LinearGradientBrush(
                Color.FromArgb(a1, r1, g1, b1),
                Color.FromArgb(a2, r2, g2, b2),
                new Point(0, 0),
                new Point(0, 1));
            brush.Freeze();
            return brush;
        }
    }

    private sealed class DeviceSlotView
    {
        public required Border BadgeBorder { get; init; }
        public required TextBlock BadgeText { get; init; }
        public required Run TempValueRun { get; init; }
        public required Run TempUnitRun { get; init; }
        public required Run PowerValueRun { get; init; }
        public required Run PowerUnitRun { get; init; }
        public required Run ClockValueRun { get; init; }
        public required Run ClockUnitRun { get; init; }
        public required Border LoadTrack { get; init; }
        public required Border LoadFill { get; init; }
        public required Run LoadValueRun { get; init; }
        public required Run LoadUnitRun { get; init; }
        public Rectangle? LeadingSeparator { get; init; }
    }

    public OverlayBarWindow(
        AppConfig config,
        Action<System.Drawing.Point> showContextMenu,
        Action onTaskbarRecreated)
    {
        _config = config;
        _showContextMenu = showContextMenu;
        _onTaskbarRecreated = onTaskbarRecreated;
        InitializeComponent();

        _zOrderSettleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(75)
        };
        _zOrderSettleTimer.Tick += (_, _) =>
        {
            _zOrderSettleTimer.Stop();
            EnsureZOrderNow();
        };

        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
        Loaded += (_, _) =>
        {
            RefreshThemeAndPosition();
            RenderPlaceholder();
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        TaskbarTracker.ApplyOverlayWindowStyles(_hwnd);

        _taskbarCreatedMsgId = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        RefreshThemeAndPosition();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _zOrderSettleTimer.Stop();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsgId != 0 && (uint)msg == _taskbarCreatedMsgId)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _onTaskbarRecreated();
                RefreshThemeAndPosition();
            });
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Explorer 窗口事件触发时立即校正层级，并安排一次 75ms 防抖补校正，防止鼠标悬浮缩略图动画结束时再次压住常驻条
    /// </summary>
    public void HandleTaskbarZOrderSignal()
    {
        EnsureZOrderNow();
        _zOrderSettleTimer.Stop();
        _zOrderSettleTimer.Start();
    }

    private void EnsureZOrderNow()
    {
        if (_hwnd == IntPtr.Zero || Visibility != Visibility.Visible) return;
        _currentTaskbar ??= TaskbarTracker.GetTargetTaskbar(_config.TargetMonitorDeviceName);
        if (_currentTaskbar is not null)
        {
            TaskbarTracker.EnsureAboveTaskbar(_hwnd, _currentTaskbar.TaskbarHandle);
        }
    }

    public void UpdateSnapshot(HardwareSnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        RenderSnapshot(snapshot);
        RefreshThemeAndPosition();
    }

    public void RefreshThemeAndPosition()
    {
        bool light = TaskbarTracker.IsSystemTaskbarLightTheme();
        if (light != _isLightTheme || _palette.PrimaryText is null)
        {
            _isLightTheme = light;
            _palette = light ? ThemePalette.Light : ThemePalette.Dark;
            ApplyThemeChrome();
        }
        else if (DockBorder.Background is null)
        {
            ApplyThemeChrome();
        }

        _currentTaskbar = TaskbarTracker.GetTargetTaskbar(_config.TargetMonitorDeviceName);
        if (_currentTaskbar is null)
        {
            if (Visibility == Visibility.Visible) Visibility = Visibility.Collapsed;
            return;
        }

        bool shouldHide = _currentTaskbar.IsAutoHideCollapsed ||
                          (_config.HideOnFullscreen && TaskbarTracker.IsFullscreenAppActiveOnMonitor(_currentTaskbar, _hwnd));

        if (shouldHide)
        {
            if (Visibility == Visibility.Visible) Visibility = Visibility.Collapsed;
            return;
        }

        if (Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
        }

        ApplyTaskbarGeometry(_currentTaskbar);

        if (_hwnd != IntPtr.Zero)
        {
            TaskbarTracker.EnsureAboveTaskbar(_hwnd, _currentTaskbar.TaskbarHandle);
        }
    }

    private void ApplyTaskbarGeometry(TaskbarTracker.MonitorTaskbarInfo tb)
    {
        double targetHeightDip = Math.Clamp(tb.TaskbarRectPx.Height / tb.Scale, 36.0, 64.0);
        if (Math.Abs(Height - targetHeightDip) > 0.5)
        {
            Height = targetHeightDip;
        }

        if (_hwnd == IntPtr.Zero) return;

        int xPx = tb.TaskbarRectPx.Left + (int)Math.Round(_config.HorizontalOffsetDip * tb.Scale);
        int maxX = tb.TaskbarRectPx.Right - 80;
        xPx = Math.Clamp(xPx, tb.TaskbarRectPx.Left, Math.Max(tb.TaskbarRectPx.Left, maxX));
        int yPx = tb.TaskbarRectPx.Top;

        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            xPx,
            yPx,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);
    }

    public void RerenderCurrent()
    {
        if (_latestSnapshot is not null)
        {
            RenderSnapshot(_latestSnapshot);
        }
        RefreshThemeAndPosition();
    }

    private void RenderPlaceholder()
    {
        if (_slotViews.Count > 0) return;
        var placeholder = new DeviceMetrics("init", "CPU", "正在初始化传感器", false, null, null, null, null);
        EnsureSlotLayout([placeholder]);
        UpdateSlotValues(_slotViews[0], placeholder);
    }

    private void RenderSnapshot(HardwareSnapshot snapshot)
    {
        var visibleDevices = new List<DeviceMetrics>(4);
        if (_config.ShowCpu && snapshot.Cpu is not null)
        {
            visibleDevices.Add(snapshot.Cpu);
        }

        foreach (var gpu in snapshot.Gpus)
        {
            if (!_config.HiddenGpuIds.Contains(gpu.Id))
            {
                visibleDevices.Add(gpu);
            }
        }

        if (visibleDevices.Count == 0)
        {
            visibleDevices.Add(new DeviceMetrics("empty", "监控", "所有硬件项均已隐藏，右键勾选显示", false, null, null, null, null));
        }

        EnsureSlotLayout(visibleDevices);

        for (int i = 0; i < visibleDevices.Count; i++)
        {
            UpdateSlotValues(_slotViews[i], visibleDevices[i]);
        }

        DockBorder.ToolTip = BuildTooltipText(visibleDevices);
    }

    private void EnsureSlotLayout(List<DeviceMetrics> devices)
    {
        string sig = string.Join('|', devices.Select(d => $"{d.Id}:{d.ShortName}"));
        if (sig == _lastLayoutSignature && _slotViews.Count == devices.Count)
        {
            return;
        }

        _lastLayoutSignature = sig;
        _slotViews.Clear();
        DevicesPanel.Children.Clear();

        for (int i = 0; i < devices.Count; i++)
        {
            Rectangle? sep = null;
            if (i > 0)
            {
                sep = new Rectangle
                {
                    Width = 1,
                    Height = 24,
                    Margin = new Thickness(8, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = _palette.SeparatorBrush
                };
                DevicesPanel.Children.Add(sep);
            }

            var slot = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Width = DeviceSlotWidthDip,
                VerticalAlignment = VerticalAlignment.Center
            };

            // 第一行：淡彩硬件徽标 (46) + 主温度 (40) + 主功耗 (44) = 130 DIP
            var topRow = new Grid { Height = 16 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });

            var badgeText = new TextBlock
            {
                FontFamily = UiFont,
                FontSize = 9.5,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var badgeBorder = new Border
            {
                Width = 46,
                Height = 15,
                CornerRadius = new CornerRadius(3.5),
                Padding = new Thickness(3, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeText
            };
            Grid.SetColumn(badgeBorder, 0);

            var (tempBlock, tempVal, tempUnit) = CreateDualRunMetric(11.8, FontWeights.Bold, 9.0, FontWeights.Medium, TextAlignment.Right);
            Grid.SetColumn(tempBlock, 1);

            var (powerBlock, powerVal, powerUnit) = CreateDualRunMetric(11.0, FontWeights.SemiBold, 8.8, FontWeights.Normal, TextAlignment.Right);
            Grid.SetColumn(powerBlock, 2);

            topRow.Children.Add(badgeBorder);
            topRow.Children.Add(tempBlock);
            topRow.Children.Add(powerBlock);

            // 第二行：频率 (36) + 实时负载微进度条 (62) + 占用率 (32) = 130 DIP
            var bottomRow = new Grid
            {
                Height = 14,
                Margin = new Thickness(0, 2, 0, 0)
            };
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
            bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });

            var (clockBlock, clockVal, clockUnit) = CreateDualRunMetric(10.0, FontWeights.Medium, 8.5, FontWeights.Normal, TextAlignment.Left);
            Grid.SetColumn(clockBlock, 0);

            var loadFill = new Border
            {
                Height = 4,
                Width = 0,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left
            };
            var loadTrack = new Border
            {
                Width = LoadBarTrackWidthDip,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = _palette.TrackBackground,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                ClipToBounds = true,
                Child = loadFill
            };
            Grid.SetColumn(loadTrack, 1);

            var (loadBlock, loadVal, loadUnit) = CreateDualRunMetric(10.0, FontWeights.SemiBold, 8.5, FontWeights.Normal, TextAlignment.Right);
            Grid.SetColumn(loadBlock, 2);

            bottomRow.Children.Add(clockBlock);
            bottomRow.Children.Add(loadTrack);
            bottomRow.Children.Add(loadBlock);

            slot.Children.Add(topRow);
            slot.Children.Add(bottomRow);
            DevicesPanel.Children.Add(slot);

            _slotViews.Add(new DeviceSlotView
            {
                BadgeBorder = badgeBorder,
                BadgeText = badgeText,
                TempValueRun = tempVal,
                TempUnitRun = tempUnit,
                PowerValueRun = powerVal,
                PowerUnitRun = powerUnit,
                ClockValueRun = clockVal,
                ClockUnitRun = clockUnit,
                LoadTrack = loadTrack,
                LoadFill = loadFill,
                LoadValueRun = loadVal,
                LoadUnitRun = loadUnit,
                LeadingSeparator = sep
            });
        }
    }

    private static (TextBlock Block, Run ValueRun, Run UnitRun) CreateDualRunMetric(
        double valueSize,
        FontWeight valueWeight,
        double unitSize,
        FontWeight unitWeight,
        TextAlignment alignment)
    {
        var valueRun = new Run { FontSize = valueSize, FontWeight = valueWeight };
        var unitRun = new Run { FontSize = unitSize, FontWeight = unitWeight };
        var block = new TextBlock
        {
            FontFamily = UiFont,
            TextAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        block.Inlines.Add(valueRun);
        block.Inlines.Add(unitRun);
        return (block, valueRun, unitRun);
    }

    private void UpdateSlotValues(DeviceSlotView view, DeviceMetrics m)
    {
        var accentKind = HardwareFormatter.GetAccentKind(m);
        var accent = _palette.GetAccent(accentKind, m.IsSleeping);

        view.BadgeBorder.Background = accent.TagBg;
        view.BadgeText.Text = m.ShortName;
        view.BadgeText.Foreground = accent.TagFg;
        view.LoadTrack.Background = _palette.TrackBackground;

        if (m.IsSleeping)
        {
            // 休眠态使用同宽柔和灰调渲染，不改变槽位 130 DIP 总宽度
            view.TempValueRun.Text = "休眠";
            view.TempValueRun.FontSize = 10.2;
            view.TempValueRun.FontWeight = FontWeights.Medium;
            view.TempValueRun.Foreground = _palette.MutedText;
            view.TempUnitRun.Text = string.Empty;

            view.PowerValueRun.Text = "0";
            view.PowerValueRun.Foreground = _palette.MutedText;
            view.PowerUnitRun.Text = "W";
            view.PowerUnitRun.Foreground = _palette.UnitText;

            view.ClockValueRun.Text = "--";
            view.ClockValueRun.Foreground = _palette.MutedText;
            view.ClockUnitRun.Text = "G";
            view.ClockUnitRun.Foreground = _palette.UnitText;

            view.LoadFill.Width = 0;
            view.LoadValueRun.Text = "0";
            view.LoadValueRun.Foreground = _palette.MutedText;
            view.LoadUnitRun.Text = "%";
            view.LoadUnitRun.Foreground = _palette.UnitText;
            return;
        }

        var alertLevel = HardwareFormatter.GetTemperatureAlertLevel(m.TemperatureC, _config.HighTempThresholdC);

        // 1. 温度
        view.TempValueRun.FontSize = 11.8;
        view.TempValueRun.FontWeight = FontWeights.Bold;
        view.TempValueRun.Text = HardwareFormatter.FormatTemperatureValue(m.TemperatureC);
        view.TempUnitRun.Text = "°C";
        view.TempUnitRun.Foreground = _palette.UnitText;
        view.TempValueRun.Foreground = m.TemperatureC.HasValue
            ? alertLevel switch
            {
                TemperatureAlertLevel.Danger => _palette.DangerText,
                TemperatureAlertLevel.Warning => _palette.WarnText,
                _ => _palette.PrimaryText
            }
            : _palette.MutedText;

        // 2. 功耗
        view.PowerValueRun.Text = HardwareFormatter.FormatPowerValue(m.PowerW);
        view.PowerValueRun.Foreground = m.PowerW.HasValue ? _palette.PrimaryText : _palette.MutedText;
        view.PowerUnitRun.Text = "W";
        view.PowerUnitRun.Foreground = _palette.UnitText;

        // 3. 频率
        view.ClockValueRun.Text = HardwareFormatter.FormatClockValue(m.ClockMHz);
        view.ClockValueRun.Foreground = m.ClockMHz is > 10f ? _palette.SecondaryText : _palette.MutedText;
        view.ClockUnitRun.Text = "G";
        view.ClockUnitRun.Foreground = _palette.UnitText;

        // 4. 迷你负载条与占用率（超温时同步着色强化视觉预警）
        float clampedLoad = m.LoadPercent.HasValue ? Math.Clamp(m.LoadPercent.Value, 0f, 100f) : 0f;
        view.LoadFill.Width = clampedLoad > 0.5f
            ? Math.Max(3.0, Math.Round(LoadBarTrackWidthDip * (clampedLoad / 100.0)))
            : 0;
        view.LoadFill.Background = alertLevel switch
        {
            TemperatureAlertLevel.Danger => _palette.DangerText,
            TemperatureAlertLevel.Warning => _palette.WarnText,
            _ => accent.BarFill
        };

        view.LoadValueRun.Text = HardwareFormatter.FormatLoadValue(m.LoadPercent);
        view.LoadValueRun.Foreground = m.LoadPercent.HasValue ? _palette.PrimaryText : _palette.MutedText;
        view.LoadUnitRun.Text = "%";
        view.LoadUnitRun.Foreground = _palette.UnitText;
    }

    private void ApplyThemeChrome()
    {
        DockBorder.Background = _isMouseHovered ? _palette.DockHoverBackground : _palette.DockBackground;
        DockBorder.BorderBrush = _isMouseHovered ? _palette.DockHoverBorderBrush : _palette.DockBorderBrush;

        foreach (var v in _slotViews)
        {
            if (v.LeadingSeparator is not null)
            {
                v.LeadingSeparator.Fill = _palette.SeparatorBrush;
            }
        }

        if (_latestSnapshot is not null)
        {
            RenderSnapshot(_latestSnapshot);
        }
    }

    private static string BuildTooltipText(List<DeviceMetrics> devices)
    {
        var lines = new List<string>(devices.Count + 1);
        foreach (var d in devices)
        {
            string state = d.IsSleeping ? "休眠中" : (d.SourceNote ?? "活跃");
            lines.Add($"{d.ShortName}：{d.FullName}（{state}）");
        }
        lines.Add("右键可调整显示项、位置与设置");
        return string.Join(Environment.NewLine, lines);
    }

    private void DockBorder_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isMouseHovered = true;
        DockBorder.Background = _palette.DockHoverBackground;
        DockBorder.BorderBrush = _palette.DockHoverBorderBrush;
        Cursor = _config.LockPosition ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.SizeWE;
    }

    private void DockBorder_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isMouseHovered = false;
        if (!_isDragging)
        {
            DockBorder.Background = _palette.DockBackground;
            DockBorder.BorderBrush = _palette.DockBorderBrush;
        }
    }

    private void DockBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_config.LockPosition || _currentTaskbar is null) return;

        _isDragging = true;
        _dragStartCursorPx = System.Windows.Forms.Cursor.Position;
        _dragStartOffsetDip = _config.HorizontalOffsetDip;
        DockBorder.CaptureMouse();
    }

    private void DockBorder_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging || _currentTaskbar is null) return;

        var nowPx = System.Windows.Forms.Cursor.Position;
        double deltaDip = (nowPx.X - _dragStartCursorPx.X) / _currentTaskbar.Scale;
        double maxOffsetDip = Math.Max(0, (_currentTaskbar.TaskbarRectPx.Width / _currentTaskbar.Scale) - ActualWidth);
        _config.HorizontalOffsetDip = Math.Clamp(Math.Round(_dragStartOffsetDip + deltaDip), 0, maxOffsetDip);
        ApplyTaskbarGeometry(_currentTaskbar);
    }

    private void DockBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        DockBorder.ReleaseMouseCapture();
        _config.Save();
    }

    private void DockBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _showContextMenu(System.Windows.Forms.Cursor.Position);
    }
}
