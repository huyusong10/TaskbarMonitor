using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;

namespace TaskbarMonitor.Ipc;

/// <summary>
/// 普通权限 UI 进程侧的硬件数据客户端：
/// 全链路显式脱离 WPF DispatcherSynchronizationContext（全部 ConfigureAwait(false)），
/// 上行命令经单消费者 Channel 严格按 FIFO 顺序写出，每次重连前清空旧会话残留指令并携带 RequestId 匹配应答；
/// 若用户取消 UAC 提权或代理连续重连失败，自动透明回落至本进程内的非管理员 HardwareMonitorService。
/// </summary>
internal sealed class SensorPipeClient : IDisposable
{
    private sealed record PendingRequest<T>(int RequestId, TaskCompletionSource<T> Tcs);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _fallbackWakeup = new(0, 1);
    private readonly Channel<SensorPipeCommand> _commandQueue = Channel.CreateUnbounded<SensorPipeCommand>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly object _fallbackLock = new();
    private readonly List<Task> _localFollowupTasks = [];
    private CancellationTokenSource? _localFollowupCts;
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private HardwareMonitorService? _localFallback;
    private PendingRequest<string>? _pendingDiag;
    private PendingRequest<(bool Ok, bool Enabled, string Error)>? _pendingStartup;

    private readonly object _adhocWaitLock = new();
    private TaskCompletionSource<HardwareSnapshot>? _pendingAdHocTcs;
    private DetailSectionKind _pendingAdHocScope;
    private string? _pendingAdHocDeviceId;

    private readonly object _detailLock = new();
    private volatile bool _isConnectedToAgent;
    private volatile bool _isElevatedAgent;
    private DetailSectionKind _detailScope = DetailSectionKind.None;
    private string? _detailDeviceId;
    private volatile int _refreshIntervalMs = 1000;
    private volatile bool _isStartupEnabled;
    private int _nextRequestId;
    private int _lastStartupReqId;
    private int _appliedStartupReqId;
    private int _shutdownNotified;
    private int _sessionHadHello;
    private volatile bool _disposed;

    public event Action<HardwareSnapshot>? SnapshotReceived;

    public bool IsConnectedToAgent => _isConnectedToAgent;
    public bool IsElevatedAgent => _isElevatedAgent;
    public bool IsStartupEnabled => _isStartupEnabled;

    public async Task RunAsync(bool spawnedByElevatedParent, int initialIntervalMs, CancellationToken ct)
    {
        _refreshIntervalMs = initialIntervalMs;

        // 1. 尝试连接已有（或由高权限父进程刚启动）的采集代理管道
        int initialConnectTimeoutMs = spawnedByElevatedParent ? 10_000 : 350;
        bool connected = await TryConnectPipeAsync(initialConnectTimeoutMs, ct).ConfigureAwait(false);

        // 2. 非高权限父进程拉起且尚未发现代理时，自动触发一次提权拉起 --sensor 代理
        if (!connected && !spawnedByElevatedParent)
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                using var agentProc = ProcessElevationHelper.LaunchElevatedSensorAgent(exePath, Environment.ProcessId);
                if (agentProc is not null)
                {
                    connected = await TryConnectPipeAsync(8000, ct).ConfigureAwait(false);
                }
            }
        }

        // 管道瞬断后先退避重连：仅对连续短时失败计数，一旦新会话稳定收到 hello 即清零计数防止长期运行累积退化
        int consecutiveFailures = 0;
        while (connected && !ct.IsCancellationRequested)
        {
            Volatile.Write(ref _sessionHadHello, 0);
            DrainCommandQueue();
            EnqueueCommand(new SensorPipeCommand("config", IntervalMs: _refreshIntervalMs));

            DetailSectionKind currentScope;
            string? currentDeviceId;
            lock (_detailLock)
            {
                currentScope = _detailScope;
                currentDeviceId = _detailDeviceId;
            }
            if (currentScope != DetailSectionKind.None)
            {
                EnqueueCommand(new SensorPipeCommand("detail", DetailOpen: true, DetailScope: currentScope, DetailDeviceId: currentDeviceId));
            }

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var writerTask = RunCommandWriterLoopAsync(sessionCts.Token);
            try
            {
                await ReadPipeLoopAsync(sessionCts.Token).ConfigureAwait(false);
            }
            finally
            {
                sessionCts.Cancel();
                try { await writerTask.ConfigureAwait(false); } catch { }
                ClosePipeResources();
            }

            if (ct.IsCancellationRequested) return;

            if (Volatile.Read(ref _sessionHadHello) != 0)
            {
                consecutiveFailures = 0;
            }
            if (++consecutiveFailures > 2) break;

            await Task.Delay(300, ct).ConfigureAwait(false);
            connected = await TryConnectPipeAsync(2500, ct).ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested) return;

        // 3. 优雅降级：用户拒绝 UAC 或代理不可用时，无缝切换本进程非管理员采集
        await RunLocalFallbackLoopAsync(ct).ConfigureAwait(false);
    }

    private void DrainCommandQueue()
    {
        while (_commandQueue.Reader.TryRead(out _))
        {
        }
    }

    private async Task<bool> TryConnectPipeAsync(int totalTimeoutMs, CancellationToken ct)
    {
        long deadline = Environment.TickCount64 + totalTimeoutMs;
        while (!ct.IsCancellationRequested && Environment.TickCount64 < deadline)
        {
            var client = new NamedPipeClientStream(".", SensorPipeProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                int sliceMs = (int)Math.Clamp(deadline - Environment.TickCount64, 50, 400);
                await client.ConnectAsync(sliceMs, ct).ConfigureAwait(false);
                _pipe = client;
                _writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                _isConnectedToAgent = true;
                AppLogger.Info("UI 进程已连接高权限采集代理管道");
                return true;
            }
            catch (TimeoutException)
            {
                client.Dispose();
                await Task.Delay(80, ct).ConfigureAwait(false);
            }
            catch (IOException)
            {
                client.Dispose();
                await Task.Delay(80, ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex)
            {
                client.Dispose();
                AppLogger.Warn("连接采集代理管道被拒绝，将回退本地降级模式", ex);
                return false;
            }
        }

        return false;
    }

    private async Task RunCommandWriterLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var cmd in _commandQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!_isConnectedToAgent) break;
                await WriteCommandSerializedAsync(cmd, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 会话结束
        }
    }

    private async Task ReadPipeLoopAsync(CancellationToken ct)
    {
        var pipe = _pipe;
        if (pipe is null) return;
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;

                var msg = SensorPipeProtocol.DeserializeMessage(line);
                if (msg is null) continue;

                switch (msg.Type)
                {
                    case "hello":
                        Volatile.Write(ref _sessionHadHello, 1);
                        _isElevatedAgent = msg.IsElevatedAgent == true;
                        // 仅在尚未发起过显式开机自启切换前采用握手回传状态，防止迟到的初始 hello 反写覆盖最新状态
                        if (msg.StartupEnabled.HasValue && Volatile.Read(ref _lastStartupReqId) == 0)
                        {
                            _isStartupEnabled = msg.StartupEnabled.Value;
                        }
                        break;

                    case "snapshot":
                        if (msg.Snapshot is not null)
                        {
                            TryCompletePendingAdHoc(msg.Snapshot);
                            SnapshotReceived?.Invoke(msg.Snapshot);
                        }
                        break;

                    case "diag":
                        CompletePendingRequest(ref _pendingDiag, msg.RequestId, msg.DiagnosticSummary ?? string.Empty);
                        break;

                    case "startup_result":
                        if (msg.StartupEnabled.HasValue &&
                            (!msg.RequestId.HasValue || msg.RequestId.Value >= Volatile.Read(ref _appliedStartupReqId)))
                        {
                            if (msg.RequestId.HasValue) Volatile.Write(ref _appliedStartupReqId, msg.RequestId.Value);
                            _isStartupEnabled = msg.StartupEnabled.Value;
                        }
                        CompletePendingRequest(ref _pendingStartup, msg.RequestId, (msg.StartupOk == true, _isStartupEnabled, msg.StartupError ?? string.Empty));
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        catch (IOException ex)
        {
            AppLogger.Warn("与采集代理管道连接中断，尝试重连或切入本地降级采集", ex);
        }
        finally
        {
            _isConnectedToAgent = false;
            Interlocked.Exchange(ref _pendingDiag, null)?.Tcs.TrySetCanceled(ct);
            Interlocked.Exchange(ref _pendingStartup, null)?.Tcs.TrySetCanceled(ct);
            CancelPendingAdHoc();
        }
    }

    private static void CompletePendingRequest<T>(ref PendingRequest<T>? slot, int? responseRequestId, T result)
    {
        var current = Volatile.Read(ref slot);
        if (current is null) return;
        if (responseRequestId.HasValue && current.RequestId != responseRequestId.Value) return;
        if (ReferenceEquals(Interlocked.CompareExchange(ref slot, null, current), current))
        {
            current.Tcs.TrySetResult(result);
        }
    }

    private async Task RunLocalFallbackLoopAsync(CancellationToken ct)
    {
        AppLogger.Info("启用普通权限本地降级采集模式（无需管理员权限）");
        _isStartupEnabled = await Task.Run(StartupManager.IsEnabled, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // 在局部变量完成硬件初始化，再受锁检查取消/释放态发布到字段，防止退出竞态泄漏 HardwareMonitorService
        var localService = new HardwareMonitorService();
        try
        {
            await Task.Run(localService.Initialize, ct).ConfigureAwait(false);
        }
        catch
        {
            localService.Dispose();
            throw;
        }

        CancellationTokenSource followupRootCts;
        lock (_fallbackLock)
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                localService.Dispose();
                return;
            }
            _localFallback = localService;
            followupRootCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _localFollowupCts = followupRootCts;
        }

        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                DetailSectionKind scope;
                string? deviceId;
                lock (_detailLock)
                {
                    scope = _detailScope;
                    deviceId = _detailDeviceId;
                }
                var snap = await Task.Run(() => localService.Collect(scope, deviceId, isAdHocRefresh: false), ct).ConfigureAwait(false);
                SnapshotReceived?.Invoke(snap);
                try
                {
                    _ = await _fallbackWakeup.WaitAsync(_refreshIntervalMs, ct).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
        finally
        {
            Task[] followups;
            lock (_fallbackLock)
            {
                try { followupRootCts.Cancel(); } catch { }
                followups = [.. _localFollowupTasks];
                _localFollowupTasks.Clear();
                if (ReferenceEquals(_localFallback, localService))
                {
                    _localFallback = null;
                }
                if (ReferenceEquals(_localFollowupCts, followupRootCts))
                {
                    _localFollowupCts = null;
                }
            }

            if (followups.Length > 0)
            {
                try { await Task.WhenAll(followups).ConfigureAwait(false); } catch { }
            }

            followupRootCts.Dispose();
            localService.Dispose();
        }
    }

    public void SetRefreshInterval(int intervalMs)
    {
        _refreshIntervalMs = intervalMs;
        if (_isConnectedToAgent)
        {
            EnqueueCommand(new SensorPipeCommand("config", IntervalMs: intervalMs));
        }
        else if (!_disposed && _fallbackWakeup.CurrentCount == 0)
        {
            try { _fallbackWakeup.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void SetDetailTarget(DetailSectionKind scope, string? deviceId = null)
    {
        lock (_detailLock)
        {
            // 相同目标去重，避免切区流程中重复向管道发两条相同的 detail 指令
            if (_detailScope == scope && string.Equals(_detailDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _detailScope = scope;
            _detailDeviceId = deviceId;
        }

        if (_isConnectedToAgent)
        {
            EnqueueCommand(new SensorPipeCommand(
                "detail",
                DetailOpen: scope != DetailSectionKind.None,
                DetailScope: scope,
                DetailDeviceId: deviceId));
        }
        else if (scope != DetailSectionKind.Cpu)
        {
            HardwareMonitorService? local;
            lock (_fallbackLock)
            {
                local = _localFallback;
            }
            local?.ResetCpuProcessBaseline();
        }
    }

    /// <summary>
    /// 请求一次按区详采并短等完整首帧回传（RAM/GPU/NET 实测约 10~15ms，超时则由调用方回退缓存兜底），
    /// 彻底避免先闪残缺空壳帧再突变内容。
    /// </summary>
    public async Task<HardwareSnapshot?> RequestAdHocDetailRefreshAsync(
        DetailSectionKind scope,
        string? deviceId = null,
        int timeoutMs = 80)
    {
        if (_isConnectedToAgent)
        {
            var tcs = new TaskCompletionSource<HardwareSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_adhocWaitLock)
            {
                _pendingAdHocTcs?.TrySetCanceled();
                _pendingAdHocTcs = tcs;
                _pendingAdHocScope = scope;
                _pendingAdHocDeviceId = deviceId;
            }

            EnqueueCommand(new SensorPipeCommand(
                "adhoc",
                DetailScope: scope,
                DetailDeviceId: deviceId));

            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
            finally
            {
                lock (_adhocWaitLock)
                {
                    if (ReferenceEquals(_pendingAdHocTcs, tcs))
                    {
                        _pendingAdHocTcs = null;
                    }
                }
            }
        }

        HardwareMonitorService? local;
        CancellationToken fallbackCt = CancellationToken.None;
        lock (_fallbackLock)
        {
            local = _localFallback;
            if (_localFollowupCts is not null) fallbackCt = _localFollowupCts.Token;
        }

        if (local is not null && !fallbackCt.IsCancellationRequested)
        {
            bool needCpuFollowup = scope == DetailSectionKind.Cpu && local.NeedsCpuProcessBaseline();
            var snap = await Task.Run(() => local.Collect(scope, deviceId, isAdHocRefresh: true)).ConfigureAwait(false);
            SnapshotReceived?.Invoke(snap);

            if (needCpuFollowup && !fallbackCt.IsCancellationRequested)
            {
                Task followupTask = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(160, fallbackCt).ConfigureAwait(false);
                        DetailSectionKind curScope;
                        string? curDev;
                        lock (_detailLock)
                        {
                            curScope = _detailScope;
                            curDev = _detailDeviceId;
                        }
                        if (!fallbackCt.IsCancellationRequested && curScope == DetailSectionKind.Cpu)
                        {
                            var followup = local.Collect(DetailSectionKind.Cpu, curDev, isAdHocRefresh: true);
                            SnapshotReceived?.Invoke(followup);
                        }
                    }
                    catch
                    {
                        // 退出或取消阶段静默忽略
                    }
                }, CancellationToken.None);

                lock (_fallbackLock)
                {
                    _localFollowupTasks.RemoveAll(t => t.IsCompleted);
                    _localFollowupTasks.Add(followupTask);
                }
            }

            return snap;
        }

        return null;
    }

    private void TryCompletePendingAdHoc(HardwareSnapshot snapshot)
    {
        TaskCompletionSource<HardwareSnapshot>? matched = null;
        lock (_adhocWaitLock)
        {
            if (_pendingAdHocTcs is not null &&
                snapshot.DetailScope == _pendingAdHocScope &&
                (string.IsNullOrEmpty(_pendingAdHocDeviceId) ||
                 string.Equals(snapshot.DetailDeviceId, _pendingAdHocDeviceId, StringComparison.OrdinalIgnoreCase)))
            {
                matched = _pendingAdHocTcs;
                _pendingAdHocTcs = null;
            }
        }
        matched?.TrySetResult(snapshot);
    }

    private void CancelPendingAdHoc()
    {
        TaskCompletionSource<HardwareSnapshot>? pending;
        lock (_adhocWaitLock)
        {
            pending = _pendingAdHocTcs;
            _pendingAdHocTcs = null;
        }
        pending?.TrySetCanceled();
    }

    public async Task<string> GetDiagnosticSummaryAsync()
    {
        if (_isConnectedToAgent)
        {
            int reqId = Interlocked.Increment(ref _nextRequestId);
            var req = new PendingRequest<string>(reqId, new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));
            Interlocked.Exchange(ref _pendingDiag, req)?.Tcs.TrySetCanceled();
            EnqueueCommand(new SensorPipeCommand("diag", RequestId: reqId));
            using var timeout = new CancellationTokenSource(1500);
            try
            {
                string res = await req.Tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                return $"运行模式：双进程同权嵌入（UI 普通权限 + 采集代理高权限隔离）\n{res}";
            }
            catch
            {
                return "查询采集代理状态超时，请稍候重试。";
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref _pendingDiag, null, req);
            }
        }

        HardwareMonitorService? local;
        lock (_fallbackLock)
        {
            local = _localFallback;
        }

        if (local is not null)
        {
            return $"运行模式：普通权限降级模式（未启用高权限采集代理，CPU 温功耗已降级）\n{local.GetDiagnosticSummary()}";
        }

        return "正在初始化采集服务，请稍候重试。";
    }

    public async Task<(bool Ok, bool Enabled, string Error)> SetStartupEnabledAsync(bool enable)
    {
        if (_isConnectedToAgent)
        {
            int reqId = Interlocked.Increment(ref _nextRequestId);
            Volatile.Write(ref _lastStartupReqId, reqId);
            var req = new PendingRequest<(bool, bool, string)>(reqId, new TaskCompletionSource<(bool, bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously));
            Interlocked.Exchange(ref _pendingStartup, req)?.Tcs.TrySetCanceled();
            EnqueueCommand(new SensorPipeCommand("startup", StartupEnable: enable, RequestId: reqId));
            using var timeout = new CancellationTokenSource(6000);
            try
            {
                return await req.Tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                return (false, _isStartupEnabled, "设置开机自启超时");
            }
            finally
            {
                _ = Interlocked.CompareExchange(ref _pendingStartup, null, req);
            }
        }

        return (false, _isStartupEnabled, "当前处于未提权降级模式，设置静默提权开机自启需要管理员权限。请重新启动程序并允许 UAC 授权后再开启。");
    }

    /// <summary>
    /// 退出前在串行写锁保护下安全发送 shutdown 指令，彻底避免与异步写协程并发撞毁 StreamWriter
    /// </summary>
    public void NotifyShutdownToAgent()
    {
        if (Interlocked.Exchange(ref _shutdownNotified, 1) != 0) return;
        if (!_isConnectedToAgent || _writer is null || _pipe is null || !_pipe.IsConnected) return;
        bool acquired = false;
        try
        {
            acquired = _writeLock.Wait(200);
            if (!acquired) return;
            if (_pipe is not null && _pipe.IsConnected && _writer is not null)
            {
                string json = SensorPipeProtocol.SerializeCommand(new SensorPipeCommand("shutdown"));
                _writer.WriteLine(json);
                _writer.Flush();
            }
        }
        catch
        {
            // 退出阶段忽略管道异常
        }
        finally
        {
            if (acquired)
            {
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void EnqueueCommand(SensorPipeCommand cmd)
    {
        _ = _commandQueue.Writer.TryWrite(cmd);
    }

    private async Task WriteCommandSerializedAsync(SensorPipeCommand cmd, CancellationToken ct)
    {
        if (!_isConnectedToAgent || _writer is null || _pipe is null || !_pipe.IsConnected) return;
        string json = SensorPipeProtocol.SerializeCommand(cmd);
        bool acquired = false;
        try
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            if (_pipe is not null && _pipe.IsConnected && _writer is not null)
            {
                await _writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 管道异常或释放阶段由读循环统一处理
        }
        finally
        {
            if (acquired)
            {
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void ClosePipeResources()
    {
        bool acquired = false;
        try
        {
            acquired = _writeLock.Wait(200);
            if (acquired)
            {
                _writer?.Dispose();
                _writer = null;
                _pipe?.Dispose();
                _pipe = null;
            }
            else
            {
                // 未拿到写锁时绝不并发 Dispose StreamWriter，仅关闭底层管道句柄强行唤醒阻塞写操作
                _pipe?.Dispose();
                _pipe = null;
            }
        }
        catch
        {
            // 释放阶段忽略异常
        }
        finally
        {
            if (acquired)
            {
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _commandQueue.Writer.TryComplete();
        NotifyShutdownToAgent();
        ClosePipeResources();

        lock (_fallbackLock)
        {
            try { _localFollowupCts?.Cancel(); } catch { }
            _localFallback?.Dispose();
            _localFallback = null;
        }

        _writeLock.Dispose();
        _fallbackWakeup.Dispose();
    }
}
