using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using TaskbarMonitor.Infrastructure;

namespace TaskbarMonitor.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TaskbarDockAlignment
{
    Left,
    Right
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TaskbarBarStyle
{
    Standard,
    HighContrast,
    Compact
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TaskbarColorTheme
{
    /// <summary>
    /// 主题 2（默认）：洁净高对比底面 + 实心高饱和硬件标签，自动适配浅深色任务栏
    /// </summary>
    SolidBadge,

    /// <summary>
    /// 主题 1：深色墨曜反差舱，无视浅深任务栏保持深邃高反差
    /// </summary>
    Obsidian,

    /// <summary>
    /// 主题 3：数据全彩语义流，核心数字按硬件类型上深饱和语义色
    /// </summary>
    SemanticColor,

    /// <summary>
    /// 主题 4：冷青赛博 HUD，深炭蓝底配顶部青绿渐变光条
    /// </summary>
    CyberCyan
}

/// <summary>
/// 应用程序持久化配置，默认保存在 %LocalAppData%\TaskbarMonitor\config.json
/// </summary>
public sealed class AppConfig
{
    public const int MinRefreshIntervalMs = 500;
    public const int MaxRefreshIntervalMs = 10000;
    public const int MinTempThresholdC = 50;
    public const int MaxTempThresholdC = 110;
    public const double DefaultDockMarginDip = 8;

    public bool ShowCpu { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowNet { get; set; } = true;

    /// <summary>
    /// 按 GPU 稳定标识记录用户隐藏的显卡；默认检测到的物理 GPU 全部显示
    /// </summary>
    public HashSet<string> HiddenGpuIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 任务栏停靠位置：Left（任务栏左下角）或 Right（系统托盘区左侧）
    /// </summary>
    public TaskbarDockAlignment DockAlignment { get; set; } = TaskbarDockAlignment.Left;

    /// <summary>
    /// 常驻条外观样式：Standard（标准仪表槽）、HighContrast（醒目大字）、Compact（极简窄栏）
    /// </summary>
    public TaskbarBarStyle BarStyle { get; set; } = TaskbarBarStyle.Standard;

    /// <summary>
    /// 常驻条配色主题：与版式解耦，默认实心彩标（主题 2）
    /// </summary>
    public TaskbarColorTheme ColorTheme { get; set; } = TaskbarColorTheme.SolidBadge;

    /// <summary>
    /// 采样刷新间隔（毫秒），默认 1000ms，避免高频轮询阻止 CPU 进入节能状态
    /// </summary>
    public int RefreshIntervalMs { get; set; } = 1000;

    /// <summary>
    /// 温度高亮预警阈值（摄氏度）
    /// </summary>
    public int HighTempThresholdC { get; set; } = 80;

    /// <summary>
    /// 目标显示器的设备名（如 \\.\DISPLAY1）；为空表示跟随主显示器
    /// </summary>
    public string? TargetMonitorDeviceName { get; set; }

    /// <summary>
    /// 相对锚点边缘的水平间距（逻辑像素 DIP）：
    /// Left 模式下为距任务栏左边缘距离；Right 模式下为距托盘左边缘距离
    /// </summary>
    public double HorizontalOffsetDip { get; set; } = DefaultDockMarginDip;

    /// <summary>
    /// 锁定位置防止误拖拽
    /// </summary>
    public bool LockPosition { get; set; } = true;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string DefaultConfigFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMonitor",
        "config.json");

    public static string PortableConfigFilePath => Path.Combine(AppContext.BaseDirectory, "config.json");

    /// <summary>
    /// 解析生效的配置文件路径：若程序目录旁存在 config.json 则启用便携模式就地读写，
    /// 否则回退到 %LocalAppData%\TaskbarMonitor\config.json，保证日常覆盖升级不丢配置。
    /// </summary>
    internal static string ResolveConfigFilePath(string? explicitFilePath = null, string? processDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitFilePath))
        {
            return explicitFilePath;
        }

        string baseDir = string.IsNullOrWhiteSpace(processDirectory) ? AppContext.BaseDirectory : processDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            string portablePath = Path.Combine(baseDir, "config.json");
            if (File.Exists(portablePath))
            {
                return portablePath;
            }
        }

        return DefaultConfigFilePath;
    }

    public static string ActiveConfigFilePath => ResolveConfigFilePath();

    public static bool IsPortableConfigActive =>
        string.Equals(ActiveConfigFilePath, PortableConfigFilePath, StringComparison.OrdinalIgnoreCase);

    public static string ActiveConfigDirectory =>
        Path.GetDirectoryName(ActiveConfigFilePath) ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TaskbarMonitor");

    public static AppConfig Load(string? filePath = null)
    {
        string path = ResolveConfigFilePath(filePath);
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg is not null)
                {
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"读取配置文件失败，已回退默认配置: {path}", ex);
        }

        return new AppConfig();
    }

    public void Normalize()
    {
        RefreshIntervalMs = RefreshIntervalMs is < MinRefreshIntervalMs or > MaxRefreshIntervalMs
            ? 1000
            : RefreshIntervalMs;
        HighTempThresholdC = HighTempThresholdC is < MinTempThresholdC or > MaxTempThresholdC
            ? 80
            : HighTempThresholdC;
        if (double.IsNaN(HorizontalOffsetDip) || double.IsInfinity(HorizontalOffsetDip) || HorizontalOffsetDip < 0)
        {
            HorizontalOffsetDip = DefaultDockMarginDip;
        }

        if (!Enum.IsDefined(DockAlignment))
        {
            DockAlignment = TaskbarDockAlignment.Left;
        }

        if (!Enum.IsDefined(BarStyle))
        {
            BarStyle = TaskbarBarStyle.Standard;
        }

        if (!Enum.IsDefined(ColorTheme))
        {
            ColorTheme = TaskbarColorTheme.SolidBadge;
        }

        HiddenGpuIds = HiddenGpuIds is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(HiddenGpuIds, StringComparer.OrdinalIgnoreCase);
    }

    public void Save(string? filePath = null)
    {
        string path = ResolveConfigFilePath(filePath);
        try
        {
            Normalize();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = path + ".tmp";
            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"保存配置文件失败: {path}", ex);
        }
    }
}
