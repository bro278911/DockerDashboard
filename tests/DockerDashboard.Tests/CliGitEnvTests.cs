using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;

namespace DockerDashboard.Tests;

// 後端 pull、切分支、切環境：沿用 CliBackendTests 的 view model 與 fake，CLI 路徑不得開選擇視窗或跳框
public class CliGitEnvTests : IDisposable
{
    private readonly CliBackendTests _env = new();

    public CliGitEnvTests()
    {
        _env._alpha.IsGitRepo = true;
        _env._alpha.AvailableEnvironments = [ProjectEnvironment.Development, ProjectEnvironment.Stage];
        _env._git.CurrentBranch = "main";
        _env._git.LocalBranches.AddRange(["main", "feat/x"]);
        _env._git.RemoteBranches.AddRange(["origin/main", "origin/feat/y"]);
    }

    public void Dispose() => _env.Dispose();

    [Fact]
    public async Task 切到清單內的分支成功且未開選擇視窗()
    {
        var response = await _env.Run("branch alpha feat/x");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Equal(["feat/x"], _env._git.CheckoutCalls);
    }

    [Fact]
    public async Task 分支不在清單內時回64且未呼叫checkout()
    {
        var response = await _env.Run("branch alpha nope");

        Assert.Equal(CliExitCode.Usage, response.ExitCode);
        Assert.Contains("feat/x", response.Message);
        Assert.Empty(_env._git.CheckoutCalls);
    }

    [Fact]
    public async Task 分支名稱以減號開頭時回64且未呼叫checkout()
    {
        // "-f" 是一般位置引數，進到 view model 後因不在清單內被擋
        var response = await _env.Run("branch alpha -f");
        Assert.Equal(CliExitCode.Usage, response.ExitCode);

        // "-- --upload-pack=x" 在解析階段就是用法錯誤，根本到不了 view model
        var parsed = CliCommandParser.Parse("branch alpha -- --upload-pack=x".Split(' '));
        Assert.Null(parsed.Command);
        Assert.NotNull(parsed.UsageError);

        Assert.Empty(_env._git.CheckoutCalls);
    }

    [Fact]
    public async Task 有未提交變更時切分支被拒絕_帶allow_dirty後放行()
    {
        _env._alpha.IsDirty = true;

        var rejected = await _env.Run("branch alpha feat/x");

        Assert.Equal(CliExitCode.Rejected, rejected.ExitCode);
        Assert.Contains(rejected.Suggestions, s => s.Note.Contains("commit"));
        Assert.Empty(_env._git.CheckoutCalls);

        var allowed = await _env.Run("branch alpha feat/x --allow-dirty");

        Assert.Equal(CliExitCode.Ok, allowed.ExitCode);
        Assert.Equal(["feat/x"], _env._git.CheckoutCalls);
    }

    [Fact]
    public async Task pull有未提交變更時拒絕且無旗標建議()
    {
        _env._git.PullResult = new GitPullResult(false, "", true, false, null, null);

        var response = await _env.Run("pull alpha");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains(response.Suggestions, s => s.Note.Contains("commit"));
        Assert.All(response.Suggestions, s => Assert.DoesNotContain("--", s.Command ?? ""));
    }

    [Fact]
    public async Task pull成功回0()
    {
        var response = await _env.Run("pull alpha");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Equal(["origin/main"], _env._git.PullCalls);
    }

    [Fact]
    public async Task pull找不到目前分支對應的遠端分支時回1且未呼叫PullAsync()
    {
        _env._git.CurrentBranch = "local-only";

        var response = await _env.Run("pull alpha");

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        Assert.Contains("local-only", response.Message);
        Assert.Empty(_env._git.PullCalls);
    }

    [Fact]
    public async Task 切到Stage預設不重啟並回報待重啟與建議()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");

        var response = await _env.Run("env alpha Stage");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Contains("待重啟", response.Message);
        Assert.Contains(response.Suggestions, s => s.Command == "dd env alpha Stage --restart");
        Assert.Equal(ProjectEnvironment.Stage, _env._alpha.SelectedEnvironment);
        Assert.Empty(_env._cli.UpCalls);
    }

    [Fact]
    public async Task 切環境帶restart時重啟()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");

        var response = await _env.Run("env alpha Stage --restart");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Equal(ProjectEnvironment.Stage, _env._alpha.SelectedEnvironment);
        Assert.Single(_env._cli.UpCalls);
    }

    [Fact]
    public async Task 已是該環境且待重啟時帶restart仍會重啟()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        _env._alpha.SelectedEnvironment = ProjectEnvironment.Stage;

        var response = await _env.Run("env alpha Stage --restart");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Single(_env._cli.UpCalls);
    }

    [Fact]
    public async Task Docker未連線時帶restart的env被拒絕且環境不變()
    {
        _env._cli.DockerAvailable = false;

        var response = await _env.Run("env alpha Stage --restart");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Equal(ProjectEnvironment.Development, _env._alpha.SelectedEnvironment);
        Assert.Empty(_env._cli.UpCalls);
    }

    [Fact]
    public async Task env已切換但重啟被拒絕時回應含已切換的項目()
    {
        await _env.MakeFastDevAsync(_env._api, "api-cid");
        // 同專案另一個在跑的服務佔著 api 要的 Port，重啟會因 Port 衝突被拒絕
        _env._api.Ports = "8080:80";
        _env._orders.Ports = "8080:80";
        _env._orders.Status = ContainerStatus.Running;

        var response = await _env.Run("env alpha Stage --restart");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Equal(ProjectEnvironment.Stage, _env._alpha.SelectedEnvironment);
        var items = Assert.IsAssignableFrom<IReadOnlyList<CliItemResult>>(response.Data);
        Assert.Contains(items, i => i.Status == "ok" && i.Message.Contains(ProjectEnvironment.Stage));
        Assert.Empty(_env._cli.UpCalls);
    }

    [Fact]
    public async Task 啟動途中環境被改成Production時CLI中止()
    {
        _env._build.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = _env.Run("up alpha");
        await _env._build.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _env._alpha.SelectedEnvironment = ProjectEnvironment.Production;
        _env._build.Gate.SetResult();
        var response = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(CliExitCode.Failed, response.ExitCode);
        Assert.Contains("Production", response.Message);
        Assert.Empty(_env._cli.UpCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task env_Production回2而不是64(bool allowProduction)
    {
        _env._vm.ApplyProjectEnvironments(new AppSettings { AllowProductionEnvironment = allowProduction });

        var response = await _env.Run("env alpha production --restart");

        Assert.Equal(CliExitCode.Rejected, response.ExitCode);
        Assert.Contains(response.Suggestions, s => s.Note.Contains("請在畫面上操作"));
        Assert.Equal(ProjectEnvironment.Development, _env._alpha.SelectedEnvironment);
    }

    [Fact]
    public async Task 不存在的環境名稱回64並列出可用環境()
    {
        var response = await _env.Run("env alpha Prod");

        Assert.Equal(CliExitCode.Usage, response.ExitCode);
        Assert.Contains("Development", response.Message);
        Assert.Contains("Stage", response.Message);
        Assert.Equal(ProjectEnvironment.Development, _env._alpha.SelectedEnvironment);
    }
}
