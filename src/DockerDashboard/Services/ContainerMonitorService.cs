using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DockerDashboard.Models;

namespace DockerDashboard.Services;

public class ContainerMonitorService : IDisposable
{
    // 事件串流健康時，定期輪詢只當保底
    internal static readonly TimeSpan EventDrivenPollFloor = TimeSpan.FromSeconds(30);
    // 串流存活這麼久（或讀到第一行）才算健康
    internal static readonly TimeSpan EventsHealthyAfter = TimeSpan.FromSeconds(5);

    private readonly IDockerCliService _dockerCli;
    private readonly TimeProvider _timeProvider;
    private readonly object _stateLock = new();
    private readonly object _pollLock = new();
    private TimeSpan _pollInterval;
    private bool _eventsHealthy;
    private bool _lastQueryFailed;
    private long _issuedQueries;
    // 最近一次失敗完成時已發出的最大序號；不大於它的查詢成功也不算數
    private long _failedThroughQuery;
    private readonly object _publishLock = new();
    private long _publishedQuery;
    private CancellationTokenSource? _pollWakeCts;
    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private Task? _eventsTask;
    private ProcessStream? _eventsProcess;
    private Dictionary<string, ContainerStatus> _previousStates = new();
    private readonly object _eventRefreshLock = new();
    private CancellationTokenSource? _eventRefreshCts;
    private int _refreshSuspendCount;
    private int _pendingRefresh;

    public event Action<List<ContainerInfo>>? ContainersUpdated;
    public event Action<string, ContainerStatus>? ContainerCrashed;

    public ContainerMonitorService(IDockerCliService dockerCli, TimeProvider? timeProvider = null)
    {
        _dockerCli = dockerCli;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal TimeSpan CurrentPollInterval
    {
        get
        {
            lock (_pollLock)
                return _eventsHealthy && !_lastQueryFailed && _pollInterval < EventDrivenPollFloor
                    ? EventDrivenPollFloor
                    : _pollInterval;
        }
    }

    internal void SetEventsHealthy(bool healthy)
    {
        lock (_pollLock)
        {
            var wasHealthy = _eventsHealthy;
            _eventsHealthy = healthy;
            // CancelAsync：不在持鎖的呼叫堆疊上直接續跑輪詢迴圈
            if (wasHealthy && !healthy)
                _ = _pollWakeCts?.CancelAsync();
        }
    }

    private long BeginQuery()
    {
        lock (_pollLock)
            return ++_issuedQueries;
    }

    // docker ps 失敗後改回設定間隔，直到失敗之後才發出的查詢成功；否則崩潰通知最晚要等到保底間隔
    private void CompleteQuery(long query, bool failed)
    {
        lock (_pollLock)
        {
            if (!failed)
            {
                if (query > _failedThroughQuery)
                    _lastQueryFailed = false;
                return;
            }

            var wasFailed = _lastQueryFailed;
            _lastQueryFailed = true;
            _failedThroughQuery = _issuedQueries;
            if (!wasFailed && _eventsHealthy)
                _ = _pollWakeCts?.CancelAsync();
        }
    }

    public void Start(TimeSpan interval)
    {
        Stop();
        lock (_pollLock)
        {
            _eventsHealthy = false;
            _lastQueryFailed = false;
            _failedThroughQuery = 0;
            _pollInterval = interval;
        }
        _cts = new CancellationTokenSource();
        _monitorTask = MonitorLoop(_cts.Token);
        _eventsTask = EventsLoop(_cts.Token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        CancelEventRefreshDebounce();
        _eventsProcess?.Dispose();
        _eventsProcess = null;
        _monitorTask = null;
        _eventsTask = null;
        _cts?.Dispose();
        _cts = null;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        CancelEventRefreshDebounce();
        _eventsProcess?.Dispose();
        _eventsProcess = null;

        var tasks = new[] { _monitorTask, _eventsTask }
            .Where(t => t is { IsCompleted: false })
            .Select(t => t!)
            .ToArray();

        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { }
        }

        _monitorTask = null;
        _eventsTask = null;
        _cts?.Dispose();
        _cts = null;
    }

    private async Task MonitorLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (IsRefreshSuspended())
                {
                    await WaitForNextPollAsync(ct);
                    continue;
                }

                var query = BeginQuery();
                var containers = await _dockerCli.GetRunningContainersAsync(ct);
                CompleteQuery(query, containers == null);
                // docker ps 失敗回 null：跳過本輪，避免整批誤判為停止（狀態燈全紅閃爍）
                if (containers != null)
                    Publish(query, containers);

                await WaitForNextPollAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ContainerMonitor] MonitorLoop error: {ex.Message}");
            }
        }
    }

    // 等下一輪輪詢；事件串流轉為不健康、或查詢轉為失敗時提早返回
    private async Task WaitForNextPollAsync(CancellationToken ct)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task delay;
        lock (_pollLock)
        {
            // 舊迴圈（已 Stop）不得覆蓋新迴圈的喚醒來源：取消檢查與發布須在同一把鎖內
            ct.ThrowIfCancellationRequested();
            _pollWakeCts = wake;
            delay = Task.Delay(CurrentPollInterval, _timeProvider, wake.Token);
        }

        try
        {
            await delay;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_pollLock)
            {
                if (ReferenceEquals(_pollWakeCts, wake))
                    _pollWakeCts = null;
            }
        }
    }

    private async Task EventsLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ProcessStream? stream = null;
            var markedHealthy = false;
            using var healthyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                stream = _dockerCli.StartDockerEvents();
                if (ct.IsCancellationRequested)
                    break;

                _eventsProcess = stream;
                var reader = stream.StandardOutput;
                var healthyDelay = Task.Delay(EventsHealthyAfter, _timeProvider, healthyCts.Token);

                while (!ct.IsCancellationRequested)
                {
                    var read = reader.ReadLineAsync(ct).AsTask();
                    if (!markedHealthy && await Task.WhenAny(read, healthyDelay) == healthyDelay)
                        MarkHealthy();

                    var line = await read;
                    if (line == null) break;
                    MarkHealthy();

                    if (IsContainerStateEvent(line))
                    {
                        ScheduleEventRefresh();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ContainerMonitor] EventsLoop error: {ex.Message}");
            }
            finally
            {
                healthyCts.Cancel();
                // 啟動即失敗的串流不喚醒輪詢；已 Stop 的舊迴圈不動新狀態
                if (markedHealthy && !ct.IsCancellationRequested)
                    SetEventsHealthy(false);
                stream?.Dispose();
                if (ReferenceEquals(_eventsProcess, stream))
                    _eventsProcess = null;
            }

            if (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(3), _timeProvider, ct); }
                catch (OperationCanceledException) { break; }
            }

            void MarkHealthy()
            {
                if (markedHealthy || ct.IsCancellationRequested) return;
                markedHealthy = true;
                SetEventsHealthy(true);
            }
        }
    }

    internal static bool IsContainerStateEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Action", out var action))
            {
                var act = action.GetString() ?? "";
                return act is "start" or "stop" or "die" or "kill" or "pause" or "unpause" or "restart"
                    or "create" or "destroy" or "rename";
            }
        }
        catch { }
        return false;
    }

    // 定期輪詢與事件刷新會並行；較舊的查詢較晚返回時丟棄，否則畫面回到舊狀態、崩潰通知重複
    private void Publish(long query, List<ContainerInfo> containers)
    {
        lock (_publishLock)
        {
            if (query < _publishedQuery) return;
            _publishedQuery = query;
            DetectCrashes(containers);
            ContainersUpdated?.Invoke(containers);
        }
    }

    private void DetectCrashes(List<ContainerInfo> containers)
    {
        var crashes = new List<(string Name, ContainerStatus Status)>();

        lock (_stateLock)
        {
            var newStates = new Dictionary<string, ContainerStatus>();

            foreach (var c in containers)
            {
                var key = c.Names.TrimStart('/');
                var status = ParseStatus(c.State);
                newStates[key] = status;

                if (_previousStates.TryGetValue(key, out var prev) &&
                    prev == ContainerStatus.Running &&
                    (status == ContainerStatus.Exited || status == ContainerStatus.Dead))
                {
                    crashes.Add((key, status));
                }
            }

            _previousStates = newStates;
        }

        foreach (var (name, status) in crashes)
            ContainerCrashed?.Invoke(name, status);
    }

    // 回傳是否真的取得容器清單並發出 ContainersUpdated（suspend／docker 失敗 = false，
    // 呼叫端據此判斷服務狀態可否信任，不可把「不知道」當「沒在跑」）
    public async Task<bool> ForceRefreshAsync()
    {
        try
        {
            if (IsRefreshSuspended())
            {
                Interlocked.Exchange(ref _pendingRefresh, 1);
                return false;
            }

            var query = BeginQuery();
            var containers = await _dockerCli.GetRunningContainersAsync();
            CompleteQuery(query, containers == null);
            if (containers == null) return false;
            Publish(query, containers);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ContainerMonitor] ForceRefreshAsync error: {ex.Message}");
            return false;
        }
    }

    public static ContainerStatus ParseStatus(string state)
    {
        return state.ToLowerInvariant() switch
        {
            "running" => ContainerStatus.Running,
            "exited" => ContainerStatus.Exited,
            "dead" => ContainerStatus.Dead,
            "restarting" => ContainerStatus.Restarting,
            "paused" => ContainerStatus.Paused,
            _ => ContainerStatus.Unknown
        };
    }

    public void Dispose()
    {
        // 先取消並殺掉 events process，再靜默等背景 task 最多 3 秒收尾
        _cts?.Cancel();
        CancelEventRefreshDebounce();
        _eventsProcess?.Dispose();
        _eventsProcess = null;

        var pending = new[] { _monitorTask, _eventsTask }
            .Where(t => t is { IsCompleted: false })
            .Select(t => t!)
            .ToArray();
        if (pending.Length > 0)
        {
            try { Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(3)); } catch { }
        }

        _monitorTask = null;
        _eventsTask = null;
        _cts?.Dispose();
        _cts = null;
        GC.SuppressFinalize(this);
    }

    public IDisposable SuspendRefreshes()
    {
        Interlocked.Increment(ref _refreshSuspendCount);
        return new RefreshSuspension(this);
    }

    private bool IsRefreshSuspended() => Volatile.Read(ref _refreshSuspendCount) > 0;

    private void ResumeRefreshes()
    {
        if (Interlocked.Decrement(ref _refreshSuspendCount) != 0)
            return;

        if (Interlocked.Exchange(ref _pendingRefresh, 0) == 1)
            _ = ForceRefreshAsync();
    }

    private void ScheduleEventRefresh()
    {
        CancellationTokenSource cts;
        lock (_eventRefreshLock)
        {
            _eventRefreshCts?.Cancel();
            _eventRefreshCts?.Dispose();
            _eventRefreshCts = new CancellationTokenSource();
            cts = _eventRefreshCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(700, cts.Token);
                await ForceRefreshAsync();
            }
            catch (OperationCanceledException) { }
        });
    }

    private void CancelEventRefreshDebounce()
    {
        lock (_eventRefreshLock)
        {
            _eventRefreshCts?.Cancel();
            _eventRefreshCts?.Dispose();
            _eventRefreshCts = null;
        }
    }

    private sealed class RefreshSuspension : IDisposable
    {
        private ContainerMonitorService? _owner;

        public RefreshSuspension(ContainerMonitorService owner) => _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ResumeRefreshes();
        }
    }
}
