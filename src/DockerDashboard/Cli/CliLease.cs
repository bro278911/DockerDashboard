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
        public List<Awaiter> Awaiters { get; } = [];
    }

    private sealed class Awaiter
    {
        public TaskCompletionSource Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // 取得當下的持有紀錄，與完成 Tcs 同在鎖內設定
        public CliLeaseHolder? Holder { get; set; }
        // 在鎖內由取消回呼設定；等待端在登記解除後於鎖內讀取
        public bool Cancelled { get; set; }
    }

    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private readonly object _gate = new();
    private readonly List<Waiter> _queue = [];
    // 因「交棒」而取得、且尚未取消的等待者；持有者以其他路徑（續約、釋放）變動時清空
    private readonly HashSet<Awaiter> _granted = [];
    private CliLeaseHolder? _holder;

    public CliLease(TimeProvider time)
    {
        _time = time;
        _timer = time.CreateTimer(OnTimer, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event Action? Changed;

    /// <summary>Holder 為判定當下（鎖內）的持有者：取得／續約是自己，HeldByOther 是擋住的人。</summary>
    public (CliLeaseOutcome Outcome, CliLeaseHolder? Holder) TryTake(string owner)
    {
        CliLeaseOutcome outcome;
        CliLeaseHolder holder;
        bool changed;
        lock (_gate)
        {
            changed = ExpireLocked();
            if (_holder is null)
            {
                holder = SetHolderLocked(owner);
                outcome = CliLeaseOutcome.Acquired;
                changed = true;
            }
            else if (_holder.Owner == owner)
            {
                holder = SetHolderLocked(owner, _holder.AcquiredAt);
                outcome = CliLeaseOutcome.Renewed;
                changed = true;
            }
            else
            {
                holder = _holder;
                outcome = CliLeaseOutcome.HeldByOther;
            }
        }
        RaiseIf(changed);
        return (outcome, holder);
    }

    /// <summary>
    /// 取得或續約即完成。同一 owner 重複排隊共用一筆佇列項目；其中一個等待被取消時，
    /// 只有該 owner 已無其他等待者才移除佇列項目。已因交棒取得、取消才到時，
    /// 只有該次取得的等待者全部取消才交棒給下一位（取消在鎖內處理，與交棒不會交錯）。
    /// </summary>
    public Task<CliLeaseHolder> TakeWaitAsync(string owner, CancellationToken ct) =>
        TakeWaitAsync(owner, ct, callback => ct.Register(callback));

    // register 是測試縫：測試可手動決定取消回呼何時觸發、登記何時解除，不必靠 CancellationTokenSource 的回呼順序
    internal async Task<CliLeaseHolder> TakeWaitAsync(
        string owner, CancellationToken ct, Func<Action, IAsyncDisposable> register)
    {
        var awaiter = new Awaiter();
        bool changed;
        lock (_gate)
        {
            changed = ExpireLocked();
            if (_holder is null)
            {
                awaiter.Holder = SetHolderLocked(owner);
                changed = true;
                awaiter.Tcs.SetResult();
            }
            else if (_holder.Owner == owner)
            {
                awaiter.Holder = SetHolderLocked(owner, _holder.AcquiredAt);
                changed = true;
                awaiter.Tcs.SetResult();
            }
            else
            {
                var waiter = _queue.Find(w => w.Owner == owner);
                if (waiter is null)
                {
                    waiter = new Waiter(owner, _time.GetUtcNow());
                    _queue.Add(waiter);
                    changed = true;
                }
                waiter.Awaiters.Add(awaiter);
            }
        }
        RaiseIf(changed);

        var registration = register(() => OnCancel(awaiter));
        await awaiter.Tcs.Task.ConfigureAwait(false);
        // Dispose 會等執行中的取消回呼結束，之後 Cancelled 不再變動
        await registration.DisposeAsync().ConfigureAwait(false);
        lock (_gate)
        {
            if (awaiter.Cancelled)
                throw new OperationCanceledException(ct);
            return awaiter.Holder!;
        }
    }

    private void OnCancel(Awaiter awaiter)
    {
        bool changed = false;
        lock (_gate)
        {
            var waiter = _queue.Find(w => w.Awaiters.Contains(awaiter));
            if (waiter is not null)
            {
                awaiter.Cancelled = true;
                waiter.Awaiters.Remove(awaiter);
                if (waiter.Awaiters.Count == 0)
                    _queue.Remove(waiter);
                changed = true;
            }
            else if (_granted.Remove(awaiter))
            {
                // 取消與取得同時發生：呼叫端已放棄；全部放棄就不能讓該 owner 白佔 2 小時
                awaiter.Cancelled = true;
                if (_granted.Count == 0)
                {
                    PromoteLocked();
                    changed = true;
                }
            }
            // 其餘（取得時即完成者）已成功取得，取消不再生效，照常回傳成功
        }
        awaiter.Tcs.TrySetResult();
        RaiseIf(changed);
    }

    /// <summary>Holder 只在 NotHolder 時有值：判定當下擋住的持有者。</summary>
    public (CliLeaseOutcome Outcome, CliLeaseHolder? Holder) Release(string owner)
    {
        CliLeaseOutcome outcome;
        CliLeaseHolder? blocking = null;
        bool changed;
        lock (_gate)
        {
            changed = ExpireLocked();
            if (_holder is null)
                outcome = CliLeaseOutcome.NotHeld;
            else if (_holder.Owner != owner)
            {
                outcome = CliLeaseOutcome.NotHolder;
                blocking = _holder;
            }
            else
            {
                PromoteLocked();
                outcome = CliLeaseOutcome.Released;
                changed = true;
            }
        }
        RaiseIf(changed);
        return (outcome, blocking);
    }

    /// <summary>只在持有者仍是 expectedOwner 時解除，避免確認期間換人後誤解除未經確認的新持有者。</summary>
    public bool ForceRelease(string expectedOwner)
    {
        bool released;
        lock (_gate)
        {
            released = _holder?.Owner == expectedOwner;
            if (released)
                PromoteLocked();
        }
        RaiseIf(released);
        return released;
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
        {
            changed = ExpireLocked();
            // 計時器依單調時鐘、到期判斷讀牆鐘，兩者可能因調時有落差：觸發時尚未到期就重排剩餘時間
            if (!changed && _holder is not null)
                _timer.Change(_holder.ExpiresAt - _time.GetUtcNow(), Timeout.InfiniteTimeSpan);
        }
        RaiseIf(changed);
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
        _granted.Clear();
        if (_queue.Count == 0)
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        var next = _queue[0];
        _queue.RemoveAt(0);
        var holder = SetHolderLocked(next.Owner);
        foreach (var awaiter in next.Awaiters)
        {
            awaiter.Holder = holder;
            _granted.Add(awaiter);
            awaiter.Tcs.TrySetResult();
        }
    }

    // 呼叫端須持鎖。acquiredAt 為 null 表示新取得
    private CliLeaseHolder SetHolderLocked(string owner, DateTimeOffset? acquiredAt = null)
    {
        var now = _time.GetUtcNow();
        _granted.Clear();
        _holder = new CliLeaseHolder(owner, acquiredAt ?? now, now + Duration);
        _timer.Change(Duration, Timeout.InfiniteTimeSpan);
        return _holder;
    }
}
