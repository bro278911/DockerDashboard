using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;
using DockerDashboard.ViewModels;

namespace DockerDashboard.Tests;

// 批次／多步驟流程由最外層持有操作鎖：確認框、設定存取、Port 衝突詢問期間不得被其他操作插隊，
// 且每個出口（拒絕、取消、例外）結束後鎖都要放掉
public class OperationLockTests : IDisposable
{
    private readonly CliBackendTests _env = new();

    public void Dispose() => _env.Dispose();

    private MainViewModel Vm => _env._vm;

    private bool Idle => Vm._operationCts == null && !Vm.IsOperating;

    // 在「確認框顯示期間」插入第二個操作（以 gate 卡住它，被放行才會佔住鎖）
    private Task StartIntruderStop(DockerService service)
    {
        _env._cli.StopGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return Vm.StopServiceCommand.ExecuteAsync(service);
    }

    private async Task ReleaseIntruderAsync(Task? intruder)
    {
        _env._cli.StopGate?.TrySetResult();
        if (intruder != null) await intruder.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task 停止的Fast_Dev確認期間插入的操作被拒絕_停止照常執行()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        Task? intruder = null;
        Vm.ConfirmBatchOverridesFastDev = _ =>
        {
            intruder = StartIntruderStop(_env._web);
            return true;
        };

        try
        {
            await Vm.AllDownCommand.ExecuteAsync(null);
            Assert.NotNull(intruder);

            Assert.Equal(2, _env._cli.DownCalls.Count);
            Assert.Empty(_env._cli.StopCalls);
            Assert.False(_env._api.IsFastDev);
        }
        finally
        {
            await ReleaseIntruderAsync(intruder);
        }
        Assert.True(Idle);
    }

    [Fact]
    public async Task 停止確認後被取消時Fast_Dev狀態不清掉()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        Vm.ConfirmBatchOverridesFastDev = _ =>
        {
            Vm.CancelOperationCommand.Execute(null);
            return true;
        };

        await Vm.AllDownCommand.ExecuteAsync(null);

        Assert.True(_env._api.IsFastDev);
        Assert.Empty(_env._cli.DownCalls);
        Assert.True(Idle);
    }

    [Fact]
    public async Task 專案停止的Fast_Dev確認期間插入的操作被拒絕()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        Task? intruder = null;
        Vm.ConfirmBatchOverridesFastDev = _ =>
        {
            intruder = StartIntruderStop(_env._web);
            return true;
        };

        try
        {
            await Vm.ProjectDownCommand.ExecuteAsync(_env._alpha);
            Assert.NotNull(intruder);

            Assert.Equal([_env._dirA], _env._cli.DownCalls);
            Assert.Empty(_env._cli.StopCalls);
        }
        finally
        {
            await ReleaseIntruderAsync(intruder);
        }
        Assert.True(Idle);
    }

    [Fact]
    public async Task 啟動的Port衝突詢問期間插入的操作被拒絕_啟動照常執行()
    {
        _env._api.Ports = "8080:80";
        _env._web.Ports = "8080:80";
        _env._web.Status = ContainerStatus.Running;
        Task? intruder = null;
        Vm.PortConflictResolver = _ =>
        {
            intruder ??= StartIntruderStop(_env._orders);
            return Task.FromResult(true);
        };

        try
        {
            await Vm.ProjectUpCommand.ExecuteAsync(_env._alpha);
            Assert.NotNull(intruder);

            Assert.Single(_env._cli.UpCalls);
            Assert.Empty(_env._cli.StopCalls);
        }
        finally
        {
            await ReleaseIntruderAsync(intruder);
        }
        Assert.True(Idle);
    }

    [Fact]
    public async Task 單服務啟動的Port衝突詢問期間插入的操作被拒絕_啟動照常執行()
    {
        _env._api.Ports = "8080:80";
        _env._web.Ports = "8080:80";
        _env._web.Status = ContainerStatus.Running;
        Task? intruder = null;
        Vm.PortConflictResolver = _ =>
        {
            intruder ??= StartIntruderStop(_env._orders);
            return Task.FromResult(true);
        };

        try
        {
            await Vm.StartServiceCommand.ExecuteAsync(_env._api);
            Assert.NotNull(intruder);

            Assert.Single(_env._cli.UpCalls);
            Assert.Empty(_env._cli.StopCalls);
        }
        finally
        {
            await ReleaseIntruderAsync(intruder);
        }
        Assert.True(Idle);
    }

    [Fact]
    public async Task 單服務以Production啟動的確認期間插入的操作被拒絕()
    {
        _env._alpha.SelectedEnvironment = ProjectEnvironment.Production;
        Task? intruder = null;
        Vm.ConfirmProductionEnvironment = _ =>
        {
            intruder ??= StartIntruderStop(_env._orders);
            return true;
        };

        try
        {
            await Vm.StartServiceCommand.ExecuteAsync(_env._api);
            Assert.NotNull(intruder);

            Assert.Single(_env._cli.UpCalls);
            Assert.Empty(_env._cli.StopCalls);
        }
        finally
        {
            await ReleaseIntruderAsync(intruder);
        }
        Assert.True(Idle);
    }

    [Fact]
    public async Task 切到Production的確認期間插入的操作被拒絕()
    {
        Vm.ApplyProjectEnvironments(new AppSettings { AllowProductionEnvironment = true });
        _env._alpha.AvailableEnvironments =
            [ProjectEnvironment.Development, ProjectEnvironment.Stage, ProjectEnvironment.Production];
        Task? intruder = null;
        Vm.ConfirmProductionEnvironment = _ =>
        {
            intruder = StartIntruderStop(_env._web);
            return true;
        };

        try
        {
            await Vm.SelectProjectEnvironmentCommand.ExecuteAsync(
                _env._alpha.EnvironmentChoices.First(c => c.Name == ProjectEnvironment.Production));
            Assert.NotNull(intruder);

            Assert.Equal(ProjectEnvironment.Production, _env._alpha.SelectedEnvironment);
            Assert.Empty(_env._cli.StopCalls);
        }
        finally
        {
            await ReleaseIntruderAsync(intruder);
        }
        Assert.True(Idle);
    }

    [Fact]
    public async Task 切環境的重啟確認期間插入的操作被拒絕_重啟照常執行()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        _env._alpha.AvailableEnvironments = [ProjectEnvironment.Development, ProjectEnvironment.Stage];
        Task? intruder = null;
        Vm.ConfirmRestartForEnvironment = _ =>
        {
            intruder = StartIntruderStop(_env._web);
            return true;
        };

        try
        {
            await Vm.SelectProjectEnvironmentCommand.ExecuteAsync(
                _env._alpha.EnvironmentChoices.First(c => c.Name == ProjectEnvironment.Stage));
            Assert.NotNull(intruder);

            Assert.Single(_env._cli.UpCalls);
            Assert.Empty(_env._cli.StopCalls);
        }
        finally
        {
            await ReleaseIntruderAsync(intruder);
        }
        Assert.True(Idle);
    }

    [Fact]
    public async Task 持鎖期間排隊的熱重載在放鎖後補跑()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        await _env.MakeFastDevAsync(_env._web, "web-cid");
        // 停止 alpha 的確認期間，beta 的檔案變動觸發熱重載：被鎖擋下排隊，不得被吞掉
        Vm.ConfirmBatchOverridesFastDev = names =>
        {
            _ = Vm.OnFastDevSolutionChangedAsync(_env._dirB);
            return true;
        };
        // 補跑必須在停止完成之後才 build：若確認期間沒持鎖，熱重載會當場開跑、搶在停止之前
        var downsWhenBuilt = -1;
        _env._build.OnBuild = () => downsWhenBuilt = _env._cli.DownCalls.Count;
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainViewModel.IsOperating)) return;
            if (!Vm.IsOperating && _env._build.Entered.Task.IsCompleted) idle.TrySetResult();
        };

        await Vm.ProjectDownCommand.ExecuteAsync(_env._alpha);
        await _env._build.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([_env._dirA], _env._cli.DownCalls);
        Assert.Equal(1, downsWhenBuilt);
        Assert.True(Idle);
    }

    [Fact]
    public async Task Fast_Dev確認被拒絕時放鎖且旗標不動()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        Vm.ConfirmBatchOverridesFastDev = _ => false;

        await Vm.AllDownCommand.ExecuteAsync(null);

        Assert.Empty(_env._cli.DownCalls);
        Assert.True(_env._api.IsFastDev);
        Assert.True(Idle);
    }

    [Fact]
    public async Task CLI停止被Fast_Dev拒絕時放鎖()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");

        var response = await _env.Run("down alpha");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.True(Idle);
    }

    [Fact]
    public async Task Fast_Dev確認丟例外時放鎖()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        Vm.ConfirmBatchOverridesFastDev = _ => throw new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Vm.AllDownCommand.ExecuteAsync(null));

        Assert.True(Idle);
    }

    [Fact]
    public async Task compose停止丟例外時放鎖()
    {
        _env._cli.DownException = new InvalidOperationException("boom");

        await Vm.AllDownCommand.ExecuteAsync(null);

        Assert.True(Idle);
    }

    [Fact]
    public async Task Port衝突被拒絕時放鎖()
    {
        _env._api.Ports = "8080:80";
        _env._web.Ports = "8080:80";
        _env._web.Status = ContainerStatus.Running;

        var response = await _env.Run("up alpha");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Empty(_env._cli.UpCalls);
        Assert.True(Idle);
    }

    [Fact]
    public async Task Production被拒絕時放鎖()
    {
        Vm.ApplyProjectEnvironments(new AppSettings { AllowProductionEnvironment = true });
        _env._alpha.AvailableEnvironments =
            [ProjectEnvironment.Development, ProjectEnvironment.Stage, ProjectEnvironment.Production];
        Vm.ConfirmProductionEnvironment = _ => false;

        await Vm.SelectProjectEnvironmentCommand.ExecuteAsync(
            _env._alpha.EnvironmentChoices.First(c => c.Name == ProjectEnvironment.Production));

        Assert.Equal(ProjectEnvironment.Development, _env._alpha.SelectedEnvironment);
        Assert.True(Idle);
    }

    [Fact]
    public async Task 多目錄啟動被取消時停止後續目錄並放鎖()
    {
        _env._cli.UpGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = _env.Run("up --all");
        await _env._cli.UpEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CliExitCode.Ok, (await _env.Run("cancel")).ExitCode);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(_env._cli.UpCalls);
        Assert.True(Idle);
    }

    [Fact]
    public async Task 多目錄啟動在Port衝突詢問期間被取消時不進入任何目錄並放鎖()
    {
        _env._api.Ports = "8080:80";
        _env._web.Ports = "8080:80";
        _env._web.Status = ContainerStatus.Running;
        Vm.PortConflictResolver = _ =>
        {
            Vm.CancelOperationCommand.Execute(null);
            return Task.FromResult(true);
        };
        var builds = 0;
        _env._build.OnBuild = () => builds++;

        await Vm.ProjectUpCommand.ExecuteAsync(_env._alpha);

        Assert.Equal(0, builds);
        Assert.Empty(_env._cli.UpCalls);
        Assert.True(Idle);
    }

    [Fact]
    public async Task 多目錄啟動第一個目錄執行中其他操作被拒絕()
    {
        _env._cli.UpGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = _env.Run("up --all");
        await _env._cli.UpEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 第一個目錄還在跑：任何其他操作都被擋
        var second = await _env.Run("service stop beta/web");
        Assert.Equal(CliExitCode.Rejected, second.ExitCode);

        _env._cli.UpGate.SetResult();
        Assert.Equal(CliExitCode.Ok, (await run).ExitCode);
        Assert.Equal(2, _env._cli.UpCalls.Count);
        Assert.True(Idle);
    }

    [Fact]
    public async Task 離開Fast_Dev的迴圈跑完所有目錄後放鎖()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");

        await Vm.ToggleProjectFastDevCommand.ExecuteAsync(_env._alpha);

        Assert.Single(_env._cli.UpCalls);
        Assert.False(_env._api.IsFastDev);
        Assert.True(Idle);
    }

    [Fact]
    public async Task 手動熱重載跑完所有目錄後放鎖()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        await _env.MakeFastDevAsync(_env._web, "web-cid");
        var builds = 0;
        _env._build.OnBuild = () => builds++;

        await Vm.ManualReloadCommand.ExecuteAsync(null);

        Assert.Equal(2, builds);
        Assert.True(Idle);
    }
}
