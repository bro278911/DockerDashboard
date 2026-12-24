using DockerDashboard.Models;
using DockerDashboard.Services;
using Microsoft.Extensions.Time.Testing;

namespace DockerDashboard.Tests;

public class ContainerMonitorServiceTests
{
    [Fact]
    public async Task ForceRefreshAsync_SkipsUpdate_WhenDockerPsFails()
    {
        var cli = new FakeDockerCliService { Containers = null };
        using var monitor = new ContainerMonitorService(cli);
        var updated = false;
        monitor.ContainersUpdated += _ => updated = true;

        await monitor.ForceRefreshAsync();

        Assert.False(updated);
    }

    [Fact]
    public async Task ForceRefreshAsync_RaisesUpdate_WhenDockerPsSucceeds()
    {
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli);
        var updated = false;
        monitor.ContainersUpdated += _ => updated = true;

        await monitor.ForceRefreshAsync();

        Assert.True(updated);
    }

    [Fact]
    public void CurrentPollInterval_依健康狀態取間隔()
    {
        using var monitor = new ContainerMonitorService(new FakeDockerCliService { Containers = [] }, new FakeTimeProvider());
        monitor.Start(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(5), monitor.CurrentPollInterval);
        monitor.SetEventsHealthy(true);
        Assert.Equal(TimeSpan.FromSeconds(30), monitor.CurrentPollInterval);
    }

    [Fact]
    public void CurrentPollInterval_設定值大於30秒時不縮短()
    {
        using var monitor = new ContainerMonitorService(new FakeDockerCliService { Containers = [] }, new FakeTimeProvider());
        monitor.Start(TimeSpan.FromSeconds(60));
        monitor.SetEventsHealthy(true);
        Assert.Equal(TimeSpan.FromSeconds(60), monitor.CurrentPollInterval);
    }

    [Fact]
    public async Task 事件串流未健康時_用設定間隔()
    {
        var time = new FakeTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(1);
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(2);
    }

    // Start 返回時第一輪已在等 5 秒（健康旗標設定前），所以先走完這 5 秒，下一輪才是 30 秒。
    // 整段在 Task.Run 內跑：沒有 SynchronizationContext，Advance 返回前輪詢迴圈已走到下一次等待，
    // 「未滿 30 秒不輪詢」的斷言才不會空過。
    [Fact]
    public Task 健康時_滿30秒才輪詢() => Task.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);
        await cli.WaitForPsCallsAsync(1);
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(2);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(2, cli.PsCalls);
        time.Advance(TimeSpan.FromSeconds(1));
        await cli.WaitForPsCallsAsync(3);
    });

    [Fact]
    public async Task 健康轉不健康_立即喚醒輪詢()
    {
        var time = new FakeTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);
        await cli.WaitForPsCallsAsync(1);
        monitor.SetEventsHealthy(false);          // 不前進時間
        await cli.WaitForPsCallsAsync(2);
        Assert.Equal(TimeSpan.FromSeconds(5), monitor.CurrentPollInterval);
    }

    [Fact]
    public Task 等待30秒中轉不健康_立即喚醒輪詢() => Task.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(2);
        monitor.SetEventsHealthy(false);          // 此時正在等 30 秒，不前進時間
        await cli.WaitForPsCallsAsync(3);
    });

    [Fact]
    public void Start_重設健康旗標()
    {
        using var monitor = new ContainerMonitorService(new FakeDockerCliService { Containers = [] }, new FakeTimeProvider());
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);
        monitor.Start(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(5), monitor.CurrentPollInterval);
    }

    [Fact]
    public Task 健康時定期輪詢查詢失敗_用設定間隔重試() => Task.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);
        cli.Containers = null;
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(2);
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(3);
    });

    [Fact]
    public Task 等待30秒中ForceRefresh查詢失敗_喚醒後用設定間隔重試() => Task.Run(async () =>
    {
        var time = new TimerSignalingTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(2);          // 此時正在等 30 秒
        cli.Containers = null;
        await monitor.ForceRefreshAsync();         // 第 3 次
        await cli.WaitForPsCallsAsync(4);          // 被喚醒的輪詢
        await time.WaitForTimersAsync(TimeSpan.FromSeconds(5), 2);   // 喚醒後的 5 秒等待已掛上
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(5);
    });

    [Fact]
    public Task 查詢失敗後成功一次_回到30秒保底() => Task.Run(async () =>
    {
        var time = new FakeTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);
        cli.Containers = null;
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(2);
        cli.Containers = [];
        time.Advance(TimeSpan.FromSeconds(5));
        await cli.WaitForPsCallsAsync(3);
        Assert.Equal(TimeSpan.FromSeconds(30), monitor.CurrentPollInterval);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(3, cli.PsCalls);
        time.Advance(TimeSpan.FromSeconds(1));
        await cli.WaitForPsCallsAsync(4);
    });

    [Fact]
    public async Task 暫停刷新期間的ForceRefresh_不算查詢失敗()
    {
        var cli = new FakeDockerCliService { Containers = null };
        using var monitor = new ContainerMonitorService(cli, new FakeTimeProvider());
        using var suspension = monitor.SuspendRefreshes();
        monitor.Start(TimeSpan.FromSeconds(5));    // 暫停中，輪詢迴圈不查 docker
        monitor.SetEventsHealthy(true);

        Assert.False(await monitor.ForceRefreshAsync());

        Assert.Equal(0, cli.PsCalls);
        Assert.Equal(TimeSpan.FromSeconds(30), monitor.CurrentPollInterval);
    }

    [Fact]
    public async Task 失敗前發出的查詢後來成功_不清除失敗狀態()
    {
        var time = new TimerSignalingTimeProvider();
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, time);
        monitor.Start(TimeSpan.FromSeconds(5));
        monitor.SetEventsHealthy(true);

        var held = new TaskCompletionSource<List<ContainerInfo>?>();
        cli.HoldNextPs = held;
        var queryA = monitor.ForceRefreshAsync();                    // A 已發出、尚未返回
        cli.Containers = null;
        Assert.False(await monitor.ForceRefreshAsync());             // B 回 null
        await time.WaitForTimersAsync(TimeSpan.FromSeconds(5), 2);   // 被喚醒的輪詢也查完（null）並掛上等待

        held.SetResult([]);
        Assert.True(await queryA);
        Assert.Equal(TimeSpan.FromSeconds(5), monitor.CurrentPollInterval);

        cli.Containers = [];
        Assert.True(await monitor.ForceRefreshAsync());              // 失敗之後才發出的查詢
        Assert.Equal(TimeSpan.FromSeconds(30), monitor.CurrentPollInterval);
    }

    [Fact]
    public async Task 較舊的查詢較晚返回_不覆蓋較新的結果()
    {
        var cli = new FakeDockerCliService { Containers = [] };
        using var monitor = new ContainerMonitorService(cli, new TimerSignalingTimeProvider());
        List<ContainerInfo>? last = null;
        monitor.ContainersUpdated += c => last = c;
        monitor.Start(TimeSpan.FromSeconds(5));

        var held = new TaskCompletionSource<List<ContainerInfo>?>();
        cli.HoldNextPs = held;
        var older = monitor.ForceRefreshAsync();
        var newer = new List<ContainerInfo> { new() { Names = "svc", State = "exited" } };
        cli.Containers = newer;
        Assert.True(await monitor.ForceRefreshAsync());

        held.SetResult([new() { Names = "svc", State = "running" }]);
        Assert.True(await older);
        Assert.Same(newer, last);
    }

    // 這三種事件只改變容器清單，不立刻刷新要等到保底輪詢（最久 30 秒）
    [Theory]
    [InlineData("create")]
    [InlineData("destroy")]
    [InlineData("rename")]
    public void 容器增刪改名事件_觸發刷新(string action) =>
        Assert.True(ContainerMonitorService.IsContainerStateEvent($$"""{"Action":"{{action}}"}"""));

    // 讓測試能等到「某個長度的計時器已掛上」，喚醒後才前進時間不會落空
    private sealed class TimerSignalingTimeProvider : FakeTimeProvider
    {
        private readonly object _lock = new();
        private readonly Dictionary<(TimeSpan, int), TaskCompletionSource> _waiters = new();
        private readonly Dictionary<TimeSpan, int> _counts = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            lock (_lock)
            {
                var count = _counts[dueTime] = _counts.GetValueOrDefault(dueTime) + 1;
                Waiter((dueTime, count)).TrySetResult();
            }
            return timer;
        }

        public Task WaitForTimersAsync(TimeSpan dueTime, int count)
        {
            lock (_lock)
                return Waiter((dueTime, count)).Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private TaskCompletionSource Waiter((TimeSpan, int) key)
        {
            if (!_waiters.TryGetValue(key, out var waiter))
                _waiters[key] = waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return waiter;
        }
    }

    private sealed class FakeDockerCliService : IDockerCliService
    {
        private readonly object _psLock = new();
        private readonly Dictionary<int, TaskCompletionSource> _psWaiters = new();

        public List<ContainerInfo>? Containers { get; set; }
        public int PsCalls { get; private set; }
        // 讓下一次 docker ps 卡住，由測試放行
        public TaskCompletionSource<List<ContainerInfo>?>? HoldNextPs { get; set; }

        // 5 秒真實逾時只是失敗保險，避免測試卡死
        public Task WaitForPsCallsAsync(int n)
        {
            lock (_psLock)
                return PsWaiter(n).Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private TaskCompletionSource PsWaiter(int n)
        {
            if (!_psWaiters.TryGetValue(n, out var waiter))
                _psWaiters[n] = waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return waiter;
        }

        public bool UseComposeV2 { get; set; } = true;
        public DockerMode DockerMode { get; set; }
        public string WslDistroName { get; set; } = "";
        public int BuildKitParallelism { get; set; }

        public Task<bool> IsDockerAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<ContainerInfo>?> GetRunningContainersAsync(CancellationToken ct = default)
        {
            var result = Containers;
            TaskCompletionSource<List<ContainerInfo>?>? hold;
            lock (_psLock)
            {
                (hold, HoldNextPs) = (HoldNextPs, null);
                PsWaiter(++PsCalls).TrySetResult();
            }
            return hold?.Task ?? Task.FromResult(result);
        }

        public ProcessStream StartComposeLogStream(string workingDirectory, string serviceName) => throw new NotSupportedException();
        public ProcessStream StartComposeWatch(string workingDirectory, IEnumerable<string> serviceNames) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> ComposeUpServicesAsync(string workingDirectory, IReadOnlyList<string> serviceNames, Action<string> onOutput, CancellationToken ct, string? extraOverrideFile = null) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> RestartContainerAsync(string containerNameOrId, Action<string> onOutput, CancellationToken ct) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> ComposeDownWithLogAsync(string workingDirectory, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> ComposeStopWithLogAsync(string workingDirectory, Action<string> onOutput, string? serviceName = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> GetContainerLogsAsync(string containerNameOrId, int tail = 30, CancellationToken ct = default) => throw new NotSupportedException();
        public ProcessStream StartDockerEvents() => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerImagePruneAsync(bool all, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerVolumePruneAsync(Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerSystemPruneAsync(bool all, bool includeVolumes, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
