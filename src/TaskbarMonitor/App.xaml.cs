using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;
using TaskbarMonitor.UI;

namespace TaskbarMonitor;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "WPF Application 生命周期由框架托管，所有可释放字段统一在 OnExit 中释放")]
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\TaskbarMonitor_SingleInstance_v1";
    private const string ActivateEventName = @"Local\TaskbarMonitor_ActivateEvent_v1";

    private static readonly int[] RefreshIntervalsMs = [1000, 2000, 3000];
    private static readonly int[] TempThresholdsC = [75, 80, 85, 90];

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private Task? _activateListenerTask;
    private readonly SemaphoreSlim _pollWakeup = new(0, 1);
    private AppConfig _config = null!;
    private HardwareMonitorService _monitorService = null!;
    private TaskbarTracker _taskbarTracker = null!;
    private NativeContextMenu _nativeMenu = null!;
    private OverlayBarWindow _overlayWindow = null!;
    private DetailPopoverWindow _detailPopover = null!;

    private CancellationTokenSource? _pollingCts;
    private HardwareSnapshot? _latestSnapshot;
    private volatile bool _isDetailOpen;
    private volatile int _refreshIntervalMs = 1000;
    // 缓存开机自启状态，避免每次右键弹出菜单在 UI 线程同步拉起 schtasks.exe 导致严重卡顿
    private volatile bool _isStartupEnabled;
    private int _envRefreshPending;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 常驻条为 1fps 平面文字渲染，使用进程级软件渲染可避免 WPF 加载约 147MB 显卡 D3D9 着色器编译模块并降低常驻内存，
        // 同时防止笔记本上 WPF 持有硬件 D3D 上下文干扰独显休眠
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);
        RegisterGlobalExceptionHandlers();
        NativeContextMenu.EnableSystemThemeMenus();

        // 无托盘架构防失联：单实例互斥 + 再次双击 exe 唤出并复位已有实例
        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstanceToReveal();
            Shutdown();
            return;
        }

        AppLogger.Info($"TaskbarMonitor 启动 (Process={Environment.ProcessPath})");

        _config = AppConfig.Load();
        _refreshIntervalMs = _config.RefreshIntervalMs;
        _monitorService = new HardwareMonitorService();
        _taskbarTracker = new TaskbarTracker();
        _nativeMenu = new NativeContextMenu();

        _detailPopover = new DetailPopoverWindow(
            _config,
            ShowNativeMenuAt,
            isOpen => _isDetailOpen = isOpen);

        _overlayWindow = new OverlayBarWindow(
            _config,
            ShowNativeMenuAt,
            RestoreAfterExplorerRestart,
            ToggleDetailPopover,
            () => _detailPopover.WindowHandle);
        _overlayWindow.Show();

        _taskbarTracker.EnvironmentChanged += OnEnvironmentChanged;
        _taskbarTracker.TaskbarZOrderPossiblyChanged += OnTaskbarZOrderPossiblyChanged;
        _taskbarTracker.StartTracking();

        _pollingCts = new CancellationTokenSource();
        StartActivateSignalListener(_pollingCts.Token);
        _ = Task.Run(() => _isStartupEnabled = StartupManager.IsEnabled(), _pollingCts.Token);
        _ = RunPollingLoopAsync(_pollingCts.Token);
    }

    private static void SignalExistingInstanceToReveal()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ActivateEventName);
            ev.Set();
        }
        catch
        {
            // 已有实例正在退出或尚未注册事件，直接忽略
        }
    }

    private void StartActivateSignalListener(CancellationToken ct)
    {
        try
        {
            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateListenerTask = Task.Run(() =>
            {
                WaitHandle[] handles = [_activateEvent, ct.WaitHandle];
                while (!ct.IsCancellationRequested)
                {
                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled != 0) break;

                    AppLogger.Info("收到二次启动唤出信号，正在复位并前置显示常驻条");
                    Dispatcher.BeginInvoke(() => _overlayWindow.ForceRevealAndReset());
                }
            }, ct);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("注册二次启动唤出监听失败", ex);
        }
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
        AppLogger.Info("检测到 Explorer 重启（TaskbarCreated），正在恢复任务栏贴合与事件钩子");
        _taskbarTracker.EnsureExplorerHookAttached();
    }

    private void OnEnvironmentChanged()
    {
        if (Interlocked.Exchange(ref _envRefreshPending, 1) != 0) return;

        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _envRefreshPending, 0);
            _overlayWindow.RefreshThemeAndPosition();
        }, DispatcherPriority.Normal);
    }

    private void OnTaskbarZOrderPossiblyChanged()
    {
        // WINEVENT_OUTOFCONTEXT 已运行在 UI 线程上：直接同步执行微秒级 Z-order 纠偏，消除调度排队导致的可见闪烁
        if (Dispatcher.CheckAccess())
        {
            _overlayWindow.HandleTaskbarZOrderSignalImmediate();
        }
        else
        {
            Dispatcher.BeginInvoke(() => _overlayWindow.HandleTaskbarZOrderSignalImmediate(), DispatcherPriority.Normal);
        }
    }

    private void ToggleDetailPopover()
    {
        if (_detailPopover.IsOpen)
        {
            _detailPopover.HidePopover();
            return;
        }

        // 防止点击常驻条关闭面板时因 Deactivated 抢先触发而导致瞬间又重新弹开
        if (_detailPopover.WasJustClosed)
        {
            return;
        }

        _detailPopover.ShowAnchoredTo(_overlayWindow, _latestSnapshot);

        // 展开瞬间立即在后台按需补采扩展详情（isAdHocRefresh=true 避免重置网速基准或向 60s 历史塞重复点）
        _ = Task.Run(() =>
        {
            var detailed = _monitorService.Collect(includeDetails: true, isAdHocRefresh: true);
            _latestSnapshot = detailed;
            Dispatcher.BeginInvoke(() =>
            {
                _overlayWindow.UpdateSnapshot(detailed);
                _detailPopover.UpdateIfOpen(detailed, _overlayWindow);
            });
        });
    }

    private async Task RunPollingLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Run(() => _monitorService.Initialize(), ct);

            while (!ct.IsCancellationRequested)
            {
                bool needDetails = _isDetailOpen;
                var snapshot = await Task.Run(() => _monitorService.Collect(includeDetails: needDetails), ct);
                _latestSnapshot = snapshot;

                await Dispatcher.InvokeAsync(
                    () =>
                    {
                        _taskbarTracker.EnsureExplorerHookAttached();
                        _overlayWindow.UpdateSnapshot(snapshot);
                        _detailPopover.UpdateIfOpen(snapshot, _overlayWindow);
                    },
                    DispatcherPriority.Normal,
                    ct);

                // 等待当前采样周期，支持右键修改刷新率后立即唤醒生效
                _ = await _pollWakeup.WaitAsync(_refreshIntervalMs, ct);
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

    private void ShowNativeMenuAt(NativeMethods.POINT screenPoint)
    {
        _detailPopover.HidePopover();
        // 右键菜单弹出期间暂停常驻条自动置顶，防止 Z-order 守卫把条体顶到系统菜单上方
        _overlayWindow.SetZOrderGuardPaused(true);
        try
        {
            _nativeMenu.ShowAt(screenPoint, BuildNativeMenu);
        }
        finally
        {
            _overlayWindow.SetZOrderGuardPaused(false);
            _overlayWindow.HandleTaskbarZOrderSignalImmediate();
        }
    }

    /// <summary>
    /// 统计当前可见监控项数量，无托盘架构下禁止隐藏最后 1 项以防界面消失无法操作
    /// </summary>
    private int CountEnabledItems()
    {
        int count = 0;
        if (_config.ShowCpu) count++;
        if (_config.ShowRam) count++;
        if (_config.ShowNet) count++;
        foreach (var gpu in _latestSnapshot?.Gpus ?? [])
        {
            if (!_config.HiddenGpuIds.Contains(gpu.Id)) count++;
        }
        return count;
    }

    private void BuildNativeMenu(NativeContextMenu.MenuBuilder menu)
    {
        // 1. 显示信息项（全部可单独开关，保底至少保留 1 项）
        menu.AddSubMenu("显示内容", sub =>
        {
            sub.AddItem("CPU（温度、功耗、频率、占用）", () =>
            {
                if (_config.ShowCpu && CountEnabledItems() <= 1) return;
                _config.ShowCpu = !_config.ShowCpu;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ShowCpu);

            sub.AddItem("内存 RAM（实际占用、提交页）", () =>
            {
                if (_config.ShowRam && CountEnabledItems() <= 1) return;
                _config.ShowRam = !_config.ShowRam;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ShowRam);

            sub.AddItem("实时网速（下载、上传）", () =>
            {
                if (_config.ShowNet && CountEnabledItems() <= 1) return;
                _config.ShowNet = !_config.ShowNet;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ShowNet);

            var knownGpus = _latestSnapshot?.Gpus ?? [];
            if (knownGpus.Count > 0)
            {
                sub.AddSeparator();
                foreach (var gpu in knownGpus)
                {
                    string gpuId = gpu.Id;
                    bool isShown = !_config.HiddenGpuIds.Contains(gpuId);
                    sub.AddItem($"{gpu.ShortName}（{gpu.FullName}）", () =>
                    {
                        if (isShown && CountEnabledItems() <= 1) return;
                        if (!_config.HiddenGpuIds.Add(gpuId))
                        {
                            _config.HiddenGpuIds.Remove(gpuId);
                        }
                        _config.Save();
                        _overlayWindow.RerenderCurrent();
                    }, isChecked: isShown);
                }
            }
        });

        // 2. 停靠位置（靠左左下角 / 靠右托盘左侧）
        menu.AddSubMenu("停靠位置", sub =>
        {
            sub.AddItem("靠左（任务栏左下角）", () =>
            {
                _config.DockAlignment = TaskbarDockAlignment.Left;
                _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
                _config.Save();
                _overlayWindow.RefreshThemeAndPosition();
            }, isChecked: _config.DockAlignment == TaskbarDockAlignment.Left);

            sub.AddItem("靠右（系统托盘左侧）", () =>
            {
                _config.DockAlignment = TaskbarDockAlignment.Right;
                _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
                _config.Save();
                _overlayWindow.RefreshThemeAndPosition();
            }, isChecked: _config.DockAlignment == TaskbarDockAlignment.Right);

            sub.AddSeparator();
            sub.AddItem("锁定位置（取消后可左键左右拖动）", () =>
            {
                _config.LockPosition = !_config.LockPosition;
                _config.Save();
            }, isChecked: _config.LockPosition);

            sub.AddItem("重置默认边距", () =>
            {
                _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
                _config.Save();
                _overlayWindow.RefreshThemeAndPosition();
            });
        });

        // 3. 外观样式（标准仪表槽 / 醒目大字 / 极简窄栏）
        menu.AddSubMenu("外观样式", sub =>
        {
            sub.AddItem("标准仪表槽（全项加进度条）", () =>
            {
                _config.BarStyle = TaskbarBarStyle.Standard;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.BarStyle == TaskbarBarStyle.Standard);

            sub.AddItem("醒目大字（高对比无进度条）", () =>
            {
                _config.BarStyle = TaskbarBarStyle.HighContrast;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.BarStyle == TaskbarBarStyle.HighContrast);

            sub.AddItem("极简窄栏（紧凑适配托盘左侧）", () =>
            {
                _config.BarStyle = TaskbarBarStyle.Compact;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.BarStyle == TaskbarBarStyle.Compact);
        });

        // 4. 配色主题（与版式解耦，4 套主题自由组合，默认实心彩标）
        menu.AddSubMenu("配色主题", sub =>
        {
            sub.AddItem("实心彩标（高对比，默认）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.SolidBadge;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ColorTheme == TaskbarColorTheme.SolidBadge);

            sub.AddItem("墨曜深舱（深色强反差）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.Obsidian;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ColorTheme == TaskbarColorTheme.Obsidian);

            sub.AddItem("全彩语义（核心数字着色）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.SemanticColor;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ColorTheme == TaskbarColorTheme.SemanticColor);

            sub.AddItem("赛博冷青（深舱配顶光条）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.CyberCyan;
                _config.Save();
                _overlayWindow.RerenderCurrent();
            }, isChecked: _config.ColorTheme == TaskbarColorTheme.CyberCyan);
        });

        // 5. 刷新频率
        menu.AddSubMenu("刷新频率", sub =>
        {
            foreach (int ms in RefreshIntervalsMs)
            {
                int interval = ms;
                sub.AddItem($"{interval / 1000} 秒", () =>
                {
                    _config.RefreshIntervalMs = interval;
                    _refreshIntervalMs = interval;
                    _config.Save();
                    if (_pollWakeup.CurrentCount == 0)
                    {
                        _pollWakeup.Release();
                    }
                }, isChecked: _config.RefreshIntervalMs == interval);
            }
        });

        // 4. 高温提醒阈值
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

        // 5. 显示屏幕
        menu.AddSubMenu("显示屏幕", sub =>
        {
            sub.AddItem("自动跟随主显示器", () =>
            {
                _config.TargetMonitorDeviceName = null;
                _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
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
                        _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
                        _config.Save();
                        _overlayWindow.RefreshThemeAndPosition();
                    }, isChecked: string.Equals(_config.TargetMonitorDeviceName, devName, StringComparison.OrdinalIgnoreCase));
                }
            }
        });

        menu.AddSeparator();

        // 6. 行为
        menu.AddItem("全屏时自动隐藏", () =>
        {
            _config.HideOnFullscreen = !_config.HideOnFullscreen;
            _config.Save();
            _overlayWindow.RefreshThemeAndPosition();
        }, isChecked: _config.HideOnFullscreen);

        menu.AddItem("开机静默自启", () =>
        {
            bool target = !_isStartupEnabled;
            _ = Task.Run(() =>
            {
                if (StartupManager.SetEnabled(target, out string err))
                {
                    _isStartupEnabled = target;
                }
                else
                {
                    Dispatcher.BeginInvoke(() =>
                        MessageBox.Show($"设置开机自启失败：{err}", "TaskbarMonitor",
                            MessageBoxButton.OK, MessageBoxImage.Warning));
                }
            });
        }, isChecked: _isStartupEnabled);

        menu.AddSeparator();

        // 7. 诊断与退出
        menu.AddItem("传感器与降级状态", () =>
        {
            string info = _monitorService.GetDiagnosticSummary();
            if (!_monitorService.IsPawnIoInstalled)
            {
                info += "\n\n提示：当前系统未检测到 PawnIO 驱动，CPU 温度与功耗已自动降级。可运行 winget install -e --id namazso.PawnIO 安装后重启。";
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

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Info("TaskbarMonitor 正常退出");

        _pollingCts?.Cancel();
        // 先等待后台二次唤出监听线程退出 WaitAny，避免释放 EventWaitHandle / CTS 触发竞态 ObjectDisposedException
        try { _activateListenerTask?.Wait(500); } catch { }

        _pollingCts?.Dispose();
        _pollWakeup.Dispose();
        _activateEvent?.Dispose();
        _taskbarTracker?.Dispose();
        _monitorService?.Dispose();
        _nativeMenu?.Dispose();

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
