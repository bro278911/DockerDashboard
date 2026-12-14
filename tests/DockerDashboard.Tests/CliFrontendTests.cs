using System.IO;
using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;

namespace DockerDashboard.Tests;

// 前端指令：沿用 CliBackendTests 的 view model 與 fake git，dev server 用真的 NodeProcessService 跑 ping；
// 每個測試結束由 view model 的 Dispose 停掉所有行程
public class CliFrontendTests : IDisposable
{
    private const string LongRunning = "ping -n 60 127.0.0.1";

    private readonly CliBackendTests _env = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clifrontend-" + Guid.NewGuid().ToString("N"));

    public CliFrontendTests()
    {
        _env._git.CurrentBranch = "main";
        _env._git.LocalBranches.AddRange(["main", "feat/x"]);
        _env._git.RemoteBranches.AddRange(["origin/main", "origin/feat/y"]);
    }

    public void Dispose()
    {
        _env.Dispose();
        Directory.Delete(_root, true);
    }

    private FrontendProject AddProject(string name, FrontendGroup group = FrontendGroup.Internal, bool git = false)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var project = new FrontendProject
        {
            Name = name,
            FolderPath = dir,
            Group = group,
            DevCommand = LongRunning,
            IsGitRepo = git,
            CurrentBranch = git ? "main" : "",
        };
        _env._vm.ProjectsOf(group).Add(project);
        return project;
    }

    private Task StartDirectAsync(FrontendProject project) =>
        _env._frontend.StartDevAsync(project, _env._vm.ProjectsOf(project.Group));

    [Fact]
    public async Task 同組已在跑時拒絕_訊息與兩筆建議符合設計稿範例()
    {
        var a = AddProject("Strato-A");
        a.CurrentBranch = "feat/x";
        AddProject("Strato-B");
        await StartDirectAsync(a);

        var response = await _env.Run("frontend start Strato-B");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Equal("同組已有「Strato-A」（Strato-A / feat/x）執行中。", response.Message);
        Assert.Equal(2, response.Suggestions.Count);
        Assert.Equal(new CliSuggestion("dd frontend stop Strato-A", "先停掉，再重下原指令"), response.Suggestions[0]);
        Assert.Equal("dd frontend start Strato-B --replace", response.Suggestions[1].Command);
        Assert.True(_env._frontend.IsDevActive(a));
    }

    [Fact]
    public async Task 帶replace時停掉佔用者並啟動()
    {
        var a = AddProject("Strato-A");
        var b = AddProject("Strato-B");
        await StartDirectAsync(a);

        var response = await _env.Run("frontend start Strato-B --replace");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.False(_env._frontend.IsDevActive(a));
        Assert.True(_env._frontend.IsDevActive(b));
    }

    [Fact]
    public async Task frontend_stop成功回0()
    {
        var a = AddProject("Strato-A");
        await StartDirectAsync(a);

        var response = await _env.Run("frontend stop Strato-A");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.False(_env._frontend.IsDevActive(a));
    }

    [Fact]
    public async Task 專案啟動中時拒絕且無旗標建議()
    {
        var a = AddProject("Strato-A");
        a.IsStarting = true;

        var response = await _env.Run("frontend start Strato-A");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains(response.Suggestions, s => s.Note.Contains("稍後重試"));
        Assert.All(response.Suggestions, s => Assert.DoesNotContain("--", s.Command ?? ""));
        Assert.False(_env._frontend.IsDevActive(a));
    }

    [Fact]
    public async Task 拒絕後IsStarting與IsGitBusy皆為false()
    {
        var a = AddProject("Strato-A");
        var b = AddProject("Strato-B");
        await StartDirectAsync(a);
        Assert.Equal(CliExitCode.Rejected, (await _env.Run("frontend start Strato-B")).ExitCode);
        Assert.False(b.IsStarting);

        var c = AddProject("Strato-C", FrontendGroup.External, git: true);
        c.IsDirty = true;
        Assert.Equal(CliExitCode.Rejected, (await _env.Run("frontend branch Strato-C feat/x")).ExitCode);
        Assert.False(c.IsGitBusy);
        Assert.False(c.IsStarting);
    }

    [Fact]
    public async Task dev_server在跑時pull被拒絕_帶allow_running後放行()
    {
        var a = AddProject("Strato-A", git: true);
        a.IsDevRunning = true;

        var rejected = await _env.Run("frontend pull Strato-A");

        Assert.Equal(CliExitCode.Rejected, rejected.ExitCode);
        Assert.Contains(rejected.Suggestions, s => s.Command == "dd frontend stop Strato-A");
        Assert.Contains(rejected.Suggestions, s => s.Command == "dd frontend pull Strato-A --allow-running");
        Assert.Empty(_env._git.PullCalls);
        Assert.False(a.IsGitBusy);

        var allowed = await _env.Run("frontend pull Strato-A --allow-running");

        Assert.Equal(CliExitCode.Ok, allowed.ExitCode);
        Assert.Equal(["origin/main"], _env._git.PullCalls);
    }

    [Fact]
    public async Task pull被拒絕的訊息與原確認框文字逐字相同()
    {
        var a = AddProject("Strato-A", git: true);
        a.IsDevRunning = true;

        var pull = await _env.Run("frontend pull Strato-A");
        var branch = await _env.Run("frontend branch Strato-A feat/x");

        Assert.Equal("專案 Strato-A 的 dev server 執行中，Pull 可能造成不一致。", pull.Message);
        Assert.Equal("專案 Strato-A 的 dev server 執行中，切換分支可能造成不一致。", branch.Message);
    }

    [Fact]
    public async Task 切分支同時命中兩種衝突時兩個都列出且建議指令帶齊兩個旗標()
    {
        var a = AddProject("Strato-A", git: true);
        a.IsDevRunning = true;
        a.IsDirty = true;

        var response = await _env.Run("frontend branch Strato-A feat/x");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains("dev server", response.Message);
        Assert.Contains("未提交", response.Message);
        var rerun = Assert.Single(response.Suggestions, s => s.Command?.StartsWith("dd frontend branch") == true);
        Assert.Contains("--allow-running", rerun.Command);
        Assert.Contains("--allow-dirty", rerun.Command);
        Assert.Empty(_env._git.CheckoutCalls);

        var allowed = await _env.Run("frontend branch Strato-A feat/x --allow-running --allow-dirty");

        Assert.Equal(CliExitCode.Ok, allowed.ExitCode);
        Assert.Equal(["feat/x"], _env._git.CheckoutCalls);
    }

    [Fact]
    public async Task 前端分支不在清單內時回64()
    {
        AddProject("Strato-A", git: true);

        var response = await _env.Run("frontend branch Strato-A nope");

        Assert.Equal(CliExitCode.Usage, response.ExitCode);
        Assert.Contains("feat/x", response.Message);
        Assert.Empty(_env._git.CheckoutCalls);
    }

    [Fact]
    public async Task GUI與CLI的前端操作交錯時各走各的確認方式()
    {
        var x = AddProject("Strato-X");
        var a = AddProject("Strato-A");
        AddProject("Strato-B");
        await StartDirectAsync(x);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        _env._vm.ConfirmFrontendReplace = (_, _) =>
        {
            Interlocked.Increment(ref asked);
            entered.SetResult();
            release.Task.Wait(TimeSpan.FromSeconds(30));
            return true;
        };

        // GUI 來源：在背景執行緒啟動，確認點被卡住
        var gui = Task.Run(() => _env._vm.StartFrontendCommand.ExecuteAsync(a));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var cli = await _env.Run("frontend start Strato-B");
        Assert.Equal(CliExitCode.Rejected, cli.ExitCode);

        release.SetResult();
        await gui.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, asked);
        Assert.True(_env._frontend.IsDevActive(a));
        Assert.False(_env._frontend.IsDevActive(x));
    }
}
