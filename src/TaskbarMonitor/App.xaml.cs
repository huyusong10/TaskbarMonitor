using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Ipc;
using TaskbarMonitor.Models;
using TaskbarMonitor.Taskbar;
using TaskbarMonitor.UI;

namespace TaskbarMonitor;

[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "WPF Application 生命周期由框架托管，所有可释放字段统一在 OnExit 中释放")]
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\TaskbarMonitor_UI_SingleInstance_v2";
    private const string ActivateEventName = @"Local\TaskbarMonitor_ActivateEvent_v1";
    private const string ProjectHomeUrl = "https://github.com/huyusong10/TaskbarMonitor";

    private static readonly int[] RefreshIntervalsMs = [1000, 2000, 3000];
    private static readonly int[] TempThresholdsC = [75, 80, 85, 90];

    private readonly bool _spawnedByElevatedParent;

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private Task? _activateListenerTask;
    private AppConfig _config = null!;
    private SensorPipeClient _sensorClient = null!;
    private TaskbarTracker _taskbarTracker = null!;
    private NativeContextMenu _nativeMenu = null!;
    private TaskbarChildHost _childHost = null!;
    private TaskbarBarRenderer _barRenderer = null!;
    private DetailPopoverWindow _detailPopover = null!;

    private CancellationTokenSource? _appCts;
    private Task? _sensorClientTask;
    private DispatcherTimer? _envSettleTimer;
    private volatile HardwareSnapshot? _latestSnapshot;
    private bool _cachedSystemLightTheme;
    private int _envRefreshPending;
    private int _trayAlignTickCounter;
    private int _detailOpenGeneration;

    public App() : this(spawnedByElevatedParent: false) { }

    internal App(bool spawnedByElevatedParent)
    {
        _spawnedByElevatedParent = spawnedByElevatedParent;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        RegisterGlobalExceptionHandlers();
        NativeContextMenu.EnableSystemThemeMenus();

        // 无托盘架构防失联：单实例互斥 + 立即注册二次启动唤出事件（避免重型初始化窗口竞态）
        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            SignalExistingInstanceToReveal();
            Shutdown();
            return;
        }

        if (!createdNew)
        {
            SignalExistingInstanceToReveal();
            Shutdown();
            return;
        }

        _appCts = new CancellationTokenSource();
        StartActivateSignalListener(_appCts.Token);

        AppLogger.Info($"TaskbarMonitor UI 启动 (PID={Environment.ProcessId}, Admin={ProcessElevationHelper.IsCurrentProcessElevated()}, FromElevatedParent={_spawnedByElevatedParent})");

        _config = AppConfig.Load();
        _cachedSystemLightTheme = TaskbarTracker.IsSystemTaskbarLightTheme();
        _sensorClient = new SensorPipeClient();
        _taskbarTracker = new TaskbarTracker();
        _nativeMenu = new NativeContextMenu();
        _barRenderer = new TaskbarBarRenderer(_config);

        _detailPopover = new DetailPopoverWindow(
            _config,
            isPointerClickingOnBar: () => _childHost.IsPointerClickingOnBar(),
            onActiveSlotChanged: HandleActiveSlotChanged,
            onSwitchAdjacentSlot: SwitchAdjacentDetailSlot,
            onProcessRowRightClick: ShowProcessRowContextMenu);

        _childHost = new TaskbarChildHost(
            _config,
            onLeftClick: HandleBarLeftClick,
            onClickCancelled: CancelPendingOrOpenDetail,
            onRightClick: ShowNativeMenuAt,
            onTaskbarRecreated: HandleTaskbarRecreated,
            onDpiChanged: OnEnvironmentChanged);

        // 切分辨率/DPI/重排时 Explorer 任务栏几何通常异步滞后 150~300ms 完成，单次尾帧定时器负责对齐最终坐标
        _envSettleTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _envSettleTimer.Tick += (_, _) =>
        {
            _envSettleTimer.Stop();
            _cachedSystemLightTheme = TaskbarTracker.IsSystemTaskbarLightTheme();
            AttachAndRenderBar(forceRender: true, refreshGeometry: true);
            if (_detailPopover.IsOpen)
            {
                var refreshed = _barRenderer.FindSlotByKey(_detailPopover.ActiveSlot?.SlotKey);
                _detailPopover.RepositionForDpiChange(_childHost, refreshed);
            }
        };

        // 挂载任务栏子窗并立刻绘制初始占位帧
        AttachAndRenderBar(forceRender: true, refreshGeometry: true);

        _taskbarTracker.EnvironmentChanged += OnEnvironmentChanged;
        _taskbarTracker.StartTracking();

        _sensorClient.SnapshotReceived += OnSnapshotReceived;

        // 显式在线程池启动客户端状态机，彻底脱离 WPF DispatcherSynchronizationContext，
        // 避免 UAC 提权阻塞 UI 线程及退出时 OnExit Wait(500) 发生 100% 上下文死锁
        var appToken = _appCts.Token;
        _sensorClientTask = Task.Run(() => RunSensorClientAsync(appToken), CancellationToken.None);
    }

    private async Task RunSensorClientAsync(CancellationToken ct)
    {
        try
        {
            await _sensorClient.RunAsync(_spawnedByElevatedParent, _config.RefreshIntervalMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            AppLogger.Error("硬件数据客户端异常中止", ex);
        }
    }

    private void OnSnapshotReceived(HardwareSnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        Dispatcher.BeginInvoke(() =>
        {
            // 靠右停靠时每 10 秒校对一次托盘左缘宽度，仅托盘或任务栏几何变化时复用 DIB 平移
            if (++_trayAlignTickCounter % 10 == 0 && _config.DockAlignment == TaskbarDockAlignment.Right)
            {
                _childHost.RefreshGeometryAndRepositionIfNeeded();
            }

            AttachAndRenderBar(forceRender: false);
            if (_detailPopover.IsOpen)
            {
                var refreshedSlot = _barRenderer.FindSlotByKey(_detailPopover.ActiveSlot?.SlotKey);
                if (refreshedSlot is null)
                {
                    _detailPopover.HidePopover();
                }
                else
                {
                    _detailPopover.UpdateIfOpen(snapshot, _childHost, refreshedSlot, _cachedSystemLightTheme);
                }
            }
        }, DispatcherPriority.Normal);
    }

    private void AttachAndRenderBar(bool forceRender, bool refreshGeometry = false)
    {
        if (!_childHost.EnsureAttachedToTaskbar(refreshGeometry) || _childHost.CurrentTaskbar is null)
        {
            return;
        }

        uint dpi = _childHost.CurrentTaskbar.Dpi;
        int tbHeightPx = _childHost.CurrentTaskbar.TaskbarRectPx.Height;
        if (_barRenderer.TryRenderFrame(_latestSnapshot, _cachedSystemLightTheme, dpi, tbHeightPx, forceRender, out var pixels, out int w, out int h))
        {
            _childHost.Present(pixels, w, h);
        }
        else if (forceRender)
        {
            _childHost.RepositionOnly();
        }
    }

    private void HandleTaskbarRecreated()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _cachedSystemLightTheme = TaskbarTracker.IsSystemTaskbarLightTheme();
            AttachAndRenderBar(forceRender: true, refreshGeometry: true);
            ScheduleEnvironmentSettlePass();
        }, DispatcherPriority.Normal);
    }

    private void OnEnvironmentChanged()
    {
        if (Interlocked.Exchange(ref _envRefreshPending, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _envRefreshPending, 0);
            _cachedSystemLightTheme = TaskbarTracker.IsSystemTaskbarLightTheme();
            AttachAndRenderBar(forceRender: true, refreshGeometry: true);
            if (_detailPopover.IsOpen)
            {
                var refreshed = _barRenderer.FindSlotByKey(_detailPopover.ActiveSlot?.SlotKey);
                _detailPopover.RepositionForDpiChange(_childHost, refreshed);
            }
            ScheduleEnvironmentSettlePass();
        }, DispatcherPriority.Normal);
    }

    private void ScheduleEnvironmentSettlePass()
    {
        if (_envSettleTimer is null) return;
        _envSettleTimer.Stop();
        _envSettleTimer.Start();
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
                try
                {
                    WaitHandle[] handles = [_activateEvent, ct.WaitHandle];
                    while (!ct.IsCancellationRequested)
                    {
                        int signaled = WaitHandle.WaitAny(handles);
                        if (signaled != 0) break;

                        AppLogger.Info("收到二次启动唤出信号，正在复位并重绘任务栏子窗");
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_childHost is null) return;
                            _childHost.ForceRevealAndReset();
                            AttachAndRenderBar(forceRender: true, refreshGeometry: true);
                        });
                    }
                }
                catch (ObjectDisposedException)
                {
                    // 退出清理期间等待句柄已释放
                }
                catch (OperationCanceledException)
                {
                    // 正常取消
                }
            }, CancellationToken.None);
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

    private void HandleBarLeftClick(int clientXpx)
    {
        var hit = _barRenderer.HitTest(clientXpx);
        if (hit is null)
        {
            CancelPendingOrOpenDetail();
            return;
        }

        // 若当前弹窗已打开且点击同一个槽位，直接关闭；点击另一槽位则原地无闪烁切换
        if (_detailPopover.IsOpen)
        {
            if (string.Equals(_detailPopover.ActiveSlot?.SlotKey, hit.SlotKey, StringComparison.OrdinalIgnoreCase))
            {
                CancelPendingOrOpenDetail();
                return;
            }

            _ = OpenOrSwitchSlotWaitFirstAsync(hit);
            return;
        }

        if (_detailPopover.WasJustClosed)
        {
            return;
        }

        _ = OpenOrSwitchSlotWaitFirstAsync(hit);
    }

    private void SwitchAdjacentDetailSlot(int delta)
    {
        if (!_detailPopover.IsOpen) return;
        var next = _barRenderer.GetAdjacentSlot(_detailPopover.ActiveSlot?.SlotKey, delta);
        if (next is null || string.Equals(next.SlotKey, _detailPopover.ActiveSlot?.SlotKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = OpenOrSwitchSlotWaitFirstAsync(next);
    }

    /// <summary>
    /// 统一取消尚未返回的 80ms 等帧请求、收起弹窗并熄灭底部激活指示条与后台详采目标，
    /// 防止首次左键等待期间被右键菜单或取消手势打断后留下孤立指示条与空转详采。
    /// </summary>
    private void CancelPendingOrOpenDetail()
    {
        Interlocked.Increment(ref _detailOpenGeneration);
        _detailPopover.HidePopover();
        _sensorClient.SetDetailTarget(DetailSectionKind.None, null);
        if (_barRenderer.SetActiveSlot(null))
        {
            AttachAndRenderBar(forceRender: false);
        }
    }

    /// <summary>
    /// 短等完整首帧直出（上限 80ms，RAM/GPU/NET 实测约 10~15ms，CPU 含常驻每核柱阵约 10ms）：
    /// 先立即点亮任务栏底部细指示条提供 0ms 触觉反馈，待详采快照返回后一次性渲染并弹窗/切区，
    /// 彻底消除先闪残缺空壳再回填变大的视觉跳变；带请求代次防快速连点竞态。
    /// </summary>
    private async Task OpenOrSwitchSlotWaitFirstAsync(BarSlotHitRegion targetSlot)
    {
        int gen = Interlocked.Increment(ref _detailOpenGeneration);

        try
        {
            _sensorClient.SetDetailTarget(targetSlot.Kind, targetSlot.DeviceId);
            if (_barRenderer.SetActiveSlot(targetSlot.SlotKey))
            {
                AttachAndRenderBar(forceRender: false);
            }

            // D3 休眠显卡无底层硬件轮询需求，直接一步秒出精简休眠卡，零等待
            bool isKnownSleepingGpu = targetSlot.Kind == DetailSectionKind.Gpu &&
                (_latestSnapshot?.Gpus.Any(g =>
                    string.Equals(g.Id, targetSlot.DeviceId, StringComparison.OrdinalIgnoreCase) && g.IsSleeping) == true);

            HardwareSnapshot? freshSnap = isKnownSleepingGpu
                ? _latestSnapshot
                : await _sensorClient.RequestAdHocDetailRefreshAsync(targetSlot.Kind, targetSlot.DeviceId, timeoutMs: 80);

            if (gen != Volatile.Read(ref _detailOpenGeneration))
            {
                return;
            }

            if (freshSnap is not null)
            {
                _latestSnapshot = freshSnap;
            }

            var refreshedSlot = _barRenderer.FindSlotByKey(targetSlot.SlotKey) ?? targetSlot;
            _detailPopover.ShowOrSwitchToSlot(refreshedSlot, _childHost, _latestSnapshot, _cachedSystemLightTheme);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"展开或切换详情区失败 ({targetSlot.SlotKey})", ex);
            if (gen == Volatile.Read(ref _detailOpenGeneration) && !_detailPopover.IsOpen)
            {
                CancelPendingOrOpenDetail();
            }
        }
    }

    private void HandleActiveSlotChanged(BarSlotHitRegion? activeSlot)
    {
        if (activeSlot is null)
        {
            Interlocked.Increment(ref _detailOpenGeneration);
            _sensorClient.SetDetailTarget(DetailSectionKind.None, null);
        }
        else
        {
            _sensorClient.SetDetailTarget(activeSlot.Kind, activeSlot.DeviceId);
        }

        if (_barRenderer.SetActiveSlot(activeSlot?.SlotKey))
        {
            AttachAndRenderBar(forceRender: false);
        }
    }

    private void ShowNativeMenuAt(NativeMethods.POINT screenPoint)
    {
        CancelPendingOrOpenDetail();
        _nativeMenu.ShowAt(screenPoint, BuildNativeMenu);
    }

    private ProcessMenuOutcome ShowProcessRowContextMenu(NativeMethods.POINT screenPoint, ProcessUsageEntry entry)
    {
        string? imagePath = entry.Pid > 0 ? ProcessElevationHelper.TryGetProcessImagePath((uint)entry.Pid) : null;
        bool canLocate = !string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath);
        var outcome = ProcessMenuOutcome.Cancelled;

        _nativeMenu.ShowAt(screenPoint, menu =>
        {
            menu.AddItem(
                canLocate ? "打开程序所在目录" : "打开程序所在目录（受保护进程无权读取路径）",
                () =>
                {
                    if (!canLocate || string.IsNullOrWhiteSpace(imagePath)) return;
                    try
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{imagePath}\"")
                        {
                            UseShellExecute = true
                        });
                        outcome = ProcessMenuOutcome.LaunchedExternal;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Warn($"打开进程所在目录失败: {imagePath}", ex);
                    }
                },
                isEnabled: canLocate);

            menu.AddItem("复制进程名与 PID", () =>
            {
                try
                {
                    Clipboard.SetText($"{entry.Name} (PID: {entry.Pid})");
                    outcome = ProcessMenuOutcome.Copied;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("复制进程信息到剪贴板失败", ex);
                }
            });

            menu.AddSeparator();
            menu.AddItem("打开任务管理器", () =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
                    outcome = ProcessMenuOutcome.LaunchedExternal;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("启动任务管理器失败", ex);
                }
            });
        });

        return outcome;
    }

    private static string GetAppVersionText()
    {
        var infoAttr = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (!string.IsNullOrWhiteSpace(infoAttr?.InformationalVersion))
        {
            int plusIdx = infoAttr.InformationalVersion.IndexOf('+');
            return plusIdx > 0 ? infoAttr.InformationalVersion[..plusIdx] : infoAttr.InformationalVersion;
        }
        var ver = typeof(App).Assembly.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
    }

    private static string? GetBuildCommitShortHash()
    {
        var infoAttr = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        string? raw = infoAttr?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        int plusIdx = raw.IndexOf('+');
        if (plusIdx < 0 || plusIdx + 1 >= raw.Length) return null;
        string rev = raw[(plusIdx + 1)..];
        return rev.Length > 7 ? rev[..7] : rev;
    }

    private static void ShowAboutDialog()
    {
        string version = GetAppVersionText();
        string? commit = GetBuildCommitShortHash();
        string versionLine = string.IsNullOrEmpty(commit)
            ? $"TaskbarMonitor v{version}"
            : $"TaskbarMonitor v{version} ({commit})";
        string configMode = AppConfig.IsPortableConfigActive ? "便携模式（程序目录）" : "用户目录模式";
        string arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

        string body =
            $"{versionLine}\n" +
            "面向 Windows 11 的轻量任务栏硬件监控常驻条\n\n" +
            $"运行环境：{RuntimeInformation.FrameworkDescription} ({arch})\n" +
            $"程序目录：{AppContext.BaseDirectory}\n" +
            $"配置模式：{configMode}\n" +
            $"配置文件：{AppConfig.ActiveConfigFilePath}\n" +
            $"项目主页：{ProjectHomeUrl}";

        MessageBox.Show(body, "关于 TaskbarMonitor", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static void LaunchPawnIoInstaller()
    {
        try
        {
            string scriptPath = Path.Combine(AppContext.BaseDirectory, "install-deps.cmd");
            if (File.Exists(scriptPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = scriptPath,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = true,
                    Verb = "runas"
                });
                return;
            }

            // 同目录不含 install-deps.cmd（如仅复制了单个 exe）时，退回提权 PowerShell 调用 winget 安装
            const string psCmd =
                "Write-Host '[TaskbarMonitor] Installing PawnIO driver via winget...'; " +
                "if (Get-Command winget -ErrorAction SilentlyContinue) { " +
                "winget install -e --id namazso.PawnIO --accept-package-agreements --accept-source-agreements " +
                "} else { " +
                "Write-Host 'winget not found. Please install PawnIO manually from https://pawnio.eu/'; " +
                "}; " +
                "Write-Host 'Done. Please restart TaskbarMonitor.'; Read-Host 'Press Enter to close'";

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCmd}\"",
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 对话框点取消，静默返回
            AppLogger.Info("用户取消了 PawnIO 驱动安装提权");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("启动 PawnIO 驱动安装器失败", ex);
            MessageBox.Show($"无法启动 PawnIO 安装程序：{ex.Message}", "TaskbarMonitor",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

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
        // 仅在检测到缺少 PawnIO 驱动降级时置顶显示一键安装入口，已安装机器保持菜单清爽
        if (_latestSnapshot is { IsPawnIoInstalled: false })
        {
            menu.AddItem("安装 PawnIO 驱动（恢复 CPU 温功耗）", LaunchPawnIoInstaller);
            menu.AddSeparator();
        }

        // 1. 显示内容
        menu.AddSubMenu("显示内容", sub =>
        {
            sub.AddItem("CPU（占用、温度、频率、功耗）", () =>
            {
                if (_config.ShowCpu && CountEnabledItems() <= 1) return;
                _config.ShowCpu = !_config.ShowCpu;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.ShowCpu);

            sub.AddItem("内存 RAM（实际占用、提交页）", () =>
            {
                if (_config.ShowRam && CountEnabledItems() <= 1) return;
                _config.ShowRam = !_config.ShowRam;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.ShowRam);

            sub.AddItem("实时网速（下载、上传）", () =>
            {
                if (_config.ShowNet && CountEnabledItems() <= 1) return;
                _config.ShowNet = !_config.ShowNet;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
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
                        AttachAndRenderBar(forceRender: true);
                    }, isChecked: isShown);
                }
            }
        });

        // 2. 停靠位置
        menu.AddSubMenu("停靠位置", sub =>
        {
            sub.AddItem("靠左（任务栏左下角）", () =>
            {
                _config.DockAlignment = TaskbarDockAlignment.Left;
                _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
                _config.Save();
                _ = _childHost.EnsureAttachedToTaskbar(refreshGeometry: true);
                _childHost.RepositionOnly();
            }, isChecked: _config.DockAlignment == TaskbarDockAlignment.Left);

            sub.AddItem("靠右（系统托盘左侧）", () =>
            {
                _config.DockAlignment = TaskbarDockAlignment.Right;
                _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
                _config.Save();
                _ = _childHost.EnsureAttachedToTaskbar(refreshGeometry: true);
                _childHost.RepositionOnly();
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
                _ = _childHost.EnsureAttachedToTaskbar(refreshGeometry: true);
                _childHost.RepositionOnly();
            });
        });

        // 3. 外观样式
        menu.AddSubMenu("外观样式", sub =>
        {
            sub.AddItem("标准仪表槽（全项加进度条）", () =>
            {
                _config.BarStyle = TaskbarBarStyle.Standard;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.BarStyle == TaskbarBarStyle.Standard);

            sub.AddItem("醒目大字（高对比无进度条）", () =>
            {
                _config.BarStyle = TaskbarBarStyle.HighContrast;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.BarStyle == TaskbarBarStyle.HighContrast);

            sub.AddItem("极简窄栏（紧凑适配托盘左侧）", () =>
            {
                _config.BarStyle = TaskbarBarStyle.Compact;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.BarStyle == TaskbarBarStyle.Compact);
        });

        // 4. 配色主题
        menu.AddSubMenu("配色主题", sub =>
        {
            sub.AddItem("实心彩标（高对比，默认）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.SolidBadge;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.ColorTheme == TaskbarColorTheme.SolidBadge);

            sub.AddItem("墨曜深舱（深色强反差）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.Obsidian;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.ColorTheme == TaskbarColorTheme.Obsidian);

            sub.AddItem("全彩语义（核心数字着色）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.SemanticColor;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
            }, isChecked: _config.ColorTheme == TaskbarColorTheme.SemanticColor);

            sub.AddItem("赛博冷青（深舱配顶光条）", () =>
            {
                _config.ColorTheme = TaskbarColorTheme.CyberCyan;
                _config.Save();
                AttachAndRenderBar(forceRender: true);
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
                    _config.Save();
                    _sensorClient.SetRefreshInterval(interval);
                }, isChecked: _config.RefreshIntervalMs == interval);
            }
        });

        // 6. 高温提醒阈值
        menu.AddSubMenu("高温提醒阈值", sub =>
        {
            foreach (int threshold in TempThresholdsC)
            {
                int t = threshold;
                sub.AddItem($"{t}°C", () =>
                {
                    _config.HighTempThresholdC = t;
                    _config.Save();
                    AttachAndRenderBar(forceRender: true);
                }, isChecked: _config.HighTempThresholdC == t);
            }
        });

        // 7. 显示屏幕
        menu.AddSubMenu("显示屏幕", sub =>
        {
            sub.AddItem("自动跟随主显示器", () =>
            {
                _config.TargetMonitorDeviceName = null;
                _config.HorizontalOffsetDip = AppConfig.DefaultDockMarginDip;
                _config.Save();
                AttachAndRenderBar(forceRender: true, refreshGeometry: true);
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
                        AttachAndRenderBar(forceRender: true, refreshGeometry: true);
                    }, isChecked: string.Equals(_config.TargetMonitorDeviceName, devName, StringComparison.OrdinalIgnoreCase));
                }
            }
        });

        menu.AddSeparator();

        // 8. 开机自启（通过高权限 --sensor 代理静默操作计划任务，无二次 UAC 弹窗）
        menu.AddItem("开机静默自启", () =>
        {
            bool target = !_sensorClient.IsStartupEnabled;
            _ = Task.Run(async () =>
            {
                var (ok, _, err) = await _sensorClient.SetStartupEnabledAsync(target);
                if (!ok)
                {
                    await Dispatcher.InvokeAsync(() =>
                        MessageBox.Show($"设置开机自启失败：{err}", "TaskbarMonitor",
                            MessageBoxButton.OK, MessageBoxImage.Warning));
                }
            });
        }, isChecked: _sensorClient.IsStartupEnabled);

        menu.AddSeparator();

        // 9. 工具、诊断与退出
        menu.AddItem("打开任务管理器", () =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppLogger.Warn("启动任务管理器失败", ex);
            }
        });

        menu.AddItem("传感器与降级状态", () =>
        {
            _ = Task.Run(async () =>
            {
                string diag = await _sensorClient.GetDiagnosticSummaryAsync();
                string configMode = AppConfig.IsPortableConfigActive ? "便携模式（程序目录）" : "用户目录模式";
                string info = $"TaskbarMonitor v{GetAppVersionText()}\n配置模式：{configMode}\n配置文件：{AppConfig.ActiveConfigFilePath}\n\n{diag}";
                if (_latestSnapshot is { IsPawnIoInstalled: false })
                {
                    info += "\n\n提示：当前系统未检测到 PawnIO 驱动，CPU 温度与功耗已自动降级。可在右键菜单直接点击“安装 PawnIO 驱动”，安装完成后重启本程序。";
                }
                await Dispatcher.InvokeAsync(() =>
                    MessageBox.Show(info, "TaskbarMonitor 传感器状态", MessageBoxButton.OK, MessageBoxImage.Information));
            });
        });

        menu.AddItem("打开配置所在目录", () =>
        {
            try
            {
                string cfgFile = AppConfig.ActiveConfigFilePath;
                if (File.Exists(cfgFile))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{cfgFile}\"") { UseShellExecute = true });
                }
                else
                {
                    Directory.CreateDirectory(AppConfig.ActiveConfigDirectory);
                    Process.Start(new ProcessStartInfo("explorer.exe", AppConfig.ActiveConfigDirectory) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("打开配置所在目录失败", ex);
            }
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

        menu.AddItem($"关于 TaskbarMonitor (v{GetAppVersionText()})", ShowAboutDialog);

        menu.AddSeparator();
        menu.AddItem("退出", Shutdown);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Info("TaskbarMonitor UI 正常退出");

        // 先在写锁保护下安全通知采集代理退出，再取消令牌并等待管道协程收敛，杜绝 Dispose 撞击读写流
        _sensorClient?.NotifyShutdownToAgent();
        _appCts?.Cancel();
        try { _sensorClientTask?.Wait(500); } catch { }
        try { _activateListenerTask?.Wait(500); } catch { }

        _envSettleTimer?.Stop();
        _detailPopover?.ForceClose();
        _childHost?.Dispose();
        _sensorClient?.Dispose();
        _taskbarTracker?.Dispose();
        _nativeMenu?.Dispose();
        _activateEvent?.Dispose();
        _appCts?.Dispose();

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
