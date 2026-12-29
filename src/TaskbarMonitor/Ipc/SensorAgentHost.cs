using System.Diagnostics;
using System.IO;
using System.Text;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;

namespace TaskbarMonitor.Ipc;

/// <summary>
/// 无头高权限采集代理（TaskbarMonitor.exe --sensor）：
/// 不加载任何 WPF 界面模块，仅承载 PawnIO/LHM/NVML/内存/网速硬件采集与计划任务自启操作，
/// 通过命名管道向普通权限 UI 进程推送遥测快照，并监听父 UI 进程存活防止产生孤儿进程。
/// </summary>
internal static class SensorAgentHost
{
    private const string AgentMutexName = @"Local\TaskbarMonitor_SensorAgent_v2";

    public static int Run(int? parentPid)
    {
        using var mutex = new Mutex(true, AgentMutexName, out bool createdNew);
        if (!createdNew)
        {
            return 0;
        }

        AppLogger.Info($"高权限采集代理启动 (PID={Environment.ProcessId}, ParentUiPid={parentPid?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, Admin={ProcessElevationHelper.IsCurrentProcessElevated()})");

        using var cts = new CancellationTokenSource();
        using var monitor = new HardwareMonitorService();
        monitor.Initialize();

        if (parentPid.HasValue)
        {
            StartParentWatcher(parentPid.Value, cts);
        }

        try
        {
            RunServerLoopAsync(monitor, cts).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (Exception ex)
        {
            AppLogger.Error("采集代理主循环异常退出", ex);
        }

        AppLogger.Info("高权限采集代理已退出");
        return 0;
    }

    private static void StartParentWatcher(int parentPid, CancellationTokenSource cts)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                await parent.WaitForExitAsync(cts.Token);
                AppLogger.Info($"检测到 UI 进程 (PID={parentPid}) 已退出，采集代理随之退出");
                cts.Cancel();
            }
            catch (ArgumentException)
            {
                // 父进程在绑定前已退出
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

    private static async Task RunServerLoopAsync(HardwareMonitorService monitor, CancellationTokenSource cts)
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

        while (!ct.IsCancellationRequested)
        {
            using var server = SensorPipeProtocol.CreateSecuredServerStream();
            await server.WaitForConnectionAsync(ct);

            using var writeLock = new SemaphoreSlim(1, 1);
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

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

            // 连上瞬间立即回传开机自启状态与管理员标识
            await SendAsync(new SensorPipeMessage(
                Type: "hello",
                StartupEnabled: StartupManager.IsEnabled(),
                IsElevatedAgent: ProcessElevationHelper.IsCurrentProcessElevated()), ct);

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sessionCt = sessionCts.Token;

            // 托管 CPU 首帧补推任务，确保切区/断连时立即取消并在会话释放 writeLock/writer/server 前完全收敛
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

            // 命令读取任务
            var readTask = Task.Run(async () =>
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
                                var (curScope, curDeviceId) = GetDetailTarget();
                                var reqScope = cmd.DetailScope ?? curScope;
                                string? reqDeviceId = cmd.DetailScope.HasValue ? cmd.DetailDeviceId : curDeviceId;
                                if (reqScope == DetailSectionKind.None) reqScope = DetailSectionKind.Cpu;

                                // 立即零等待返回首帧（RAM/GPU/NET 在 10~15ms 内即含完整 Top 5，CPU 即含完整每核柱阵）；
                                // 仅当 CPU 进程差分基线刚初始化时，后台 160ms 后静默补推一帧 Top 5 进程，零阻塞打开窗口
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
            }, sessionCt);

            // 主采样推送循环
            try
            {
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
                // 管道断开，回到外层等待重连（若父 UI 已死则 watcher 会触发 cts.Cancel）
            }

            SetDetailTarget(DetailSectionKind.None, null);
            CancelPendingFollowup();
            sessionCts.Cancel();
            try { await readTask; } catch { }

            Task[] remainingFollowups;
            lock (followupLock)
            {
                remainingFollowups = [.. pendingFollowups];
            }
            if (remainingFollowups.Length > 0)
            {
                try { await Task.WhenAll(remainingFollowups); } catch { }
            }
        }
    }
}
