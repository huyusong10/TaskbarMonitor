using TaskbarMonitor.Formatting;
using TaskbarMonitor.Models;
using Xunit;

namespace TaskbarMonitor.Tests;

public sealed class HardwareFormatterTests
{
    [Theory]
    [InlineData("NVIDIA GeForce RTX 5060 Ti", "5060Ti")]
    [InlineData("NVIDIA GeForce RTX 4050 Laptop GPU", "4050")]
    [InlineData("NVIDIA GeForce RTX 4070 Ti SUPER", "4070TiS")]
    [InlineData("NVIDIA GeForce RTX 4080 SUPER", "4080S")]
    [InlineData("Intel(R) UHD Graphics 770", "UHD770")]
    [InlineData("Intel(R) Arc(TM) Graphics", "Arc")]
    [InlineData("Intel(R) Arc(TM) B580 Graphics", "ArcB580")]
    [InlineData("Intel(R) Iris(R) Xe Graphics", "Iris")]
    [InlineData("AMD Radeon RX 7900 XTX", "7900XTX")]
    [InlineData("AMD Radeon(TM) Graphics", "Radeon")]
    [InlineData("", "GPU")]
    [InlineData(null, "GPU")]
    public void ShortenGpuName_ReturnsCompactLabel(string? fullName, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.ShortenGpuName(fullName));
    }

    [Theory]
    [InlineData(null, "--°C")]
    [InlineData(float.NaN, "--°C")]
    [InlineData(34.4f, "34°C")]
    [InlineData(66.6f, "67°C")]
    public void FormatTemperature_HandlesNormalAndMissing(float? input, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatTemperature(input));
    }

    [Theory]
    [InlineData(null, 80, TemperatureAlertLevel.Normal)]
    [InlineData(79.9f, 80, TemperatureAlertLevel.Normal)]
    [InlineData(80.0f, 80, TemperatureAlertLevel.Warning)]
    [InlineData(89.9f, 80, TemperatureAlertLevel.Warning)]
    [InlineData(90.0f, 80, TemperatureAlertLevel.Danger)]
    public void GetTemperatureAlertLevel_AppliesThresholds(float? temp, int threshold, TemperatureAlertLevel expected)
    {
        Assert.Equal(expected, HardwareFormatter.GetTemperatureAlertLevel(temp, threshold));
    }

    [Theory]
    [InlineData(null, "--W")]
    [InlineData(-1f, "0W")]
    [InlineData(0.02f, "0W")]
    [InlineData(4.24f, "4.2W")]
    [InlineData(9.94f, "9.9W")]
    [InlineData(9.96f, "10W")]
    [InlineData(107.4f, "107W")]
    public void FormatPower_SwitchesPrecisionAtTenWatts(float? input, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatPower(input));
    }

    [Theory]
    [InlineData(null, "--G")]
    [InlineData(0f, "--G")]
    [InlineData(10f, "--G")]
    [InlineData(520f, "0.5G")]
    [InlineData(1725f, "1.7G")]
    [InlineData(5677.2f, "5.7G")]
    public void FormatClock_FormatsInGigahertz(float? input, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatClock(input));
    }

    [Theory]
    [InlineData(null, "--%")]
    [InlineData(-5f, "0%")]
    [InlineData(15.6f, "16%")]
    [InlineData(120f, "100%")]
    public void FormatLoad_ClampsToZeroThroughHundred(float? input, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatLoad(input));
    }

    [Fact]
    public void GetAccentKind_ClassifiesCpuIntelAndDiscreteGpu()
    {
        var cpu = new DeviceMetrics("cpu:0", "CPU", "Intel Core i9-14900K", false, 50, 40, 5400, 10);
        var intelGpu = new DeviceMetrics("gpu:1", "UHD770", "Intel(R) UHD Graphics 770", true, null, 0, null, 0, true);
        var arcGpu = new DeviceMetrics("gpu:2", "Arc", "Intel(R) Arc(TM) Graphics", true, 46, 4.2f, 800, 8);
        var nvGpu = new DeviceMetrics("gpu:3", "5060Ti", "NVIDIA GeForce RTX 5060 Ti", true, 34, 15, 1700, 5);

        Assert.Equal(DeviceAccentKind.Cpu, HardwareFormatter.GetAccentKind(cpu));
        Assert.Equal(DeviceAccentKind.IntelGpu, HardwareFormatter.GetAccentKind(intelGpu));
        Assert.Equal(DeviceAccentKind.IntelGpu, HardwareFormatter.GetAccentKind(arcGpu));
        Assert.Equal(DeviceAccentKind.DiscreteGpu, HardwareFormatter.GetAccentKind(nvGpu));
    }

    [Theory]
    [InlineData(0L, "0.0")]
    [InlineData(26_414_048_870L, "24.6")]
    [InlineData(109_521_666_048L, "102")]
    public void FormatGigabytesCompactValue_SwitchesPrecisionAt100Gb(long bytes, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatGigabytesCompactValue(bytes));
    }

    [Theory]
    [InlineData(0.0, "0", "K/s")]
    [InlineData(400.0, "0", "K/s")]
    [InlineData(850 * 1024.0, "850", "K/s")]
    [InlineData(12.4 * 1024.0 * 1024.0, "12.4", "M/s")]
    [InlineData(125.0 * 1024.0 * 1024.0, "125", "M/s")]
    [InlineData(1.25 * 1024.0 * 1024.0 * 1024.0, "1.3", "G/s")]
    public void FormatNetworkSpeedParts_ScalesCleanly(double bps, string expectedVal, string expectedUnit)
    {
        var (val, unit) = HardwareFormatter.FormatNetworkSpeedParts(bps);
        Assert.Equal(expectedVal, val);
        Assert.Equal(expectedUnit, unit);
    }

    [Theory]
    [InlineData(null, "计算中")]
    [InlineData(0, "计算中")]
    [InlineData(2700, "45 分钟")]
    [InlineData(15600, "4 小时 20 分")]
    public void FormatRemainingTime_FormatsHoursAndMinutes(int? seconds, string expected)
    {
        Assert.Equal(expected, HardwareFormatter.FormatRemainingTime(seconds));
    }
}
