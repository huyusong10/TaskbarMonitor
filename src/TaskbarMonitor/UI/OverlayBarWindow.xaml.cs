using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Models;
using TaskbarMonitor.Taskbar;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace TaskbarMonitor.UI;

public partial class OverlayBarWindow : Window
{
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

    private HardwareSnapshot? _latestSnapshot;

    // 复用每个设备的视觉节点，避免每秒重建 WPF 控件树引发内存抖动
    private readonly List<DeviceColumnView> _columnViews = [];
    private string _lastLayoutSignature = string.Empty;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Small, Segoe UI, Microsoft YaHei UI");

    private ThemePalette _palette = ThemePalette.Dark;

    private readonly record struct ThemePalette(
        Brush PrimaryText,
        Brush LabelText,
        Brush MutedText,
        Brush SeparatorBrush,
        Brush HoverBg,
        Brush WarnTempBrush,
        Brush DangerTempBrush)
    {
        public static readonly ThemePalette Light = new(
            PrimaryText: CreateFrozenBrush(0xFF, 0x1A, 0x1A, 0x1A),
            LabelText: CreateFrozenBrush(0xFF, 0x4F, 0x4F, 0x4F),
            MutedText: CreateFrozenBrush(0xFF, 0x6E, 0x6E, 0x6E),
            SeparatorBrush: CreateFrozenBrush(0x28, 0x00, 0x00, 0x00),
            HoverBg: CreateFrozenBrush(0x14, 0x00, 0x00, 0x00),
            WarnTempBrush: CreateFrozenBrush(0xFF, 0xC4, 0x3E, 0x1C),
            DangerTempBrush: CreateFrozenBrush(0xFF, 0xC5, 0x0F, 0x1F));

        public static readonly ThemePalette Dark = new(
            PrimaryText: CreateFrozenBrush(0xFF, 0xF3, 0xF3, 0xF3),
            LabelText: CreateFrozenBrush(0xFF, 0xB8, 0xB8, 0xB8),
            MutedText: CreateFrozenBrush(0xFF, 0x90, 0x90, 0x90),
            SeparatorBrush: CreateFrozenBrush(0x2A, 0xFF, 0xFF, 0xFF),
            HoverBg: CreateFrozenBrush(0x1A, 0xFF, 0xFF, 0xFF),
            WarnTempBrush: CreateFrozenBrush(0xFF, 0xFF, 0xB9, 0x00),
            DangerTempBrush: CreateFrozenBrush(0xFF, 0xFF, 0x6B, 0x6B));

        private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    private sealed class DeviceColumnView
    {
        public required TextBlock NameText { get; init; }
        public required TextBlock TempText { get; init; }
        public required TextBlock PowerText { get; init; }
        public required TextBlock ClockText { get; init; }
        public required TextBlock LoadText { get; init; }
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

        // 监听 Windows Explorer 重启后广播的 TaskbarCreated 消息，自动恢复任务栏贴合与托盘图标
        _taskbarCreatedMsgId = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        RefreshThemeAndPosition();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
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
            ApplyPaletteToExistingViews();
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

    /// <summary>
    /// 使用目标显示器的物理像素坐标与 DPI 直接贴合任务栏，避免多屏不同缩放下 WPF 坐标飘移
    /// </summary>
    private void ApplyTaskbarGeometry(TaskbarTracker.MonitorTaskbarInfo tb)
    {
        double targetHeightDip = Math.Clamp(tb.TaskbarRectPx.Height / tb.Scale, 36.0, 64.0);
        if (Math.Abs(Height - targetHeightDip) > 0.5)
        {
            Height = targetHeightDip;
        }

        if (_hwnd == IntPtr.Zero) return;

        int xPx = tb.TaskbarRectPx.Left + (int)Math.Round(_config.HorizontalOffsetDip * tb.Scale);
        int maxX = tb.TaskbarRectPx.Right - 60;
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
        if (_columnViews.Count > 0) return;
        var placeholder = new DeviceMetrics("init", "CPU", "正在初始化传感器", false, null, null, null, null);
        EnsureColumnLayout([placeholder]);
        UpdateColumnValues(_columnViews[0], placeholder);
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

        EnsureColumnLayout(visibleDevices);

        for (int i = 0; i < visibleDevices.Count; i++)
        {
            UpdateColumnValues(_columnViews[i], visibleDevices[i]);
        }

        RootBorder.ToolTip = BuildTooltipText(visibleDevices);
    }

    private void EnsureColumnLayout(List<DeviceMetrics> devices)
    {
        string sig = string.Join('|', devices.Select(d => $"{d.Id}:{d.ShortName}"));
        if (sig == _lastLayoutSignature && _columnViews.Count == devices.Count)
        {
            return;
        }

        _lastLayoutSignature = sig;
        _columnViews.Clear();
        DevicesPanel.Children.Clear();

        for (int i = 0; i < devices.Count; i++)
        {
            var dev = devices[i];
            Rectangle? sep = null;
            if (i > 0)
            {
                sep = new Rectangle
                {
                    Width = 1,
                    Height = 22,
                    Margin = new Thickness(8, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = _palette.SeparatorBrush
                };
                DevicesPanel.Children.Add(sep);
            }

            var grid = new Grid
            {
                VerticalAlignment = VerticalAlignment.Center
            };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            // 固定两个数值列最小宽度并右对齐，防止数值位数变化引起整条左右抖动
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 33 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 34 });

            var nameText = CreateTextBlock(dev.ShortName, 11.0, FontWeights.SemiBold, _palette.LabelText, TextAlignment.Left);
            nameText.VerticalAlignment = VerticalAlignment.Center;
            nameText.Margin = new Thickness(0, 0, 5, 0);
            Grid.SetRow(nameText, 0);
            Grid.SetRowSpan(nameText, 2);
            Grid.SetColumn(nameText, 0);

            var tempText = CreateMetricTextBlock(marginRight: 5);
            Grid.SetRow(tempText, 0);
            Grid.SetColumn(tempText, 1);

            var powerText = CreateMetricTextBlock(marginRight: 0);
            Grid.SetRow(powerText, 0);
            Grid.SetColumn(powerText, 2);

            var clockText = CreateMetricTextBlock(marginRight: 5);
            Grid.SetRow(clockText, 1);
            Grid.SetColumn(clockText, 1);

            var loadText = CreateMetricTextBlock(marginRight: 0);
            Grid.SetRow(loadText, 1);
            Grid.SetColumn(loadText, 2);

            grid.Children.Add(nameText);
            grid.Children.Add(tempText);
            grid.Children.Add(powerText);
            grid.Children.Add(clockText);
            grid.Children.Add(loadText);

            DevicesPanel.Children.Add(grid);

            _columnViews.Add(new DeviceColumnView
            {
                NameText = nameText,
                TempText = tempText,
                PowerText = powerText,
                ClockText = clockText,
                LoadText = loadText,
                LeadingSeparator = sep
            });
        }
    }

    private TextBlock CreateMetricTextBlock(double marginRight)
    {
        var tb = CreateTextBlock("--", 11.2, FontWeights.Medium, _palette.PrimaryText, TextAlignment.Right);
        tb.Margin = new Thickness(0, -0.5, marginRight, -0.5);
        // 启用表格等宽数字，兼顾 Segoe UI 原生观感与数值刷新零抖动
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

    private static TextBlock CreateTextBlock(
        string text,
        double fontSize,
        FontWeight weight,
        Brush foreground,
        TextAlignment align)
    {
        return new TextBlock
        {
            Text = text,
            FontFamily = UiFont,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = foreground,
            TextAlignment = align,
            LineHeight = 15,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };
    }

    private void UpdateColumnValues(DeviceColumnView view, DeviceMetrics m)
    {
        view.NameText.Text = m.ShortName;
        view.NameText.Foreground = _palette.LabelText;

        if (m.IsSleeping)
        {
            view.TempText.Text = "休眠";
            view.TempText.Foreground = _palette.MutedText;
            view.PowerText.Text = "0W";
            view.PowerText.Foreground = _palette.MutedText;
            view.ClockText.Text = "--G";
            view.ClockText.Foreground = _palette.MutedText;
            view.LoadText.Text = "0%";
            view.LoadText.Foreground = _palette.MutedText;
            return;
        }

        view.TempText.Text = HardwareFormatter.FormatTemperature(m.TemperatureC);
        view.TempText.Foreground = m.TemperatureC.HasValue
            ? HardwareFormatter.GetTemperatureAlertLevel(m.TemperatureC, _config.HighTempThresholdC) switch
            {
                TemperatureAlertLevel.Danger => _palette.DangerTempBrush,
                TemperatureAlertLevel.Warning => _palette.WarnTempBrush,
                _ => _palette.PrimaryText
            }
            : _palette.MutedText;

        view.PowerText.Text = HardwareFormatter.FormatPower(m.PowerW);
        view.PowerText.Foreground = m.PowerW.HasValue ? _palette.PrimaryText : _palette.MutedText;

        view.ClockText.Text = HardwareFormatter.FormatClock(m.ClockMHz);
        view.ClockText.Foreground = m.ClockMHz is > 10f ? _palette.PrimaryText : _palette.MutedText;

        view.LoadText.Text = HardwareFormatter.FormatLoad(m.LoadPercent);
        view.LoadText.Foreground = m.LoadPercent.HasValue ? _palette.PrimaryText : _palette.MutedText;
    }

    private void ApplyPaletteToExistingViews()
    {
        RootBorder.Background = _isMouseHovered ? _palette.HoverBg : Brushes.Transparent;
        foreach (var v in _columnViews)
        {
            v.NameText.Foreground = _palette.LabelText;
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

    private void RootBorder_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isMouseHovered = true;
        RootBorder.Background = _palette.HoverBg;
        Cursor = _config.LockPosition ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.SizeWE;
    }

    private void RootBorder_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isMouseHovered = false;
        if (!_isDragging)
        {
            RootBorder.Background = Brushes.Transparent;
        }
    }

    private void RootBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_config.LockPosition || _currentTaskbar is null) return;

        _isDragging = true;
        _dragStartCursorPx = System.Windows.Forms.Cursor.Position;
        _dragStartOffsetDip = _config.HorizontalOffsetDip;
        RootBorder.CaptureMouse();
    }

    private void RootBorder_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging || _currentTaskbar is null) return;

        var nowPx = System.Windows.Forms.Cursor.Position;
        double deltaDip = (nowPx.X - _dragStartCursorPx.X) / _currentTaskbar.Scale;
        double maxOffsetDip = Math.Max(0, (_currentTaskbar.TaskbarRectPx.Width / _currentTaskbar.Scale) - ActualWidth);
        _config.HorizontalOffsetDip = Math.Clamp(Math.Round(_dragStartOffsetDip + deltaDip), 0, maxOffsetDip);
        ApplyTaskbarGeometry(_currentTaskbar);
    }

    private void RootBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        RootBorder.ReleaseMouseCapture();
        _config.Save();
    }

    private void RootBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _showContextMenu(System.Windows.Forms.Cursor.Position);
    }
}
