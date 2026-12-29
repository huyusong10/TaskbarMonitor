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
/// 先校验父 UI 进程身份、创建首实例独占命名管道（并在接入后通过 GetNamedPipeClientProcessId 强鉴权），
/// 再后台异步完成硬件初始化，消除冷开机管道超时、本地提权抢占与 PID 复用孤儿隐患。
/// </summary>
internal static class SensorAgentHost
{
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
        // 通过父 UI 进程校验可执行路径（防 --parent-pid 复用绑定无关进程）并解析 UI 用户 SID（兼容标准用户跨账号 UAC）
        string? selfExePath = Environment.ProcessPath;
        string? targetClientSid = null;
        if (parentPid.HasValue)
        {
            if (parentProcessHandle is null)
            {
                string? parentPath = ProcessElevationHelper.TryGetProcessImagePath((uint)parentPid.Value);
                if (!ProcessElevationHelper.IsSameExecutablePath(parentPath, selfExePath))
                {
                    AppLogger.Warn($"拒绝绑定非同源父进程 (PID={parentPid.Value}, Path={parentPath ?? "null"})，采集代理退出");
                    return 0;
                }
            }
            targetClientSid = ProcessElevationHelper.TryGetProcessUserSid((uint)parentPid.Value);
        }

        string selfSid = ProcessElevationHelper.GetCurrentUserSid();
        string effectiveClientSid = !string.IsNullOrWhiteSpace(targetClientSid) ? targetClientSid : selfSid;
        // 跨账号 UAC（标准用户通过管理员凭据提权）下，禁止用管理员账号为标准用户目录注册 LogonTrigger 计划任务
        bool isCrossAccountUac = !string.Equals(effectiveClientSid, selfSid, StringComparison.OrdinalIgnoreCase);

        // 等待退出中的旧代理最多 3 秒释放互斥量，避免快速重启撞上旧代理慢速 monitor.Dispose() 误判重复实例而自杀
        string scopedMutexName = $@"Local\TaskbarMonitor_SensorAgent_v3_{SensorPipeProtocol.ComputeSidHashHex(effectiveClientSid)}";
        Mutex? mutex = null;
        bool ownsMutex = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, scopedMutexName);
            try
            {
                ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(3));
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                AppLogger.Info("检测到已有高权限采集代理处于活跃运行中，当前实例退出");
                mutex.Dispose();
                return 0;
            }
        }
        catch (UnauthorizedAccessException)
        {
            mutex?.Dispose();
            return 0;
        }

        void ReleaseMutexOnce()
        {
            if (!ownsMutex || mutex is null) return;
            ownsMutex = false;
            try { mutex.ReleaseMutex(); } catch { }
        }

        using (mutex)
        {
            AppLogger.Info($"高权限采集代理启动 (PID={Environment.ProcessId}, ParentUiPid={parentPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, Admin={ProcessElevationHelper.IsCurrentProcessElevated()}, CrossAccount={isCrossAccountUac})");

            using var cts = new CancellationTokenSource();
            using var monitor = new HardwareMonitorService();

            Task? parentWatcherTask = StartParentWatcher(parentPid, parentProcessHandle, cts);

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
                RunServerLoopAsync(monitor, initTask, parentPid, effectiveClientSid, isCrossAccountUac, selfExePath, cts).GetAwaiter().GetResult();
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
                // 管道循环已退出并关闭独占句柄，先释放单实例互斥量再执行慢速 LHM/NVML 卸载，确保快速重启立即无缝接管
                ReleaseMutexOnce();
                try { initTask.Wait(2000); } catch { }
                try { parentWatcherTask?.Wait(1000); } catch { }
            }

            AppLogger.Info("高权限采集代理已退出");
            return 0;
        }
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
                await parent.WaitForExitAsync(cts.Token).ConfigureAwait(false);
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

    private static bool IsAuthorizedPipeClient(
        System.IO.Pipes.NamedPipeServerStream server,
        int? expectedParentPid,
        string? selfExePath,
        out uint clientPid)
    {
        if (!SensorPipeProtocol.TryGetConnectedClientPid(server, out clientPid))
        {
            return false;
        }

        if (expectedParentPid.HasValue && clientPid != (uint)expectedParentPid.Value)
        {
            return false;
        }

        string? clientPath = ProcessElevationHelper.TryGetProcessImagePath(clientPid);
        return ProcessElevationHelper.IsSameExecutablePath(clientPath, selfExePath);
    }

    private static async Task RunServerLoopAsync(
        HardwareMonitorService monitor,
        Task initTask,
        int? expectedParentPid,
        string targetClientSid,
        bool isCrossAccountUac,
        string? selfExePath,
        CancellationTokenSource cts)
    {
        var ct = cts.Token;
        int intervalMs = 1000;
        var detailStateLock = new object();
        DetailSectionKind detailScope = DetailSectionKind.None;
        string? detailDeviceId = null;
        using var wakeup = new SemaphoreSlim(0, 1);
        uint lastRejectedPid = 0;
        long lastRejectedLogTickMs = 0;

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

        // 整个代理生命周期复用同一首实例独占管道句柄，断连后无条件 Disconnect 等待重连，消除间隙抢占窗口
        using var server = SensorPipeProtocol.CreateSecuredServerStream(targetClientSid);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException ex)
            {
                AppLogger.Warn("命名管道等待连接异常，重置管道状态后继续等待", ex);
                try { server.Disconnect(); } catch { }
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            // 强制核验客户端真实 PID 与可执行镜像路径，阻断同会话任意其他 Medium IL 进程接入高权限代理；
            // 拒绝后增加 150ms 退避并按 5 秒节流日志，防止恶意循环连管造成自旋或日志刷盘
            if (!IsAuthorizedPipeClient(server, expectedParentPid, selfExePath, out uint clientPid))
            {
                long nowTick = Environment.TickCount64;
                if (clientPid != lastRejectedPid || nowTick - lastRejectedLogTickMs >= 5000)
                {
                    lastRejectedPid = clientPid;
                    lastRejectedLogTickMs = nowTick;
                    AppLogger.Warn($"拒绝未授权客户端连接高权限采集管道 (ClientPid={clientPid})");
                }
                try { server.Disconnect(); } catch { }
                try { await Task.Delay(150, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            using var writeLock = new SemaphoreSlim(1, 1);
            using var startupOpLock = new SemaphoreSlim(1, 1);
            int startupMutationCount = 0;
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sessionCt = sessionCts.Token;

            async Task SendAsync(SensorPipeMessage msg, CancellationToken sendCt)
            {
                string json = SensorPipeProtocol.SerializeMessage(msg);
                await writeLock.WaitAsync(sendCt).ConfigureAwait(false);
                try
                {
                    if (server.IsConnected)
                    {
                        await writer.WriteLineAsync(json.AsMemory(), sendCt).ConfigureAwait(false);
                    }
                }
                finally
                {
                    writeLock.Release();
                }
            }

            // 托管会话内所有后台子任务（CPU 首帧补推、异步自启查询/修改），确保释放流前全部取消并收敛
            var bgLock = new object();
            CancellationTokenSource? activeFollowupCts = null;
            var pendingBgTasks = new List<Task>();

            void TrackBackgroundTask(Task task)
            {
                lock (bgLock)
                {
                    pendingBgTasks.RemoveAll(t => t.IsCompleted);
                    pendingBgTasks.Add(task);
                }
            }

            void CancelPendingFollowup()
            {
                lock (bgLock)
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
                        await Task.Delay(160, localCt).ConfigureAwait(false);
                        var (afterScope, afterDev) = GetDetailTarget();
                        if (afterScope == DetailSectionKind.Cpu && server.IsConnected && !localCt.IsCancellationRequested)
                        {
                            var followup = monitor.Collect(DetailSectionKind.Cpu, afterDev, isAdHocRefresh: true);
                            await SendAsync(new SensorPipeMessage("snapshot", Snapshot: followup), localCt).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        // 取消或管道断开时静默退出
                    }
                    finally
                    {
                        lock (bgLock)
                        {
                            if (ReferenceEquals(activeFollowupCts, localCts))
                            {
                                activeFollowupCts = null;
                            }
                        }
                        localCts.Dispose();
                    }
                }, CancellationToken.None);

                lock (bgLock)
                {
                    activeFollowupCts = localCts;
                }
                TrackBackgroundTask(spawned);
            }

            Task? readTask = null;

            try
            {
                bool isElevated = ProcessElevationHelper.IsCurrentProcessElevated();
                await SendAsync(new SensorPipeMessage(
                    Type: "hello",
                    StartupEnabled: null,
                    IsElevatedAgent: isElevated), sessionCt).ConfigureAwait(false);

                TrackBackgroundTask(Task.Run(async () =>
                {
                    try
                    {
                        await startupOpLock.WaitAsync(sessionCt).ConfigureAwait(false);
                        try
                        {
                            // 若用户已发起显式 startup 修改，放弃滞后的初始 hello 状态补推，防止旧值反写覆盖新状态
                            if (Volatile.Read(ref startupMutationCount) > 0) return;
                            bool startupEnabled = !isCrossAccountUac && StartupManager.IsEnabled();
                            if (!sessionCt.IsCancellationRequested && server.IsConnected && Volatile.Read(ref startupMutationCount) == 0)
                            {
                                await SendAsync(new SensorPipeMessage(
                                    Type: "hello",
                                    StartupEnabled: startupEnabled,
                                    IsElevatedAgent: isElevated), sessionCt).ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            startupOpLock.Release();
                        }
                    }
                    catch
                    {
                        // 握手期断开或取消时静默结束
                    }
                }, CancellationToken.None));

                // 命令读取任务
                readTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!sessionCt.IsCancellationRequested && server.IsConnected)
                        {
                            string? line = await reader.ReadLineAsync(sessionCt).ConfigureAwait(false);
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
                                    await initTask.WaitAsync(sessionCt).ConfigureAwait(false);
                                    var (curScope, curDeviceId) = GetDetailTarget();
                                    var reqScope = cmd.DetailScope ?? curScope;
                                    string? reqDeviceId = cmd.DetailScope.HasValue ? cmd.DetailDeviceId : curDeviceId;
                                    if (reqScope == DetailSectionKind.None) reqScope = DetailSectionKind.Cpu;

                                    bool needCpuFollowup = reqScope == DetailSectionKind.Cpu && monitor.NeedsCpuProcessBaseline();
                                    var adhocSnap = monitor.Collect(reqScope, reqDeviceId, isAdHocRefresh: true);
                                    await SendAsync(new SensorPipeMessage("snapshot", Snapshot: adhocSnap), sessionCt).ConfigureAwait(false);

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
                                    await initTask.WaitAsync(sessionCt).ConfigureAwait(false);
                                    string diag = monitor.GetDiagnosticSummary();
                                    await SendAsync(new SensorPipeMessage("diag", DiagnosticSummary: diag, RequestId: cmd.RequestId), sessionCt).ConfigureAwait(false);
                                    break;

                                case "startup":
                                    // 串行化计划任务读写并带回 RequestId，既不阻塞 readTask 处理 shutdown/detail/adhoc，也杜绝并发连点 COM 竞态
                                    bool target = cmd.StartupEnable == true;
                                    int? reqId = cmd.RequestId;
                                    Interlocked.Increment(ref startupMutationCount);
                                    TrackBackgroundTask(Task.Run(async () =>
                                    {
                                        try
                                        {
                                            if (isCrossAccountUac)
                                            {
                                                if (!sessionCt.IsCancellationRequested && server.IsConnected)
                                                {
                                                    await SendAsync(new SensorPipeMessage(
                                                        Type: "startup_result",
                                                        StartupEnabled: false,
                                                        StartupOk: false,
                                                        StartupError: "跨账号 UAC 会话下无法为标准用户注册高权限开机自启，请直接使用管理员账户登录桌面后再开启。",
                                                        RequestId: reqId), sessionCt).ConfigureAwait(false);
                                                }
                                                return;
                                            }

                                            await startupOpLock.WaitAsync(sessionCt).ConfigureAwait(false);
                                            try
                                            {
                                                bool ok = StartupManager.SetEnabled(target, out string err);
                                                bool enabledNow = ok ? target : StartupManager.IsEnabled();
                                                if (!sessionCt.IsCancellationRequested && server.IsConnected)
                                                {
                                                    await SendAsync(new SensorPipeMessage(
                                                        Type: "startup_result",
                                                        StartupEnabled: enabledNow,
                                                        StartupOk: ok,
                                                        StartupError: err,
                                                        RequestId: reqId), sessionCt).ConfigureAwait(false);
                                                }
                                            }
                                            finally
                                            {
                                                startupOpLock.Release();
                                            }
                                        }
                                        catch
                                        {
                                            // 会话断开时静默结束
                                        }
                                    }, CancellationToken.None));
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

                await initTask.WaitAsync(sessionCt).ConfigureAwait(false);

                while (!sessionCt.IsCancellationRequested && server.IsConnected)
                {
                    var (scope, deviceId) = GetDetailTarget();
                    var snap = monitor.Collect(scope, deviceId, isAdHocRefresh: false);
                    await SendAsync(new SensorPipeMessage("snapshot", Snapshot: snap), sessionCt).ConfigureAwait(false);

                    int waitMs = Volatile.Read(ref intervalMs);
                    _ = await wakeup.WaitAsync(waitMs, sessionCt).ConfigureAwait(false);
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
                    try { await readTask.ConfigureAwait(false); } catch { }
                }

                Task[] remainingBg;
                lock (bgLock)
                {
                    remainingBg = [.. pendingBgTasks];
                }
                if (remainingBg.Length > 0)
                {
                    try { await Task.WhenAll(remainingBg).ConfigureAwait(false); } catch { }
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
