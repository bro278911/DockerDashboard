using System.IO;
using System.Text.Json;
using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;
using DockerDashboard.ViewModels;
using Microsoft.Extensions.Time.Testing;

namespace DockerDashboard.Tests;

// 後端指令：每個操作把結果回報進 CLI 內容，ExecuteCliAsync 依指令種類分派
public class CliBackendTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clibackend-" + Guid.NewGuid().ToString("N"));
    private readonly FastDevReloadService _reload = new();
    internal readonly string _dirA;
    internal readonly string _dirB;
    internal readonly FakeCli _cli = new();
    internal readonly FakeGit _git = new();
    internal readonly FakeHostBuild _build = new();
    internal readonly FrontendProcessManager _frontend = new(new NodeProcessService());
    internal readonly FakeTimeProvider _time = new();
    internal readonly CliLease _lease;
    internal readonly SettingsService _settings;
    internal readonly MainViewModel _vm;
    internal readonly DockerProject _alpha;
    internal readonly DockerProject _beta;
    internal readonly DockerService _api;
    internal readonly DockerService _orders;
    internal readonly DockerService _web;

    public CliBackendTests()
    {
        _dirA = MakeDir("alpha-src", "api", "orders");
        _dirB = MakeDir("beta-src", "web");

        _settings = new SettingsService(Path.Combine(_root, "settings.json"));
        _lease = new CliLease(_time);
        _vm = new MainViewModel(
            _cli, _git, new ComposeFileScanner(new ScanCacheService(Path.Combine(_root, "cache.json"))),
            _settings, new ContainerMonitorService(_cli), _build, _reload,
            // UpdateService 建構子需要 Velopack 安裝環境，測試用不到更新功能，跳過建構子
            (UpdateService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(UpdateService)),
            _frontend, _lease)
        {
            _dotnetSdkChecked = true,
            _dotnetSdkAvailable = true,
            _dockerProjectsLoaded = true,
            IsDockerAvailable = true,
            IsModalDialogOpen = () => false,
            // CLI 路徑若走到對話框就會卡死，所以一律改成丟例外
            ConfirmProductionEnvironment = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
            ConfirmRestartForEnvironment = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
            ConfirmLeaveFastDev = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
            ConfirmStopPortConflicts = _ => throw new InvalidOperationException("CLI 路徑不得跳框"),
            ConfirmFrontendReplace = (_, _) => throw new InvalidOperationException("CLI 路徑不得跳框"),
        };

        _api = NewService("api", _dirA);
        _orders = NewService("orders", _dirA);
        _web = NewService("web", _dirB);
        _alpha = AddProject("alpha", _dirA, _api, _orders);
        _beta = AddProject("beta", _dirB, _web);
    }

    public void Dispose()
    {
        _vm.Dispose();
        FastDevOverrideStore.Delete(_dirA);
        FastDevOverrideStore.Delete(_dirB);
        Directory.Delete(_root, true);
    }

    private string MakeDir(string folder, params string[] services)
    {
        var dir = Path.Combine(_root, folder);
        foreach (var name in services)
        {
            Directory.CreateDirectory(Path.Combine(dir, name));
            File.WriteAllText(Path.Combine(dir, name, name + ".csproj"),
                "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        }
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "services: {}");
        return dir;
    }

    private static DockerService NewService(string name, string dir) => new()
    {
        Name = name,
        WorkingDirectory = dir,
        ComposeFilePath = Path.Combine(dir, "docker-compose.yml"),
    };

    private DockerProject AddProject(string name, string dir, params DockerService[] services)
    {
        var compose = new ComposeFile { DirectoryPath = dir, FileName = "docker-compose.yml" };
        foreach (var service in services) compose.Services.Add(service);
        var project = new DockerProject { Name = name, FolderPath = dir };
        project.ComposeFiles.Add(compose);
        _vm.Projects.Add(project);
        return project;
    }

    internal Task<CliResponse> Run(string line)
    {
        var parsed = CliCommandParser.Parse(line.Split(' '));
        return _vm.ExecuteCliAsync(parsed.Command!);
    }

    private static IReadOnlyList<CliItemResult> Items(CliResponse response) =>
        Assert.IsAssignableFrom<IReadOnlyList<CliItemResult>>(response.Data);

    // 模擬服務先前已在 Fast Dev：旗標、持久化設定都就位
    internal async Task MakeFastDevAsync(DockerService service, string container)
    {
        var settings = await _settings.LoadAsync();
        MainViewModel.PersistFastDev(settings, service.WatchKey, new FastDevConfig
        {
            ServiceKey = service.WatchKey,
            CsprojRelativePath = $"{service.Name}/{service.Name}.csproj",
            RuntimeImage = "aspnet",
            Tfm = "net10.0",
            AssemblyName = service.Name,
            SrcRoot = service.WorkingDirectory,
        }, enabled: true);
        await _settings.SaveAsync(settings);
        service.IsFastDev = true;
        service.Status = ContainerStatus.Running;
        service.ContainerId = container;
    }

    [Fact]
    public async Task service_stop成功回0且有一筆結果()
    {
        var response = await Run("service stop alpha/api");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        var item = Assert.Single(Items(response));
        Assert.Equal("alpha/api", item.Target);
        Assert.Equal("ok", item.Status);
        Assert.Single(_cli.StopCalls);
    }

    [Fact]
    public async Task compose失敗時回1()
    {
        _cli.UpExitCode = 1;

        var response = await Run("service start alpha/api");

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        var item = Assert.Single(Items(response));
        Assert.Equal("failed", item.Status);
    }

    [Fact]
    public async Task up_all逐目錄列出結果且任一失敗整體為1()
    {
        _cli.UpExitByDirectory[_dirB] = 1;

        var response = await Run("up --all");

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        var items = Items(response);
        Assert.Equal(2, items.Count);
        Assert.Equal("ok", items.Single(i => i.Target == "alpha/alpha-src").Status);
        Assert.Equal("failed", items.Single(i => i.Target == "beta/beta-src").Status);
    }

    [Fact]
    public async Task up_all不受畫面選取的專案影響()
    {
        _vm.SelectedProject = _alpha;

        await Run("up --all");

        Assert.Contains(_cli.UpCalls, c => c.Directory == _dirA);
        Assert.Contains(_cli.UpCalls, c => c.Directory == _dirB);
    }

    [Fact]
    public async Task down會踩掉FastDev時拒絕_帶旗標後放行()
    {
        await MakeFastDevAsync(_api, "api-cid");

        var rejected = await Run("down alpha");

        Assert.Equal(CliExitCode.Rejected, rejected.ExitCode);
        Assert.Empty(_cli.DownCalls);
        Assert.True(_api.IsFastDev);

        var allowed = await Run("down alpha --exit-fastdev");

        Assert.Equal(CliExitCode.Ok, allowed.ExitCode);
        Assert.Single(_cli.DownCalls);
        Assert.False(_api.IsFastDev);
    }

    [Fact]
    public async Task 後端忙碌時down被拒絕且FastDev旗標未被清掉()
    {
        await MakeFastDevAsync(_api, "api-cid");
        _vm._operationCts = new CancellationTokenSource();
        CliResponse response;
        try
        {
            response = await Run("down alpha --exit-fastdev");
        }
        finally
        {
            _vm._operationCts.Dispose();
            _vm._operationCts = null;
        }

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains(response.Suggestions, s => s.Command == "dd cancel");
        Assert.True(_api.IsFastDev);
        Assert.Empty(_cli.DownCalls);
    }

    [Fact]
    public async Task 專案清單尚未載入時拒絕()
    {
        _vm._dockerProjectsLoaded = false;

        var response = await Run("service stop alpha/api");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains(response.Suggestions, s => s.Note.Contains("程式仍在啟動"));
        Assert.Empty(_cli.StopCalls);
    }

    [Fact]
    public async Task rebuild會離開FastDev時拒絕並建議apply()
    {
        await MakeFastDevAsync(_api, "api-cid");

        var response = await Run("service rebuild alpha/api");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Equal("dd service apply alpha/api", response.Suggestions[0].Command);
        Assert.Empty(_cli.UpCalls);
        Assert.True(_api.IsFastDev);
    }

    [Fact]
    public async Task Port衝突時拒絕並列出各佔用服務的stop指令()
    {
        _api.Ports = "8080:80";
        _web.Ports = "8080:80";
        _web.Status = ContainerStatus.Running;

        var rejected = await Run("service start alpha/api");

        Assert.Equal(CliExitCode.Rejected, rejected.ExitCode);
        Assert.Contains(rejected.Suggestions, s => s.Command == "dd service stop beta/web");
        Assert.Empty(_cli.UpCalls);

        var allowed = await Run("service start alpha/api --stop-conflicts");

        Assert.Equal(CliExitCode.Ok, allowed.ExitCode);
        Assert.Contains(_cli.StopCalls, c => c.Name == "web");
        Assert.Single(_cli.UpCalls);
    }

    [Fact]
    public async Task Port衝突停服務失敗時回1且訊息指出停止失敗()
    {
        _api.Ports = "8080:80";
        _web.Ports = "8080:80";
        _web.Status = ContainerStatus.Running;
        _cli.StopExitCode = 1;
        var statusBefore = _vm.StatusMessage;

        var response = await Run("service start alpha/api --stop-conflicts");

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        var item = Assert.Single(Items(response));
        Assert.Equal("failed", item.Status);
        Assert.Equal("web", item.Target);
        Assert.Contains("web", response.Message);
        Assert.NotEqual(statusBefore, response.Message);
        Assert.Empty(_cli.UpCalls);
    }

    [Fact]
    public async Task 選定環境為Production的專案up一律拒絕()
    {
        _alpha.SelectedEnvironment = ProjectEnvironment.Production;

        var response = await Run("up alpha --stop-conflicts");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Empty(_cli.UpCalls);
        Assert.DoesNotContain(response.Suggestions, s => s.Command != null && s.Command.StartsWith("dd up"));
    }

    [Fact]
    public async Task 第二個後端指令在第一個進行中時被拒絕()
    {
        _cli.UpGate = new TaskCompletionSource();
        var first = Run("service start beta/web");
        await _cli.UpEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await Run("service stop alpha/api");

        Assert.Equal(CliExitCode.Rejected, second.ExitCode);
        Assert.Contains(second.Suggestions, s => s.Command == "dd cancel");
        Assert.Empty(_cli.StopCalls);

        _cli.UpGate.SetResult();
        Assert.Equal(CliExitCode.Ok, (await first).ExitCode);
    }

    [Fact]
    public async Task cancel在沒有操作時回1_有操作時回0並取消該操作()
    {
        var none = await Run("cancel");

        Assert.Equal(CliExitCode.Failed, none.ExitCode);
        Assert.Equal("目前沒有進行中的操作", none.Message);

        _cli.StopGate = new TaskCompletionSource();
        var running = Run("service stop alpha/api");
        await _cli.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cancel = await Run("cancel");

        Assert.Equal(CliExitCode.Ok, cancel.ExitCode);
        var stopped = await running;
        Assert.Equal(CliExitCode.Failed, stopped.ExitCode);
        Assert.Equal("cancelled", stopped.Status);
        Assert.Equal("cancelled", Assert.Single(Items(stopped)).Status);
    }

    [Fact]
    public async Task cancel遇到不可取消的操作時回1且不進入取消中狀態()
    {
        // 切分支、pull 這類操作只亮 IsOperating、沒有可取消的 CTS
        _vm.IsOperating = true;

        var cancel = await Run("cancel");

        Assert.Equal(CliExitCode.Failed, cancel.ExitCode);
        Assert.Equal("目前的操作無法取消", cancel.Message);
        Assert.False(_vm.IsCancelling);
        _vm.IsOperating = false;
    }

    [Fact]
    public async Task GUI有對話框開著時任何指令都被拒絕()
    {
        _vm.IsModalDialogOpen = () => true;

        var response = await Run("service stop alpha/api");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains(response.Suggestions, s => s.Note.Contains("請先在畫面上關閉對話框"));
        Assert.Empty(_cli.StopCalls);
    }

    [Fact]
    public async Task Docker無法連線時拒絕()
    {
        _cli.DockerAvailable = false;

        var response = await Run("up alpha");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains(response.Suggestions, s => s.Note.Contains("請在畫面上處理"));
        Assert.Empty(_cli.UpCalls);

        // cancel 不受 Docker 連線狀態影響
        Assert.Equal(CliExitCode.Failed, (await Run("cancel")).ExitCode);
    }

    [Fact]
    public async Task 啟動時Docker未連線但之後恢復時CLI照常執行()
    {
        _vm.IsDockerAvailable = false;
        _cli.DockerAvailable = true;

        var response = await Run("up alpha");

        Assert.NotEqual(CliExitCode.Rejected, response.ExitCode);
        Assert.NotEmpty(_cli.UpCalls);
    }

    [Fact]
    public async Task 設定還原前CLI被拒絕()
    {
        await _settings.SaveAsync(new AppSettings { AutoCheckUpdate = false });
        _vm._dockerProjectsLoaded = false;
        _cli.PsGate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var init = _vm.InitializeAsync();
        await _cli.PsEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var early = await Run("status");
        Assert.Equal(CliExitCode.Rejected, early.ExitCode);
        Assert.Contains("專案清單尚未載入完成", early.Message);

        _cli.PsGate.SetResult();
        await init.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CliExitCode.Ok, (await Run("status")).ExitCode);
    }

    [Fact]
    public async Task 回應訊息不含憑證()
    {
        _cli.UpExitCode = 1;
        _cli.EmitOutput = ["AZURE_CLIENT_SECRET=xyz"];

        var response = await Run("service start alpha/api");

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        Assert.DoesNotContain("xyz", JsonSerializer.Serialize(response));
    }

    internal sealed record UpCall(string Directory, List<string> Names);

    internal sealed class FakeHostBuild : HostBuildService
    {
        public TaskCompletionSource? Gate { get; set; }
        public Action? OnBuild { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<(int ExitCode, string Output)> BuildAsync(
            string? solutionPath, IReadOnlyList<string> serviceProjectFullPaths,
            Action<string> onOutput, CancellationToken ct)
        {
            OnBuild?.Invoke();
            Entered.TrySetResult();
            if (Gate != null) await Gate.Task.WaitAsync(ct);
            return (0, string.Empty);
        }
    }

    // 分支清單、dirty 狀態與 pull 結果可設定，並記錄 checkout／pull 的呼叫；預設值與原本固定回傳相同
    internal sealed class FakeGit : IGitService
    {
        public string CurrentBranch { get; set; } = "";
        public List<string> LocalBranches { get; } = [];
        public List<string> RemoteBranches { get; } = [];
        public bool Dirty { get; set; }
        public GitPullResult PullResult { get; set; } = new(true, "", false, true, null, null);
        public List<string> CheckoutCalls { get; } = [];
        public List<string> PullCalls { get; } = [];

        public bool IsGitRepository(string folderPath) => false;
        public Task<string> GetCurrentBranchAsync(string folderPath) => Task.FromResult(CurrentBranch);
        public Task<List<string>> GetLocalBranchesAsync(string folderPath) => Task.FromResult(new List<string>(LocalBranches));
        public Task<List<string>> GetRemoteBranchesAsync(string folderPath) => Task.FromResult(new List<string>(RemoteBranches));
        public Task<bool> IsDirtyAsync(string folderPath) => Task.FromResult(Dirty);
        public Task<GitStatus> GetStatusAsync(string folderPath) => Task.FromResult(new GitStatus(CurrentBranch, Dirty));
        public Task<(bool Success, string Output)> CheckoutAsync(string folderPath, string branchName)
        {
            CheckoutCalls.Add(branchName);
            return Task.FromResult((true, ""));
        }
        public Task<GitPullResult> PullAsync(string folderPath, string remoteBranch)
        {
            PullCalls.Add(remoteBranch);
            return Task.FromResult(PullResult);
        }
    }

    private string MakeImportable(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "services:\n  svc:\n    image: busybox\n");
        return dir;
    }

    [Fact]
    public async Task import成功後出現在Projects並存檔()
    {
        var dir = MakeImportable("gamma");

        var response = await Run("import " + dir);

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Contains(_vm.Projects, p => p.FolderPath == dir);
        Assert.Contains(dir, (await _settings.LoadAsync()).ImportedFolders);
    }

    // 事件串流正常時定期輪詢間隔是 30 秒，匯入後不立刻查一次，新服務的狀態要等到下一輪才出現
    [Fact]
    public async Task import成功後立刻查詢容器狀態()
    {
        var dir = MakeImportable("delta");

        await Run("import " + dir);

        Assert.True(_cli.PsEntered.Task.IsCompleted);
    }

    // IsDockerAvailable 只在啟動時賦值，GUI 先於 Docker 啟動時會一直是 false
    [Fact]
    public async Task import時Docker標記未連線_仍查詢容器狀態()
    {
        _vm.IsDockerAvailable = false;
        var dir = MakeImportable("epsilon");

        await Run("import " + dir);

        Assert.True(_cli.PsEntered.Task.IsCompleted);
    }

    [Fact]
    public async Task import已匯入回0不重複()
    {
        var response = await Run("import " + _dirA);

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Contains("已匯入", response.Message);
        Assert.Single(_vm.Projects, p => p.FolderPath == _dirA);
    }

    [Fact]
    public async Task import不存在路徑回1()
    {
        var response = await Run("import " + Path.Combine(_root, "nope"));

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
    }

    [Fact]
    public async Task import無compose檔回1附原因()
    {
        var dir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(dir);

        var response = await Run("import " + dir);

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        Assert.Contains("compose", response.Message);
        Assert.DoesNotContain(_vm.Projects, p => p.FolderPath == dir);
    }

    [Theory]
    [InlineData("import .")]
    [InlineData("import gamma")]
    [InlineData("frontend import . --internal")]
    [InlineData("frontend import gamma --external")]
    public async Task 匯入相對路徑回64且不匯入(string line)
    {
        var response = await Run(line);

        Assert.Equal(CliExitCode.Usage, response.ExitCode);
        Assert.Contains("絕對路徑", response.Message);
        Assert.Equal(2, _vm.Projects.Count);
    }

    [Theory]
    [InlineData("import C:\\")]
    [InlineData("frontend import C:\\ --internal")]
    public async Task 匯入磁碟根目錄回64(string line)
    {
        var response = await Run(line);

        Assert.Equal(CliExitCode.Usage, response.ExitCode);
        Assert.Contains("專案名稱", response.Message);
    }

    [Fact]
    public async Task remove移除專案()
    {
        var response = await Run("remove beta");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.DoesNotContain(_vm.Projects, p => p.Name == "beta");
        Assert.Contains(_dirB, (await _settings.LoadAsync()).RecentlyRemovedFolders);
    }

    // 與 CliConfirmTests 的 FakeCli 相比，新增：down 記錄與回傳碼、各目錄 up 回傳碼、
    // up／stop 可用 TaskCompletionSource 卡住（供忙碌與取消測試）
    internal sealed class FakeCli : IDockerCliService
    {
        public List<UpCall> UpCalls { get; } = [];
        public List<string> DownCalls { get; } = [];
        public List<(string Dir, string? Name)> StopCalls { get; } = [];
        public int UpExitCode { get; set; }
        public int StopExitCode { get; set; }
        public Dictionary<string, int> UpExitByDirectory { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string[] EmitOutput { get; set; } = [];
        public TaskCompletionSource? UpGate { get; set; }
        public TaskCompletionSource? StopGate { get; set; }
        public TaskCompletionSource UpEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool UseComposeV2 { get; set; } = true;
        public DockerMode DockerMode { get; set; }
        public string WslDistroName { get; set; } = "";
        public int BuildKitParallelism { get; set; }

        public bool DockerAvailable { get; set; } = true;

        public Task<bool> IsDockerAvailableAsync(CancellationToken ct = default) => Task.FromResult(DockerAvailable);
        public TaskCompletionSource? PsGate { get; set; }
        public TaskCompletionSource PsEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<List<ContainerInfo>?> GetRunningContainersAsync(CancellationToken ct = default)
        {
            PsEntered.TrySetResult();
            if (PsGate != null) await PsGate.Task.WaitAsync(ct);
            return [];
        }

        public async Task<(int ExitCode, string Output)> ComposeUpServicesAsync(
            string workingDirectory, IReadOnlyList<string> serviceNames, Action<string> onOutput,
            CancellationToken ct, string? extraOverrideFile = null)
        {
            lock (UpCalls) UpCalls.Add(new UpCall(workingDirectory, [.. serviceNames]));
            UpEntered.TrySetResult();
            if (UpGate != null) await UpGate.Task.WaitAsync(ct);
            foreach (var line in EmitOutput) onOutput(line);
            return (UpExitByDirectory.GetValueOrDefault(workingDirectory, UpExitCode), string.Empty);
        }

        public Task<(int ExitCode, string Output)> RestartContainerAsync(
            string containerNameOrId, Action<string> onOutput, CancellationToken ct) =>
            Task.FromResult((0, string.Empty));

        public ProcessStream StartComposeLogStream(string workingDirectory, string serviceName) => throw new NotSupportedException();
        public ProcessStream StartComposeWatch(string workingDirectory, IEnumerable<string> serviceNames) => throw new NotSupportedException();

        public Exception? DownException { get; set; }

        public Task<(int ExitCode, string Output)> ComposeDownWithLogAsync(string workingDirectory, Action<string> onOutput, CancellationToken ct = default)
        {
            lock (DownCalls) DownCalls.Add(workingDirectory);
            if (DownException != null) throw DownException;
            return Task.FromResult((0, string.Empty));
        }

        public async Task<(int ExitCode, string Output)> ComposeStopWithLogAsync(string workingDirectory, Action<string> onOutput, string? serviceName = null, CancellationToken ct = default)
        {
            lock (StopCalls) StopCalls.Add((workingDirectory, serviceName));
            StopEntered.TrySetResult();
            if (StopGate != null) await StopGate.Task.WaitAsync(ct);
            return (StopExitCode, string.Empty);
        }

        public Task<string> GetContainerLogsAsync(string containerNameOrId, int tail = 30, CancellationToken ct = default) => throw new NotSupportedException();
        public ProcessStream StartDockerEvents() => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerImagePruneAsync(bool all, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerVolumePruneAsync(Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(int ExitCode, string Output)> DockerSystemPruneAsync(bool all, bool includeVolumes, Action<string> onOutput, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
