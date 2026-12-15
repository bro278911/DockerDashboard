using DockerDashboard.Cli;
using Microsoft.Extensions.Time.Testing;

namespace DockerDashboard.Tests;

public class CliLeaseTests
{
    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(5);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
    private readonly CliLease _lease;

    public CliLeaseTests() => _lease = new CliLease(_time);

    [Fact]
    public void 無人佔用時TryTake取得()
    {
        var (outcome, returned) = _lease.TryTake("A");
        Assert.Equal(CliLeaseOutcome.Acquired, outcome);
        var holder = _lease.Snapshot().Holder!;
        Assert.Equal("A", holder.Owner);
        Assert.Equal(_time.GetUtcNow() + CliLease.Duration, holder.ExpiresAt);
        Assert.Equal(holder, returned);
    }

    [Fact]
    public void 持有者再TryTake為續約並延長到期()
    {
        _lease.TryTake("A");
        _time.Advance(TimeSpan.FromMinutes(30));
        var (outcome, returned) = _lease.TryTake("A");
        Assert.Equal(CliLeaseOutcome.Renewed, outcome);
        Assert.Equal(_time.GetUtcNow() + CliLease.Duration, _lease.Snapshot().Holder!.ExpiresAt);
        Assert.Equal(_time.GetUtcNow() + CliLease.Duration, returned!.ExpiresAt);
    }

    [Fact]
    public void 續約後原到期時間不會交棒()
    {
        _lease.TryTake("A");
        var t = _lease.TakeWaitAsync("B", CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(90));
        _lease.TryTake("A");
        _time.Advance(TimeSpan.FromMinutes(60));
        Assert.False(t.IsCompleted);
        Assert.Equal("A", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public void 他人佔用時TryTake回HeldByOther()
    {
        _lease.TryTake("A");
        var (outcome, blocking) = _lease.TryTake("B");
        Assert.Equal(CliLeaseOutcome.HeldByOther, outcome);
        Assert.Equal("A", blocking!.Owner);
        Assert.Equal("A", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public async Task Release後佇列下一位取得()
    {
        _lease.TryTake("A");
        var t = _lease.TakeWaitAsync("B", CancellationToken.None);
        Assert.False(t.IsCompleted);

        Assert.Equal(CliLeaseOutcome.Released, _lease.Release("A").Outcome);
        var granted = await t.WaitAsync(Safety);
        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);
        Assert.Equal(_lease.Snapshot().Holder, granted);
    }

    [Fact]
    public async Task 佇列依先來後到()
    {
        _lease.TryTake("A");
        var b = _lease.TakeWaitAsync("B", CancellationToken.None);
        var c = _lease.TakeWaitAsync("C", CancellationToken.None);
        Assert.Equal(new[] { "B", "C" }, _lease.Snapshot().Queue.Select(q => q.Owner));

        _lease.Release("A");
        await b.WaitAsync(Safety);
        Assert.False(c.IsCompleted);
        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);

        _lease.Release("B");
        await c.WaitAsync(Safety);
        Assert.Equal("C", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public async Task 同一owner重複排隊只保留一筆()
    {
        _lease.TryTake("A");
        var b1 = _lease.TakeWaitAsync("B", CancellationToken.None);
        var b2 = _lease.TakeWaitAsync("B", CancellationToken.None);
        Assert.Single(_lease.Snapshot().Queue);

        _lease.Release("A");
        await b1.WaitAsync(Safety);
        await b2.WaitAsync(Safety);
    }

    [Fact]
    public async Task 同一owner其中一個等待取消時仍保留排隊()
    {
        _lease.TryTake("A");
        using var cts = new CancellationTokenSource();
        var b1 = _lease.TakeWaitAsync("B", cts.Token);
        var b2 = _lease.TakeWaitAsync("B", CancellationToken.None);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b1.WaitAsync(Safety));
        Assert.Single(_lease.Snapshot().Queue);

        _lease.Release("A");
        await b2.WaitAsync(Safety);
        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public async Task 等待被取消時自佇列移除且不取得()
    {
        _lease.TryTake("A");
        using var cts = new CancellationTokenSource();
        var t = _lease.TakeWaitAsync("B", cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.WaitAsync(Safety));
        Assert.Empty(_lease.Snapshot().Queue);

        _lease.Release("A");
        Assert.Null(_lease.Snapshot().Holder);
    }

    [Fact]
    public async Task 持有者自己TakeWait即續約並立即完成()
    {
        _lease.TryTake("A");
        _time.Advance(TimeSpan.FromMinutes(10));
        await _lease.TakeWaitAsync("A", CancellationToken.None).WaitAsync(Safety);
        Assert.Equal(_time.GetUtcNow() + CliLease.Duration, _lease.Snapshot().Holder!.ExpiresAt);
        Assert.Empty(_lease.Snapshot().Queue);
    }

    [Fact]
    public async Task 無人佔用時TakeWait直接取得()
    {
        await _lease.TakeWaitAsync("A", CancellationToken.None).WaitAsync(Safety);
        Assert.Equal("A", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public async Task 持有逾時後自動交給佇列下一位()
    {
        _lease.TryTake("A");
        var t = _lease.TakeWaitAsync("B", CancellationToken.None);
        var changed = 0;
        _lease.Changed += () => changed++;

        _time.Advance(CliLease.Duration);

        await t.WaitAsync(Safety);
        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void 持有逾時且無人排隊時釋放()
    {
        _lease.TryTake("A");
        _time.Advance(CliLease.Duration);
        Assert.Null(_lease.Snapshot().Holder);
    }

    [Fact]
    public void 非持有者Release回NotHolder_無人佔用Release回NotHeld()
    {
        Assert.Equal(CliLeaseOutcome.NotHeld, _lease.Release("A").Outcome);
        _lease.TryTake("A");
        var (outcome, blocking) = _lease.Release("B");
        Assert.Equal(CliLeaseOutcome.NotHolder, outcome);
        Assert.Equal("A", blocking!.Owner);
        Assert.Equal("A", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public void CheckWrite無人佔用允許()
    {
        Assert.True(_lease.CheckWrite(null, out var blocking));
        Assert.Null(blocking);
    }

    [Fact]
    public void CheckWrite匿名在他人持有時拒絕並回持有者()
    {
        _lease.TryTake("A");
        Assert.False(_lease.CheckWrite(null, out var blocking));
        Assert.Equal("A", blocking!.Owner);
        Assert.False(_lease.CheckWrite("B", out _));
    }

    [Fact]
    public void CheckWrite持有者本人允許並續約()
    {
        _lease.TryTake("A");
        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.True(_lease.CheckWrite("A", out var blocking));
        Assert.Null(blocking);
        Assert.Equal(_time.GetUtcNow() + CliLease.Duration, _lease.Snapshot().Holder!.ExpiresAt);
    }

    [Fact]
    public async Task ForceRelease交棒並觸發Changed()
    {
        _lease.TryTake("A");
        var t = _lease.TakeWaitAsync("B", CancellationToken.None);
        var changed = 0;
        _lease.Changed += () => changed++;

        Assert.True(_lease.ForceRelease("A"));

        await t.WaitAsync(Safety);
        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task ForceRelease持有者已不是預期對象時不解除()
    {
        _lease.TryTake("A");
        var t = _lease.TakeWaitAsync("B", CancellationToken.None);
        _lease.Release("A");
        await t.WaitAsync(Safety);
        var changed = 0;
        _lease.Changed += () => changed++;

        Assert.False(_lease.ForceRelease("A"));

        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);
        Assert.Equal(0, changed);
    }

    // 取消競態的決定性測試：取消回呼由測試手動觸發，且等待端的「登記解除」會卡到測試放行，
    // 所以「先取得、後取消」的順序完全由測試決定，不靠 CancellationTokenSource 的回呼順序或執行緒排程
    private sealed class ManualCancel : IAsyncDisposable
    {
        private readonly TaskCompletionSource _unregister = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _callback;

        public IAsyncDisposable Register(Action callback)
        {
            _callback = callback;
            return this;
        }

        public void Cancel()
        {
            _callback!();
            _unregister.SetResult();
        }

        public ValueTask DisposeAsync() => new(_unregister.Task);
    }

    private Task<CliLeaseHolder> TakeWithManualCancel(string owner, ManualCancel cancel) =>
        _lease.TakeWaitAsync(owner, CancellationToken.None, cancel.Register);

    [Fact]
    public async Task 同owner兩個等待者_一個在取得後才取消_另一個仍保有佔用()
    {
        _lease.TryTake("A");
        var cancel = new ManualCancel();
        var b1 = TakeWithManualCancel("B", cancel);
        var b2 = _lease.TakeWaitAsync("B", CancellationToken.None);
        var c = _lease.TakeWaitAsync("C", CancellationToken.None);

        _lease.Release("A");
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b1.WaitAsync(Safety));
        await b2.WaitAsync(Safety);
        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);
        Assert.Equal("C", Assert.Single(_lease.Snapshot().Queue).Owner);
        GC.KeepAlive(c);
    }

    [Fact]
    public async Task 同owner兩個等待者都在取得後取消_交棒給下一位()
    {
        _lease.TryTake("A");
        var cancel1 = new ManualCancel();
        var cancel2 = new ManualCancel();
        var b1 = TakeWithManualCancel("B", cancel1);
        var b2 = TakeWithManualCancel("B", cancel2);
        var c = _lease.TakeWaitAsync("C", CancellationToken.None);

        _lease.Release("A");
        cancel1.Cancel();
        cancel2.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b1.WaitAsync(Safety));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b2.WaitAsync(Safety));
        await c.WaitAsync(Safety);
        Assert.Equal("C", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public async Task 單一等待者在取得後才取消_交棒給下一位()
    {
        _lease.TryTake("A");
        var cancel = new ManualCancel();
        var b = TakeWithManualCancel("B", cancel);
        var c = _lease.TakeWaitAsync("C", CancellationToken.None);

        _lease.Release("A");
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.WaitAsync(Safety));
        await c.WaitAsync(Safety);
        Assert.Equal("C", _lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public async Task 取得後持有者以TryTake續約_之後等待者取消不會交棒()
    {
        _lease.TryTake("A");
        var cancel = new ManualCancel();
        var b = TakeWithManualCancel("B", cancel);
        var c = _lease.TakeWaitAsync("C", CancellationToken.None);

        _lease.Release("A");
        _lease.TryTake("B");
        cancel.Cancel();

        // B 已以 TryTake 合法續約，取消不得把這份佔用交出去
        await b.WaitAsync(Safety);
        Assert.Equal("B", _lease.Snapshot().Holder!.Owner);
        Assert.Equal("C", Assert.Single(_lease.Snapshot().Queue).Owner);
        GC.KeepAlive(c);
    }

    [Fact]
    public async Task 計時器觸發時牆鐘尚未到期_重排計時器後仍會交棒()
    {
        var skewed = new SkewedTimeProvider(_time);
        var lease = new CliLease(skewed);
        lease.TryTake("A");
        var t = lease.TakeWaitAsync("B", CancellationToken.None);
        skewed.Skew = TimeSpan.FromMinutes(10);

        _time.Advance(CliLease.Duration);
        Assert.False(t.IsCompleted);

        _time.Advance(TimeSpan.FromMinutes(10));
        await t.WaitAsync(Safety);
        Assert.Equal("B", lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public void ForceRelease無人持有時不觸發Changed()
    {
        var changed = 0;
        _lease.Changed += () => changed++;
        Assert.False(_lease.ForceRelease("A"));
        Assert.Equal(0, changed);
    }

    // 牆鐘（GetUtcNow）落後計時器所用的單調時鐘，模擬 NTP 調時
    private sealed class SkewedTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        public TimeSpan Skew { get; set; }

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() - Skew;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }

    [Fact]
    public void Changed在鎖外觸發_事件內可呼叫Snapshot()
    {
        CliLeaseSnapshot? seen = null;
        _lease.Changed += () => seen = _lease.Snapshot();
        _lease.TryTake("A");
        Assert.Equal("A", seen!.Holder!.Owner);
    }
}
