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
    private const int WM_LBUTTONUP = 0x0202;

    // 严格等宽紧凑规格（全部使用整数像素字号 12/11/10/9 对齐 96 DPI 物理像素网格）：
    // CPU / GPU 槽固定 118 DIP（第一行 44+37+37，第二行 33+55+30），活跃与休眠切换 0 像素宽变；
    // RAM 槽固定 122 DIP（第一行 36+52+34，第二行 62+60）；
    // NET 槽固定 68 DIP（两行 12+56）。
    private const double ComputeSlotWidthDip = 118.0;
    private const double ComputeBarTrackDip = 49.0;
    private const double MemorySlotWidthDip = 122.0;
    private const double MemoryBarTrackDip = 56.0;
    private const double NetworkSlotWidthDip = 68.0;

    private readonly AppConfig _config;
    private readonly Action<System.Drawing.Point> _showContextMenu;
    private readonly Action _onTaskbarRecreated;
    private readonly Action _onToggleDetailPopover;
    private readonly Func<IntPtr> _getPopoverHwnd;

    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private uint _taskbarCreatedMsgId;
    private TaskbarTracker.MonitorTaskbarInfo? _currentTaskbar;
    private bool _isLightTheme;
    private bool _isDraggingUnlocked;
    private bool _hasDraggedUnlocked;
    private System.Drawing.Point _dragStartCursorPx;
    private double _dragStartOffsetDip;

    private readonly DispatcherTimer _zOrderSettleTimer;
    private HardwareSnapshot? _latestSnapshot;

    private readonly Dictionary<string, ComputeSlotView> _computeViews = new(StringComparer.OrdinalIgnoreCase);
    private MemorySlotView? _memoryView;
    private NetworkSlotView? _networkView;
    private readonly List<Rectangle> _separators = [];
    private string _lastLayoutSignature = string.Empty;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Small, Segoe UI, Microsoft YaHei UI");
    private ThemePalette _palette = ThemePalette.Dark;

    private readonly record struct AccentPair(Brush TagBg, Brush TagFg, Brush BarFill, Brush BarSubtleFill);

    private readonly record struct ThemePalette(
        Brush DockBackground,
        Brush DockBorderBrush,
        Brush PrimaryText,
        Brush SecondaryText,
        Brush UnitText,
        Brush MutedText,
        Brush SeparatorBrush,
        Brush TrackBackground,
        Brush WarnText,
        Brush DangerText,
        Brush NetDownAccent,
        Brush NetUpAccent,
        AccentPair CpuAccent,
        AccentPair MemoryAccent,
        AccentPair IntelGpuAccent,
        AccentPair DiscreteGpuAccent,
        AccentPair SleepAccent)
    {
        public static readonly ThemePalette Light = new(
            // 高不透明度（约 88%）同色系冷蓝白底：色相贴合 Win11 浅色任务栏不刺白，同时保证分层窗文字锐利不发虚
            DockBackground: CreateVerticalGradient(0xDE, 0xEC, 0xF2, 0xFA, 0xE6, 0xE3, 0xEC, 0xF7),
            DockBorderBrush: CreateBrush(0x1B, 0x0F, 0x17, 0x2A),
            PrimaryText: CreateBrush(0xFF, 0x0B, 0x12, 0x20),
            SecondaryText: CreateBrush(0xFF, 0x33, 0x41, 0x55),
            UnitText: CreateBrush(0xFF, 0x4B, 0x5A, 0x70),
            MutedText: CreateBrush(0xFF, 0x5E, 0x6D, 0x82),
            SeparatorBrush: CreateBrush(0x1B, 0x0F, 0x17, 0x2A),
            TrackBackground: CreateBrush(0x1E, 0x0F, 0x17, 0x2A),
            WarnText: CreateBrush(0xFF, 0xC8, 0x5A, 0x00),
            DangerText: CreateBrush(0xFF, 0xCC, 0x1C, 0x24),
            NetDownAccent: CreateBrush(0xFF, 0x0E, 0x8A, 0x45),
            NetUpAccent: CreateBrush(0xFF, 0xC8, 0x62, 0x0A),
            CpuAccent: new AccentPair(
                CreateBrush(0x22, 0x25, 0x63, 0xEB),
                CreateBrush(0xFF, 0x1D, 0x4E, 0xD8),
                CreateBrush(0xFF, 0x25, 0x63, 0xEB),
                CreateBrush(0x4D, 0x25, 0x63, 0xEB)),
            MemoryAccent: new AccentPair(
                CreateBrush(0x20, 0x7C, 0x3A, 0xED),
                CreateBrush(0xFF, 0x6D, 0x28, 0xD9),
                CreateBrush(0xFF, 0x7C, 0x3A, 0xED),
                CreateBrush(0x55, 0x7C, 0x3A, 0xED)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0x22, 0x02, 0x84, 0xC7),
                CreateBrush(0xFF, 0x03, 0x69, 0xA1),
                CreateBrush(0xFF, 0x02, 0x84, 0xC7),
                CreateBrush(0x4D, 0x02, 0x84, 0xC7)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0x22, 0x16, 0xA3, 0x4A),
                CreateBrush(0xFF, 0x15, 0x80, 0x3D),
                CreateBrush(0xFF, 0x16, 0xA3, 0x4A),
                CreateBrush(0x4D, 0x16, 0xA3, 0x4A)),
            SleepAccent: new AccentPair(
                CreateBrush(0x16, 0x0F, 0x17, 0x2A),
                CreateBrush(0xFF, 0x56, 0x65, 0x7A),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0x00, 0x00, 0x00, 0x00)));

        public static readonly ThemePalette Dark = new(
            // 高不透明度同色系深灰蓝底：贴合 Win11 深色任务栏，文字边缘清锐
            DockBackground: CreateVerticalGradient(0xDF, 0x21, 0x27, 0x32, 0xE8, 0x1B, 0x20, 0x29),
            DockBorderBrush: CreateBrush(0x1F, 0xFF, 0xFF, 0xFF),
            PrimaryText: CreateBrush(0xFF, 0xFA, 0xFC, 0xFF),
            SecondaryText: CreateBrush(0xFF, 0xC0, 0xCC, 0xDE),
            UnitText: CreateBrush(0xFF, 0x90, 0xA0, 0xB8),
            MutedText: CreateBrush(0xFF, 0x90, 0xA0, 0xB6),
            SeparatorBrush: CreateBrush(0x1E, 0xFF, 0xFF, 0xFF),
            TrackBackground: CreateBrush(0x22, 0xFF, 0xFF, 0xFF),
            WarnText: CreateBrush(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: CreateBrush(0xFF, 0xFF, 0x6B, 0x6B),
            NetDownAccent: CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
            NetUpAccent: CreateBrush(0xFF, 0xFB, 0xBF, 0x24),
            CpuAccent: new AccentPair(
                CreateBrush(0x34, 0x3B, 0x82, 0xF6),
                CreateBrush(0xFF, 0x72, 0xB1, 0xFF),
                CreateBrush(0xFF, 0x60, 0xA5, 0xFA),
                CreateBrush(0x55, 0x60, 0xA5, 0xFA)),
            MemoryAccent: new AccentPair(
                CreateBrush(0x34, 0x8B, 0x5C, 0xF6),
                CreateBrush(0xFF, 0xC8, 0xBA, 0xFE),
                CreateBrush(0xFF, 0xA7, 0x8B, 0xFA),
                CreateBrush(0x5A, 0xA7, 0x8B, 0xFA)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0x34, 0x0E, 0xA5, 0xE9),
                CreateBrush(0xFF, 0x52, 0xC7, 0xFC),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8),
                CreateBrush(0x55, 0x38, 0xBD, 0xF8)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0x34, 0x22, 0xC5, 0x5E),
                CreateBrush(0xFF, 0x5E, 0xE5, 0x8F),
                CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
                CreateBrush(0x55, 0x4A, 0xDE, 0x80)),
            SleepAccent: new AccentPair(
                CreateBrush(0x18, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0x00, 0x00, 0x00, 0x00)));

        public AccentPair GetAccent(DeviceAccentKind kind, bool isSleeping)
        {
            if (isSleeping) return SleepAccent;
            return kind switch
            {
                DeviceAccentKind.Cpu => CpuAccent,
                DeviceAccentKind.Memory => MemoryAccent,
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

    private sealed class ComputeSlotView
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
    }

    private sealed class MemorySlotView
    {
        public required Border BadgeBorder { get; init; }
        public required TextBlock BadgeText { get; init; }
        public required Run UsedValueRun { get; init; }
        public required Run UsedUnitRun { get; init; }
        public required Run PctValueRun { get; init; }
        public required Run PctUnitRun { get; init; }
        public required Run CommitPrefixRun { get; init; }
        public required Run CommitValueRun { get; init; }
        public required Run CommitUnitRun { get; init; }
        public required Border TrackBorder { get; init; }
        public required Border CommitFill { get; init; }
        public required Border PhysicalFill { get; init; }
    }

    private sealed class NetworkSlotView
    {
        public required TextBlock DownArrow { get; init; }
        public required Run DownValueRun { get; init; }
        public required Run DownUnitRun { get; init; }
        public required TextBlock UpArrow { get; init; }
        public required Run UpValueRun { get; init; }
        public required Run UpUnitRun { get; init; }
    }

    public IntPtr WindowHandle => _hwnd;
    internal TaskbarTracker.MonitorTaskbarInfo? CurrentTaskbar => _currentTaskbar;

    public OverlayBarWindow(
        AppConfig config,
        Action<System.Drawing.Point> showContextMenu,
        Action onTaskbarRecreated,
        Action onToggleDetailPopover,
        Func<IntPtr> getPopoverHwnd)
    {
        _config = config;
        _showContextMenu = showContextMenu;
        _onTaskbarRecreated = onTaskbarRecreated;
        _onToggleDetailPopover = onToggleDetailPopover;
        _getPopoverHwnd = getPopoverHwnd;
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
        SizeChanged += (_, _) =>
        {
            if (_currentTaskbar is not null && Visibility == Visibility.Visible)
            {
                ApplyTaskbarGeometry(_currentTaskbar);
            }
        };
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
            return IntPtr.Zero;
        }

        // 锁定位置状态下在 WndProc 直接截获原生左键抬起消息，
        // 避免 WS_EX_NOACTIVATE 窗口上 WPF CaptureMouse 在非前台态丢点击
        if (msg == WM_LBUTTONUP && _config.LockPosition)
        {
            handled = true;
            Dispatcher.BeginInvoke(_onToggleDetailPopover, DispatcherPriority.Input);
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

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

    public void ForceRevealAndReset()
    {
        _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
        _config.Save();
        Visibility = Visibility.Visible;
        RefreshThemeAndPosition();
        EnsureZOrderNow();
    }

    internal NativeMethods.RECT GetBoundsPx()
    {
        if (_hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(_hwnd, out var r))
        {
            return r;
        }
        return default;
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
                          (_config.HideOnFullscreen && TaskbarTracker.IsFullscreenAppActiveOnMonitor(_currentTaskbar, _hwnd, _getPopoverHwnd()));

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

        int selfWidthPx = (int)Math.Round(ActualWidth * tb.Scale);
        if (selfWidthPx <= 0 && NativeMethods.GetWindowRect(_hwnd, out var selfRect))
        {
            selfWidthPx = selfRect.Width;
        }

        int offsetPx = (int)Math.Round(_config.HorizontalOffsetDip * tb.Scale);
        int xPx;

        if (_config.DockAlignment == TaskbarDockAlignment.Right)
        {
            int rightAnchorPx = tb.TrayAreaLeftPx ?? (tb.TaskbarRectPx.Right - (int)Math.Round(84 * tb.Scale));
            xPx = rightAnchorPx - selfWidthPx - offsetPx;
        }
        else
        {
            xPx = tb.TaskbarRectPx.Left + offsetPx;
        }

        int maxX = Math.Max(tb.TaskbarRectPx.Left, tb.TaskbarRectPx.Right - Math.Max(80, selfWidthPx));
        xPx = Math.Clamp(xPx, tb.TaskbarRectPx.Left, maxX);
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
        if (!string.IsNullOrEmpty(_lastLayoutSignature)) return;
        var placeholder = new DeviceMetrics("cpu:0", "CPU", "正在初始化传感器", false, null, null, null, null);
        EnsureLayout([placeholder], showRam: false, showNet: false);
        UpdateComputeSlot(_computeViews[placeholder.Id], placeholder);
    }

    private void RenderSnapshot(HardwareSnapshot snapshot)
    {
        var computeDevices = new List<DeviceMetrics>(4);
        if (_config.ShowCpu && snapshot.Cpu is not null)
        {
            computeDevices.Add(snapshot.Cpu);
        }

        foreach (var gpu in snapshot.Gpus)
        {
            if (!_config.HiddenGpuIds.Contains(gpu.Id))
            {
                computeDevices.Add(gpu);
            }
        }

        bool showRam = _config.ShowRam && snapshot.Memory is not null;
        bool showNet = _config.ShowNet && snapshot.Network is not null;

        if (computeDevices.Count == 0 && !showRam && !showNet)
        {
            computeDevices.Add(snapshot.Cpu ?? new DeviceMetrics("fallback", "监控", "右键选择显示项", false, null, null, null, null));
        }

        EnsureLayout(computeDevices, showRam, showNet);

        foreach (var dev in computeDevices)
        {
            if (_computeViews.TryGetValue(dev.Id, out var view))
            {
                UpdateComputeSlot(view, dev);
            }
        }

        if (showRam && _memoryView is not null && snapshot.Memory is not null)
        {
            UpdateMemorySlot(_memoryView, snapshot.Memory);
        }

        if (showNet && _networkView is not null && snapshot.Network is not null)
        {
            UpdateNetworkSlot(_networkView, snapshot.Network);
        }
    }

    private void EnsureLayout(List<DeviceMetrics> computeDevices, bool showRam, bool showNet)
    {
        string sig = $"{string.Join('|', computeDevices.Select(d => $"{d.Id}:{d.ShortName}"))}#R:{showRam}#N:{showNet}";
        if (sig == _lastLayoutSignature) return;

        _lastLayoutSignature = sig;
        _computeViews.Clear();
        _memoryView = null;
        _networkView = null;
        _separators.Clear();
        DevicesPanel.Children.Clear();

        bool hasPrevious = false;
        void AddSeparatorIfNeeded()
        {
            if (!hasPrevious)
            {
                hasPrevious = true;
                return;
            }
            var sep = new Rectangle
            {
                Width = 1,
                Height = 24,
                Margin = new Thickness(5, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = _palette.SeparatorBrush
            };
            _separators.Add(sep);
            DevicesPanel.Children.Add(sep);
        }

        var cpu = computeDevices.FirstOrDefault(d => !d.IsGpu);
        if (cpu is not null)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildComputeSlot();
            _computeViews[cpu.Id] = view;
            DevicesPanel.Children.Add(panel);
        }

        if (showRam)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildMemorySlot();
            _memoryView = view;
            DevicesPanel.Children.Add(panel);
        }

        foreach (var gpu in computeDevices.Where(d => d.IsGpu))
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildComputeSlot();
            _computeViews[gpu.Id] = view;
            DevicesPanel.Children.Add(panel);
        }

        if (showNet)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildNetworkSlot();
            _networkView = view;
            DevicesPanel.Children.Add(panel);
        }
    }

    private (StackPanel Panel, ComputeSlotView View) BuildComputeSlot()
    {
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = ComputeSlotWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

        // 第一行：徽标 (44) + 温度 (37) + 功耗 (37) = 118 DIP
        var topRow = new Grid { Height = 16 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(37) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(37) });

        var badgeText = new TextBlock
        {
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var badgeBorder = new Border
        {
            Width = 44,
            Height = 15,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (tempBlock, tempVal, tempUnit) = CreateDualRunMetric(12, FontWeights.Bold, 9, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(tempBlock, 1);

        var (powerBlock, powerVal, powerUnit) = CreateDualRunMetric(11, FontWeights.SemiBold, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(powerBlock, 2);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(tempBlock);
        topRow.Children.Add(powerBlock);

        // 第二行：频率 (33) + 进度条区 (55) + 占用率 (30) = 118 DIP
        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 2, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(33) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(55) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

        var (clockBlock, clockVal, clockUnit) = CreateDualRunMetric(10, FontWeights.Medium, 9, FontWeights.Normal, TextAlignment.Left);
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
            Width = ComputeBarTrackDip,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = _palette.TrackBackground,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
            Child = loadFill
        };
        Grid.SetColumn(loadTrack, 1);

        var (loadBlock, loadVal, loadUnit) = CreateDualRunMetric(10, FontWeights.SemiBold, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(loadBlock, 2);

        bottomRow.Children.Add(clockBlock);
        bottomRow.Children.Add(loadTrack);
        bottomRow.Children.Add(loadBlock);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new ComputeSlotView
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
            LoadUnitRun = loadUnit
        });
    }

    private (StackPanel Panel, MemorySlotView View) BuildMemorySlot()
    {
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = MemorySlotWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

        // 第一行：紫标 RAM (36) + 物理实际占用 (52) + 物理占用率 (34) = 122 DIP
        var topRow = new Grid { Height = 16 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });

        var badgeText = new TextBlock
        {
            Text = "RAM",
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badgeBorder = new Border
        {
            Width = 36,
            Height = 15,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (usedBlock, usedVal, usedUnit) = CreateDualRunMetric(12, FontWeights.Bold, 9, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(usedBlock, 1);

        var (pctBlock, pctVal, pctUnit) = CreateDualRunMetric(11, FontWeights.SemiBold, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(pctBlock, 2);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(usedBlock);
        topRow.Children.Add(pctBlock);

        // 第二行：提交页读数 (62) + 双层进度条 (60) = 122 DIP
        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 2, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });

        var commitPrefix = new Run { Text = "交 ", FontSize = 9, FontWeight = FontWeights.Normal };
        var commitVal = new Run { FontSize = 10, FontWeight = FontWeights.Medium };
        var commitUnit = new Run { Text = "G", FontSize = 9, FontWeight = FontWeights.Normal };
        var commitBlock = new TextBlock
        {
            FontFamily = UiFont,
            TextAlignment = TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(commitBlock, FontNumeralAlignment.Tabular);
        commitBlock.Inlines.Add(commitPrefix);
        commitBlock.Inlines.Add(commitVal);
        commitBlock.Inlines.Add(commitUnit);
        Grid.SetColumn(commitBlock, 0);

        var commitFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        var physFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        var barHost = new Grid();
        barHost.Children.Add(commitFill);
        barHost.Children.Add(physFill);

        var trackBorder = new Border
        {
            Width = MemoryBarTrackDip,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = _palette.TrackBackground,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
            Child = barHost
        };
        Grid.SetColumn(trackBorder, 1);

        bottomRow.Children.Add(commitBlock);
        bottomRow.Children.Add(trackBorder);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new MemorySlotView
        {
            BadgeBorder = badgeBorder,
            BadgeText = badgeText,
            UsedValueRun = usedVal,
            UsedUnitRun = usedUnit,
            PctValueRun = pctVal,
            PctUnitRun = pctUnit,
            CommitPrefixRun = commitPrefix,
            CommitValueRun = commitVal,
            CommitUnitRun = commitUnit,
            TrackBorder = trackBorder,
            CommitFill = commitFill,
            PhysicalFill = physFill
        });
    }

    private static (StackPanel Panel, NetworkSlotView View) BuildNetworkSlot()
    {
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = NetworkSlotWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

        var downRow = new Grid { Height = 16 };
        downRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        downRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

        var downArrow = new TextBlock
        {
            Text = "↓",
            FontFamily = UiFont,
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(downArrow, 0);

        var (downBlock, downVal, downUnit) = CreateDualRunMetric(11, FontWeights.SemiBold, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(downBlock, 1);
        downRow.Children.Add(downArrow);
        downRow.Children.Add(downBlock);

        var upRow = new Grid { Height = 14, Margin = new Thickness(0, 2, 0, 0) };
        upRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        upRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

        var upArrow = new TextBlock
        {
            Text = "↑",
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(upArrow, 0);

        var (upBlock, upVal, upUnit) = CreateDualRunMetric(10, FontWeights.Medium, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(upBlock, 1);
        upRow.Children.Add(upArrow);
        upRow.Children.Add(upBlock);

        slot.Children.Add(downRow);
        slot.Children.Add(upRow);

        return (slot, new NetworkSlotView
        {
            DownArrow = downArrow,
            DownValueRun = downVal,
            DownUnitRun = downUnit,
            UpArrow = upArrow,
            UpValueRun = upVal,
            UpUnitRun = upUnit
        });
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

    private void UpdateComputeSlot(ComputeSlotView view, DeviceMetrics m)
    {
        var accent = _palette.GetAccent(HardwareFormatter.GetAccentKind(m), m.IsSleeping);
        view.BadgeBorder.Background = accent.TagBg;
        view.BadgeText.Text = m.ShortName;
        view.BadgeText.Foreground = accent.TagFg;
        view.LoadTrack.Background = _palette.TrackBackground;

        if (m.IsSleeping)
        {
            view.TempValueRun.Text = "休眠";
            view.TempValueRun.FontSize = 10;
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

        var alert = HardwareFormatter.GetTemperatureAlertLevel(m.TemperatureC, _config.HighTempThresholdC);

        view.TempValueRun.FontSize = 12;
        view.TempValueRun.FontWeight = FontWeights.Bold;
        view.TempValueRun.Text = HardwareFormatter.FormatTemperatureValue(m.TemperatureC);
        view.TempUnitRun.Text = "°C";
        view.TempUnitRun.Foreground = _palette.UnitText;
        view.TempValueRun.Foreground = m.TemperatureC.HasValue
            ? alert switch
            {
                TemperatureAlertLevel.Danger => _palette.DangerText,
                TemperatureAlertLevel.Warning => _palette.WarnText,
                _ => _palette.PrimaryText
            }
            : _palette.MutedText;

        view.PowerValueRun.Text = HardwareFormatter.FormatPowerValue(m.PowerW);
        view.PowerValueRun.Foreground = m.PowerW.HasValue ? _palette.PrimaryText : _palette.MutedText;
        view.PowerUnitRun.Text = "W";
        view.PowerUnitRun.Foreground = _palette.UnitText;

        view.ClockValueRun.Text = HardwareFormatter.FormatClockValue(m.ClockMHz);
        view.ClockValueRun.Foreground = m.ClockMHz is > 10f ? _palette.SecondaryText : _palette.MutedText;
        view.ClockUnitRun.Text = "G";
        view.ClockUnitRun.Foreground = _palette.UnitText;

        float clampedLoad = m.LoadPercent.HasValue ? Math.Clamp(m.LoadPercent.Value, 0f, 100f) : 0f;
        view.LoadFill.Width = clampedLoad > 0.5f
            ? Math.Max(3.0, Math.Round(ComputeBarTrackDip * (clampedLoad / 100.0)))
            : 0;
        view.LoadFill.Background = alert switch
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

    private void UpdateMemorySlot(MemorySlotView view, MemoryMetrics mem)
    {
        var accent = _palette.MemoryAccent;
        view.BadgeBorder.Background = accent.TagBg;
        view.BadgeText.Foreground = accent.TagFg;
        view.TrackBorder.Background = _palette.TrackBackground;

        float physPct = Math.Clamp(mem.PhysicalUsedPercent, 0f, 100f);
        float commitPct = Math.Clamp(mem.CommitPercent, 0f, 100f);
        bool highPressure = physPct >= 90f || commitPct >= 90f;
        bool warnPressure = physPct >= 80f || commitPct >= 85f;

        Brush activeFill = highPressure ? _palette.DangerText : warnPressure ? _palette.WarnText : accent.BarFill;

        view.UsedValueRun.Text = HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalUsedBytes);
        view.UsedValueRun.Foreground = highPressure ? _palette.DangerText : warnPressure ? _palette.WarnText : _palette.PrimaryText;
        view.UsedUnitRun.Text = "G";
        view.UsedUnitRun.Foreground = _palette.UnitText;

        view.PctValueRun.Text = HardwareFormatter.FormatLoadValue(physPct);
        view.PctValueRun.Foreground = _palette.PrimaryText;
        view.PctUnitRun.Text = "%";
        view.PctUnitRun.Foreground = _palette.UnitText;

        view.CommitPrefixRun.Foreground = _palette.UnitText;
        view.CommitValueRun.Text = HardwareFormatter.FormatGigabytesCompactValue(mem.CommitTotalBytes);
        view.CommitValueRun.Foreground = commitPct >= 85f ? _palette.WarnText : _palette.SecondaryText;
        view.CommitUnitRun.Foreground = _palette.UnitText;

        view.CommitFill.Width = commitPct > 0.5f ? Math.Max(3.0, Math.Round(MemoryBarTrackDip * (commitPct / 100.0))) : 0;
        view.CommitFill.Background = highPressure ? _palette.DangerText : accent.BarSubtleFill;

        view.PhysicalFill.Width = physPct > 0.5f ? Math.Max(3.0, Math.Round(MemoryBarTrackDip * (physPct / 100.0))) : 0;
        view.PhysicalFill.Background = activeFill;
    }

    private void UpdateNetworkSlot(NetworkSlotView view, NetworkMetrics net)
    {
        var (downVal, downUnit) = HardwareFormatter.FormatNetworkSpeedParts(net.DownloadBytesPerSec);
        var (upVal, upUnit) = HardwareFormatter.FormatNetworkSpeedParts(net.UploadBytesPerSec);

        bool downActive = net.DownloadBytesPerSec >= 1024;
        bool upActive = net.UploadBytesPerSec >= 1024;

        view.DownArrow.Foreground = downActive ? _palette.NetDownAccent : _palette.MutedText;
        view.DownValueRun.Text = downVal;
        view.DownValueRun.Foreground = downActive ? _palette.PrimaryText : _palette.MutedText;
        view.DownUnitRun.Text = " " + downUnit;
        view.DownUnitRun.Foreground = _palette.UnitText;

        view.UpArrow.Foreground = upActive ? _palette.NetUpAccent : _palette.MutedText;
        view.UpValueRun.Text = upVal;
        view.UpValueRun.Foreground = upActive ? _palette.SecondaryText : _palette.MutedText;
        view.UpUnitRun.Text = " " + upUnit;
        view.UpUnitRun.Foreground = _palette.UnitText;
    }

    private void ApplyThemeChrome()
    {
        DockBorder.Background = _palette.DockBackground;
        DockBorder.BorderBrush = _palette.DockBorderBrush;

        foreach (var sep in _separators)
        {
            sep.Fill = _palette.SeparatorBrush;
        }

        if (_latestSnapshot is not null)
        {
            RenderSnapshot(_latestSnapshot);
        }
    }

    // 仅在用户主动解锁位置（LockPosition == false）时启用拖动，锁定态下所有点击由 WndProc 直接零延迟处理
    private void DockBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_config.LockPosition || _currentTaskbar is null) return;

        _isDraggingUnlocked = true;
        _hasDraggedUnlocked = false;
        _dragStartCursorPx = System.Windows.Forms.Cursor.Position;
        _dragStartOffsetDip = _config.HorizontalOffsetDip;
        DockBorder.CaptureMouse();
    }

    private void DockBorder_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDraggingUnlocked || _currentTaskbar is null) return;

        var nowPx = System.Windows.Forms.Cursor.Position;
        int dxPx = nowPx.X - _dragStartCursorPx.X;
        if (!_hasDraggedUnlocked && Math.Abs(dxPx) < 5) return;

        _hasDraggedUnlocked = true;
        double deltaDip = dxPx / _currentTaskbar.Scale;
        double signedDelta = _config.DockAlignment == TaskbarDockAlignment.Right ? -deltaDip : deltaDip;
        double maxOffsetDip = Math.Max(0, (_currentTaskbar.TaskbarRectPx.Width / _currentTaskbar.Scale) - ActualWidth);
        _config.HorizontalOffsetDip = Math.Clamp(Math.Round(_dragStartOffsetDip + signedDelta), 0, maxOffsetDip);
        ApplyTaskbarGeometry(_currentTaskbar);
    }

    private void DockBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingUnlocked) return;
        _isDraggingUnlocked = false;
        DockBorder.ReleaseMouseCapture();

        if (_hasDraggedUnlocked)
        {
            _hasDraggedUnlocked = false;
            _config.Save();
        }
        else
        {
            _onToggleDetailPopover();
        }
    }

    private void DockBorder_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        // 在鼠标右键抬起同步栈帧内直接弹出 Win32 原生菜单，保留系统前台输入权限
        _showContextMenu(System.Windows.Forms.Cursor.Position);
    }
}
