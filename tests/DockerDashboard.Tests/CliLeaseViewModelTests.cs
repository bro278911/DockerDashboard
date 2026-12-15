using System.IO;
using DockerDashboard.Cli;
using DockerDashboard.Services;
using DockerDashboard.ViewModels;
using Microsoft.Extensions.Time.Testing;

namespace DockerDashboard.Tests;

// 主視窗的 CLI 佔用標籤與強制解除；測試中沒有 Dispatcher，標籤同步更新
public class CliLeaseViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clileasevm-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new();
    private readonly CliLease _lease;
    private readonly MainViewModel _vm;

    public CliLeaseViewModelTests()
    {
        _lease = new CliLease(_time);
        _vm = new MainViewModel(
            new CliBackendTests.FakeCli(), new CliBackendTests.FakeGit(),
            new ComposeFileScanner(new ScanCacheService(Path.Combine(_root, "cache.json"))),
            new SettingsService(Path.Combine(_root, "settings.json")),
            new ContainerMonitorService(new CliBackendTests.FakeCli()), new CliBackendTests.FakeHostBuild(),
            new FastDevReloadService(),
            (UpdateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(UpdateService)),
            new FrontendProcessManager(new NodeProcessService()), _lease);
    }

    public void Dispose()
    {
        _vm.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void 無人佔用時標籤為null()
    {
        Assert.Null(_vm.CliLeaseLabel);
    }

    [Fact]
    public void 取得佔用後標籤含擁有者與到期時間()
    {
        _lease.TryTake("alice");

        var expires = _lease.Snapshot().Holder!.ExpiresAt.ToLocalTime();
        Assert.Equal($"CLI 佔用：alice（到 {expires:HH:mm}）", _vm.CliLeaseLabel);
    }

    [Fact]
    public async Task 有人排隊時標籤附排隊人數()
    {
        _lease.TryTake("alice");
        using var cts = new CancellationTokenSource();
        var waiting = _lease.TakeWaitAsync("bob", cts.Token);

        Assert.EndsWith("，排隊 1", _vm.CliLeaseLabel);

        cts.Cancel();
        await waiting.ContinueWith(_ => { });
    }

    [Fact]
    public void 釋放後標籤回到null()
    {
        _lease.TryTake("alice");
        _lease.Release("alice");

        Assert.Null(_vm.CliLeaseLabel);
    }

    [Fact]
    public void 強制解除確認Yes後佔用被清掉()
    {
        _lease.TryTake("alice");
        _vm.ConfirmForceReleaseCliLease = _ => true;

        _vm.ForceReleaseCliLeaseCommand.Execute(null);

        Assert.Null(_lease.Snapshot().Holder);
        Assert.Null(_vm.CliLeaseLabel);
    }

    [Fact]
    public void 確認期間持有者換人時不解除新持有者()
    {
        _lease.TryTake("alice");
        _vm.ConfirmForceReleaseCliLease = _ =>
        {
            // 對話框開著時 alice 釋放、bob 取得
            _lease.Release("alice");
            _lease.TryTake("bob");
            return true;
        };

        _vm.ForceReleaseCliLeaseCommand.Execute(null);

        Assert.Equal("bob", _lease.Snapshot().Holder?.Owner);
    }

    [Fact]
    public void 強制解除確認No時不動()
    {
        _lease.TryTake("alice");
        _vm.ConfirmForceReleaseCliLease = _ => false;

        _vm.ForceReleaseCliLeaseCommand.Execute(null);

        Assert.Equal("alice", _lease.Snapshot().Holder?.Owner);
        Assert.NotNull(_vm.CliLeaseLabel);
    }
}
