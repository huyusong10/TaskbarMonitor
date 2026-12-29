using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.Reflection;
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
    private static readonly int[] RefreshIntervalsMs = [1000, 2000, 3000];
    private static readonly int[] TempThresholdsC = [75, 80, 85, 90];

    private Mutex? _singleInstanceMutex;
    private AppConfig _config = null!;
    private HardwareMonitorService _monitorService = null!;
    private TaskbarTracker _taskbarTracker = null!;
    private NativeContextMenu _nativeMenu = null!;
    private OverlayBarWindow _overlayWindow = null!;
    private WinForms.NotifyIcon _trayIcon = null!;
    private Icon? _appIcon;

    private CancellationTokenSource? _pollingCts;
    private HardwareSnapshot? _latestSnapshot;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        RegisterGlobalExceptionHandlers();
        NativeContextMenu.EnableSystemThemeMenus();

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
        _nativeMenu = new NativeContextMenu();

        _appIcon = LoadEmbeddedAppIcon();
        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "TaskbarMonitor 硬件监控",
            Visible = true
        };
        // 托盘右键同样走 Win32 原生弹出菜单，与常驻条右键视觉和选项 100% 统一
        _trayIcon.MouseUp += (_, args) =>
        {
            if (args.Button == WinForms.MouseButtons.Right)
            {
                ShowNativeMenuAt(WinForms.Cursor.Position);
            }
        };

        _overlayWindow = new OverlayBarWindow(_config, ShowNativeMenuAt, RestoreAfterExplorerRestart);
        _overlayWindow.Show();

        _taskbarTracker.EnvironmentChanged += OnEnvironmentChanged;
        _taskbarTracker.TaskbarZOrderPossiblyChanged += OnTaskbarZOrderPossiblyChanged;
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

    private void RestoreAfterExplorerRestart()
    {
        AppLogger.Info("检测到 Explorer 重启（TaskbarCreated），正在恢复托盘图标、任务栏贴合与事件钩子");
        _taskbarTracker.EnsureExplorerHookAttached();
        _trayIcon.Visible = false;
        _trayIcon.Visible = true;
    }

    private void OnEnvironmentChanged()
    {
        Dispatcher.BeginInvoke(() => _overlayWindow.RefreshThemeAndPosition(), DispatcherPriority.Background);
    }

    private void OnTaskbarZOrderPossiblyChanged()
    {
        Dispatcher.BeginInvoke(() => _overlayWindow.HandleTaskbarZOrderSignal(), DispatcherPriority.Send);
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
                    () =>
                    {
                        _taskbarTracker.EnsureExplorerHookAttached();
                        _overlayWindow.UpdateSnapshot(snapshot);
                    },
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

    private void ShowNativeMenuAt(System.Drawing.Point screenPoint)
    {
        _nativeMenu.ShowAt(screenPoint, BuildNativeMenu);
    }

    private void BuildNativeMenu(NativeContextMenu.MenuBuilder menu)
    {
        // 1. 显示设备
        menu.AddSubMenu("显示设备", sub =>
        {
            sub.AddItem("CPU", () =>
            {
                _config.ShowCpu = !_config.ShowCpu;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ShowCpu);

            var knownGpus = _latestSnapshot?.Gpus ?? [];
            if (knownGpus.Count > 0)
            {
                sub.AddSeparator();
                foreach (var gpu in knownGpus)
                {
                    string gpuId = gpu.Id;
                    sub.AddItem($"{gpu.ShortName}（{gpu.FullName}）", () =>
                    {
                        if (!_config.HiddenGpuIds.Add(gpuId))
                        {
                            _config.HiddenGpuIds.Remove(gpuId);
                        }
                        _config.Save();
                        _overlayWindow.RerenderCurrent();
                    }, isChecked: !_config.HiddenGpuIds.Contains(gpuId));
                }
            }
        });

        // 2. 刷新频率
        menu.AddSubMenu("刷新频率", sub =>
        {
            foreach (int ms in RefreshIntervalsMs)
            {
                int interval = ms;
                sub.AddItem($"{interval / 1000} 秒", () =>
                {
                    _config.RefreshIntervalMs = interval;
                    _config.Save();
                }, isChecked: _config.RefreshIntervalMs == interval);
            }
        });

        // 3. 高温提醒阈值
        menu.AddSubMenu("高温提醒阈值", sub =>
        {
            foreach (int threshold in TempThresholdsC)
            {
                int t = threshold;
                sub.AddItem($"{t}°C", () =>
                {
                    _config.HighTempThresholdC = t;
                    _config.Save();
                    _overlayWindow.RerenderCurrent();
                }, isChecked: _config.HighTempThresholdC == t);
            }
        });

        // 4. 显示屏幕
        menu.AddSubMenu("显示屏幕", sub =>
        {
            sub.AddItem("自动跟随主显示器", () =>
            {
                _config.TargetMonitorDeviceName = null;
                _config.HorizontalOffsetDip = 8;
                _config.Save();
                _overlayWindow.RefreshThemeAndPosition();
            }, isChecked: string.IsNullOrWhiteSpace(_config.TargetMonitorDeviceName));

            var taskbars = TaskbarTracker.EnumerateTaskbars();
            if (taskbars.Count > 0)
            {
                sub.AddSeparator();
                foreach (var tb in taskbars)
                {
                    string devName = tb.DeviceName;
                    sub.AddItem(tb.DisplayLabel, () =>
                    {
                        _config.TargetMonitorDeviceName = devName;
                        _config.HorizontalOffsetDip = 8;
                        _config.Save();
                        _overlayWindow.RefreshThemeAndPosition();
                    }, isChecked: string.Equals(_config.TargetMonitorDeviceName, devName, StringComparison.OrdinalIgnoreCase));
                }
            }
        });

        menu.AddSeparator();

        // 5. 位置与行为
        menu.AddItem("锁定位置（取消后可左键左右拖动）", () =>
        {
            _config.LockPosition = !_config.LockPosition;
            _config.Save();
        }, isChecked: _config.LockPosition);

        menu.AddItem("重置到左下角", () =>
        {
            _config.HorizontalOffsetDip = 8;
            _config.Save();
            _overlayWindow.RefreshThemeAndPosition();
        });

        menu.AddItem("全屏时自动隐藏", () =>
        {
            _config.HideOnFullscreen = !_config.HideOnFullscreen;
            _config.Save();
            _overlayWindow.RefreshThemeAndPosition();
        }, isChecked: _config.HideOnFullscreen);

        menu.AddItem("开机静默自启", () =>
        {
            bool target = !StartupManager.IsEnabled();
            if (!StartupManager.SetEnabled(target, out string err))
            {
                MessageBox.Show($"设置开机自启失败：{err}", "TaskbarMonitor",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }, isChecked: StartupManager.IsEnabled());

        menu.AddSeparator();

        // 6. 诊断与退出
        menu.AddItem("传感器与驱动状态", () =>
        {
            string info = _latestSnapshot?.DiagnosticSummary ?? "正在初始化采集服务，请稍候重试。";
            if (!_monitorService.IsPawnIoInstalled)
            {
                info += "\n\n提示：当前系统未检测到 PawnIO 驱动，请运行 winget install -e --id namazso.PawnIO 安装后重启本程序。";
            }
            MessageBox.Show(info, "TaskbarMonitor 传感器状态", MessageBoxButton.OK, MessageBoxImage.Information);
        });

        menu.AddItem("打开日志目录", () =>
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
        });

        menu.AddSeparator();
        menu.AddItem("退出", Shutdown);
    }

    /// <summary>
    /// 从程序集内嵌资源加载棱镜芯片多尺寸图标，与 exe 文件图标保持单一真相源
    /// </summary>
    private static Icon LoadEmbeddedAppIcon()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("TaskbarMonitor.app.ico");
            if (stream is not null)
            {
                return new Icon(stream, new System.Drawing.Size(32, 32));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("加载内嵌 app.ico 失败，尝试回退可执行文件图标", ex);
        }

        if (!string.IsNullOrEmpty(Environment.ProcessPath))
        {
            var extracted = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
            if (extracted is not null) return extracted;
        }

        return SystemIcons.Application;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Info("TaskbarMonitor 正常退出");

        _pollingCts?.Cancel();
        _pollingCts?.Dispose();

        _taskbarTracker?.Dispose();
        _monitorService?.Dispose();
        _nativeMenu?.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _appIcon?.Dispose();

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
