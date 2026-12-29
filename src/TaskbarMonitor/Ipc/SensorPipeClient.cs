using System.IO;
using System.IO.Pipes;
using System.Text;
using TaskbarMonitor.Infrastructure;
using TaskbarMonitor.Models;
using TaskbarMonitor.Sensors;
using TaskbarMonitor.Taskbar;

namespace TaskbarMonitor.Ipc;

/// <summary>
/// 普通权限 UI 进程侧的硬件数据客户端：
/// 优先连接高权限 --sensor 采集代理的命名管道；若用户取消 UAC 提权或代理暂不可用，
/// 自动透明回落至本进程内的非管理员 HardwareMonitorService（仍完整采集 Win32 CPU 频载、NVML GPU、内存与网速）。
/// </summary>
internal sealed class SensorPipeClient : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _fallbackWakeup = new(0, 1);

    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private HardwareMonitorService? _localFallback;
    private TaskCompletionSource<string>? _pendingDiagTcs;
    private TaskCompletionSource<(bool Ok, bool Enabled, string Error)>? _pendingStartupTcs;

    private readonly object _detailLock = new();
    private volatile bool _isConnectedToAgent;
    private volatile bool _isElevatedAgent;
    private DetailSectionKind _detailScope = DetailSectionKind.None;
    private string? _detailDeviceId;
    private volatile int _refreshIntervalMs = 1000;
    private volatile bool _isStartupEnabled;
    private bool _disposed;

    public event Action<HardwareSnapshot>? SnapshotReceived;

    public bool IsConnectedToAgent => _isConnectedToAgent;
    public bool IsElevatedAgent => _isElevatedAgent;
    public bool IsStartupEnabled => _isStartupEnabled;

    public async Task RunAsync(bool spawnedByElevatedParent, int initialIntervalMs, CancellationToken ct)
    {
        _refreshIntervalMs = initialIntervalMs;

        // 1. 尝试连接已有（或由高权限父进程刚启动）的采集代理管道
        int initialConnectTimeoutMs = spawnedByElevatedParent ? 4000 : 350;
        bool connected = await TryConnectPipeAsync(initialConnectTimeoutMs, ct);

        // 2. 非高权限父进程拉起且尚未发现代理时，自动触发一次提权拉起 --sensor 代理
        if (!connected && !spawnedByElevatedParent)
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var agentProc = ProcessElevationHelper.LaunchElevatedSensorAgent(exePath, Environment.ProcessId);
                if (agentProc is not null)
                {
                    connected = await TryConnectPipeAsync(6000, ct);
                }
            }
        }

        if (connected)
        {
            await SendCommandAsync(new SensorPipeCommand("config", IntervalMs: _refreshIntervalMs), ct);
            await ReadPipeLoopAsync(ct);
            if (ct.IsCancellationRequested) return;
        }

        // 3. 优雅降级：用户拒绝 UAC 或代理不可用时，无缝切换本进程非管理员采集
        await RunLocalFallbackLoopAsync(ct);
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
                await client.ConnectAsync(sliceMs, ct);
                _pipe = client;
                _writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                _isConnectedToAgent = true;
                AppLogger.Info("UI 进程已连接高权限采集代理管道");
                return true;
            }
            catch (TimeoutException)
            {
                client.Dispose();
                await Task.Delay(80, ct);
            }
            catch (IOException)
            {
                client.Dispose();
                await Task.Delay(80, ct);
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

    private async Task ReadPipeLoopAsync(CancellationToken ct)
    {
        if (_pipe is null) return;
        using var reader = new StreamReader(_pipe, Encoding.UTF8, leaveOpen: true);
        try
        {
            while (!ct.IsCancellationRequested && _pipe.IsConnected)
            {
                string? line = await reader.ReadLineAsync(ct);
                if (line is null) break;

                var msg = SensorPipeProtocol.DeserializeMessage(line);
                if (msg is null) continue;

                switch (msg.Type)
                {
                    case "hello":
                        _isElevatedAgent = msg.IsElevatedAgent == true;
                        if (msg.StartupEnabled.HasValue) _isStartupEnabled = msg.StartupEnabled.Value;
                        break;

                    case "snapshot":
                        if (msg.Snapshot is not null)
                        {
                            SnapshotReceived?.Invoke(msg.Snapshot);
                        }
                        break;

                    case "diag":
                        _pendingDiagTcs?.TrySetResult(msg.DiagnosticSummary ?? string.Empty);
                        break;

                    case "startup_result":
                        if (msg.StartupEnabled.HasValue) _isStartupEnabled = msg.StartupEnabled.Value;
                        _pendingStartupTcs?.TrySetResult((msg.StartupOk == true, _isStartupEnabled, msg.StartupError ?? string.Empty));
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
            AppLogger.Warn("与采集代理管道连接中断，切入本地降级采集", ex);
        }
        finally
        {
            _isConnectedToAgent = false;
            _pendingDiagTcs?.TrySetCanceled(ct);
            _pendingStartupTcs?.TrySetCanceled(ct);
        }
    }

    private async Task RunLocalFallbackLoopAsync(CancellationToken ct)
    {
        AppLogger.Info("启用普通权限本地降级采集模式（无需管理员权限）");
        _isStartupEnabled = await Task.Run(StartupManager.IsEnabled, ct);

        _localFallback = new HardwareMonitorService();
        await Task.Run(() => _localFallback.Initialize(), ct);

        while (!ct.IsCancellationRequested)
        {
            DetailSectionKind scope;
            string? deviceId;
            lock (_detailLock)
            {
                scope = _detailScope;
                deviceId = _detailDeviceId;
            }
            var snap = await Task.Run(() => _localFallback.Collect(scope, deviceId, isAdHocRefresh: false), ct);
            SnapshotReceived?.Invoke(snap);
            _ = await _fallbackWakeup.WaitAsync(_refreshIntervalMs, ct);
        }
    }

    public void SetRefreshInterval(int intervalMs)
    {
        _refreshIntervalMs = intervalMs;
        if (_isConnectedToAgent)
        {
            _ = SendCommandAsync(new SensorPipeCommand("config", IntervalMs: intervalMs), CancellationToken.None);
        }
        else if (_fallbackWakeup.CurrentCount == 0)
        {
            _fallbackWakeup.Release();
        }
    }

    public void SetDetailTarget(DetailSectionKind scope, string? deviceId = null)
    {
        lock (_detailLock)
        {
            _detailScope = scope;
            _detailDeviceId = deviceId;
        }

        if (_isConnectedToAgent)
        {
            _ = SendCommandAsync(new SensorPipeCommand(
                "detail",
                DetailOpen: scope != DetailSectionKind.None,
                DetailScope: scope,
                DetailDeviceId: deviceId), CancellationToken.None);
        }
        else if (scope != DetailSectionKind.Cpu)
        {
            _localFallback?.ResetCpuDeltaBaseline();
        }
    }

    public void RequestAdHocDetailRefresh(DetailSectionKind scope, string? deviceId = null)
    {
        if (_isConnectedToAgent)
        {
            _ = SendCommandAsync(new SensorPipeCommand(
                "adhoc",
                DetailScope: scope,
                DetailDeviceId: deviceId), CancellationToken.None);
        }
        else if (_localFallback is not null)
        {
            _ = Task.Run(async () =>
            {
                if (scope == DetailSectionKind.Cpu && _localFallback.NeedsCpuDeltaWarmup())
                {
                    _localFallback.CaptureCpuDeltaBaseline();
                    await Task.Delay(150);
                }
                var snap = _localFallback.Collect(scope, deviceId, isAdHocRefresh: true);
                SnapshotReceived?.Invoke(snap);
            });
        }
    }

    public async Task<string> GetDiagnosticSummaryAsync()
    {
        if (_isConnectedToAgent)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingDiagTcs = tcs;
            await SendCommandAsync(new SensorPipeCommand("diag"), CancellationToken.None);
            using var timeout = new CancellationTokenSource(1500);
            try
            {
                string res = await tcs.Task.WaitAsync(timeout.Token);
                return $"运行模式：双进程同权嵌入（UI 普通权限 + 采集代理高权限隔离）\n{res}";
            }
            catch
            {
                return "查询采集代理状态超时，请稍候重试。";
            }
        }

        if (_localFallback is not null)
        {
            return $"运行模式：普通权限降级模式（未启用高权限采集代理，CPU 温功耗已降级）\n{_localFallback.GetDiagnosticSummary()}";
        }

        return "正在初始化采集服务，请稍候重试。";
    }

    public async Task<(bool Ok, bool Enabled, string Error)> SetStartupEnabledAsync(bool enable)
    {
        if (_isConnectedToAgent)
        {
            var tcs = new TaskCompletionSource<(bool, bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingStartupTcs = tcs;
            await SendCommandAsync(new SensorPipeCommand("startup", StartupEnable: enable), CancellationToken.None);
            using var timeout = new CancellationTokenSource(6000);
            try
            {
                return await tcs.Task.WaitAsync(timeout.Token);
            }
            catch
            {
                return (false, _isStartupEnabled, "设置开机自启超时");
            }
        }

        return (false, _isStartupEnabled, "当前处于未提权降级模式，设置静默提权开机自启需要管理员权限。请重新启动程序并允许 UAC 授权后再开启。");
    }

    public void NotifyShutdownToAgent()
    {
        if (!_isConnectedToAgent || _writer is null || _pipe is null || !_pipe.IsConnected) return;
        try
        {
            string json = SensorPipeProtocol.SerializeCommand(new SensorPipeCommand("shutdown"));
            _writer.WriteLine(json);
            _writer.Flush();
        }
        catch
        {
            // 退出阶段忽略管道异常
        }
    }

    private async Task SendCommandAsync(SensorPipeCommand cmd, CancellationToken ct)
    {
        if (!_isConnectedToAgent || _writer is null || _pipe is null || !_pipe.IsConnected) return;
        string json = SensorPipeProtocol.SerializeCommand(cmd);
        await _writeLock.WaitAsync(ct);
        try
        {
            if (_pipe is not null && _pipe.IsConnected && _writer is not null)
            {
                await _writer.WriteLineAsync(json.AsMemory(), ct);
            }
        }
        catch
        {
            // 管道异常由读循环统一触发降级
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        NotifyShutdownToAgent();
        _writer?.Dispose();
        _pipe?.Dispose();
        _localFallback?.Dispose();
        _writeLock.Dispose();
        _fallbackWakeup.Dispose();
    }
}
