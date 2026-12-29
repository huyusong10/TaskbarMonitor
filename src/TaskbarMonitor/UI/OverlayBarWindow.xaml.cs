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

    // 样式 1（Standard 标准仪表槽）：计算 118、内存 122、网速 68 DIP
    private const double StdComputeWidthDip = 118.0;
    private const double StdComputeBarDip = 49.0;
    private const double StdMemoryWidthDip = 122.0;
    private const double StdMemoryBarDip = 56.0;
    private const double StdNetworkWidthDip = 68.0;

    // 样式 2（HighContrast 醒目大字）：去进度条，空间全给 13/12/11 粗体大字
    private const double HighComputeWidthDip = 98.0;
    private const double HighMemoryWidthDip = 106.0;
    private const double HighNetworkWidthDip = 74.0;

    // 样式 3（Compact 极简窄栏）：总宽压缩近半，适配系统托盘左侧与高缩放笔记本（72 DIP 保证 UHD770 徽标完整不截断）
    private const double CompactComputeWidthDip = 72.0;
    private const double CompactMemoryWidthDip = 68.0;
    private const double CompactNetworkWidthDip = 62.0;

    private readonly AppConfig _config;
    private readonly Action<System.Drawing.Point> _showContextMenu;
    private readonly Action _onTaskbarRecreated;
    private readonly Action _onToggleDetailPopover;
    private readonly Func<IntPtr> _getPopoverHwnd;

    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private uint _taskbarCreatedMsgId;
    private TaskbarTracker.MonitorTaskbarInfo? _currentTaskbar;
    private bool? _lastLightTheme;
    private TaskbarColorTheme? _lastColorTheme;
    private int _lastAppliedXPx = int.MinValue;
    private int _lastAppliedYPx = int.MinValue;
    private bool _zOrderGuardPaused;
    private int _zOrderBurstRemaining;
    private bool _isDraggingUnlocked;
    private bool _hasDraggedUnlocked;
    private System.Drawing.Point _dragStartCursorPx;
    private double _dragStartOffsetDip;

    private readonly DispatcherTimer _zOrderBurstTimer;
    private readonly DispatcherTimer _zOrderWatchdogTimer;
    private HardwareSnapshot? _latestSnapshot;

    private readonly Dictionary<string, ComputeSlotView> _computeViews = new(StringComparer.OrdinalIgnoreCase);
    private MemorySlotView? _memoryView;
    private NetworkSlotView? _networkView;
    private readonly List<Rectangle> _separators = [];
    private string _lastLayoutSignature = string.Empty;

    private static readonly FontFamily UiFont = new("Segoe UI Variable Small, Segoe UI, Microsoft YaHei UI");
    private ThemePalette _palette = ThemePalette.SolidBadgeLight;

    private readonly record struct AccentPair(
        Brush TagBg,
        Brush TagFg,
        Brush BarFill,
        Brush BarSubtleFill,
        Brush PrimaryValueText);

    private readonly record struct ThemePalette(
        Brush DockBackground,
        Brush DockBorderBrush,
        Brush? TopAccentBrush,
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
        bool ColoredNetNumbers,
        AccentPair CpuAccent,
        AccentPair MemoryAccent,
        AccentPair IntelGpuAccent,
        AccentPair DiscreteGpuAccent,
        AccentPair SleepAccent)
    {
        // 主题 2（默认）：实心彩标高对比（浅色洁净白底 + 实心高饱和标签配纯白字，高锐度且不与任务栏融色）
        public static readonly ThemePalette SolidBadgeLight = new(
            DockBackground: CreateVerticalGradient(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF4, 0xF7, 0xFC),
            DockBorderBrush: CreateBrush(0x2E, 0x0F, 0x17, 0x2A),
            TopAccentBrush: null,
            PrimaryText: CreateBrush(0xFF, 0x00, 0x00, 0x00),
            SecondaryText: CreateBrush(0xFF, 0x1E, 0x29, 0x3B),
            UnitText: CreateBrush(0xFF, 0x47, 0x55, 0x69),
            MutedText: CreateBrush(0xFF, 0x64, 0x74, 0x8B),
            SeparatorBrush: CreateBrush(0x1F, 0x0F, 0x17, 0x2A),
            TrackBackground: CreateBrush(0x1F, 0x0F, 0x17, 0x2A),
            WarnText: CreateBrush(0xFF, 0xD9, 0x53, 0x00),
            DangerText: CreateBrush(0xFF, 0xDC, 0x26, 0x26),
            NetDownAccent: CreateBrush(0xFF, 0x15, 0x80, 0x3D),
            NetUpAccent: CreateBrush(0xFF, 0xC2, 0x41, 0x0C),
            ColoredNetNumbers: false,
            CpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x1D, 0x4E, 0xD8),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x1D, 0x4E, 0xD8),
                CreateBrush(0x52, 0x1D, 0x4E, 0xD8),
                CreateBrush(0xFF, 0x00, 0x00, 0x00)),
            MemoryAccent: new AccentPair(
                CreateBrush(0xFF, 0x6D, 0x28, 0xD9),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x6D, 0x28, 0xD9),
                CreateBrush(0x52, 0x6D, 0x28, 0xD9),
                CreateBrush(0xFF, 0x00, 0x00, 0x00)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x03, 0x69, 0xA1),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x02, 0x84, 0xC7),
                CreateBrush(0x52, 0x02, 0x84, 0xC7),
                CreateBrush(0xFF, 0x00, 0x00, 0x00)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x15, 0x80, 0x3D),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x16, 0xA3, 0x4A),
                CreateBrush(0x52, 0x16, 0xA3, 0x4A),
                CreateBrush(0xFF, 0x00, 0x00, 0x00)),
            SleepAccent: new AccentPair(
                CreateBrush(0xFF, 0xCB, 0xD5, 0xE1),
                CreateBrush(0xFF, 0x47, 0x55, 0x69),
                CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0xFF, 0x64, 0x74, 0x8B)));

        public static readonly ThemePalette SolidBadgeDark = new(
            DockBackground: CreateVerticalGradient(0xFF, 0x25, 0x2C, 0x38, 0xFF, 0x1C, 0x22, 0x2C),
            DockBorderBrush: CreateBrush(0x2E, 0xFF, 0xFF, 0xFF),
            TopAccentBrush: null,
            PrimaryText: CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
            SecondaryText: CreateBrush(0xFF, 0xE2, 0xE8, 0xF0),
            UnitText: CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
            MutedText: CreateBrush(0xFF, 0x7C, 0x8B, 0xA1),
            SeparatorBrush: CreateBrush(0x21, 0xFF, 0xFF, 0xFF),
            TrackBackground: CreateBrush(0x26, 0xFF, 0xFF, 0xFF),
            WarnText: CreateBrush(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: CreateBrush(0xFF, 0xFF, 0x6B, 0x6B),
            NetDownAccent: CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
            NetUpAccent: CreateBrush(0xFF, 0xFB, 0x92, 0x3C),
            ColoredNetNumbers: false,
            CpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x25, 0x63, 0xEB),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x60, 0xA5, 0xFA),
                CreateBrush(0x55, 0x60, 0xA5, 0xFA),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            MemoryAccent: new AccentPair(
                CreateBrush(0xFF, 0x7C, 0x3A, 0xED),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0xA7, 0x8B, 0xFA),
                CreateBrush(0x59, 0xA7, 0x8B, 0xFA),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x02, 0x84, 0xC7),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8),
                CreateBrush(0x55, 0x38, 0xBD, 0xF8),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x16, 0xA3, 0x4A),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
                CreateBrush(0x55, 0x4A, 0xDE, 0x80),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            SleepAccent: new AccentPair(
                CreateBrush(0xFF, 0x33, 0x41, 0x55),
                CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
                CreateBrush(0xFF, 0x64, 0x74, 0x8B),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0xFF, 0x7C, 0x8B, 0xA1)));

        // 主题 1：深色墨曜反差舱（浅深任务栏均采用深邃石墨黑蓝底 + 实心彩标 + 纯白大字）
        public static readonly ThemePalette ObsidianOnLight = CreateObsidian(CreateBrush(0x73, 0x0F, 0x17, 0x2A));
        public static readonly ThemePalette ObsidianOnDark = CreateObsidian(CreateBrush(0x3D, 0x94, 0xA3, 0xB8));

        // 主题 3：数据全彩语义流（核心数字本体携带高饱和硬件语义色，网速上下行同步着色）
        public static readonly ThemePalette SemanticLight = new(
            DockBackground: CreateVerticalGradient(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF6, 0xF8, 0xFC),
            DockBorderBrush: CreateBrush(0x29, 0x0F, 0x17, 0x2A),
            TopAccentBrush: null,
            PrimaryText: CreateBrush(0xFF, 0x0F, 0x17, 0x2A),
            SecondaryText: CreateBrush(0xFF, 0x33, 0x41, 0x55),
            UnitText: CreateBrush(0xFF, 0x64, 0x74, 0x8B),
            MutedText: CreateBrush(0xFF, 0x64, 0x74, 0x8B),
            SeparatorBrush: CreateBrush(0x1F, 0x0F, 0x17, 0x2A),
            TrackBackground: CreateBrush(0x1C, 0x0F, 0x17, 0x2A),
            WarnText: CreateBrush(0xFF, 0xD9, 0x53, 0x00),
            DangerText: CreateBrush(0xFF, 0xDC, 0x26, 0x26),
            NetDownAccent: CreateBrush(0xFF, 0x0F, 0x76, 0x6E),
            NetUpAccent: CreateBrush(0xFF, 0xC2, 0x41, 0x0C),
            ColoredNetNumbers: true,
            CpuAccent: new AccentPair(
                CreateBrush(0x1F, 0x1D, 0x4E, 0xD8),
                CreateBrush(0xFF, 0x1D, 0x4E, 0xD8),
                CreateBrush(0xFF, 0x1D, 0x4E, 0xD8),
                CreateBrush(0x4D, 0x1D, 0x4E, 0xD8),
                CreateBrush(0xFF, 0x1E, 0x40, 0xAF)),
            MemoryAccent: new AccentPair(
                CreateBrush(0x1F, 0x6D, 0x28, 0xD9),
                CreateBrush(0xFF, 0x6D, 0x28, 0xD9),
                CreateBrush(0xFF, 0x6D, 0x28, 0xD9),
                CreateBrush(0x4D, 0x6D, 0x28, 0xD9),
                CreateBrush(0xFF, 0x5B, 0x21, 0xB6)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0x1F, 0x03, 0x69, 0xA1),
                CreateBrush(0xFF, 0x03, 0x69, 0xA1),
                CreateBrush(0xFF, 0x02, 0x84, 0xC7),
                CreateBrush(0x4D, 0x02, 0x84, 0xC7),
                CreateBrush(0xFF, 0x07, 0x59, 0x85)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0x1F, 0x15, 0x80, 0x3D),
                CreateBrush(0xFF, 0x15, 0x80, 0x3D),
                CreateBrush(0xFF, 0x16, 0xA3, 0x4A),
                CreateBrush(0x4D, 0x16, 0xA3, 0x4A),
                CreateBrush(0xFF, 0x16, 0x65, 0x34)),
            SleepAccent: new AccentPair(
                CreateBrush(0x14, 0x0F, 0x17, 0x2A),
                CreateBrush(0xFF, 0x64, 0x74, 0x8B),
                CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0xFF, 0x64, 0x74, 0x8B)));

        public static readonly ThemePalette SemanticDark = new(
            DockBackground: CreateVerticalGradient(0xFF, 0x1E, 0x24, 0x2E, 0xFF, 0x17, 0x1C, 0x24),
            DockBorderBrush: CreateBrush(0x29, 0xFF, 0xFF, 0xFF),
            TopAccentBrush: null,
            PrimaryText: CreateBrush(0xFF, 0xF8, 0xFA, 0xFC),
            SecondaryText: CreateBrush(0xFF, 0xCB, 0xD5, 0xE1),
            UnitText: CreateBrush(0xFF, 0x8F, 0xA3, 0xBD),
            MutedText: CreateBrush(0xFF, 0x78, 0x8B, 0xA3),
            SeparatorBrush: CreateBrush(0x21, 0xFF, 0xFF, 0xFF),
            TrackBackground: CreateBrush(0x24, 0xFF, 0xFF, 0xFF),
            WarnText: CreateBrush(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: CreateBrush(0xFF, 0xFF, 0x5C, 0x6C),
            NetDownAccent: CreateBrush(0xFF, 0x34, 0xD3, 0x99),
            NetUpAccent: CreateBrush(0xFF, 0xFB, 0x92, 0x3C),
            ColoredNetNumbers: true,
            CpuAccent: new AccentPair(
                CreateBrush(0x38, 0x3B, 0x82, 0xF6),
                CreateBrush(0xFF, 0x93, 0xC5, 0xFD),
                CreateBrush(0xFF, 0x60, 0xA5, 0xFA),
                CreateBrush(0x55, 0x60, 0xA5, 0xFA),
                CreateBrush(0xFF, 0x60, 0xA5, 0xFA)),
            MemoryAccent: new AccentPair(
                CreateBrush(0x38, 0x8B, 0x5C, 0xF6),
                CreateBrush(0xFF, 0xDD, 0xD6, 0xFE),
                CreateBrush(0xFF, 0xC0, 0x84, 0xFC),
                CreateBrush(0x57, 0xC0, 0x84, 0xFC),
                CreateBrush(0xFF, 0xC4, 0xB5, 0xFD)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0x38, 0x0E, 0xA5, 0xE9),
                CreateBrush(0xFF, 0x7D, 0xD3, 0xFC),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8),
                CreateBrush(0x55, 0x38, 0xBD, 0xF8),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0x38, 0x22, 0xC5, 0x5E),
                CreateBrush(0xFF, 0x86, 0xEF, 0xAC),
                CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
                CreateBrush(0x55, 0x4A, 0xDE, 0x80),
                CreateBrush(0xFF, 0x4A, 0xDE, 0x80)),
            SleepAccent: new AccentPair(
                CreateBrush(0x1A, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
                CreateBrush(0xFF, 0x64, 0x74, 0x8B),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0xFF, 0x78, 0x8B, 0xA3)));

        // 主题 4：冷青赛博 HUD（深炭蓝底 + 顶部青绿渐变光条 + 统一冷青高对比数字）
        public static readonly ThemePalette CyberCyan = new(
            DockBackground: CreateVerticalGradient(0xFF, 0x0E, 0x17, 0x22, 0xFF, 0x09, 0x10, 0x18),
            DockBorderBrush: CreateBrush(0x6B, 0x2D, 0xD4, 0xBF),
            TopAccentBrush: CreateHorizontalTripleGradient(
                Color.FromRgb(0x06, 0xB6, 0xD4),
                Color.FromRgb(0x2D, 0xD4, 0xBF),
                Color.FromRgb(0x34, 0xD3, 0x99)),
            PrimaryText: CreateBrush(0xFF, 0xE6, 0xFF, 0xFA),
            SecondaryText: CreateBrush(0xFF, 0x99, 0xF6, 0xE4),
            UnitText: CreateBrush(0xFF, 0x5E, 0xEA, 0xD4),
            MutedText: CreateBrush(0xFF, 0x64, 0x74, 0x8B),
            SeparatorBrush: CreateBrush(0x33, 0x2D, 0xD4, 0xBF),
            TrackBackground: CreateBrush(0x29, 0x2D, 0xD4, 0xBF),
            WarnText: CreateBrush(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: CreateBrush(0xFF, 0xFF, 0x5C, 0x6C),
            NetDownAccent: CreateBrush(0xFF, 0x2D, 0xD4, 0xBF),
            NetUpAccent: CreateBrush(0xFF, 0xFB, 0x92, 0x3C),
            ColoredNetNumbers: false,
            CpuAccent: new AccentPair(
                CreateBrush(0x38, 0x06, 0xB6, 0xD4),
                CreateBrush(0xFF, 0x67, 0xE8, 0xF9),
                CreateBrush(0xFF, 0x22, 0xD3, 0xEE),
                CreateBrush(0x55, 0x22, 0xD3, 0xEE),
                CreateBrush(0xFF, 0xF0, 0xFD, 0xFA)),
            MemoryAccent: new AccentPair(
                CreateBrush(0x38, 0x2D, 0xD4, 0xBF),
                CreateBrush(0xFF, 0x5E, 0xEA, 0xD4),
                CreateBrush(0xFF, 0x2D, 0xD4, 0xBF),
                CreateBrush(0x59, 0x2D, 0xD4, 0xBF),
                CreateBrush(0xFF, 0xF0, 0xFD, 0xFA)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0x33, 0x38, 0xBD, 0xF8),
                CreateBrush(0xFF, 0x7D, 0xD3, 0xFC),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8),
                CreateBrush(0x55, 0x38, 0xBD, 0xF8),
                CreateBrush(0xFF, 0xF0, 0xFD, 0xFA)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0x38, 0x34, 0xD3, 0x99),
                CreateBrush(0xFF, 0x6E, 0xE7, 0xB7),
                CreateBrush(0xFF, 0x34, 0xD3, 0x99),
                CreateBrush(0x55, 0x34, 0xD3, 0x99),
                CreateBrush(0xFF, 0xF0, 0xFD, 0xFA)),
            SleepAccent: new AccentPair(
                CreateBrush(0x24, 0x94, 0xA3, 0xB8),
                CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
                CreateBrush(0xFF, 0x47, 0x55, 0x69),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0xFF, 0x64, 0x74, 0x8B)));

        public static ThemePalette Resolve(TaskbarColorTheme theme, bool isSystemLight) =>
            theme switch
            {
                TaskbarColorTheme.Obsidian => isSystemLight ? ObsidianOnLight : ObsidianOnDark,
                TaskbarColorTheme.SemanticColor => isSystemLight ? SemanticLight : SemanticDark,
                TaskbarColorTheme.CyberCyan => CyberCyan,
                _ => isSystemLight ? SolidBadgeLight : SolidBadgeDark
            };

        private static ThemePalette CreateObsidian(Brush borderBrush) => new(
            DockBackground: CreateVerticalGradient(0xFF, 0x1B, 0x22, 0x2D, 0xFF, 0x12, 0x17, 0x20),
            DockBorderBrush: borderBrush,
            TopAccentBrush: null,
            PrimaryText: CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
            SecondaryText: CreateBrush(0xFF, 0xCB, 0xD5, 0xE1),
            UnitText: CreateBrush(0xFF, 0x8F, 0xA3, 0xBD),
            MutedText: CreateBrush(0xFF, 0x78, 0x8B, 0xA3),
            SeparatorBrush: CreateBrush(0x24, 0xFF, 0xFF, 0xFF),
            TrackBackground: CreateBrush(0x24, 0xFF, 0xFF, 0xFF),
            WarnText: CreateBrush(0xFF, 0xFB, 0xBF, 0x24),
            DangerText: CreateBrush(0xFF, 0xFF, 0x5C, 0x6C),
            NetDownAccent: CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
            NetUpAccent: CreateBrush(0xFF, 0xFB, 0x92, 0x3C),
            ColoredNetNumbers: false,
            CpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x25, 0x63, 0xEB),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x60, 0xA5, 0xFA),
                CreateBrush(0x55, 0x60, 0xA5, 0xFA),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            MemoryAccent: new AccentPair(
                CreateBrush(0xFF, 0x7C, 0x3A, 0xED),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0xC0, 0x84, 0xFC),
                CreateBrush(0x59, 0xC0, 0x84, 0xFC),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            IntelGpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x02, 0x84, 0xC7),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x38, 0xBD, 0xF8),
                CreateBrush(0x55, 0x38, 0xBD, 0xF8),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            DiscreteGpuAccent: new AccentPair(
                CreateBrush(0xFF, 0x16, 0xA3, 0x4A),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x4A, 0xDE, 0x80),
                CreateBrush(0x55, 0x4A, 0xDE, 0x80),
                CreateBrush(0xFF, 0xFF, 0xFF, 0xFF)),
            SleepAccent: new AccentPair(
                CreateBrush(0x1F, 0xFF, 0xFF, 0xFF),
                CreateBrush(0xFF, 0x94, 0xA3, 0xB8),
                CreateBrush(0xFF, 0x47, 0x55, 0x69),
                CreateBrush(0x00, 0x00, 0x00, 0x00),
                CreateBrush(0xFF, 0x78, 0x8B, 0xA3)));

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

        private static LinearGradientBrush CreateHorizontalTripleGradient(Color c1, Color c2, Color c3)
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.5),
                EndPoint = new Point(1, 0.5),
                GradientStops =
                [
                    new GradientStop(c1, 0.0),
                    new GradientStop(c2, 0.5),
                    new GradientStop(c3, 1.0)
                ]
            };
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>
    /// 三套样式共用同一套槽位视图绑定：不同样式仅在构造时决定布局与可选组件，刷新逻辑保持单一真相源
    /// </summary>
    private sealed class ComputeSlotView
    {
        public required TaskbarBarStyle Style { get; init; }
        public Border? BadgeBorder { get; init; }
        public Border? AccentBar { get; init; }
        public required TextBlock BadgeText { get; init; }
        public required Run TempValueRun { get; init; }
        public required Run TempUnitRun { get; init; }
        public required Run PowerValueRun { get; init; }
        public required Run PowerUnitRun { get; init; }
        public Run? ClockValueRun { get; init; }
        public Run? ClockUnitRun { get; init; }
        public Border? LoadTrack { get; init; }
        public Border? LoadFill { get; init; }
        public required Run LoadValueRun { get; init; }
        public required Run LoadUnitRun { get; init; }
        public double ActiveTempFontSize { get; init; }
        public double SleepTempFontSize { get; init; }
        public string TempUnitSymbol { get; init; } = "°C";
    }

    private sealed class MemorySlotView
    {
        public required TaskbarBarStyle Style { get; init; }
        public Border? BadgeBorder { get; init; }
        public Border? AccentBar { get; init; }
        public required TextBlock BadgeText { get; init; }
        public required Run UsedValueRun { get; init; }
        public required Run UsedUnitRun { get; init; }
        public required Run PctValueRun { get; init; }
        public required Run PctUnitRun { get; init; }
        public required Run CommitPrefixRun { get; init; }
        public required Run CommitValueRun { get; init; }
        public required Run CommitUnitRun { get; init; }
        public Border? TrackBorder { get; init; }
        public Border? CommitFill { get; init; }
        public Border? PhysicalFill { get; init; }
    }

    private sealed class NetworkSlotView
    {
        public required TextBlock DownArrow { get; init; }
        public required Run DownValueRun { get; init; }
        public required Run DownUnitRun { get; init; }
        public required TextBlock UpArrow { get; init; }
        public required Run UpValueRun { get; init; }
        public required Run UpUnitRun { get; init; }
        public bool IncludeSpaceBeforeUnit { get; init; } = true;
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

        // 事件触发后的 6 帧短脉冲补校（20ms 步进，覆盖 120ms 动画期）：每次仅做微秒级 IsWindowAbove 校验
        _zOrderBurstTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };
        _zOrderBurstTimer.Tick += (_, _) =>
        {
            EnsureZOrderNow();
            if (--_zOrderBurstRemaining <= 0)
            {
                _zOrderBurstTimer.Stop();
            }
        };

        // 200ms 极轻量巡检兜底：覆盖 Windows 不发 WinEvent 的静默任务栏重排，未压住时零 SetWindowPos 开销
        _zOrderWatchdogTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _zOrderWatchdogTimer.Tick += (_, _) => EnsureZOrderNow();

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
            _zOrderWatchdogTimer.Start();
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
        _zOrderBurstTimer.Stop();
        _zOrderWatchdogTimer.Stop();
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsgId != 0 && (uint)msg == _taskbarCreatedMsgId)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _lastAppliedXPx = int.MinValue;
                _lastAppliedYPx = int.MinValue;
                _onTaskbarRecreated();
                RefreshThemeAndPosition();
            });
            return IntPtr.Zero;
        }

        if (msg == WM_LBUTTONUP && _config.LockPosition)
        {
            handled = true;
            Dispatcher.BeginInvoke(_onToggleDetailPopover, DispatcherPriority.Input);
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    public void SetZOrderGuardPaused(bool paused)
    {
        _zOrderGuardPaused = paused;
        if (paused)
        {
            _zOrderBurstTimer.Stop();
            _zOrderBurstRemaining = 0;
        }
    }

    public void HandleTaskbarZOrderSignalImmediate()
    {
        if (_zOrderGuardPaused) return;
        EnsureZOrderNow();
        _zOrderBurstRemaining = 6;
        if (!_zOrderBurstTimer.IsEnabled)
        {
            _zOrderBurstTimer.Start();
        }
    }

    private void EnsureZOrderNow()
    {
        if (_zOrderGuardPaused || _hwnd == IntPtr.Zero || Visibility != Visibility.Visible) return;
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
        _lastAppliedXPx = int.MinValue;
        _lastAppliedYPx = int.MinValue;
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
        if (light != _lastLightTheme || _config.ColorTheme != _lastColorTheme)
        {
            _lastLightTheme = light;
            _lastColorTheme = _config.ColorTheme;
            _palette = ThemePalette.Resolve(_config.ColorTheme, light);
            ApplyThemeChrome();
        }
        else if (DockBorder.Background is null)
        {
            ApplyThemeChrome();
        }

        _currentTaskbar = TaskbarTracker.GetTargetTaskbar(_config.TargetMonitorDeviceName);
        if (_currentTaskbar is null)
        {
            if (Visibility == Visibility.Visible)
            {
                Visibility = Visibility.Collapsed;
                _lastAppliedXPx = int.MinValue;
                _lastAppliedYPx = int.MinValue;
            }
            return;
        }

        bool shouldHide = _currentTaskbar.IsAutoHideCollapsed ||
                          (_config.HideOnFullscreen && TaskbarTracker.IsFullscreenAppActiveOnMonitor(_currentTaskbar, _hwnd, _getPopoverHwnd()));

        if (shouldHide)
        {
            if (Visibility == Visibility.Visible)
            {
                Visibility = Visibility.Collapsed;
                _lastAppliedXPx = int.MinValue;
                _lastAppliedYPx = int.MinValue;
            }
            return;
        }

        if (Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
            _lastAppliedXPx = int.MinValue;
            _lastAppliedYPx = int.MinValue;
        }

        ApplyTaskbarGeometry(_currentTaskbar);

        if (!_zOrderGuardPaused && _hwnd != IntPtr.Zero)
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

        // 坐标未发生变化时跳过 SetWindowPos，避免每秒采样与切窗回调触发冗余窗口重绘
        if (xPx == _lastAppliedXPx && yPx == _lastAppliedYPx) return;

        _lastAppliedXPx = xPx;
        _lastAppliedYPx = yPx;
        NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            xPx,
            yPx,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOCOPYBITS);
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
        var style = _config.BarStyle;
        string sig = $"S:{style}|{string.Join('|', computeDevices.Select(d => $"{d.Id}:{d.ShortName}"))}#R:{showRam}#N:{showNet}";
        if (sig == _lastLayoutSignature) return;

        _lastLayoutSignature = sig;
        _computeViews.Clear();
        _memoryView = null;
        _networkView = null;
        _separators.Clear();
        DevicesPanel.Children.Clear();

        DevicesPanel.Margin = style == TaskbarBarStyle.Compact
            ? new Thickness(6, 2, 6, 2)
            : new Thickness(7, 2, 7, 2);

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
            DevicesPanel.Children.Add(sep);
        }

        var cpu = computeDevices.FirstOrDefault(d => !d.IsGpu);
        if (cpu is not null)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildComputeSlot(style);
            _computeViews[cpu.Id] = view;
            DevicesPanel.Children.Add(panel);
        }

        if (showRam)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildMemorySlot(style);
            _memoryView = view;
            DevicesPanel.Children.Add(panel);
        }

        foreach (var gpu in computeDevices.Where(d => d.IsGpu))
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildComputeSlot(style);
            _computeViews[gpu.Id] = view;
            DevicesPanel.Children.Add(panel);
        }

        if (showNet)
        {
            AddSeparatorIfNeeded();
            var (panel, view) = BuildNetworkSlot(style);
            _networkView = view;
            DevicesPanel.Children.Add(panel);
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
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = StdComputeWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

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
            Width = StdComputeBarDip,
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
            Style = TaskbarBarStyle.Standard,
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
            ActiveTempFontSize = 12,
            SleepTempFontSize = 10,
            TempUnitSymbol = "°C"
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
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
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
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (tempBlock, tempVal, tempUnit) = CreateDualRunMetric(13, FontWeights.Bold, 10, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(tempBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(tempBlock);

        var bottomRow = new Grid { Height = 15, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });

        var (powerBlock, powerVal, powerUnit) = CreateDualRunMetric(11, FontWeights.Bold, 9, FontWeights.Normal, TextAlignment.Left);
        Grid.SetColumn(powerBlock, 0);

        var (loadBlock, loadVal, loadUnit) = CreateDualRunMetric(11, FontWeights.Bold, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(loadBlock, 1);

        bottomRow.Children.Add(powerBlock);
        bottomRow.Children.Add(loadBlock);

        rows.Children.Add(topRow);
        rows.Children.Add(bottomRow);

        root.Children.Add(accentBar);
        root.Children.Add(rows);

        return (root, new ComputeSlotView
        {
            Style = TaskbarBarStyle.HighContrast,
            BadgeBorder = badgeBorder,
            AccentBar = accentBar,
            BadgeText = badgeText,
            TempValueRun = tempVal,
            TempUnitRun = tempUnit,
            PowerValueRun = powerVal,
            PowerUnitRun = powerUnit,
            LoadValueRun = loadVal,
            LoadUnitRun = loadUnit,
            ActiveTempFontSize = 13,
            SleepTempFontSize = 11,
            TempUnitSymbol = "°C"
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

        // 第一行：品牌实心短标 (44) + 大温度 (28) = 72 DIP
        var topRow = new Grid { Height = 16 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });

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
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (tempBlock, tempVal, tempUnit) = CreateDualRunMetric(12, FontWeights.Bold, 9, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(tempBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(tempBlock);

        // 第二行：功耗 (42) + 占用率 (30) = 72 DIP
        var bottomRow = new Grid { Height = 15, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

        var (powerBlock, powerVal, powerUnit) = CreateDualRunMetric(10, FontWeights.Bold, 9, FontWeights.Normal, TextAlignment.Left);
        Grid.SetColumn(powerBlock, 0);

        var (loadBlock, loadVal, loadUnit) = CreateDualRunMetric(10, FontWeights.Bold, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(loadBlock, 1);

        bottomRow.Children.Add(powerBlock);
        bottomRow.Children.Add(loadBlock);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new ComputeSlotView
        {
            Style = TaskbarBarStyle.Compact,
            BadgeBorder = badgeBorder,
            BadgeText = badgeText,
            TempValueRun = tempVal,
            TempUnitRun = tempUnit,
            PowerValueRun = powerVal,
            PowerUnitRun = powerUnit,
            LoadValueRun = loadVal,
            LoadUnitRun = loadUnit,
            ActiveTempFontSize = 12,
            SleepTempFontSize = 9,
            TempUnitSymbol = "°"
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
        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = StdMemoryWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };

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

        var bottomRow = new Grid { Height = 14, Margin = new Thickness(0, 2, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });

        var (commitBlock, commitPrefix, commitVal, commitUnit) = CreateCommitMetric("交 ", 10, FontWeights.Medium, 9);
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
            Width = StdMemoryBarDip,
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
            Style = TaskbarBarStyle.Standard,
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

    private static (FrameworkElement Panel, MemorySlotView View) BuildHighContrastMemorySlot()
    {
        var root = new Grid
        {
            Width = HighMemoryWidthDip,
            VerticalAlignment = VerticalAlignment.Center
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(98) });

        var accentBar = new Border
        {
            Width = 3,
            Height = 26,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(accentBar, 0);

        var rows = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(rows, 1);

        var topRow = new Grid { Height = 17 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });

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
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (usedBlock, usedVal, usedUnit) = CreateDualRunMetric(13, FontWeights.Bold, 10, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(usedBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(usedBlock);

        var bottomRow = new Grid { Height = 15, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

        var (commitBlock, commitPrefix, commitVal, commitUnit) = CreateCommitMetric("交 ", 10, FontWeights.SemiBold, 9);
        Grid.SetColumn(commitBlock, 0);

        var (pctBlock, pctVal, pctUnit) = CreateDualRunMetric(11, FontWeights.Bold, 9, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(pctBlock, 1);

        bottomRow.Children.Add(commitBlock);
        bottomRow.Children.Add(pctBlock);

        rows.Children.Add(topRow);
        rows.Children.Add(bottomRow);

        root.Children.Add(accentBar);
        root.Children.Add(rows);

        return (root, new MemorySlotView
        {
            Style = TaskbarBarStyle.HighContrast,
            BadgeBorder = badgeBorder,
            AccentBar = accentBar,
            BadgeText = badgeText,
            UsedValueRun = usedVal,
            UsedUnitRun = usedUnit,
            PctValueRun = pctVal,
            PctUnitRun = pctUnit,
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
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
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
            Padding = new Thickness(2.5, 0, 2.5, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = badgeText
        };
        Grid.SetColumn(badgeBorder, 0);

        var (usedBlock, usedVal, usedUnit) = CreateDualRunMetric(12, FontWeights.Bold, 9, FontWeights.Medium, TextAlignment.Right);
        Grid.SetColumn(usedBlock, 1);

        topRow.Children.Add(badgeBorder);
        topRow.Children.Add(usedBlock);

        var bottomRow = new Grid { Height = 15, Margin = new Thickness(0, 1, 0, 0) };
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });

        var (commitBlock, commitPrefix, commitVal, commitUnit) = CreateCommitMetric("交", 9, FontWeights.SemiBold, 8);
        Grid.SetColumn(commitBlock, 0);

        var (pctBlock, pctVal, pctUnit) = CreateDualRunMetric(10, FontWeights.Bold, 8, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(pctBlock, 1);

        bottomRow.Children.Add(commitBlock);
        bottomRow.Children.Add(pctBlock);

        slot.Children.Add(topRow);
        slot.Children.Add(bottomRow);

        return (slot, new MemorySlotView
        {
            Style = TaskbarBarStyle.Compact,
            BadgeBorder = badgeBorder,
            BadgeText = badgeText,
            UsedValueRun = usedVal,
            UsedUnitRun = usedUnit,
            PctValueRun = pctVal,
            PctUnitRun = pctUnit,
            CommitPrefixRun = commitPrefix,
            CommitValueRun = commitVal,
            CommitUnitRun = commitUnit
        });
    }

    /// <summary>
    /// 网速槽上下行统一采用完全一致的字号与字重，仅靠翠绿 ↓ 与暖橙 ↑ 区分方向
    /// </summary>
    private static (FrameworkElement Panel, NetworkSlotView View) BuildNetworkSlot(TaskbarBarStyle style)
    {
        double width = style switch
        {
            TaskbarBarStyle.HighContrast => HighNetworkWidthDip,
            TaskbarBarStyle.Compact => CompactNetworkWidthDip,
            _ => StdNetworkWidthDip
        };
        double arrowCol = style == TaskbarBarStyle.HighContrast ? 14 : style == TaskbarBarStyle.Compact ? 11 : 12;
        double valueCol = width - arrowCol;
        double arrowFont = style == TaskbarBarStyle.HighContrast ? 11 : 10;
        double valueFont = style == TaskbarBarStyle.HighContrast ? 12 : 11;
        double unitFont = style == TaskbarBarStyle.Compact ? 8 : 9;
        FontWeight valueWeight = style == TaskbarBarStyle.Standard ? FontWeights.SemiBold : FontWeights.Bold;

        var slot = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Width = width,
            VerticalAlignment = VerticalAlignment.Center
        };

        var downRow = new Grid { Height = 16 };
        downRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(arrowCol) });
        downRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(valueCol) });

        var downArrow = new TextBlock
        {
            Text = "↓",
            FontFamily = UiFont,
            FontSize = arrowFont,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(downArrow, 0);

        var (downBlock, downVal, downUnit) = CreateDualRunMetric(valueFont, valueWeight, unitFont, FontWeights.Normal, TextAlignment.Right);
        Grid.SetColumn(downBlock, 1);
        downRow.Children.Add(downArrow);
        downRow.Children.Add(downBlock);

        var upRow = new Grid { Height = 16, Margin = new Thickness(0, 1, 0, 0) };
        upRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(arrowCol) });
        upRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(valueCol) });

        var upArrow = new TextBlock
        {
            Text = "↑",
            FontFamily = UiFont,
            FontSize = arrowFont,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(upArrow, 0);

        var (upBlock, upVal, upUnit) = CreateDualRunMetric(valueFont, valueWeight, unitFont, FontWeights.Normal, TextAlignment.Right);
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
            UpUnitRun = upUnit,
            IncludeSpaceBeforeUnit = style != TaskbarBarStyle.Compact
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
        double auxSize)
    {
        var prefixRun = new Run { Text = prefix, FontSize = auxSize, FontWeight = FontWeights.Normal };
        var valueRun = new Run { FontSize = valueSize, FontWeight = valueWeight };
        var unitRun = new Run { Text = "G", FontSize = auxSize, FontWeight = FontWeights.Normal };
        var block = new TextBlock
        {
            FontFamily = UiFont,
            TextAlignment = TextAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(block, FontNumeralAlignment.Tabular);
        block.Inlines.Add(prefixRun);
        block.Inlines.Add(valueRun);
        block.Inlines.Add(unitRun);
        return (block, prefixRun, valueRun, unitRun);
    }

    private void UpdateComputeSlot(ComputeSlotView view, DeviceMetrics m)
    {
        var accent = _palette.GetAccent(HardwareFormatter.GetAccentKind(m), m.IsSleeping);
        if (view.BadgeBorder is not null) view.BadgeBorder.Background = accent.TagBg;
        view.BadgeText.Text = m.ShortName;
        view.BadgeText.Foreground = accent.TagFg;
        if (view.LoadTrack is not null) view.LoadTrack.Background = _palette.TrackBackground;

        if (m.IsSleeping)
        {
            if (view.AccentBar is not null) view.AccentBar.Background = accent.BarFill;
            view.TempValueRun.Text = "休眠";
            view.TempValueRun.FontSize = view.SleepTempFontSize;
            view.TempValueRun.FontWeight = FontWeights.Medium;
            view.TempValueRun.Foreground = _palette.MutedText;
            view.TempUnitRun.Text = string.Empty;

            view.PowerValueRun.Text = "0";
            view.PowerValueRun.Foreground = _palette.MutedText;
            view.PowerUnitRun.Text = "W";
            view.PowerUnitRun.Foreground = _palette.UnitText;

            if (view.ClockValueRun is not null && view.ClockUnitRun is not null)
            {
                view.ClockValueRun.Text = "--";
                view.ClockValueRun.Foreground = _palette.MutedText;
                view.ClockUnitRun.Text = "G";
                view.ClockUnitRun.Foreground = _palette.UnitText;
            }

            if (view.LoadFill is not null) view.LoadFill.Width = 0;

            view.LoadValueRun.Text = "0";
            view.LoadValueRun.Foreground = _palette.MutedText;
            view.LoadUnitRun.Text = "%";
            view.LoadUnitRun.Foreground = _palette.UnitText;
            return;
        }

        var alert = HardwareFormatter.GetTemperatureAlertLevel(m.TemperatureC, _config.HighTempThresholdC);
        Brush statusAccent = alert switch
        {
            TemperatureAlertLevel.Danger => _palette.DangerText,
            TemperatureAlertLevel.Warning => _palette.WarnText,
            _ => accent.BarFill
        };

        if (view.AccentBar is not null) view.AccentBar.Background = statusAccent;

        view.TempValueRun.FontSize = view.ActiveTempFontSize;
        view.TempValueRun.FontWeight = FontWeights.Bold;
        view.TempValueRun.Text = HardwareFormatter.FormatTemperatureValue(m.TemperatureC);
        view.TempUnitRun.Text = view.TempUnitSymbol;
        view.TempUnitRun.Foreground = _palette.UnitText;
        view.TempValueRun.Foreground = m.TemperatureC.HasValue
            ? alert switch
            {
                TemperatureAlertLevel.Danger => _palette.DangerText,
                TemperatureAlertLevel.Warning => _palette.WarnText,
                _ => accent.PrimaryValueText
            }
            : _palette.MutedText;

        view.PowerValueRun.Text = HardwareFormatter.FormatPowerValue(m.PowerW);
        view.PowerValueRun.Foreground = m.PowerW.HasValue ? _palette.PrimaryText : _palette.MutedText;
        view.PowerUnitRun.Text = "W";
        view.PowerUnitRun.Foreground = _palette.UnitText;

        if (view.ClockValueRun is not null && view.ClockUnitRun is not null)
        {
            view.ClockValueRun.Text = HardwareFormatter.FormatClockValue(m.ClockMHz);
            view.ClockValueRun.Foreground = m.ClockMHz is > 10f ? _palette.SecondaryText : _palette.MutedText;
            view.ClockUnitRun.Text = "G";
            view.ClockUnitRun.Foreground = _palette.UnitText;
        }

        if (view.LoadFill is not null)
        {
            float clampedLoad = m.LoadPercent.HasValue ? Math.Clamp(m.LoadPercent.Value, 0f, 100f) : 0f;
            view.LoadFill.Width = clampedLoad > 0.5f
                ? Math.Max(3.0, Math.Round(StdComputeBarDip * (clampedLoad / 100.0)))
                : 0;
            view.LoadFill.Background = statusAccent;
        }

        view.LoadValueRun.Text = HardwareFormatter.FormatLoadValue(m.LoadPercent);
        view.LoadValueRun.Foreground = m.LoadPercent.HasValue ? _palette.PrimaryText : _palette.MutedText;
        view.LoadUnitRun.Text = "%";
        view.LoadUnitRun.Foreground = _palette.UnitText;
    }

    private void UpdateMemorySlot(MemorySlotView view, MemoryMetrics mem)
    {
        var accent = _palette.MemoryAccent;
        if (view.BadgeBorder is not null) view.BadgeBorder.Background = accent.TagBg;
        view.BadgeText.Foreground = accent.TagFg;
        if (view.TrackBorder is not null) view.TrackBorder.Background = _palette.TrackBackground;

        float physPct = Math.Clamp(mem.PhysicalUsedPercent, 0f, 100f);
        float commitPct = Math.Clamp(mem.CommitPercent, 0f, 100f);
        bool highPressure = physPct >= 90f || commitPct >= 90f;
        bool warnPressure = physPct >= 80f || commitPct >= 85f;

        Brush activeFill = highPressure ? _palette.DangerText : warnPressure ? _palette.WarnText : accent.BarFill;
        if (view.AccentBar is not null) view.AccentBar.Background = activeFill;

        view.UsedValueRun.Text = HardwareFormatter.FormatGigabytesCompactValue(mem.PhysicalUsedBytes);
        view.UsedValueRun.Foreground = highPressure ? _palette.DangerText : warnPressure ? _palette.WarnText : accent.PrimaryValueText;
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

        if (view.CommitFill is not null && view.PhysicalFill is not null)
        {
            view.CommitFill.Width = commitPct > 0.5f ? Math.Max(3.0, Math.Round(StdMemoryBarDip * (commitPct / 100.0))) : 0;
            view.CommitFill.Background = highPressure ? _palette.DangerText : accent.BarSubtleFill;

            view.PhysicalFill.Width = physPct > 0.5f ? Math.Max(3.0, Math.Round(StdMemoryBarDip * (physPct / 100.0))) : 0;
            view.PhysicalFill.Background = activeFill;
        }
    }

    private void UpdateNetworkSlot(NetworkSlotView view, NetworkMetrics net)
    {
        var (downVal, downUnit) = HardwareFormatter.FormatNetworkSpeedParts(net.DownloadBytesPerSec);
        var (upVal, upUnit) = HardwareFormatter.FormatNetworkSpeedParts(net.UploadBytesPerSec);
        string sp = view.IncludeSpaceBeforeUnit ? " " : string.Empty;

        bool downActive = net.DownloadBytesPerSec >= 1024;
        bool upActive = net.UploadBytesPerSec >= 1024;

        view.DownArrow.Foreground = downActive ? _palette.NetDownAccent : _palette.MutedText;
        view.DownValueRun.Text = downVal;
        view.DownValueRun.Foreground = downActive
            ? (_palette.ColoredNetNumbers ? _palette.NetDownAccent : _palette.PrimaryText)
            : _palette.MutedText;
        view.DownUnitRun.Text = sp + downUnit;
        view.DownUnitRun.Foreground = _palette.UnitText;

        // 上传与下载使用相同的活跃主色/语义色与字号权重，视觉完全对称
        view.UpArrow.Foreground = upActive ? _palette.NetUpAccent : _palette.MutedText;
        view.UpValueRun.Text = upVal;
        view.UpValueRun.Foreground = upActive
            ? (_palette.ColoredNetNumbers ? _palette.NetUpAccent : _palette.PrimaryText)
            : _palette.MutedText;
        view.UpUnitRun.Text = sp + upUnit;
        view.UpUnitRun.Foreground = _palette.UnitText;
    }

    private void ApplyThemeChrome()
    {
        DockBorder.Background = _palette.DockBackground;
        DockBorder.BorderBrush = _palette.DockBorderBrush;

        if (_palette.TopAccentBrush is not null)
        {
            TopAccentStrip.Background = _palette.TopAccentBrush;
            TopAccentStrip.Visibility = Visibility.Visible;
        }
        else
        {
            TopAccentStrip.Visibility = Visibility.Collapsed;
        }

        foreach (var sep in _separators)
        {
            sep.Fill = _palette.SeparatorBrush;
        }

        if (_latestSnapshot is not null)
        {
            RenderSnapshot(_latestSnapshot);
        }
    }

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
        _showContextMenu(System.Windows.Forms.Cursor.Position);
    }
}
