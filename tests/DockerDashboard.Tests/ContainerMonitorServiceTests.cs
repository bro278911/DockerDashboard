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

    private sealed class FakeDockerCliService : IDockerCliService
    {
        private readonly object _psLock = new();
        private readonly Dictionary<int, TaskCompletionSource> _psWaiters = new();

        public List<ContainerInfo>? Containers { get; set; }
        public int PsCalls { get; private set; }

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
            lock (_psLock)
                PsWaiter(++PsCalls).TrySetResult();
            return Task.FromResult(Containers);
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
