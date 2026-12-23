using System.IO;
using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;
using DockerDashboard.ViewModels;

namespace DockerDashboard.Tests;

// 確認點依來源（GUI／CLI）改道：GUI 照舊詢問，CLI 回拒絕與建議，不得跳框
public class CliConfirmTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cliconfirm-" + Guid.NewGuid().ToString("N"));
    private readonly FastDevReloadService _reload = new();
    private readonly string _dir;
    private readonly FakeCli _cli = new();
    private readonly FakeHostBuild _build = new();
    private readonly SettingsService _settings;
    private readonly MainViewModel _vm;
    private readonly DockerService _api;
    private readonly DockerService _orders;

    public CliConfirmTests()
    {
        _dir = Path.Combine(_root, "proj");
        foreach (var name in new[] { "api", "orders" })
        {
            Directory.CreateDirectory(Path.Combine(_dir, name));
            File.WriteAllText(Path.Combine(_dir, name, name + ".csproj"),
                "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        }
        File.WriteAllText(Path.Combine(_dir, "docker-compose.yml"), "services: {}");

        _settings = new SettingsService(Path.Combine(_root, "settings.json"));
        _vm = new MainViewModel(
            _cli, new FakeGit(), new ComposeFileScanner(new ScanCacheService(Path.Combine(_root, "cache.json"))),
            _settings, new ContainerMonitorService(_cli), _build, _reload,
            // UpdateService 建構子需要 Velopack 安裝環境，測試用不到更新功能，跳過建構子
            (UpdateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(UpdateService)),
            new FrontendProcessManager(new NodeProcessService()), new CliLease(TimeProvider.System))
        {
            _dotnetSdkChecked = true,
            _dotnetSdkAvailable = true,
            // CLI 路徑若走到對話框就會卡死，所以一律改成丟例外
            ConfirmProductionEnvironment = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
            ConfirmRestartForEnvironment = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
            ConfirmLeaveFastDev = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
            ConfirmStopPortConflicts = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
        };

        _api = NewService("api");
        _orders = NewService("orders");
        var compose = new ComposeFile { DirectoryPath = _dir };
        compose.Services.Add(_api);
        compose.Services.Add(_orders);
        var project = new DockerProject { Name = "proj", FolderPath = _dir };
        project.ComposeFiles.Add(compose);
        _vm.Projects.Add(project);
    }

    public void Dispose()
    {
        _vm.Dispose();
        FastDevOverrideStore.Delete(_dir);
        Directory.Delete(_root, true);
    }

    private DockerService NewService(string name) => new()
    {
        Name = name,
        WorkingDirectory = _dir,
        ComposeFilePath = Path.Combine(_dir, "docker-compose.yml"),
    };

    private static CliCommand Cmd(CliCommandKind kind, string[] rawArgs, params string[] flags) =>
        new(kind, null, null, false, false, new HashSet<string>(flags), rawArgs);

    // 模擬服務先前已在 Fast Dev：旗標、持久化設定都就位
    private async Task MakeFastDevAsync(DockerService service, string container)
    {
        var settings = await _settings.LoadAsync();
        MainViewModel.PersistFastDev(settings, service.WatchKey, new FastDevConfig
        {
            ServiceKey = service.WatchKey,
            CsprojRelativePath = $"{service.Name}/{service.Name}.csproj",
            RuntimeImage = "aspnet",
            Tfm = "net10.0",
            AssemblyName = service.Name,
            SrcRoot = _dir,
        }, enabled: true);
        await _settings.SaveAsync(settings);
        service.IsFastDev = true;
        service.Status = ContainerStatus.Running;
        service.ContainerId = container;
    }

    private static bool 不該被詢問() => throw new InvalidOperationException("CLI 路徑不得詢問");

    [Fact]
    public void GUI來源時照舊詢問()
    {
        var asked = 0;

        var result = _vm.ConfirmOrReject(CliConflict.BatchOverridesFastDev, "會踩掉 Fast Dev", "--exit-fastdev",
            () => { asked++; return true; });

        Assert.True(result);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void CLI來源未帶旗標時拒絕且不詢問()
    {
        var ctx = new CliContext(Cmd(CliCommandKind.Down, ["down", "proj"]));
        using var _ = CliScope.Enter(ctx);

        var result = _vm.ConfirmOrReject(CliConflict.BatchOverridesFastDev, "會踩掉 Fast Dev", "--exit-fastdev",
            不該被詢問, new CliSuggestion(null, "改對個別服務下指令"));

        Assert.False(result);
        var response = ctx.ToResponse("x");
        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Equal("rejected", response.Status);
        Assert.Equal("dd down proj --exit-fastdev", response.Suggestions[^1].Command);
    }

    [Fact]
    public void CLI來源帶旗標時放行且不詢問()
    {
        var ctx = new CliContext(Cmd(CliCommandKind.Down, ["down", "proj", "--exit-fastdev"], "--exit-fastdev"));
        using var _ = CliScope.Enter(ctx);

        var result = _vm.ConfirmOrReject(CliConflict.BatchOverridesFastDev, "會踩掉 Fast Dev", "--exit-fastdev",
            不該被詢問);

        Assert.True(result);
    }

    [Fact]
    public void 無旗標可放行的衝突不產生帶旗標建議()
    {
        var ctx = new CliContext(Cmd(CliCommandKind.Up, ["up", "proj"]));
        using var _ = CliScope.Enter(ctx);

        var result = _vm.ConfirmOrReject(CliConflict.Production, "Production 需在畫面上確認", null,
            不該被詢問, new CliSuggestion(null, "請在畫面上操作"));

        Assert.False(result);
        var response = ctx.ToResponse("x");
        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        var only = Assert.Single(response.Suggestions);
        Assert.Null(only.Command);
        Assert.Equal("請在畫面上操作", only.Note);
    }

    [Fact]
    public void 已帶的旗標保留在建議指令內且不重複()
    {
        var ctx = new CliContext(Cmd(CliCommandKind.Up, ["up", "proj", "--stop-conflicts"], "--stop-conflicts"));
        using var _ = CliScope.Enter(ctx);

        _vm.ConfirmOrReject(CliConflict.PortConflict, "Port 衝突", "--stop-conflicts", 不該被詢問);
        _vm.ConfirmOrReject(CliConflict.RebuildLeavesFastDev, "會離開 Fast Dev", "--exit-fastdev", 不該被詢問);
        _vm.ConfirmOrReject(CliConflict.BatchOverridesFastDev, "會踩掉 Fast Dev", "--exit-fastdev", 不該被詢問);

        var last = ctx.ToResponse("x").Suggestions[^1].Command;
        Assert.Equal("dd up proj --stop-conflicts --exit-fastdev", last);
    }

    [Fact]
    public void 拒絕時仍帶出已回報的結果()
    {
        var ctx = new CliContext(Cmd(CliCommandKind.Up, ["up", "--all"]));
        ctx.Report("proj/api", "ok", "已啟動");
        ctx.Reject(CliConflict.BatchOverridesFastDev, "後面目錄忙碌", null);

        var response = ctx.ToResponse("x");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Equal("rejected", response.Status);
        var items = Assert.IsAssignableFrom<IReadOnlyList<CliItemResult>>(response.Data);
        var item = Assert.Single(items);
        Assert.Equal("proj/api", item.Target);
        Assert.Equal("ok", item.Status);
    }

    [Fact]
    public void 沒有任何回報時視為失敗()
    {
        var response = new CliContext(Cmd(CliCommandKind.Up, ["up", "proj"])).ToResponse("x");

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        Assert.Equal("failed", response.Status);
        Assert.Equal("x", response.Message);
    }

    [Fact]
    public async Task 後端忙碌時CLI被拒絕並建議cancel()
    {
        _vm._operationCts = new CancellationTokenSource();
        var ctx = new CliContext(Cmd(CliCommandKind.ServiceStop, ["service", "stop", "proj/api"]));
        try
        {
            using (CliScope.Enter(ctx))
                await _vm.StopServiceCommand.ExecuteAsync(_api);
        }
        finally
        {
            _vm._operationCts.Dispose();
            _vm._operationCts = null;
        }

        var response = ctx.ToResponse("x");
        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains("後端有操作進行中", response.Message);
        Assert.Contains(response.Suggestions, s => s.Command == "dd cancel");
        Assert.Empty(_cli.StopCalls);
    }

    [Fact]
    public async Task 被拒絕後操作鎖已釋放()
    {
        await MakeFastDevAsync(_api, "api-cid");
        var ctx = new CliContext(Cmd(CliCommandKind.ServiceRebuild, ["service", "rebuild", "proj/api"]));
        using (CliScope.Enter(ctx))
            await _vm.RebuildRestartServiceCommand.ExecuteAsync(_api);

        Assert.Equal(CliExitCode.Rejected, ctx.ToResponse("x").ExitCode);
        Assert.False(_vm.IsOperating);

        // 下一個操作能取得鎖
        await _vm.StopServiceCommand.ExecuteAsync(_orders);
        Assert.Single(_cli.StopCalls);
    }

    [Fact]
    public async Task 補跑的熱重載以GUI來源執行()
    {
        await MakeFastDevAsync(_orders, "orders-cid");
        var seen = new TaskCompletionSource<CliContext?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _build.OnBuild = () => seen.TrySetResult(CliScope.Current);

        // 操作進行中來了一次熱重載 → 記入補跑
        _vm._operationCts = new CancellationTokenSource();
        await _vm.OnFastDevSolutionChangedAsync(_dir);
        _vm._operationCts.Dispose();
        _vm._operationCts = null;

        // 在 CLI 來源內跑完一個操作，結束時會觸發補跑
        var ctx = new CliContext(Cmd(CliCommandKind.ServiceStop, ["service", "stop", "proj/api"]));
        using (CliScope.Enter(ctx))
            await _vm.StopServiceCommand.ExecuteAsync(_api);

        Assert.Null(await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        // 等補跑結束再讓 Dispose 清理
        for (var i = 0; i < 200 && _vm.IsOperating; i++) await Task.Delay(25);
        Assert.False(_vm.IsOperating);
    }

    [Fact]
    public async Task 來源不會流到另一個並行的呼叫()
    {
        var ctxA = new CliContext(Cmd(CliCommandKind.Up, ["up", "a"]));
        var ctxB = new CliContext(Cmd(CliCommandKind.Up, ["up", "b"]));
        var aEntered = new TaskCompletionSource();
        var bEntered = new TaskCompletionSource();

        async Task<CliContext?> Run(CliContext ctx, TaskCompletionSource mine, TaskCompletionSource other)
        {
            using var _ = CliScope.Enter(ctx);
            mine.SetResult();
            await other.Task;   // 等對方也進入來源後再讀
            await Task.Yield();
            return CliScope.Current;
        }

        var taskA = Task.Run(() => Run(ctxA, aEntered, bEntered));
        var taskB = Task.Run(() => Run(ctxB, bEntered, aEntered));

        Assert.Same(ctxA, await taskA);
        Assert.Same(ctxB, await taskB);
        Assert.Null(CliScope.Current);
    }

    private sealed record UpCall(string Directory, List<string> Names, string? OverridePath, string? OverrideText);

    private sealed class FakeHostBuild : HostBuildService
    {
        public List<List<string>> Calls { get; } = [];
        public int ExitCode { get; set; }
        public Action? OnBuild { get; set; }

        public override Task<(int ExitCode, string Output)> BuildAsync(
            string? solutionPath, IReadOnlyList<string> serviceProjectFullPaths,
            Action<string> onOutput, CancellationToken ct)
        {
            Calls.Add([.. serviceProjectFullPaths]);
            OnBuild?.Invoke();
            return Task.FromResult((ExitCode, string.Empty));
        }
    }

    private sealed class FakeGit : IGitService
    {
        public bool IsGitRepository(string folderPath) => false;
        public Task<string> GetCurrentBranchAsync(string folderPath) => Task.FromResult("");
        public Task<List<string>> GetLocalBranchesAsync(string folderPath) => Task.FromResult(new List<string>());
        public Task<List<string>> GetRemoteBranchesAsync(string folderPath) => Task.FromResult(new List<string>());
        public Task<bool> IsDirtyAsync(string folderPath) => Task.FromResult(false);
        public Task<GitStatus> GetStatusAsync(string folderPath) => Task.FromResult(new GitStatus("", false));
        public Task<(bool Success, string Output)> CheckoutAsync(string folderPath, string branchName) =>
            Task.FromResult((true, ""));
        public Task<GitPullResult> PullAsync(string folderPath, string remoteBranch) =>
            Task.FromResult(new GitPullResult(true, "", false, true, null, null));
    }

    private sealed class FakeCli : IDockerCliService
    {
        public List<UpCall> UpCalls { get; } = [];
        public List<string> RestartCalls { get; } = [];
        public List<(string Dir, string Name)> ComposeLogCalls { get; } = [];
        public List<(string Dir, string? Name)> StopCalls { get; } = [];
        public List<ContainerInfo>? RunningContainers { get; set; } = [];
        public int UpExitCode { get; set; }
        public Action? OnUp { get; set; }
        public int RestartExitCode { get; set; }
        // 模擬 compose 在 up 過程輸出的行（走 onOutput，等同寫進操作日誌）
        public string[] EmitOutput { get; set; } = [];

        public bool UseComposeV2 { get; set; } = true;
        public DockerMode DockerMode { get; set; }
        public string WslDistroName { get; set; } = "";
        public int BuildKitParallelism { get; set; }

        public Task<bool> IsDockerAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<List<ContainerInfo>?> GetRunningContainersAsync(CancellationToken ct = default) =>
            Task.FromResult(RunningContainers);

        public Task<(int ExitCode, string Output)> ComposeUpServicesAsync(
            string workingDirectory, IReadOnlyList<string> serviceNames, Action<string> onOutput,
            CancellationToken ct, string? extraOverrideFile = null)
        {
            // override 檔會被後續操作覆寫／刪除，呼叫當下就讀內容
            var text = extraOverrideFile != null ? File.ReadAllText(extraOverrideFile) : null;
            UpCalls.Add(new UpCall(workingDirectory, [.. serviceNames], extraOverrideFile, text));
            OnUp?.Invoke();
            foreach (var line in EmitOutput) onOutput(line);
            return Task.FromResult((UpExitCode, string.Empty));
        }

        public Task<(int ExitCode, string Output)> RestartContainerAsync(
            string containerNameOrId, Action<string> onOutput, CancellationToken ct)
        {
            lock (RestartCalls) RestartCalls.Add(containerNameOrId);
            return Task.FromResult((RestartExitCode, string.Empty));
        }

        public ProcessStream StartComposeLogStream(string workingDirectory, string serviceName)
        {
            ComposeLogCalls.Add((workingDirectory, serviceName));
            // ViewLogs 會讀串流，給一個立刻結束的真實行程
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c echo hi")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            return new ProcessStream(ProcessLauncher.Start(psi));
        }
        public ProcessStream StartComposeWatch(string workingDirectory, IEnumerable<string> serviceNames) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> ComposeDownWithLogAsync(string workingDirectory, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> ComposeStopWithLogAsync(string workingDirectory, Action<string> onOutput, string? serviceName = null, CancellationToken ct = default)
        {
            StopCalls.Add((workingDirectory, serviceName));
            return Task.FromResult((0, string.Empty));
        }
        public Task<string> GetContainerLogsAsync(string containerNameOrId, int tail = 30, CancellationToken ct = default) => throw new NotSupportedException();
        public ProcessStream StartDockerEvents() => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerImagePruneAsync(bool all, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerVolumePruneAsync(Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerSystemPruneAsync(bool all, bool includeVolumes, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
