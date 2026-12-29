using System.IO;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using Xunit;

namespace TaskbarMonitor.Tests;

public sealed class AppConfigTests : IDisposable
{
    private readonly string _tempDir;

    public AppConfigTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"TaskbarMonitor_Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsAllSettings()
    {
        string path = Path.Combine(_tempDir, "config.json");
        var original = new AppConfig
        {
            ShowCpu = false,
            ShowRam = false,
            ShowNet = false,
            DockAlignment = TaskbarDockAlignment.Right,
            BarStyle = TaskbarBarStyle.Compact,
            ColorTheme = TaskbarColorTheme.SemanticColor,
            RefreshIntervalMs = 2000,
            HighTempThresholdC = 85,
            TargetMonitorDeviceName = @"\\.\DISPLAY2",
            HorizontalOffsetDip = 24,
            LockPosition = false,
            HiddenGpuIds = ["gpu:intel:0"]
        };

        original.Save(path);
        var loaded = AppConfig.Load(path);

        Assert.False(loaded.ShowCpu);
        Assert.False(loaded.ShowRam);
        Assert.False(loaded.ShowNet);
        Assert.Equal(TaskbarDockAlignment.Right, loaded.DockAlignment);
        Assert.Equal(TaskbarBarStyle.Compact, loaded.BarStyle);
        Assert.Equal(TaskbarColorTheme.SemanticColor, loaded.ColorTheme);
        Assert.Equal(2000, loaded.RefreshIntervalMs);
        Assert.Equal(85, loaded.HighTempThresholdC);
        Assert.Equal(@"\\.\DISPLAY2", loaded.TargetMonitorDeviceName);
        Assert.Equal(24, loaded.HorizontalOffsetDip);
        Assert.False(loaded.LockPosition);
        // 验证隐藏 GPU 集合保持大小写不敏感匹配
        Assert.Contains("GPU:INTEL:0", loaded.HiddenGpuIds);
    }

    [Fact]
    public void Load_NormalizesOutOfRangeValues()
    {
        string path = Path.Combine(_tempDir, "invalid_values.json");
        File.WriteAllText(path, """
            {
              "RefreshIntervalMs": 50,
              "HighTempThresholdC": 300,
              "HorizontalOffsetDip": -100
            }
            """);

        var cfg = AppConfig.Load(path);

        Assert.Equal(1000, cfg.RefreshIntervalMs);
        Assert.Equal(80, cfg.HighTempThresholdC);
        Assert.Equal(8, cfg.HorizontalOffsetDip);
        Assert.Equal(TaskbarColorTheme.SolidBadge, cfg.ColorTheme);
    }

    [Fact]
    public void Load_LegacyJsonWithRemovedHideOnFullscreen_LoadsCleanly()
    {
        string path = Path.Combine(_tempDir, "legacy.json");
        File.WriteAllText(path, """
            {
              "ShowCpu": true,
              "HideOnFullscreen": false,
              "RefreshIntervalMs": 2000
            }
            """);

        var cfg = AppConfig.Load(path);

        Assert.True(cfg.ShowCpu);
        Assert.Equal(2000, cfg.RefreshIntervalMs);
    }

    [Fact]
    public void Load_CorruptedJson_FallsBackToDefaults()
    {
        string path = Path.Combine(_tempDir, "corrupted.json");
        File.WriteAllText(path, "{ not valid json");

        AppLogger.SuppressFileWriteForTests = true;
        try
        {
            var cfg = AppConfig.Load(path);

            Assert.True(cfg.ShowCpu);
            Assert.Equal(1000, cfg.RefreshIntervalMs);
            Assert.Equal(80, cfg.HighTempThresholdC);
        }
        finally
        {
            AppLogger.SuppressFileWriteForTests = false;
        }
    }

    [Fact]
    public void ResolveConfigFilePath_PrefersPortableConfigWhenPresentNextToExe()
    {
        // 程序目录不存在 config.json 时回退到默认 %LocalAppData% 路径
        string withoutPortable = AppConfig.ResolveConfigFilePath(explicitFilePath: null, processDirectory: _tempDir);
        Assert.Equal(AppConfig.DefaultConfigFilePath, withoutPortable);

        // 程序目录放置 config.json 后立即切换为便携路径
        string portablePath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(portablePath, "{}");
        string withPortable = AppConfig.ResolveConfigFilePath(explicitFilePath: null, processDirectory: _tempDir);
        Assert.Equal(portablePath, withPortable);

        // 显式指定路径优先级最高
        string explicitPath = Path.Combine(_tempDir, "custom.json");
        Assert.Equal(explicitPath, AppConfig.ResolveConfigFilePath(explicitFilePath: explicitPath, processDirectory: _tempDir));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
