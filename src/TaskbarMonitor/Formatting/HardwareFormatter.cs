using System.Globalization;
using System.Text.RegularExpressions;
using TaskbarMonitor.Models;

namespace TaskbarMonitor.Formatting;

public enum TemperatureAlertLevel
{
    Normal,
    Warning,
    Danger
}

public enum MemoryPressureLevel
{
    Normal,
    Warning,
    Danger
}

public enum DeviceAccentKind
{
    Cpu,
    Memory,
    IntelGpu,
    DiscreteGpu,
    Network
}

/// <summary>
/// 硬件标签压缩、品牌色分类与全套指标格式化的单一真相源，独立于 UI 层便于单元测试与口径统一
/// </summary>
public static partial class HardwareFormatter
{
    private const double BytesPerKb = 1024.0;
    private const double BytesPerMb = 1024.0 * 1024.0;
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;

    public static DeviceAccentKind GetAccentKind(DeviceMetrics metrics)
    {
        if (!metrics.IsGpu) return DeviceAccentKind.Cpu;

        if (metrics.FullName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            metrics.ShortName.StartsWith("UHD", StringComparison.OrdinalIgnoreCase) ||
            metrics.ShortName.StartsWith("Arc", StringComparison.OrdinalIgnoreCase) ||
            metrics.ShortName.StartsWith("Iris", StringComparison.OrdinalIgnoreCase))
        {
            return DeviceAccentKind.IntelGpu;
        }

        return DeviceAccentKind.DiscreteGpu;
    }

    public static string ShortenGpuName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "GPU";

        var nvMatch = NvidiaRegex().Match(fullName);
        if (nvMatch.Success)
        {
            string model = nvMatch.Groups[1].Value;
            string rawSuffix = nvMatch.Groups[2].Value.Replace(" ", "");
            string suffix = rawSuffix.ToUpperInvariant() switch
            {
                "TI" => "Ti",
                "SUPER" => "S",
                "TISUPER" => "TiS",
                _ => string.Empty
            };
            return model + suffix;
        }

        var uhdMatch = IntelUhdRegex().Match(fullName);
        if (uhdMatch.Success)
        {
            string num = uhdMatch.Groups[1].Value;
            return string.IsNullOrEmpty(num) ? "UHD" : $"UHD{num}";
        }

        if (fullName.Contains("Arc", StringComparison.OrdinalIgnoreCase))
        {
            var arcMatch = IntelArcModelRegex().Match(fullName);
            return arcMatch.Success ? $"Arc{arcMatch.Groups[1].Value.ToUpperInvariant()}" : "Arc";
        }

        if (fullName.Contains("Iris", StringComparison.OrdinalIgnoreCase))
        {
            return "Iris";
        }

        var amdMatch = AmdRxRegex().Match(fullName);
        if (amdMatch.Success)
        {
            return amdMatch.Groups[1].Value.Replace(" ", "").ToUpperInvariant();
        }

        if (fullName.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
        {
            return "Radeon";
        }

        string cleaned = fullName
            .Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel(R) ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Intel ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Graphics", "", StringComparison.OrdinalIgnoreCase)
            .Trim();

        if (string.IsNullOrEmpty(cleaned)) return "GPU";
        return cleaned.Length <= 8 ? cleaned : cleaned[..8];
    }

    public static string FormatTemperatureValue(float? tempC)
    {
        if (!tempC.HasValue || float.IsNaN(tempC.Value) || float.IsInfinity(tempC.Value))
        {
            return "--";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(tempC.Value):0}");
    }

    public static string FormatTemperature(float? tempC) => FormatTemperatureValue(tempC) + "°C";

    public static TemperatureAlertLevel GetTemperatureAlertLevel(float? tempC, int warningThresholdC)
    {
        if (!tempC.HasValue || !float.IsFinite(tempC.Value)) return TemperatureAlertLevel.Normal;
        if (tempC.Value >= warningThresholdC + 10) return TemperatureAlertLevel.Danger;
        if (tempC.Value >= warningThresholdC) return TemperatureAlertLevel.Warning;
        return TemperatureAlertLevel.Normal;
    }

    /// <summary>
    /// 内存压力分级预警阈值：物理占用 >= 85% 或已提交页 >= 90% 触发琥珀预警，物理 >= 92% 或已提交 >= 95% 触发红色告警
    /// </summary>
    public static MemoryPressureLevel GetMemoryPressureLevel(float physicalUsedPercent, float commitPercent)
    {
        float phys = float.IsFinite(physicalUsedPercent) ? Math.Clamp(physicalUsedPercent, 0f, 100f) : 0f;
        float commit = float.IsFinite(commitPercent) ? Math.Clamp(commitPercent, 0f, 100f) : 0f;
        if (phys >= 92f || commit >= 95f) return MemoryPressureLevel.Danger;
        if (phys >= 85f || commit >= 90f) return MemoryPressureLevel.Warning;
        return MemoryPressureLevel.Normal;
    }

    public static string FormatPowerValue(float? powerW)
    {
        if (!powerW.HasValue || float.IsNaN(powerW.Value) || float.IsInfinity(powerW.Value))
        {
            return "--";
        }

        float p = MathF.Max(0f, powerW.Value);
        return p is >= 0.05f and < 9.95f
            ? string.Create(CultureInfo.InvariantCulture, $"{p:0.0}")
            : string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(p):0}");
    }

    public static string FormatPower(float? powerW) => FormatPowerValue(powerW) + "W";

    public static string FormatClockValue(float? clockMHz)
    {
        if (!clockMHz.HasValue || !float.IsFinite(clockMHz.Value) || clockMHz.Value <= 10f)
        {
            return "--";
        }

        float ghz = clockMHz.Value / 1000f;
        return string.Create(CultureInfo.InvariantCulture, $"{ghz:0.0}");
    }

    public static string FormatClock(float? clockMHz) => FormatClockValue(clockMHz) + "G";

    public static string FormatLoadValue(float? loadPercent)
    {
        if (!loadPercent.HasValue || float.IsNaN(loadPercent.Value) || float.IsInfinity(loadPercent.Value))
        {
            return "--";
        }

        float clamped = Math.Clamp(loadPercent.Value, 0f, 100f);
        return string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(clamped):0}");
    }

    public static string FormatLoad(float? loadPercent) => FormatLoadValue(loadPercent) + "%";

    /// <summary>
    /// 紧凑格式化内存容量为 GB 数值（常驻条使用：100GB 以下保留 1 位小数，以上取整防溢宽）
    /// </summary>
    public static string FormatGigabytesCompactValue(long bytes)
    {
        if (bytes <= 0) return "0.0";
        double gb = bytes / BytesPerGb;
        return gb >= 99.95
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(gb):0}")
            : string.Create(CultureInfo.InvariantCulture, $"{gb:0.0}");
    }

    /// <summary>
    /// 详情面板用字节容量格式化（如 24.6 GB、680 MB）
    /// </summary>
    public static string FormatBytesReadable(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        if (bytes >= BytesPerGb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / BytesPerGb:0.0} GB");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / BytesPerMb:0} MB");
    }

    /// <summary>
    /// 紧凑格式化实时网速，拆分数值与单位（K/s、M/s、G/s），保证 78 DIP 槽位内永不抖动
    /// </summary>
    public static (string Value, string Unit) FormatNetworkSpeedParts(double bytesPerSec)
    {
        if (double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec) || bytesPerSec <= 0)
        {
            return ("0", "K/s");
        }

        if (bytesPerSec >= BytesPerGb)
        {
            double g = bytesPerSec / BytesPerGb;
            return (string.Create(CultureInfo.InvariantCulture, $"{g:0.0}"), "G/s");
        }

        if (bytesPerSec >= BytesPerMb)
        {
            double m = bytesPerSec / BytesPerMb;
            string val = m >= 99.95
                ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(m):0}")
                : string.Create(CultureInfo.InvariantCulture, $"{m:0.0}");
            return (val, "M/s");
        }

        double k = bytesPerSec / BytesPerKb;
        if (k < 1.0)
        {
            // 小于 1 KB/s 的极低背景心跳统一归零显示 0 K/s，避免 0.1/0.2 频繁干扰视线
            return k >= 0.5 ? ("1", "K/s") : ("0", "K/s");
        }

        return (string.Create(CultureInfo.InvariantCulture, $"{Math.Round(k):0}"), "K/s");
    }

    public static string FormatNetworkSpeed(double bytesPerSec)
    {
        var (v, u) = FormatNetworkSpeedParts(bytesPerSec);
        return $"{v} {u}";
    }

    public static string FormatRemainingTime(int? seconds)
    {
        if (!seconds.HasValue || seconds.Value <= 0) return "计算中";
        int mins = seconds.Value / 60;
        int hours = mins / 60;
        int remMins = mins % 60;
        return hours > 0 ? $"{hours} 小时 {remMins} 分" : $"{remMins} 分钟";
    }

    public static string FormatUptime(long uptimeSeconds)
    {
        if (uptimeSeconds < 60) return "不足 1 分钟";
        long totalMinutes = uptimeSeconds / 60;
        long days = totalMinutes / (60 * 24);
        long hours = (totalMinutes / 60) % 24;
        long mins = totalMinutes % 60;
        if (days > 0) return $"{days} 天 {hours} 小时";
        if (hours > 0) return $"{hours} 小时 {mins} 分";
        return $"{mins} 分钟";
    }

    public static string FormatLinkSpeed(long? bitsPerSec)
    {
        if (!bitsPerSec.HasValue || bitsPerSec.Value <= 0) return "--";
        double bps = bitsPerSec.Value;
        if (bps >= 1_000_000_000.0)
        {
            double gbps = bps / 1_000_000_000.0;
            return Math.Abs(gbps - Math.Round(gbps)) < 0.05
                ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(gbps):0} Gbps")
                : string.Create(CultureInfo.InvariantCulture, $"{gbps:0.0} Gbps");
        }
        if (bps >= 1_000_000.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(bps / 1_000_000.0):0} Mbps");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(bps / 1_000.0):0} Kbps");
    }

    public static string FormatSessionTraffic(long bytes)
    {
        if (bytes <= 0) return "0 KB";
        if (bytes >= BytesPerGb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / BytesPerGb:0.00} GB");
        }
        if (bytes >= BytesPerMb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / BytesPerMb:0.0} MB");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, Math.Round(bytes / BytesPerKb)):0} KB");
    }

    /// <summary>
    /// 统一裁剪进程名后缀与路径，供 Top 5 进程聚合展示
    /// </summary>
    public static string NormalizeProcessDisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "System";
        string trimmed = rawName.Trim();
        int slash = trimmed.LastIndexOfAny(['\\', '/']);
        if (slash >= 0 && slash < trimmed.Length - 1)
        {
            trimmed = trimmed[(slash + 1)..];
        }
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
        {
            trimmed = trimmed[..^4];
        }
        return trimmed;
    }

    [GeneratedRegex(@"(?:RTX|GTX)\s*(\d{3,4})\s*(Ti\s*SUPER|Ti|SUPER)?", RegexOptions.IgnoreCase)]
    private static partial Regex NvidiaRegex();

    [GeneratedRegex(@"UHD\s*(?:Graphics\s*)?(\d{3,4})?", RegexOptions.IgnoreCase)]
    private static partial Regex IntelUhdRegex();

    [GeneratedRegex(@"Arc(?:\(TM\)|\(R\))?\s*(?:Pro\s*)?([AB]\d{3}\w*)", RegexOptions.IgnoreCase)]
    private static partial Regex IntelArcModelRegex();

    [GeneratedRegex(@"RX\s*(\d{3,4}\s*XTX|\d{3,4}\s*XT|\d{3,4})", RegexOptions.IgnoreCase)]
    private static partial Regex AmdRxRegex();
}
