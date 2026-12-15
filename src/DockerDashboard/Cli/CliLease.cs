namespace DockerDashboard.Cli;

public sealed record CliLeaseHolder(string Owner, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt);

public sealed record CliLeaseSnapshot(CliLeaseHolder? Holder, IReadOnlyList<(string Owner, DateTimeOffset QueuedAt)> Queue);

public enum CliLeaseOutcome { Acquired, Renewed, HeldByOther, Released, NotHolder, NotHeld }

/// <summary>
/// CLI 環境佔用：全機單一持有者＋FIFO 排隊＋逾時自動交棒。只存記憶體。
/// 所有狀態由單一 lock 保護；<see cref="Changed"/> 一律在鎖外觸發。
/// </summary>
public sealed class CliLease
{
    public static readonly TimeSpan Duration = TimeSpan.FromHours(2);

    private sealed class Waiter(string owner, DateTimeOffset queuedAt)
    {
        public string Owner { get; } = owner;
        public DateTimeOffset QueuedAt { get; } = queuedAt;
        // 同一 owner 重複排隊共用一筆，各自等待的 Task 都掛在這裡
        public List<TaskCompletionSource> Awaiters { get; } = [];
    }

    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private readonly List<Waiter> _queue = [];
    private CliLeaseHolder? _holder;

    public CliLease(TimeProvider time)
    {
        _time = time;
        _timer = time.CreateTimer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action? Changed;

    public CliLeaseOutcome TryTake(string owner)
    {
        CliLeaseOutcome outcome;
        bool changed;
        lock (_gate)
        {
            changed = ExpireLocked();
            if (_holder is null)
            {
                SetHolderLocked(owner);
                outcome = CliLeaseOutcome.Acquired;
                changed = true;
            }
            else if (_holder.Owner == owner)
            {
                SetHolderLocked(owner, _holder.AcquiredAt);
                outcome = CliLeaseOutcome.Renewed;
                changed = true;
            }
            else
            {
                outcome = CliLeaseOutcome.HeldByOther;
            }
        }
        RaiseIf(changed);
        return outcome;
    }

    /// <summary>
    /// 取得或續約即完成。同一 owner 重複排隊共用一筆佇列項目；其中一個等待被取消時，
    /// 只有該 owner 已無其他等待者才移除佇列項目。
    /// </summary>
    public async Task TakeWaitAsync(string owner, CancellationToken ct)
    {
        TaskCompletionSource tcs;
        bool changed = false;
        lock (_gate)
        {
            changed = ExpireLocked();
            if (_holder is null)
            {
                SetHolderLocked(owner);
                changed = true;
                tcs = Completed();
            }
            else if (_holder.Owner == owner)
            {
                SetHolderLocked(owner, _holder.AcquiredAt);
                changed = true;
                tcs = Completed();
            }
            else
            {
                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var waiter = _queue.Find(w => w.Owner == owner);
                if (waiter is null)
                {
                    waiter = new Waiter(owner, _time.GetUtcNow());
                    _queue.Add(waiter);
                    changed = true;
                }
                waiter.Awaiters.Add(tcs);
            }
        }
        RaiseIf(changed);

        try
        {
            await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            bool cancelChanged = false;
            lock (_gate)
            {
                var waiter = _queue.Find(w => w.Awaiters.Contains(tcs));
                if (waiter is not null)
                {
                    waiter.Awaiters.Remove(tcs);
                    if (waiter.Awaiters.Count == 0)
                        _queue.Remove(waiter);
                    cancelChanged = true;
                }
                else if (tcs.Task.IsCompletedSuccessfully && _holder?.Owner == owner)
                {
                    // 取消與取得同時發生：呼叫端已放棄，不能讓它白佔 2 小時
                    PromoteLocked();
                    cancelChanged = true;
                }
            }
            RaiseIf(cancelChanged);
            throw;
        }
    }

    public CliLeaseOutcome Release(string owner)
    {
        CliLeaseOutcome outcome;
        bool changed;
        lock (_gate)
        {
            changed = ExpireLocked();
            if (_holder is null)
                outcome = CliLeaseOutcome.NotHeld;
            else if (_holder.Owner != owner)
                outcome = CliLeaseOutcome.NotHolder;
            else
            {
                PromoteLocked();
                outcome = CliLeaseOutcome.Released;
                changed = true;
            }
        }
        RaiseIf(changed);
        return outcome;
    }

    public void ForceRelease()
    {
        lock (_gate)
            PromoteLocked();
        RaiseIf(true);
    }

    public bool CheckWrite(string? owner, out CliLeaseHolder? blocking)
    {
        bool allowed;
        bool changed;
        lock (_gate)
        {
            changed = ExpireLocked();
            if (_holder is null)
            {
                blocking = null;
                allowed = true;
            }
            else if (owner is not null && _holder.Owner == owner)
            {
                SetHolderLocked(owner, _holder.AcquiredAt);
                blocking = null;
                allowed = true;
                changed = true;
            }
            else
            {
                blocking = _holder;
                allowed = false;
            }
        }
        RaiseIf(changed);
        return allowed;
    }

    public CliLeaseSnapshot Snapshot()
    {
        bool changed;
        CliLeaseSnapshot snapshot;
        lock (_gate)
        {
            changed = ExpireLocked();
            snapshot = new CliLeaseSnapshot(_holder, _queue.Select(w => (w.Owner, w.QueuedAt)).ToList());
        }
        RaiseIf(changed);
        return snapshot;
    }

    private void OnTimer(object? _)
    {
        bool changed;
        lock (_gate)
            changed = ExpireLocked();
        RaiseIf(changed);
    }

    private static TaskCompletionSource Completed()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private void RaiseIf(bool changed)
    {
        if (changed)
            Changed?.Invoke();
    }

    // 呼叫端須持鎖。計時器之外再做惰性檢查，避免計時器延遲時讀到過期持有者
    private bool ExpireLocked()
    {
        if (_holder is null || _time.GetUtcNow() < _holder.ExpiresAt)
            return false;
        PromoteLocked();
        return true;
    }

    // 呼叫端須持鎖。清掉持有者並交給佇列下一位（可能無人）
    private void PromoteLocked()
    {
        _holder = null;
        if (_queue.Count == 0)
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        var next = _queue[0];
        _queue.RemoveAt(0);
        SetHolderLocked(next.Owner);
        foreach (var tcs in next.Awaiters)
            tcs.TrySetResult();
    }

    // 呼叫端須持鎖。acquiredAt 為 null 表示新取得
    private void SetHolderLocked(string owner, DateTimeOffset? acquiredAt = null)
    {
        var now = _time.GetUtcNow();
        _holder = new CliLeaseHolder(owner, acquiredAt ?? now, now + Duration);
        _timer.Change(Duration, Timeout.InfiniteTimeSpan);
    }
}
