using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;
using TaskbarMonitor.UI;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using WinForms = System.Windows.Forms;

namespace TaskbarMonitor;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "WPF Application 生命周期由框架托管，所有可释放字段统一在 OnExit 中释放")]
public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private AppConfig _config = null!;
    private HardwareMonitorService _monitorService = null!;
    private TaskbarTracker _taskbarTracker = null!;
    private OverlayBarWindow _overlayWindow = null!;
    private WinForms.NotifyIcon _trayIcon = null!;
    private WinForms.ContextMenuStrip _sharedMenu = null!;
    private Icon? _generatedIcon;

    private CancellationTokenSource? _pollingCts;
    private HardwareSnapshot? _latestSnapshot;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        RegisterGlobalExceptionHandlers();

        // 单实例互斥，避免重复启动产生重叠浮窗
        _singleInstanceMutex = new Mutex(true, @"Local\TaskbarMonitor_SingleInstance_v1", out bool createdNew);
        if (!createdNew)
        {
            AppLogger.Info("检测到已有运行中实例，当前进程退出");
            Shutdown();
            return;
        }

        AppLogger.Info($"TaskbarMonitor 启动 (Process={Environment.ProcessPath})");

        _config = AppConfig.Load();
        _monitorService = new HardwareMonitorService();
        _taskbarTracker = new TaskbarTracker();

        _sharedMenu = new WinForms.ContextMenuStrip();
        _sharedMenu.Opening += (_, _) => RebuildMenuItems();

        _generatedIcon = CreateTrayIcon();
        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "TaskbarMonitor 硬件监控",
            Visible = true,
            ContextMenuStrip = _sharedMenu
        };

        _overlayWindow = new OverlayBarWindow(_config, ShowSharedMenuAt, RestoreTrayIconAfterExplorerRestart);
        _overlayWindow.Show();

        _taskbarTracker.EnvironmentChanged += OnEnvironmentChanged;
        _taskbarTracker.StartTracking();

        _pollingCts = new CancellationTokenSource();
        _ = RunPollingLoopAsync(_pollingCts.Token);
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Error("UI 线程未处理异常", args.Exception);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                AppLogger.Error("AppDomain 未处理异常", ex);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Error("后台任务未观察异常", args.Exception);
            args.SetObserved();
        };
    }

    private void RestoreTrayIconAfterExplorerRestart()
    {
        AppLogger.Info("检测到 Explorer 重启（TaskbarCreated），正在恢复托盘图标与任务栏贴合");
        _trayIcon.Visible = false;
        _trayIcon.Visible = true;
    }

    private void OnEnvironmentChanged()
    {
        Dispatcher.BeginInvoke(() => _overlayWindow.RefreshThemeAndPosition(), DispatcherPriority.Background);
    }

    private async Task RunPollingLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Run(() => _monitorService.Initialize(), ct);

            while (!ct.IsCancellationRequested)
            {
                var snapshot = await Task.Run(() => _monitorService.Collect(), ct);
                _latestSnapshot = snapshot;

                await Dispatcher.InvokeAsync(
                    () => _overlayWindow.UpdateSnapshot(snapshot),
                    DispatcherPriority.Normal,
                    ct);

                await Task.Delay(_config.RefreshIntervalMs, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            AppLogger.Error("硬件监控后台采样循环异常中止", ex);
            await Dispatcher.InvokeAsync(() =>
                MessageBox.Show($"硬件监控后台采样异常：{ex.Message}\n详情已写入日志：{AppLogger.LogFilePath}",
                    "TaskbarMonitor", MessageBoxButton.OK, MessageBoxImage.Warning));
        }
    }

    private void ShowSharedMenuAt(System.Drawing.Point screenPoint)
    {
        // 透明浮窗带 WS_EX_NOACTIVATE，显式将菜单句柄置为前台以确保点击外部时自动收起
        RebuildMenuItems();
        _sharedMenu.Show(screenPoint);
        if (_sharedMenu.IsHandleCreated)
        {
            NativeMethods.SetForegroundWindow(_sharedMenu.Handle);
        }
    }

    /// <summary>
    /// 常驻条右键与系统托盘右键共用同一套动态菜单，确保配置项始终同步
    /// </summary>
    private void RebuildMenuItems()
    {
        _sharedMenu.Items.Clear();

        // 1. 显示设备
        var devicesMenu = new WinForms.ToolStripMenuItem("显示设备");
        var cpuItem = new WinForms.ToolStripMenuItem("CPU")
        {
            Checked = _config.ShowCpu,
            CheckOnClick = false
        };
        cpuItem.Click += (_, _) =>
        {
            _config.ShowCpu = !_config.ShowCpu;
            _config.Save();
            _overlayWindow.RerenderCurrent();
        };
        devicesMenu.DropDownItems.Add(cpuItem);

        var knownGpus = _latestSnapshot?.Gpus ?? [];
        if (knownGpus.Count > 0)
        {
            devicesMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());
            foreach (var gpu in knownGpus)
            {
                string gpuId = gpu.Id;
                var gpuItem = new WinForms.ToolStripMenuItem($"{gpu.ShortName}（{gpu.FullName}）")
                {
                    Checked = !_config.HiddenGpuIds.Contains(gpuId),
                    CheckOnClick = false
                };
                gpuItem.Click += (_, _) =>
                {
                    if (!_config.HiddenGpuIds.Add(gpuId))
                    {
                        _config.HiddenGpuIds.Remove(gpuId);
                    }
                    _config.Save();
                    _overlayWindow.RerenderCurrent();
                };
                devicesMenu.DropDownItems.Add(gpuItem);
            }
        }
        _sharedMenu.Items.Add(devicesMenu);

        // 2. 刷新间隔
        var intervalMenu = new WinForms.ToolStripMenuItem("刷新频率");
        foreach (int ms in new[] { 1000, 2000, 3000 })
        {
            var item = new WinForms.ToolStripMenuItem($"{ms / 1000} 秒")
            {
                Checked = _config.RefreshIntervalMs == ms
            };
            item.Click += (_, _) =>
            {
                _config.RefreshIntervalMs = ms;
                _config.Save();
            };
            intervalMenu.DropDownItems.Add(item);
        }
        _sharedMenu.Items.Add(intervalMenu);

        // 3. 高温提醒阈值
        var tempMenu = new WinForms.ToolStripMenuItem("高温提醒阈值");
        foreach (int threshold in new[] { 75, 80, 85, 90 })
        {
            var item = new WinForms.ToolStripMenuItem($"{threshold}°C")
            {
                Checked = _config.HighTempThresholdC == threshold
            };
            item.Click += (_, _) =>
            {
                _config.HighTempThresholdC = threshold;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            };
            tempMenu.DropDownItems.Add(item);
        }
        _sharedMenu.Items.Add(tempMenu);

        // 4. 显示屏幕
        var monitorMenu = new WinForms.ToolStripMenuItem("显示屏幕");
        var primaryAuto = new WinForms.ToolStripMenuItem("自动跟随主显示器")
        {
            Checked = string.IsNullOrWhiteSpace(_config.TargetMonitorDeviceName)
        };
        primaryAuto.Click += (_, _) =>
        {
            _config.TargetMonitorDeviceName = null;
            _config.HorizontalOffsetDip = 8;
            _config.Save();
            _overlayWindow.RefreshThemeAndPosition();
        };
        monitorMenu.DropDownItems.Add(primaryAuto);

        var taskbars = TaskbarTracker.EnumerateTaskbars();
        if (taskbars.Count > 0)
        {
            monitorMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());
            foreach (var tb in taskbars)
            {
                string devName = tb.DeviceName;
                var monItem = new WinForms.ToolStripMenuItem(tb.DisplayLabel)
                {
                    Checked = string.Equals(_config.TargetMonitorDeviceName, devName, StringComparison.OrdinalIgnoreCase)
                };
                monItem.Click += (_, _) =>
                {
                    _config.TargetMonitorDeviceName = devName;
                    _config.HorizontalOffsetDip = 8;
                    _config.Save();
                    _overlayWindow.RefreshThemeAndPosition();
                };
                monitorMenu.DropDownItems.Add(monItem);
            }
        }
        _sharedMenu.Items.Add(monitorMenu);

        _sharedMenu.Items.Add(new WinForms.ToolStripSeparator());

        // 5. 位置控制
        var lockPosItem = new WinForms.ToolStripMenuItem("锁定位置（取消后可左键左右拖动）")
        {
            Checked = _config.LockPosition
        };
        lockPosItem.Click += (_, _) =>
        {
            _config.LockPosition = !_config.LockPosition;
            _config.Save();
        };
        _sharedMenu.Items.Add(lockPosItem);

        var resetPosItem = new WinForms.ToolStripMenuItem("重置到左下角");
        resetPosItem.Click += (_, _) =>
        {
            _config.HorizontalOffsetDip = 8;
            _config.Save();
            _overlayWindow.RefreshThemeAndPosition();
        };
        _sharedMenu.Items.Add(resetPosItem);

        var hideFsItem = new WinForms.ToolStripMenuItem("全屏时自动隐藏")
        {
            Checked = _config.HideOnFullscreen
        };
        hideFsItem.Click += (_, _) =>
        {
            _config.HideOnFullscreen = !_config.HideOnFullscreen;
            _config.Save();
            _overlayWindow.RefreshThemeAndPosition();
        };
        _sharedMenu.Items.Add(hideFsItem);

        // 6. 开机静默自启
        var startupItem = new WinForms.ToolStripMenuItem("开机静默自启")
        {
            Checked = StartupManager.IsEnabled()
        };
        startupItem.Click += (_, _) =>
        {
            bool target = !StartupManager.IsEnabled();
            if (!StartupManager.SetEnabled(target, out string err))
            {
                MessageBox.Show($"设置开机自启失败：{err}", "TaskbarMonitor",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        _sharedMenu.Items.Add(startupItem);

        _sharedMenu.Items.Add(new WinForms.ToolStripSeparator());

        // 7. 诊断与日志
        var diagItem = new WinForms.ToolStripMenuItem("传感器与驱动状态");
        diagItem.Click += (_, _) =>
        {
            string info = _latestSnapshot?.DiagnosticSummary ?? "正在初始化采集服务，请稍候重试。";
            if (!_monitorService.IsPawnIoInstalled)
            {
                info += "\n\n提示：当前系统未检测到 PawnIO 驱动，请运行 winget install -e --id namazso.PawnIO 安装后重启本程序。";
            }
            MessageBox.Show(info, "TaskbarMonitor 传感器状态", MessageBoxButton.OK, MessageBoxImage.Information);
        };
        _sharedMenu.Items.Add(diagItem);

        var openLogDirItem = new WinForms.ToolStripMenuItem("打开日志目录");
        openLogDirItem.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(AppLogger.LogDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", AppLogger.LogDirectory) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("打开日志目录失败", ex);
            }
        };
        _sharedMenu.Items.Add(openLogDirItem);

        // 8. 退出
        var exitItem = new WinForms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Shutdown();
        _sharedMenu.Items.Add(exitItem);
    }

    private static Icon CreateTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);

        using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(255, 32, 120, 214));
        using var pen = new Pen(System.Drawing.Color.White, 2.2f);
        g.FillRectangle(bgBrush, 5, 5, 22, 22);
        g.DrawRectangle(pen, 9, 9, 14, 14);
        using var coreBrush = new SolidBrush(System.Drawing.Color.White);
        g.FillRectangle(coreBrush, 13, 13, 6, 6);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Info("TaskbarMonitor 正常退出");

        _pollingCts?.Cancel();
        _pollingCts?.Dispose();

        _taskbarTracker?.Dispose();
        _monitorService?.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _sharedMenu?.Dispose();
        _generatedIcon?.Dispose();

        try
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        catch
        {
            // 非本线程持有时忽略
        }
        _singleInstanceMutex?.Dispose();

        base.OnExit(e);
    }
}
