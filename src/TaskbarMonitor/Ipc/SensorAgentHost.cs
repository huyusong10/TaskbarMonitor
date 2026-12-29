using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;

namespace TaskbarMonitor.Ipc;

/// <summary>
/// 无头高权限采集代理（TaskbarMonitor.exe --sensor）：
/// 不加载任何 WPF 界面模块，仅承载 PawnIO/LHM/NVML/内存/网速硬件采集与计划任务自启操作。
/// 先建立父进程监控与首实例独占命名管道，再后台异步完成硬件初始化，消除冷开机 4 秒管道超时与 PID 复用孤儿隐患。
/// </summary>
internal static class SensorAgentHost
{
    private const string AgentMutexName = @"Local\TaskbarMonitor_SensorAgent_v2";

    private sealed class BorrowedProcessWaitHandle : WaitHandle
    {
        public BorrowedProcessWaitHandle(SafeProcessHandle processHandle)
        {
            // 仅在等待期间借用底层进程内核句柄，不接管释放权
            SafeWaitHandle = new SafeWaitHandle(processHandle.DangerousGetHandle(), ownsHandle: false);
        }
    }

    public static int Run(int? parentPid, SafeProcessHandle? parentProcessHandle = null)
    {
        using var mutex = new Mutex(true, AgentMutexName, out bool createdNew);
        if (!createdNew)
        {
            return 0;
        }

        AppLogger.Info($"高权限采集代理启动 (PID={Environment.ProcessId}, ParentUiPid={parentPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, Admin={ProcessElevationHelper.IsCurrentProcessElevated()})");

        using var cts = new CancellationTokenSource();
        using var monitor = new HardwareMonitorService();

        // 先启动父进程存活监听（句柄直连优先，杜绝初始化耗时窗口内 PID 复用导致孤儿代理）
        Task? parentWatcherTask = StartParentWatcher(parentPid, parentProcessHandle, cts);

        // 后台异步初始化 LHM/PawnIO/PDH，同时主循环立刻创建独占命名管道接受 UI 连接，避免冷开机超时降级
        Task initTask = Task.Run(() =>
        {
            try
            {
                monitor.Initialize();
            }
            catch (Exception ex)
            {
                AppLogger.Error("硬件监控后台初始化异常", ex);
            }
        });

        try
        {
            RunServerLoopAsync(monitor, initTask, cts).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            AppLogger.Error("采集代理主循环异常退出", ex);
        }
        finally
        {
            cts.Cancel();
            try { initTask.Wait(2000); } catch { }
            try { parentWatcherTask?.Wait(1000); } catch { }
        }

        AppLogger.Info("高权限采集代理已退出");
        return 0;
    }

    private static Task? StartParentWatcher(int? parentPid, SafeProcessHandle? parentProcessHandle, CancellationTokenSource cts)
    {
        if (parentProcessHandle is { IsInvalid: false, IsClosed: false })
        {
            return Task.Run(() =>
            {
                bool refAdded = false;
                try
                {
                    parentProcessHandle.DangerousAddRef(ref refAdded);
                    using var procWait = new BorrowedProcessWaitHandle(parentProcessHandle);
                    WaitHandle[] handles = [procWait, cts.Token.WaitHandle];
                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled == 0 && !cts.IsCancellationRequested)
                    {
                        AppLogger.Info($"检测到 UI 进程 (PID={parentPid}) 已退出，采集代理随之退出");
                        cts.Cancel();
                    }
                }
                catch (ObjectDisposedException)
                {
                    // 正常退出阶段
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("监听父 UI 进程句柄退出异常", ex);
                }
                finally
                {
                    if (refAdded)
                    {
                        parentProcessHandle.DangerousRelease();
                    }
                }
            });
        }

        if (!parentPid.HasValue) return null;

        int pid = parentPid.Value;
        return Task.Run(async () =>
        {
            try
            {
                using var parent = Process.GetProcessById(pid);
                await parent.WaitForExitAsync(cts.Token);
                AppLogger.Info($"检测到 UI 进程 (PID={pid}) 已退出，采集代理随之退出");
                cts.Cancel();
            }
            catch (ArgumentException)
            {
                cts.Cancel();
            }
            catch (OperationCanceledException)
            {
                // 正常取消
            }
            catch (Exception ex)
            {
                AppLogger.Warn("监听父 UI 进程退出异常", ex);
            }
        });
    }

    private static async Task RunServerLoopAsync(HardwareMonitorService monitor, Task initTask, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        int intervalMs = 1000;
        var detailStateLock = new object();
        DetailSectionKind detailScope = DetailSectionKind.None;
        string? detailDeviceId = null;
        using var wakeup = new SemaphoreSlim(0, 1);

        (DetailSectionKind Scope, string? DeviceId) GetDetailTarget()
        {
            lock (detailStateLock)
            {
                return (detailScope, detailDeviceId);
            }
        }

        void SetDetailTarget(DetailSectionKind scope, string? deviceId)
        {
            lock (detailStateLock)
            {
                detailScope = scope;
                detailDeviceId = deviceId;
            }
            if (scope != DetailSectionKind.Cpu)
            {
                monitor.ResetCpuProcessBaseline();
            }
        }

        // 整个代理生命周期复用同一首实例独占管道句柄，断连后 Disconnect 等待重连，彻底消除间隙被抢占窗口
        using var server = SensorPipeProtocol.CreateSecuredServerStream();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException ex)
            {
                AppLogger.Warn("命名管道等待连接异常，重置管道状态后继续等待", ex);
                try { server.Disconnect(); } catch { }
                try { await Task.Delay(200, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            using var writeLock = new SemaphoreSlim(1, 1);
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sessionCt = sessionCts.Token;

            async Task SendAsync(SensorPipeMessage msg, CancellationToken sendCt)
            {
                string json = SensorPipeProtocol.SerializeMessage(msg);
                await writeLock.WaitAsync(sendCt);
                try
                {
                    if (server.IsConnected)
                    {
                        await writer.WriteLineAsync(json.AsMemory(), sendCt);
                    }
                }
                finally
                {
                    writeLock.Release();
                }
            }

            // 托管 CPU 首帧补推与异步自启状态查询任务，确保断连或退出时先取消再全部收敛，绝不越界访问已释放流
            var followupLock = new object();
            CancellationTokenSource? activeFollowupCts = null;
            var pendingFollowups = new List<Task>();

            void CancelPendingFollowup()
            {
                lock (followupLock)
                {
                    if (activeFollowupCts is not null)
                    {
                        try { activeFollowupCts.Cancel(); } catch { }
                    }
                }
            }

            void ScheduleCpuFollowup()
            {
                CancelPendingFollowup();
                var localCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
                var localCt = localCts.Token;
                Task spawned = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(160, localCt);
                        var (afterScope, afterDev) = GetDetailTarget();
                        if (afterScope == DetailSectionKind.Cpu && server.IsConnected && !localCt.IsCancellationRequested)
                        {
                            var followup = monitor.Collect(DetailSectionKind.Cpu, afterDev, isAdHocRefresh: true);
                            await SendAsync(new SensorPipeMessage("snapshot", Snapshot: followup), localCt);
                        }
                    }
                    catch
                    {
                        // 取消或管道断开时静默退出
                    }
                    finally
                    {
                        lock (followupLock)
                        {
                            if (ReferenceEquals(activeFollowupCts, localCts))
                            {
                                activeFollowupCts = null;
                            }
                        }
                        localCts.Dispose();
                    }
                }, CancellationToken.None);

                lock (followupLock)
                {
                    pendingFollowups.RemoveAll(t => t.IsCompleted);
                    activeFollowupCts = localCts;
                    pendingFollowups.Add(spawned);
                }
            }

            Task? readTask = null;
            Task? startupHelloTask = null;

            try
            {
                // 连上瞬间立即回传管理员标识（不阻塞在 schtasks.exe），再后台异步补推开机自启状态
                bool isElevated = ProcessElevationHelper.IsCurrentProcessElevated();
                await SendAsync(new SensorPipeMessage(
                    Type: "hello",
                    StartupEnabled: null,
                    IsElevatedAgent: isElevated), sessionCt);

                startupHelloTask = Task.Run(async () =>
                {
                    try
                    {
                        bool startupEnabled = StartupManager.IsEnabled();
                        if (!sessionCt.IsCancellationRequested && server.IsConnected)
                        {
                            await SendAsync(new SensorPipeMessage(
                                Type: "hello",
                                StartupEnabled: startupEnabled,
                                IsElevatedAgent: isElevated), sessionCt);
                        }
                    }
                    catch
                    {
                        // 握手期断开或取消时静默结束
                    }
                }, CancellationToken.None);

                // 命令读取任务
                readTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!sessionCt.IsCancellationRequested && server.IsConnected)
                        {
                            string? line = await reader.ReadLineAsync(sessionCt);
                            if (line is null) break;

                            var cmd = SensorPipeProtocol.DeserializeCommand(line);
                            if (cmd is null) continue;

                            switch (cmd.Cmd)
                            {
                                case "config":
                                    if (cmd.IntervalMs is >= 500 and <= 10000)
                                    {
                                        Volatile.Write(ref intervalMs, cmd.IntervalMs.Value);
                                        if (wakeup.CurrentCount == 0) wakeup.Release();
                                    }
                                    break;

                                case "detail":
                                    var nextScope = cmd.DetailScope
                                        ?? (cmd.DetailOpen == true ? DetailSectionKind.Cpu : DetailSectionKind.None);
                                    if (nextScope != DetailSectionKind.Cpu)
                                    {
                                        CancelPendingFollowup();
                                    }
                                    SetDetailTarget(nextScope, cmd.DetailDeviceId);
                                    break;

                                case "adhoc":
                                    await initTask.WaitAsync(sessionCt);
                                    var (curScope, curDeviceId) = GetDetailTarget();
                                    var reqScope = cmd.DetailScope ?? curScope;
                                    string? reqDeviceId = cmd.DetailScope.HasValue ? cmd.DetailDeviceId : curDeviceId;
                                    if (reqScope == DetailSectionKind.None) reqScope = DetailSectionKind.Cpu;

                                    bool needCpuFollowup = reqScope == DetailSectionKind.Cpu && monitor.NeedsCpuProcessBaseline();
                                    var adhocSnap = monitor.Collect(reqScope, reqDeviceId, isAdHocRefresh: true);
                                    await SendAsync(new SensorPipeMessage("snapshot", Snapshot: adhocSnap), sessionCt);

                                    if (needCpuFollowup)
                                    {
                                        ScheduleCpuFollowup();
                                    }
                                    else
                                    {
                                        CancelPendingFollowup();
                                    }
                                    break;

                                case "diag":
                                    await initTask.WaitAsync(sessionCt);
                                    string diag = monitor.GetDiagnosticSummary();
                                    await SendAsync(new SensorPipeMessage("diag", DiagnosticSummary: diag), sessionCt);
                                    break;

                                case "startup":
                                    bool target = cmd.StartupEnable == true;
                                    bool ok = StartupManager.SetEnabled(target, out string err);
                                    await SendAsync(new SensorPipeMessage(
                                        Type: "startup_result",
                                        StartupEnabled: ok ? target : StartupManager.IsEnabled(),
                                        StartupOk: ok,
                                        StartupError: err), sessionCt);
                                    break;

                                case "shutdown":
                                    AppLogger.Info("采集代理收到 UI 退出指令，准备清理释放");
                                    cts.Cancel();
                                    return;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // 正常断开
                    }
                    catch (IOException)
                    {
                        // 管道对端关闭
                    }
                    finally
                    {
                        sessionCts.Cancel();
                    }
                }, CancellationToken.None);

                // 等待后台硬件初始化完成后再进入周期推送，保证连接不超时且首帧数据完整
                await initTask.WaitAsync(sessionCt);

                while (!sessionCt.IsCancellationRequested && server.IsConnected)
                {
                    var (scope, deviceId) = GetDetailTarget();
                    var snap = monitor.Collect(scope, deviceId, isAdHocRefresh: false);
                    await SendAsync(new SensorPipeMessage("snapshot", Snapshot: snap), sessionCt);

                    int waitMs = Volatile.Read(ref intervalMs);
                    _ = await wakeup.WaitAsync(waitMs, sessionCt);
                }
            }
            catch (OperationCanceledException)
            {
                // 会话结束
            }
            catch (IOException)
            {
                // 握手或采样期管道断开，回到外层断开复用并等待重连
            }
            finally
            {
                SetDetailTarget(DetailSectionKind.None, null);
                CancelPendingFollowup();
                sessionCts.Cancel();

                if (readTask is not null)
                {
                    try { await readTask; } catch { }
                }
                if (startupHelloTask is not null)
                {
                    try { await startupHelloTask; } catch { }
                }

                Task[] remainingFollowups;
                lock (followupLock)
                {
                    remainingFollowups = [.. pendingFollowups];
                }
                if (remainingFollowups.Length > 0)
                {
                    try { await Task.WhenAll(remainingFollowups); } catch { }
                }

                // 无论管道处于 Connected 还是 Broken 态都必须无条件调用 Disconnect() 触发内核 DisconnectNamedPipe；
                // 不能以 server.IsConnected 为前提（对端异常断流后 PipeState.Broken 会使 IsConnected=false，跳过将导致下次 WaitForConnectionAsync 抛 ERROR_NO_DATA）
                try
                {
                    server.Disconnect();
                }
                catch (InvalidOperationException)
                {
                    // 已处于 WaitingToConnect 或 Closed 状态时忽略
                }
                catch (IOException)
                {
                    // 句柄瞬态异常交由下一轮 WaitForConnectionAsync 统一重置
                }
            }
        }
    }
}
