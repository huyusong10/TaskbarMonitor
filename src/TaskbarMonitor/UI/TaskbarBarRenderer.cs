using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using TaskbarMonitor.Formatting;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.UI;

/// <summary>
/// 常驻条离屏光栅化渲染器：
/// 复用 4 套冻结主题色板与 3 套等宽版式（标准仪表槽、醒目大字、极简窄栏），
/// 仅在数值、画刷、布局或 DPI 实际变化时通过 WPF RenderTargetBitmap (Pbgra32) 光栅化一帧，
/// 输出 32 位预乘 BGRA 像素供纯 Win32 任务栏子窗 UpdateLayeredWindow 零闪烁呈现。
/// </summary>
internal sealed class TaskbarBarRenderer
{
    private const double BarHeightDip = 38.0;

    // 样式 1（Standard 标准仪表槽）：统一三列严对齐网格 [44 徽标/进度条 | 36 占用%/频率 | 40 温度/功耗或内存]
    private const double StdSlotWidthDip = 120.0;
    private const double StdCol0Dip = 44.0;
    private const double StdCol1Dip = 36.0;
    private const double StdCol2Dip = 40.0;
    private const double StdBarWidthDip = 44.0;
    private const double StdNetworkWidthDip = 55.0;

    // 样式 2（HighContrast 醒目大字）：去进度条，上行大字突出占用率，下行左右对齐温度功耗/已用提交
    private const double HighComputeWidthDip = 98.0;
    private const double HighMemoryWidthDip = 104.0;
    private const double HighNetworkWidthDip = 62.0;

    // 样式 3（Compact 极简窄栏）：紧凑适配托盘左侧，全线保持占用率在上主次一致
    private const double CompactComputeWidthDip = 76.0;
    private const double CompactMemoryWidthDip = 76.0;
    private const double CompactNetworkWidthDip = 50.0;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Small, Segoe UI, Microsoft YaHei UI");

    private readonly AppConfig _config;
    private readonly Border _dockBorder;
    private readonly Border _topAccentStrip;
    private readonly StackPanel _devicesPanel;

    private readonly Dictionary<string, ComputeSlotView> _computeViews = new(StringComparer.OrdinalIgnoreCase);
    private MemorySlotView? _memoryView;
    private NetworkSlotView? _networkView;
    private readonly List<Rectangle> _separators = [];
    private readonly List<SlotVisualEntry> _slotEntries = [];
    private List<BarSlotHitRegion> _hitRegions = [];
    private string? _activeSlotKey;

    private sealed class SlotVisualEntry
    {
        public required DetailSectionKind Kind { get; init; }
        public required string SlotKey { get; init; }
        public string? DeviceId { get; init; }
        public required string Label { get; init; }
        public required DeviceAccentKind AccentKind { get; init; }
        public required FrameworkElement Container { get; init; }
        public required Border ActiveIndicator { get; init; }
    }

    public IReadOnlyList<BarSlotHitRegion> HitRegions => _hitRegions;

    private bool _hasBuiltLayout;
    private TaskbarBarStyle _lastLayoutStyle;
    private bool _lastLayoutShowRam;
    private bool _lastLayoutShowNet;
    private readonly List<(string Id, string ShortName)> _lastLayoutDevices = [];

    private bool? _lastLightTheme;
    private TaskbarColorTheme? _lastColorTheme;
    private BarThemePalette _palette = BarThemePalette.SolidBadgeLight;

    // 复用离屏位图与像素缓冲，稳态刷新零大对象堆分配
    private RenderTargetBitmap? _rtb;
    private byte[] _pixelBuffer = [];
    private int _rtbWidthPx;
    private int _rtbHeightPx;
    private uint _lastDpi;
    private double _lastBarHeightDip = BarHeightDip;
    private bool _isDirty = true;

    private sealed class ComputeSlotView
    {
        public Border? BadgeBorder { get; init; }
        public Border? AccentBar { get; init; }
        public required TextBlock BadgeText { get; init; }
        public required Run LoadValueRun { get; init; }
        public required Run LoadUnitRun { get; init; }
        public required Run TempValueRun { get; init; }
        public required Run TempUnitRun { get; init; }
        public required Run PowerValueRun { get; init; }
        public required Run PowerUnitRun { get; init; }
        public Run? ClockValueRun { get; init; }
        public Run? ClockUnitRun { get; init; }
        public Border? LoadTrack { get; init; }
        public Border? LoadFill { get; init; }
        public double ActiveLoadFontSize { get; init; }
        public double SleepLabelFontSize { get; init; }
        public double ActiveTempFontSize { get; init; }
        public FontWeight ActiveTempWeight { get; init; } = FontWeights.Bold;
        public bool TempIsPrimaryRow { get; init; } = true;
    }

    private sealed class MemorySlotView
    {
        public Border? BadgeBorder { get; init; }
        public Border? AccentBar { get; init; }
        public required TextBlock BadgeText { get; init; }
        public required Run PctValueRun { get; init; }
        public required Run PctUnitRun { get; init; }
        public required Run UsedValueRun { get; init; }
        public required Run UsedUnitRun { get; init; }
        public TextBlock? CommitLabelBlock { get; init; }
        public Run? CommitPrefixRun { get; init; }
        public required Run CommitValueRun { get; init; }
        public required Run CommitUnitRun { get; init; }
        public Border? TrackBorder { get; init; }
        public Border? CommitFill { get; init; }
        public Border? PhysicalFill { get; init; }
    }

    private sealed class NetworkSlotView
    {
        public required TextBlock DownArrow { get; init; }
        public required TextBlock DownValueText { get; init; }
        public required TextBlock DownUnitText { get; init; }
        public required TextBlock UpArrow { get; init; }
        public required TextBlock UpValueText { get; init; }
        public required TextBlock UpUnitText { get; init; }
    }

    public TaskbarBarRenderer(AppConfig config)
    {
        _config = config;

        _topAccentStrip = new Border
        {
            Height = 2,
            Margin = new Thickness(3, 0, 3, 0),
            CornerRadius = new CornerRadius(1),
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed
        };

        _devicesPanel = new StackPanel
        {
            Margin = new Thickness(7, 2, 7, 2),
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var rootGrid = new Grid();
        rootGrid.Children.Add(_topAccentStrip);
        rootGrid.Children.Add(_devicesPanel);

        _dockBorder = new Border
        {
            Height = BarHeightDip,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Child = rootGrid
        };
        TextOptions.SetTextFormattingMode(_dockBorder, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(_dockBorder, TextRenderingMode.Grayscale);
    }

    /// <summary>
    /// 设置当前展开详情所对应的激活槽位（仅在弹窗开启时点亮底部 2px 主题指示条，不做悬停动效）
    /// </summary>
    public bool SetActiveSlot(string? slotKey)
    {
        if (string.Equals(_activeSlotKey, slotKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        _activeSlotKey = slotKey;
        RefreshActiveIndicators();
        _isDirty = true;
        return true;
    }

    public BarSlotHitRegion? HitTest(int clientXpx) => HitTestRegion(_hitRegions, clientXpx);

    public BarSlotHitRegion? FindSlotByKey(string? slotKey)
    {
        if (string.IsNullOrWhiteSpace(slotKey)) return null;
        foreach (var r in _hitRegions)
        {
            if (string.Equals(r.SlotKey, slotKey, StringComparison.OrdinalIgnoreCase))
            {
                return r;
            }
        }
        return null;
    }

    public BarSlotHitRegion? GetAdjacentSlot(string? currentSlotKey, int delta)
    {
        if (_hitRegions.Count == 0) return null;
        int idx = -1;
        for (int i = 0; i < _hitRegions.Count; i++)
        {
            if (string.Equals(_hitRegions[i].SlotKey, currentSlotKey, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }

        if (idx < 0) return _hitRegions[0];
        int next = ((idx + delta) % _hitRegions.Count + _hitRegions.Count) % _hitRegions.Count;
        return _hitRegions[next];
    }

    internal static BarSlotHitRegion? HitTestRegion(IReadOnlyList<BarSlotHitRegion> regions, int clientXpx)
    {
        if (regions.Count == 0) return null;
        foreach (var region in regions)
        {
            if (clientXpx >= region.HitLeftPx && clientXpx <= region.HitRightPx)
            {
                return region;
            }
        }
        return clientXpx < regions[0].HitLeftPx ? regions[0] : regions[^1];
    }

    /// <summary>
    /// 按相邻槽位中点无缝扩展点击命中区间，彻底消除分隔线与外边距点击死区，同时保留精确的视觉居中锚点
    /// </summary>
    internal static List<BarSlotHitRegion> BuildSeamlessHitRegions(
        IReadOnlyList<(DetailSectionKind Kind, string SlotKey, string? DeviceId, string Label, int VisualLeftPx, int VisualRightPx)> visualSlots,
        int totalWidthPx)
    {
        var result = new List<BarSlotHitRegion>(visualSlots.Count);
        if (visualSlots.Count == 0 || totalWidthPx <= 0) return result;

        for (int i = 0; i < visualSlots.Count; i++)
        {
            var cur = visualSlots[i];
            int hitLeft = i == 0
                ? 0
                : (visualSlots[i - 1].VisualRightPx + cur.VisualLeftPx) / 2;
            int hitRight = i == visualSlots.Count - 1
                ? totalWidthPx - 1
                : ((cur.VisualRightPx + visualSlots[i + 1].VisualLeftPx) / 2) - 1;
            if (hitRight < hitLeft) hitRight = hitLeft;

            int anchorCenter = (cur.VisualLeftPx + cur.VisualRightPx) / 2;
            result.Add(new BarSlotHitRegion(
                cur.Kind,
                cur.SlotKey,
                cur.DeviceId,
                cur.Label,
                hitLeft,
                hitRight,
                anchorCenter));
        }

        return result;
    }

    /// <summary>
    /// 按目标任务栏物理高度与当前缩放比例自适应条体逻辑高度（标准 Win11 48 DIP 任务栏稳取 38 DIP，紧凑任务栏自动收口防裁剪）
    /// </summary>
    internal static double ComputeBarHeightDip(int taskbarHeightPx, double scale)
    {
        if (taskbarHeightPx <= 0 || scale <= 0) return BarHeightDip;
        double taskbarHeightDip = taskbarHeightPx / scale;
        return Math.Clamp(Math.Floor(taskbarHeightDip - 8.0), 30.0, BarHeightDip);
    }

    /// <summary>
    /// 计算分数缩放（125%/150%/175%/225%）下的向上取整像素画布尺寸，防止右侧与底边 1px 描边因四舍五入被切掉 0.25px
    /// </summary>
    internal static (int WidthPx, int HeightPx) ComputeRenderPixelSize(double widthDip, double heightDip, double scale)
    {
        double s = Math.Max(1.0, scale);
        int wPx = Math.Max(32, (int)Math.Ceiling(widthDip * s));
        int hPx = Math.Max(24, (int)Math.Ceiling(heightDip * s));
        return (wPx, hPx);
    }

    /// <summary>
    /// 更新快照并按需光栅化；若帧像素未发生实质变化且未强制刷新，返回 false 供宿主跳过 UpdateLayeredWindow
    /// </summary>
    public bool TryRenderFrame(
        HardwareSnapshot? snapshot,
        bool isSystemLightTheme,
        uint dpi,
        int taskbarHeightPx,
        bool forceRender,
        out byte[] pixels,
        out int widthPx,
        out int heightPx)
    {
        if (isSystemLightTheme != _lastLightTheme || _config.ColorTheme != _lastColorTheme)
        {
            _lastLightTheme = isSystemLightTheme;
            _lastColorTheme = _config.ColorTheme;
            _palette = BarThemePalette.Resolve(_config.ColorTheme, isSystemLightTheme);
            ApplyThemeChrome();
            _isDirty = true;
        }

        if (snapshot is null)
        {
            RenderPlaceholder();
        }
        else
        {
            RenderSnapshot(snapshot);
        }

        double scale = Math.Max(1.0, dpi / 96.0);
        double barHeightDip = ComputeBarHeightDip(taskbarHeightPx, scale);

        if (dpi != _lastDpi || Math.Abs(barHeightDip - _lastBarHeightDip) > 0.1)
        {
            _lastDpi = dpi;
            _lastBarHeightDip = barHeightDip;
            _dockBorder.Height = barHeightDip;
            ApplyPanelPaddingAndScale(_config.BarStyle, barHeightDip);

            // 离屏 Visual 未挂在 HwndSource 下，必须显式同步 RootDpi 让 UseLayoutRounding 与 SnapsToDevicePixels
            // 对齐到目标显示器的真实物理像素网格（覆盖 125%/150%/175%/200%/225% 及混合多屏 DPI）
            VisualTreeHelper.SetRootDpi(_dockBorder, new DpiScale(scale, scale));

            // 100% 屏走 Display 保证 GDI 级锐利像素对齐；125% 及以上高分屏走 Ideal 启用 DirectWrite 亚像素平滑字距
            TextOptions.SetTextFormattingMode(_dockBorder, dpi <= 108 ? TextFormattingMode.Display : TextFormattingMode.Ideal);
            _isDirty = true;
        }

        if (!forceRender && !_isDirty && _rtbWidthPx > 0 && _rtbHeightPx > 0)
        {
            pixels = _pixelBuffer;
            widthPx = _rtbWidthPx;
            heightPx = _rtbHeightPx;
            return false;
        }

        _dockBorder.Measure(new Size(double.PositiveInfinity, barHeightDip));
        double desiredWidthDip = Math.Ceiling(_dockBorder.DesiredSize.Width);
        (widthPx, heightPx) = ComputeRenderPixelSize(desiredWidthDip, barHeightDip, scale);

        // 用向上取整后的精确逻辑尺寸 Arrange，使外框 1px 描边严格贴合画布整数物理像素边缘
        _dockBorder.Arrange(new Rect(0, 0, widthPx / scale, heightPx / scale));
        _dockBorder.UpdateLayout();
        RebuildHitRegions(scale, widthPx);

        if (_rtb is null || _rtbWidthPx != widthPx || _rtbHeightPx != heightPx || Math.Abs(_rtb.DpiX - dpi) > 0.1)
        {
            _rtb = new RenderTargetBitmap(widthPx, heightPx, dpi, dpi, PixelFormats.Pbgra32);
            _rtbWidthPx = widthPx;
            _rtbHeightPx = heightPx;
            _pixelBuffer = new byte[widthPx * heightPx * 4];
        }
        else
        {
            _rtb.Clear();
        }

        _rtb.Render(_dockBorder);
        _rtb.CopyPixels(_pixelBuffer, widthPx * 4, 0);
        _isDirty = false;

        pixels = _pixelBuffer;
        return true;
    }

    private void ApplyThemeChrome()
    {
        _dockBorder.Background = _palette.DockBackground;
        _dockBorder.BorderBrush = _palette.DockBorderBrush;

        if (_palette.TopAccentBrush is not null)
        {
            _topAccentStrip.Background = _palette.TopAccentBrush;
            _topAccentStrip.Visibility = Visibility.Visible;
        }
        else
        {
            _topAccentStrip.Visibility = Visibility.Collapsed;
        }

        foreach (var sep in _separators)
        {
            sep.Fill = _palette.SeparatorBrush;
        }

        RefreshActiveIndicators();
    }

    /// <summary>
    /// 统一单一真相源：按版式决定水平边距（Compact=6，其余=7），按条体高度决定垂直边距与紧凑任务栏等比缩放，
    /// 确保 EnsureLayout 重建与 DPI/高度变更分支绝不互相覆写。
    /// </summary>
    private void ApplyPanelPaddingAndScale(TaskbarBarStyle style, double barHeightDip)
    {
        double hMargin = style == TaskbarBarStyle.Compact ? 6.0 : 7.0;
        double vMargin = barHeightDip < BarHeightDip ? 1.0 : 2.0;
        _devicesPanel.Margin = new Thickness(hMargin, vMargin, hMargin, vMargin);

        double availableContentDip = Math.Max(20.0, barHeightDip - 2.0 - vMargin * 2.0);
        double contentScale = availableContentDip < 32.0 ? Math.Clamp(availableContentDip / 32.0, 0.75, 1.0) : 1.0;
        _devicesPanel.LayoutTransform = contentScale < 0.995
            ? new ScaleTransform(contentScale, contentScale)
            : Transform.Identity;
    }

    private void RebuildHitRegions(double scale, int totalWidthPx)
    {
        var visualSlots = new List<(DetailSectionKind, string, string?, string, int, int)>(_slotEntries.Count);
        foreach (var entry in _slotEntries)
        {
            var transform = entry.Container.TransformToAncestor(_dockBorder);
            double localWidthDip = entry.Container.ActualWidth > 0 ? entry.Container.ActualWidth : entry.Container.DesiredSize.Width;
            double leftDip = transform.Transform(new Point(0, 0)).X;
            double rightDip = transform.Transform(new Point(localWidthDip, 0)).X;
            int leftPx = Math.Clamp((int)Math.Round(leftDip * scale), 0, Math.Max(0, totalWidthPx - 1));
            int rightPx = Math.Clamp((int)Math.Round(rightDip * scale), leftPx, Math.Max(0, totalWidthPx - 1));
            visualSlots.Add((entry.Kind, entry.SlotKey, entry.DeviceId, entry.Label, leftPx, rightPx));
        }
        _hitRegions = BuildSeamlessHitRegions(visualSlots, totalWidthPx);
    }

    private void RefreshActiveIndicators()
    {
        foreach (var entry in _slotEntries)
        {
            bool isActive = !string.IsNullOrEmpty(_activeSlotKey)
                && string.Equals(entry.SlotKey, _activeSlotKey, StringComparison.OrdinalIgnoreCase);
            entry.ActiveIndicator.Background = ResolveSlotIndicatorBrush(entry.AccentKind);
            entry.ActiveIndicator.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private Brush ResolveSlotIndicatorBrush(DeviceAccentKind accentKind) =>
        accentKind switch
        {
            DeviceAccentKind.Cpu => _palette.CpuAccent.BarFill,
            DeviceAccentKind.Memory => _palette.MemoryAccent.BarFill,
            DeviceAccentKind.IntelGpu => _palette.IntelGpuAccent.BarFill,
            DeviceAccentKind.DiscreteGpu => _palette.DiscreteGpuAccent.BarFill,
            DeviceAccentKind.Network => _palette.NetDownAccent,
            _ => _palette.CpuAccent.BarFill
        };

    private Grid WrapSlotWithIndicator(
        FrameworkElement content,
        DetailSectionKind kind,
        string slotKey,
        string? deviceId,
        string label,
        DeviceAccentKind accentKind)
    {
        content.VerticalAlignment = VerticalAlignment.Center;
        var indicator = new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            Margin = new Thickness(3, 0, 3, -1),
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = ResolveSlotIndicatorBrush(accentKind),
            Visibility = (!string.IsNullOrEmpty(_activeSlotKey) &&
                          string.Equals(slotKey, _activeSlotKey, StringComparison.OrdinalIgnoreCase))
                ? Visibility.Visible
                : Visibility.Collapsed
        };

        var wrapper = new Grid
        {
            VerticalAlignment = VerticalAlignment.Stretch
        };
        wrapper.Children.Add(content);
        wrapper.Children.Add(indicator);

        _slotEntries.Add(new SlotVisualEntry
        {
            Kind = kind,
            SlotKey = slotKey,
            DeviceId = deviceId,
            Label = label,
            AccentKind = accentKind,
            Container = wrapper,
            ActiveIndicator = indicator
        });

        return wrapper;
    }

    private void RenderPlaceholder()
    {
        if (_hasBuiltLayout) return;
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

    private bool MatchesCurrentLayout(TaskbarBarStyle style, List<DeviceMetrics> computeDevices, bool showRam, bool showNet)
    {
        if (!_hasBuiltLayout ||
            _lastLayoutStyle != style ||
            _lastLayoutShowRam != showRam ||
            _lastLayoutShowNet != showNet ||
            _lastLayoutDevices.Count != computeDevices.Count)
        {
            return false;
        }

        for (int i = 0; i < computeDevices.Count; i++)
        {
            var prev = _lastLayoutDevices[i];
            var cur = computeDevices[i];
            if (!string.Equals(prev.Id, cur.Id, StringComparison.Ordinal) ||
                !string.Equals(prev.ShortName, cur.ShortName, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void EnsureLayout(List<DeviceMetrics> computeDevices, bool showRam, bool showNet)
    {
        var style = _config.BarStyle;
        if (MatchesCurrentLayout(style, computeDevices, showRam, showNet)) return;

        _hasBuiltLayout = true;
        _isDirty = true;
        _lastLayoutStyle = style;
        _lastLayoutShowRam = showRam;
        _lastLayoutShowNet = showNet;
        _lastLayoutDevices.Clear();
        foreach (var d in computeDevices)
        {
            _lastLayoutDevices.Add((d.Id, d.ShortName));
        }

        _computeViews.Clear();
        _memoryView = null;
        _networkView = null;
        _separators.Clear();
        _slotEntries.Clear();
        _devicesPanel.Children.Clear();
        ApplyPanelPaddingAndScale(style, _lastBarHeightDip > 0 ? _lastBarHeightDip : BarHeightDip);

        double sepMarginX = style == TaskbarBarStyle.Compact ? 4 : 5;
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
                Margin = new Thickness(sepMarginX, 0, sepMarginX, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = _palette.SeparatorBrush
            };
            _separators.Add(sep);
            _devicesPanel.Children.Add(sep);
        }

        var cpu = computeDevices.FirstOrDefault(d => !d.IsGpu);
        if (cpu is not null)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildComputeSlot(style);
            _computeViews[cpu.Id] = view;
            _devicesPanel.Children.Add(WrapSlotWithIndicator(
                panel, DetailSectionKind.Cpu, cpu.Id, cpu.Id, cpu.ShortName, DeviceAccentKind.Cpu));
        }

        if (showRam)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildMemorySlot(style);
            _memoryView = view;
            _devicesPanel.Children.Add(WrapSlotWithIndicator(
                panel, DetailSectionKind.Memory, "ram", null, "RAM", DeviceAccentKind.Memory));
        }

        foreach (var gpu in computeDevices.Where(d => d.IsGpu))
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildComputeSlot(style);
            _computeViews[gpu.Id] = view;
            var accentKind = HardwareFormatter.GetAccentKind(gpu);
            _devicesPanel.Children.Add(WrapSlotWithIndicator(
                panel, DetailSectionKind.Gpu, gpu.Id, gpu.Id, gpu.ShortName, accentKind));
        }

        if (showNet)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildNetworkSlot(style);
            _networkView = view;
            _devicesPanel.Children.Add(WrapSlotWithIndicator(
                panel, DetailSectionKind.Network, "net", null, "NET", DeviceAccentKind.Network));
        }
    }

    private (FrameworkElement Panel, ComputeSlotView View) BuildComputeSlot(TaskbarBarStyle style) =>
        style switch
        {
            TaskbarBarStyle.HighContrast => BuildHighContrastComputeSlot(),
            TaskbarBarStyle.Compact => BuildCompactComputeSlot(),
            _ => BuildStandardComputeSlot()
        };

    private (FrameworkElement Panel, ComputeSlotView View) BuildStandardComputeSlot()
    {
        // 方案 A 统一三列严对齐网格：上下两行共用完全相同的 [44 | 36 | 40] 列轨，
        // 徽标与等宽 44px 进度条上下直落，第一指标占用率与温度同字号居顶行、频率与功耗居底行
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = StdSlotWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

        var topRow = new Grid { Height = 16 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol0Dip) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol1Dip) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol2Dip) });

        var badgeText = new TextBlock
        {
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var badgeBorder = new Border
        {
            Width = StdCol0Dip,
            Height = 15,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(2, 0, 2, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (loadBlock, loadVal, loadUnit) = CreateDualRunMetric(11.5, FontWeights.Bold, 8.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(loadBlock, 1);

        var (tempBlock, tempVal, tempUnit) = CreateDualRunMetric(11.5, FontWeights.Bold, 8.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(tempBlock, 2);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(loadBlock);
        topRow.Children.Add(tempBlock);

        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 2, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol0Dip) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol1Dip) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol2Dip) });

        var loadFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var loadTrack = new Border
        {
            Width = StdBarWidthDip,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = _palette.TrackBackground,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
            Child = loadFill
        };
        Grid.SetColumn(loadTrack, 0);

        var (clockBlock, clockVal, clockUnit) = CreateDualRunMetric(10, FontWeights.Medium, 8.5, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(clockBlock, 1);

        var (powerBlock, powerVal, powerUnit) = CreateDualRunMetric(10, FontWeights.Medium, 8.5, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(powerBlock, 2);

        bottomRow.Children.Add(loadTrack);
        bottomRow.Children.Add(clockBlock);
        bottomRow.Children.Add(powerBlock);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new ComputeSlotView
        {
            BadgeBorder = badgeBorder,
            BadgeText = badgeText,
            LoadValueRun = loadVal,
            LoadUnitRun = loadUnit,
            TempValueRun = tempVal,
            TempUnitRun = tempUnit,
            ClockValueRun = clockVal,
            ClockUnitRun = clockUnit,
            PowerValueRun = powerVal,
            PowerUnitRun = powerUnit,
            LoadTrack = loadTrack,
            LoadFill = loadFill,
            ActiveLoadFontSize = 11.5,
            SleepLabelFontSize = 10,
            ActiveTempFontSize = 11.5,
            ActiveTempWeight = FontWeights.Bold,
            TempIsPrimaryRow = true
        });
    }

    private static (FrameworkElement Panel, ComputeSlotView View) BuildHighContrastComputeSlot()
    {
        var root = new Grid
        {
            Width = HighComputeWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });

        var accentBar = new Border
        {
            Width = 3,
            Height = 26,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(accentBar, 0);

        var rows = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(rows, 1);

        var topRow = new Grid { Height = 17 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

        var badgeText = new TextBlock
        {
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var badgeBorder = new Border
        {
            Height = 15,
            MaxWidth = 48,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(2.5, 0, 2.5, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (loadBlock, loadVal, loadUnit) = CreateDualRunMetric(13, FontWeights.Bold, 9.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(loadBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(loadBlock);

        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(45) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(45) });

        var (tempBlock, tempVal, tempUnit) = CreateDualRunMetric(11, FontWeights.Bold, 8.5, FontWeights.Medium, TextAlignment.Left);
        Grid.SetColumn(tempBlock, 0);

        var (powerBlock, powerVal, powerUnit) = CreateDualRunMetric(11, FontWeights.SemiBold, 8.5, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(powerBlock, 1);

        bottomRow.Children.Add(tempBlock);
        bottomRow.Children.Add(powerBlock);

        rows.Children.Add(topRow);
        rows.Children.Add(bottomRow);

        root.Children.Add(accentBar);
        root.Children.Add(rows);

        return (root, new ComputeSlotView
        {
            BadgeBorder = badgeBorder,
            AccentBar = accentBar,
            BadgeText = badgeText,
            LoadValueRun = loadVal,
            LoadUnitRun = loadUnit,
            TempValueRun = tempVal,
            TempUnitRun = tempUnit,
            PowerValueRun = powerVal,
            PowerUnitRun = powerUnit,
            ActiveLoadFontSize = 13,
            SleepLabelFontSize = 11,
            ActiveTempFontSize = 11,
            ActiveTempWeight = FontWeights.Bold,
            TempIsPrimaryRow = false
        });
    }

    private static (FrameworkElement Panel, ComputeSlotView View) BuildCompactComputeSlot()
    {
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = CompactComputeWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

        var topRow = new Grid { Height = 16 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });

        var badgeText = new TextBlock
        {
            FontFamily = UiFont,
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var badgeBorder = new Border
        {
            Height = 14,
            MaxWidth = 44,
            CornerRadius = new CornerRadius(2.5),
            Padding = new Thickness(2, 0, 2, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (loadBlock, loadVal, loadUnit) = CreateDualRunMetric(11.5, FontWeights.Bold, 8.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(loadBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(loadBlock);

        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });

        var (tempBlock, tempVal, tempUnit) = CreateDualRunMetric(10, FontWeights.SemiBold, 8, FontWeights.Medium, TextAlignment.Left);
        Grid.SetColumn(tempBlock, 0);

        var (powerBlock, powerVal, powerUnit) = CreateDualRunMetric(10, FontWeights.SemiBold, 8, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(powerBlock, 1);

        bottomRow.Children.Add(tempBlock);
        bottomRow.Children.Add(powerBlock);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new ComputeSlotView
        {
            BadgeBorder = badgeBorder,
            BadgeText = badgeText,
            LoadValueRun = loadVal,
            LoadUnitRun = loadUnit,
            TempValueRun = tempVal,
            TempUnitRun = tempUnit,
            PowerValueRun = powerVal,
            PowerUnitRun = powerUnit,
            ActiveLoadFontSize = 11.5,
            SleepLabelFontSize = 9.5,
            ActiveTempFontSize = 10,
            ActiveTempWeight = FontWeights.SemiBold,
            TempIsPrimaryRow = false
        });
    }

    private (FrameworkElement Panel, MemorySlotView View) BuildMemorySlot(TaskbarBarStyle style) =>
        style switch
        {
            TaskbarBarStyle.HighContrast => BuildHighContrastMemorySlot(),
            TaskbarBarStyle.Compact => BuildCompactMemorySlot(),
            _ => BuildStandardMemorySlot()
        };

    private (FrameworkElement Panel, MemorySlotView View) BuildStandardMemorySlot()
    {
        // 与 Compute 槽共享完全一致的 [44 | 36 | 40] 三列网格：
        // 顶行 [RAM 44px | 占用% | 实占G]，底行 [44px 双层进度条 | 提交标签 | 提交G]
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = StdSlotWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

        var topRow = new Grid { Height = 16 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol0Dip) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol1Dip) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol2Dip) });

        var badgeText = new TextBlock
        {
            Text = "RAM",
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badgeBorder = new Border
        {
            Width = StdCol0Dip,
            Height = 15,
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (pctBlock, pctVal, pctUnit) = CreateDualRunMetric(11.5, FontWeights.Bold, 8.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(pctBlock, 1);

        var (usedBlock, usedVal, usedUnit) = CreateDualRunMetric(11.5, FontWeights.Bold, 8.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(usedBlock, 2);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(pctBlock);
        topRow.Children.Add(usedBlock);

        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 2, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol0Dip) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol1Dip) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(StdCol2Dip) });

        var commitFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var physFill = new Border
        {
            Height = 4,
            Width = 0,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var barHost = new Grid();
        barHost.Children.Add(commitFill);
        barHost.Children.Add(physFill);

        var trackBorder = new Border
        {
            Width = StdBarWidthDip,
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = _palette.TrackBackground,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true,
            Child = barHost
        };
        Grid.SetColumn(trackBorder, 0);

        var commitLabelBlock = new TextBlock
        {
            Text = "提交",
            FontFamily = UiFont,
            FontSize = 9.5,
            FontWeight = FontWeights.Normal,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(commitLabelBlock, 1);

        var (commitBlock, commitVal, commitUnit) = CreateDualRunMetric(10, FontWeights.Medium, 8.5, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(commitBlock, 2);

        bottomRow.Children.Add(trackBorder);
        bottomRow.Children.Add(commitLabelBlock);
        bottomRow.Children.Add(commitBlock);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new MemorySlotView
        {
            BadgeBorder = badgeBorder,
            BadgeText = badgeText,
            PctValueRun = pctVal,
            PctUnitRun = pctUnit,
            UsedValueRun = usedVal,
            UsedUnitRun = usedUnit,
            CommitLabelBlock = commitLabelBlock,
            CommitValueRun = commitVal,
            CommitUnitRun = commitUnit,
            TrackBorder = trackBorder,
            CommitFill = commitFill,
            PhysicalFill = physFill
        });
    }

    private static (FrameworkElement Panel, MemorySlotView View) BuildHighContrastMemorySlot()
    {
        var root = new Grid
        {
            Width = HighMemoryWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });

        var accentBar = new Border
        {
            Width = 3,
            Height = 26,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(accentBar, 0);

        var rows = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(rows, 1);

        var topRow = new Grid { Height = 17 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });

        var badgeText = new TextBlock
        {
            Text = "RAM",
            FontFamily = UiFont,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badgeBorder = new Border
        {
            Height = 15,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (pctBlock, pctVal, pctUnit) = CreateDualRunMetric(13, FontWeights.Bold, 9.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(pctBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(pctBlock);

        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });

        var (usedBlock, usedVal, usedUnit) = CreateDualRunMetric(11, FontWeights.Bold, 8.5, FontWeights.Normal, TextAlignment.Left);
        Grid.SetColumn(usedBlock, 0);

        var (commitBlock, commitPrefix, commitVal, commitUnit) = CreateCommitMetric("交 ", 10, FontWeights.SemiBold, 8.5, TextAlignment.Right);
        Grid.SetColumn(commitBlock, 1);

        bottomRow.Children.Add(usedBlock);
        bottomRow.Children.Add(commitBlock);

        rows.Children.Add(topRow);
        rows.Children.Add(bottomRow);

        root.Children.Add(accentBar);
        root.Children.Add(rows);

        return (root, new MemorySlotView
        {
            BadgeBorder = badgeBorder,
            AccentBar = accentBar,
            BadgeText = badgeText,
            PctValueRun = pctVal,
            PctUnitRun = pctUnit,
            UsedValueRun = usedVal,
            UsedUnitRun = usedUnit,
            CommitPrefixRun = commitPrefix,
            CommitValueRun = commitVal,
            CommitUnitRun = commitUnit
        });
    }

    private static (FrameworkElement Panel, MemorySlotView View) BuildCompactMemorySlot()
    {
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = CompactMemoryWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

        var topRow = new Grid { Height = 16 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

        var badgeText = new TextBlock
        {
            Text = "RAM",
            FontFamily = UiFont,
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badgeBorder = new Border
        {
            Height = 14,
            CornerRadius = new CornerRadius(2.5),
            Padding = new Thickness(3, 0, 3, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (pctBlock, pctVal, pctUnit) = CreateDualRunMetric(11.5, FontWeights.Bold, 8.5, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(pctBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(pctBlock);

        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

        var (usedBlock, usedVal, usedUnit) = CreateDualRunMetric(10, FontWeights.SemiBold, 8, FontWeights.Normal, TextAlignment.Left);
        Grid.SetColumn(usedBlock, 0);

        var (commitBlock, commitPrefix, commitVal, commitUnit) = CreateCommitMetric("交", 9.5, FontWeights.Medium, 8, TextAlignment.Right);
        Grid.SetColumn(commitBlock, 1);

        bottomRow.Children.Add(usedBlock);
        bottomRow.Children.Add(commitBlock);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new MemorySlotView
        {
            BadgeBorder = badgeBorder,
            BadgeText = badgeText,
            PctValueRun = pctVal,
            PctUnitRun = pctUnit,
            UsedValueRun = usedVal,
            UsedUnitRun = usedUnit,
            CommitPrefixRun = commitPrefix,
            CommitValueRun = commitVal,
            CommitUnitRun = commitUnit
        });
    }

    private static (FrameworkElement Panel, NetworkSlotView View) BuildNetworkSlot(TaskbarBarStyle style)
    {
        // 收紧三列 [箭头 | 数值右对齐 | 单位左对齐]：消除低速时箭头与数字之间的空洞，并保证上下行单位基线垂直齐平
        (double width, double arrowCol, double valueCol, double unitCol, double arrowFont, double valueFont, double unitFont, double unitGapLeft) =
            style switch
            {
                TaskbarBarStyle.HighContrast => (HighNetworkWidthDip, 12.0, 29.0, 21.0, 11.0, 12.0, 9.0, 2.0),
                TaskbarBarStyle.Compact => (CompactNetworkWidthDip, 9.5, 23.0, 17.5, 9.5, 10.5, 8.0, 1.5),
                _ => (StdNetworkWidthDip, 10.0, 26.0, 19.0, 10.0, 11.0, 8.5, 2.0)
            };
        FontWeight valueWeight = style == TaskbarBarStyle.Standard ? FontWeights.SemiBold : FontWeights.Bold;

        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = width,
            VerticalAlignment = VerticalAlignment.Center
        };

        (Grid Row, TextBlock Arrow, TextBlock ValueText, TextBlock UnitText) BuildRow(string arrowGlyph, double rowHeight, double topMargin)
        {
            var row = new Grid { Height = rowHeight, Margin = new Thickness(0, topMargin, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(arrowCol) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(valueCol) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(unitCol) });

            var arrow = new TextBlock
            {
                Text = arrowGlyph,
                FontFamily = UiFont,
                FontSize = arrowFont,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(arrow, 0);

            var valueText = new TextBlock
            {
                FontFamily = UiFont,
                FontSize = valueFont,
                FontWeight = valueWeight,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(valueText, FontNumeralAlignment.Tabular);
            Grid.SetColumn(valueText, 1);

            // 独立列的小字号单位加 1.5 DIP 顶部微调，与左侧大字号数值底部基线齐平
            var unitText = new TextBlock
            {
                FontFamily = UiFont,
                FontSize = unitFont,
                FontWeight = FontWeights.Normal,
                TextAlignment = TextAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(unitGapLeft, 1.5, 0, 0)
            };
            Grid.SetColumn(unitText, 2);

            row.Children.Add(arrow);
            row.Children.Add(valueText);
            row.Children.Add(unitText);
            return (row, arrow, valueText, unitText);
        }

        var (downRow, downArrow, downVal, downUnit) = BuildRow("↓", rowHeight: 16, topMargin: 0);
        var (upRow, upArrow, upVal, upUnit) = BuildRow("↑", rowHeight: 14, topMargin: 2);

        slot.Children.Add(downRow);
        slot.Children.Add(upRow);

        return (slot, new NetworkSlotView
        {
            DownArrow = downArrow,
            DownValueText = downVal,
            DownUnitText = downUnit,
            UpArrow = upArrow,
            UpValueText = upVal,
            UpUnitText = upUnit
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

    private static (TextBlock Block, Run PrefixRun, Run ValueRun, Run UnitRun) CreateCommitMetric(
        string prefix,
        double valueSize,
        FontWeight valueWeight,
        double auxSize,
        TextAlignment alignment = TextAlignment.Left)
    {
        var prefixRun = new Run { Text = prefix, FontSize = auxSize, FontWeight = FontWeights.Normal };
        var valueRun = new Run { FontSize = valueSize, FontWeight = valueWeight };
        var unitRun = new Run { Text = "G", FontSize = auxSize, FontWeight = FontWeights.Normal };
        var block = new TextBlock
        {
            FontFamily = UiFont,
            TextAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        block.Inlines.Add(prefixRun);
        block.Inlines.Add(valueRun);
        block.Inlines.Add(unitRun);
        return (block, prefixRun, valueRun, unitRun);
    }

    private void SetRun(Run run, string text, Brush foreground)
    {
        if (!string.Equals(run.Text, text, StringComparison.Ordinal))
        {
            run.Text = text;
            _isDirty = true;
        }
        if (!ReferenceEquals(run.Foreground, foreground))
        {
            run.Foreground = foreground;
            _isDirty = true;
        }
    }

    private void SetRunForeground(Run run, Brush foreground)
    {
        if (!ReferenceEquals(run.Foreground, foreground))
        {
            run.Foreground = foreground;
            _isDirty = true;
        }
    }

    private void SetTextBlock(TextBlock block, string text, Brush foreground)
    {
        if (!string.Equals(block.Text, text, StringComparison.Ordinal))
        {
            block.Text = text;
            _isDirty = true;
        }
        if (!ReferenceEquals(block.Foreground, foreground))
        {
            block.Foreground = foreground;
            _isDirty = true;
        }
    }

    private void SetTextBlockForeground(TextBlock block, Brush foreground)
    {
        if (!ReferenceEquals(block.Foreground, foreground))
        {
            block.Foreground = foreground;
            _isDirty = true;
        }
    }

    private void SetBorderBackground(Border? border, Brush background)
    {
        if (border is not null && !ReferenceEquals(border.Background, background))
        {
            border.Background = background;
            _isDirty = true;
        }
    }

    private void SetBar(Border border, double width, Brush background)
    {
        if (Math.Abs(border.Width - width) > 0.1)
        {
            border.Width = width;
            _isDirty = true;
        }
        if (!ReferenceEquals(border.Background, background))
        {
            border.Background = background;
            _isDirty = true;
        }
    }

    private void UpdateComputeSlot(ComputeSlotView view, DeviceMetrics m)
    {
        var accent = _palette.GetAccent(HardwareFormatter.GetAccentKind(m), m.IsSleeping);
        SetBorderBackground(view.BadgeBorder, accent.TagBg);
        SetTextBlock(view.BadgeText, m.ShortName, accent.TagFg);
        SetBorderBackground(view.LoadTrack, _palette.TrackBackground);

        if (m.IsSleeping)
        {
            SetBorderBackground(view.AccentBar, accent.BarFill);
            if (Math.Abs(view.LoadValueRun.FontSize - view.SleepLabelFontSize) > 0.1)
            {
                view.LoadValueRun.FontSize = view.SleepLabelFontSize;
                _isDirty = true;
            }
            if (view.LoadValueRun.FontWeight != FontWeights.Medium)
            {
                view.LoadValueRun.FontWeight = FontWeights.Medium;
                _isDirty = true;
            }
            SetRun(view.LoadValueRun, "休眠", _palette.MutedText);
            SetRun(view.LoadUnitRun, string.Empty, _palette.UnitText);

            SetRun(view.TempValueRun, "--", _palette.MutedText);
            SetRun(view.TempUnitRun, "°C", _palette.UnitText);

            SetRun(view.PowerValueRun, "0", _palette.MutedText);
            SetRun(view.PowerUnitRun, "W", _palette.UnitText);

            if (view.ClockValueRun is not null && view.ClockUnitRun is not null)
            {
                SetRun(view.ClockValueRun, "--", _palette.MutedText);
                SetRun(view.ClockUnitRun, "G", _palette.UnitText);
            }

            if (view.LoadFill is not null)
            {
                SetBar(view.LoadFill, 0, accent.BarFill);
            }
            return;
        }

        var alert = HardwareFormatter.GetTemperatureAlertLevel(m.TemperatureC, _config.HighTempThresholdC);
        Brush statusAccent = alert switch
        {
            TemperatureAlertLevel.Danger => _palette.DangerText,
            TemperatureAlertLevel.Warning => _palette.WarnText,
            _ => accent.BarFill
        };

        SetBorderBackground(view.AccentBar, statusAccent);

        if (Math.Abs(view.LoadValueRun.FontSize - view.ActiveLoadFontSize) > 0.1)
        {
            view.LoadValueRun.FontSize = view.ActiveLoadFontSize;
            _isDirty = true;
        }
        if (view.LoadValueRun.FontWeight != FontWeights.Bold)
        {
            view.LoadValueRun.FontWeight = FontWeights.Bold;
            _isDirty = true;
        }
        SetRun(view.LoadValueRun, HardwareFormatter.FormatLoadValue(m.LoadPercent), m.LoadPercent.HasValue ? accent.PrimaryValueText : _palette.MutedText);
        SetRun(view.LoadUnitRun, "%", _palette.UnitText);

        if (Math.Abs(view.TempValueRun.FontSize - view.ActiveTempFontSize) > 0.1)
        {
            view.TempValueRun.FontSize = view.ActiveTempFontSize;
            _isDirty = true;
        }
        if (view.TempValueRun.FontWeight != view.ActiveTempWeight)
        {
            view.TempValueRun.FontWeight = view.ActiveTempWeight;
            _isDirty = true;
        }
        Brush normalTempBrush = view.TempIsPrimaryRow ? _palette.PrimaryText : _palette.SecondaryText;
        Brush tempBrush = m.TemperatureC.HasValue
            ? alert switch
            {
                TemperatureAlertLevel.Danger => _palette.DangerText,
                TemperatureAlertLevel.Warning => _palette.WarnText,
                _ => normalTempBrush
            }
            : _palette.MutedText;
        SetRun(view.TempValueRun, HardwareFormatter.FormatTemperatureValue(m.TemperatureC), tempBrush);
        SetRun(view.TempUnitRun, "°C", _palette.UnitText);

        SetRun(view.PowerValueRun, HardwareFormatter.FormatPowerValue(m.PowerW), m.PowerW.HasValue ? _palette.SecondaryText : _palette.MutedText);
        SetRun(view.PowerUnitRun, "W", _palette.UnitText);

        if (view.ClockValueRun is not null && view.ClockUnitRun is not null)
        {
            SetRun(view.ClockValueRun, HardwareFormatter.FormatClockValue(m.ClockMHz), m.ClockMHz is > 10f ? _palette.SecondaryText : _palette.MutedText);
            SetRun(view.ClockUnitRun, "G", _palette.UnitText);
        }

        if (view.LoadFill is not null)
        {
            float clampedLoad = m.LoadPercent.HasValue ? Math.Clamp(m.LoadPercent.Value, 0f, 100f) : 0f;
            double fillW = clampedLoad > 0.5f
                ? Math.Max(3.0, Math.Round(StdBarWidthDip * (clampedLoad / 100.0)))
                : 0;
            SetBar(view.LoadFill, fillW, statusAccent);
        }
    }

    private void UpdateMemorySlot(MemorySlotView view, MemoryMetrics mem)
    {
        var accent = _palette.MemoryAccent;
        SetBorderBackground(view.BadgeBorder, accent.TagBg);
        SetTextBlockForeground(view.BadgeText, accent.TagFg);
        SetBorderBackground(view.TrackBorder, _palette.TrackBackground);

        float physPct = Math.Clamp(mem.PhysicalUsedPercent, 0f, 100f);
        float commitPct = Math.Clamp(mem.CommitPercent, 0f, 100f);
        var pressure = HardwareFormatter.GetMemoryPressureLevel(physPct, commitPct);

        Brush activeFill = pressure switch
        {
            MemoryPressureLevel.Danger => _palette.DangerText,
            MemoryPressureLevel.Warning => _palette.WarnText,
            _ => accent.BarFill
        };
        SetBorderBackground(view.AccentBar, activeFill);

        Brush pctBrush = pressure switch
        {
            MemoryPressureLevel.Danger => _palette.DangerText,
            MemoryPressureLevel.Warning => _palette.WarnText,
            _ => accent.PrimaryValueText
        };
        Brush usedBrush = pressure switch
        {
            MemoryPressureLevel.Danger => _palette.DangerText,
            MemoryPressureLevel.Warning => _palette.WarnText,
            _ => _palette.PrimaryText
        };
        SetRun(view.PctValueRun, HardwareFormatter.FormatLoadValue(physPct), pctBrush);
        SetRun(view.PctUnitRun, "%", _palette.UnitText);

        SetRun(view.UsedValueRun, HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalUsedBytes), usedBrush);
        SetRun(view.UsedUnitRun, "G", _palette.UnitText);

        if (view.CommitLabelBlock is not null)
        {
            SetTextBlockForeground(view.CommitLabelBlock, _palette.UnitText);
        }
        if (view.CommitPrefixRun is not null)
        {
            SetRunForeground(view.CommitPrefixRun, _palette.UnitText);
        }

        Brush commitBrush = commitPct >= 95f ? _palette.DangerText
            : commitPct >= 90f ? _palette.WarnText
            : _palette.SecondaryText;
        SetRun(view.CommitValueRun, HardwareFormatter.FormatGigabytesCompactValue(mem.CommitTotalBytes), commitBrush);
        SetRun(view.CommitUnitRun, "G", _palette.UnitText);

        if (view.CommitFill is not null && view.PhysicalFill is not null)
        {
            Brush commitBarBrush = commitPct >= 95f ? _palette.DangerText
                : commitPct >= 90f ? _palette.WarnText
                : accent.BarSubtleFill;
            double commitW = commitPct > 0.5f ? Math.Max(3.0, Math.Round(StdBarWidthDip * (commitPct / 100.0))) : 0;
            SetBar(view.CommitFill, commitW, commitBarBrush);

            double physW = physPct > 0.5f ? Math.Max(3.0, Math.Round(StdBarWidthDip * (physPct / 100.0))) : 0;
            SetBar(view.PhysicalFill, physW, activeFill);
        }
    }

    private void UpdateNetworkSlot(NetworkSlotView view, NetworkMetrics net)
    {
        var (downVal, downUnit) = HardwareFormatter.FormatNetworkSpeedParts(net.DownloadBytesPerSec);
        var (upVal, upUnit) = HardwareFormatter.FormatNetworkSpeedParts(net.UploadBytesPerSec);

        bool downActive = net.DownloadBytesPerSec >= 1024;
        bool upActive = net.UploadBytesPerSec >= 1024;

        SetTextBlockForeground(view.DownArrow, downActive ? _palette.NetDownAccent : _palette.MutedText);
        Brush downValBrush = downActive
            ? (_palette.ColoredNetNumbers ? _palette.NetDownAccent : _palette.PrimaryText)
            : _palette.MutedText;
        SetTextBlock(view.DownValueText, downVal, downValBrush);
        SetTextBlock(view.DownUnitText, downUnit, _palette.UnitText);

        SetTextBlockForeground(view.UpArrow, upActive ? _palette.NetUpAccent : _palette.MutedText);
        Brush upValBrush = upActive
            ? (_palette.ColoredNetNumbers ? _palette.NetUpAccent : _palette.PrimaryText)
            : _palette.MutedText;
        SetTextBlock(view.UpValueText, upVal, upValBrush);
        SetTextBlock(view.UpUnitText, upUnit, _palette.UnitText);
    }
}
