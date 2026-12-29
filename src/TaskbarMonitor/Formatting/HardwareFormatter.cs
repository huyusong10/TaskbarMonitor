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

public enum DeviceAccentKind
{
    Cpu,
    IntelGpu,
    DiscreteGpu
}

/// <summary>
/// 硬件标签压缩、品牌色分类与四项指标格式化的单一真相源，独立于 UI 层便于单元测试与口径统一
/// </summary>
public static partial class HardwareFormatter
{
    /// <summary>
    /// 按硬件类别分配视觉主题色（CPU 蓝、Intel 核显青蓝、独显翠绿）
    /// </summary>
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

    /// <summary>
    /// 将冗长的显卡全名压缩为适配 Win11 48px 任务栏的短标签（4 到 8 字符）
    /// </summary>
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
        if (!tempC.HasValue || float.IsNaN(tempC.Value)) return TemperatureAlertLevel.Normal;
        if (tempC.Value >= warningThresholdC + 10) return TemperatureAlertLevel.Danger;
        if (tempC.Value >= warningThresholdC) return TemperatureAlertLevel.Warning;
        return TemperatureAlertLevel.Normal;
    }

    public static string FormatPowerValue(float? powerW)
    {
        if (!powerW.HasValue || float.IsNaN(powerW.Value) || float.IsInfinity(powerW.Value))
        {
            return "--";
        }

        float p = MathF.Max(0f, powerW.Value);
        // 10W 以下保留 1 位小数（如待机核显 4.2W），10W 及以上取整避免字符过宽
        return p is >= 0.05f and < 9.95f
            ? string.Create(CultureInfo.InvariantCulture, $"{p:0.0}")
            : string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(p):0}");
    }

    public static string FormatPower(float? powerW) => FormatPowerValue(powerW) + "W";

    public static string FormatClockValue(float? clockMHz)
    {
        // 低于 10 MHz 通常属于休眠或无效读数
        if (!clockMHz.HasValue || float.IsNaN(clockMHz.Value) || clockMHz.Value <= 10f)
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

    [GeneratedRegex(@"(?:RTX|GTX)\s*(\d{3,4})\s*(Ti\s*SUPER|Ti|SUPER)?", RegexOptions.IgnoreCase)]
    private static partial Regex NvidiaRegex();

    [GeneratedRegex(@"UHD\s*(?:Graphics\s*)?(\d{3,4})?", RegexOptions.IgnoreCase)]
    private static partial Regex IntelUhdRegex();

    [GeneratedRegex(@"Arc(?:\(TM\)|\(R\))?\s*(?:Pro\s*)?([AB]\d{3}\w*)", RegexOptions.IgnoreCase)]
    private static partial Regex IntelArcModelRegex();

    [GeneratedRegex(@"RX\s*(\d{3,4}\s*XTX|\d{3,4}\s*XT|\d{3,4})", RegexOptions.IgnoreCase)]
    private static partial Regex AmdRxRegex();
}
