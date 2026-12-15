using System.IO;
using System.Text.Json;
using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;

namespace DockerDashboard.Tests;

// status 指令：回報目前狀態，不受忙碌與 Docker 狀態影響；目標指名統一走解析器
public class CliStatusTests : IDisposable
{
    private readonly CliBackendTests _env = new();

    public void Dispose() => _env.Dispose();

    private static JsonElement DataOf(CliResponse response) =>
        JsonDocument.Parse(JsonSerializer.Serialize(response.Data)).RootElement;

    [Fact]
    public async Task status_json含專案服務前端與進行中的操作()
    {
        _env._alpha.SelectedEnvironment = ProjectEnvironment.Stage;
        _env._alpha.CurrentBranch = "main";
        _env._api.Status = ContainerStatus.Running;
        _env._api.IsFastDev = true;
        var frontend = new FrontendProject
        {
            Name = "Strato", FolderPath = Path.Combine(Path.GetTempPath(), "status-fe", "strato-dir"),
            Group = FrontendGroup.External, Status = FrontendStatus.Running, CurrentBranch = "feat/x",
        };
        _env._vm.ProjectsOf(FrontendGroup.External).Add(frontend);
        _env._vm.IsOperating = true;
        _env._vm.StatusMessage = "啟動中";

        var response = await _env.Run("status --json");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        var data = DataOf(response);
        Assert.Equal("啟動中", data.GetProperty("operation").GetString());

        var alpha = data.GetProperty("projects").EnumerateArray().First(p => p.GetProperty("name").GetString() == "alpha");
        Assert.Equal("Stage", alpha.GetProperty("environment").GetString());
        Assert.False(alpha.GetProperty("pendingRestart").GetBoolean());
        Assert.Equal("main", alpha.GetProperty("branch").GetString());
        var api = alpha.GetProperty("services").EnumerateArray().First(s => s.GetProperty("name").GetString() == "api");
        Assert.Equal("Running", api.GetProperty("status").GetString());
        Assert.True(api.GetProperty("fastDev").GetBoolean());

        var fe = Assert.Single(data.GetProperty("frontends").EnumerateArray());
        Assert.Equal("Strato", fe.GetProperty("name").GetString());
        Assert.Equal("strato-dir", fe.GetProperty("folderName").GetString());
        Assert.Equal("External", fe.GetProperty("group").GetString());
        Assert.Equal("Running", fe.GetProperty("status").GetString());
        Assert.Equal("feat/x", fe.GetProperty("branch").GetString());

        // 文字形式：每個專案一行標頭、其下每個服務一行，再列前端
        var lines = response.Message.Split('\n');
        Assert.Contains(lines, l => l.Contains("alpha") && l.Contains("Stage"));
        Assert.Contains(lines, l => l.Contains("api") && l.Contains("Running"));
        Assert.Contains(lines, l => l.Contains("Strato") && l.Contains("feat/x"));
    }

    [Fact]
    public async Task status輸出含佔用行與排隊行且json含lease物件()
    {
        _env._lease.TryTake("A");
        var waiting = _env._lease.TakeWaitAsync("B", CancellationToken.None);

        var response = await _env.Run("status --json");
        var text = (await _env.Run("status")).Message.Split('\n');

        var lease = DataOf(response).GetProperty("lease");
        Assert.Equal("A", lease.GetProperty("holder").GetString());
        Assert.Equal("B", Assert.Single(lease.GetProperty("queue").EnumerateArray()).GetProperty("owner").GetString());
        var snapshot = _env._lease.Snapshot();
        var holder = snapshot.Holder!;
        Assert.Equal($"佔用：A（取得 {CliLeaseReport.Time(holder.AcquiredAt)}，到期 {CliLeaseReport.Time(holder.ExpiresAt)}）", text[0]);
        Assert.Equal($"排隊：B（{CliLeaseReport.Time(snapshot.Queue[0].QueuedAt)} 起）", text[1]);

        _env._lease.Release("A");
        await waiting;
    }

    [Fact]
    public async Task 無人佔用時status第一行為佔用無()
    {
        var response = await _env.Run("status");

        Assert.Equal("佔用：無", response.Message.Split('\n')[0]);
        Assert.DoesNotContain("排隊：", response.Message);
    }

    [Fact]
    public async Task 後端忙碌時status仍回0()
    {
        _env._vm.IsOperating = true;
        _env._vm.IsDockerAvailable = false;
        var frontend = new FrontendProject { Name = "Strato", FolderPath = @"C:\x\strato", IsGitBusy = true };
        _env._vm.ProjectsOf(FrontendGroup.Internal).Add(frontend);

        var response = await _env.Run("status");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
        Assert.Contains("alpha", response.Message);
    }

    [Fact]
    public async Task 沒有進行中的操作時operation為null()
    {
        var response = await _env.Run("status");

        Assert.Equal(JsonValueKind.Null, DataOf(response).GetProperty("operation").ValueKind);
    }

    [Fact]
    public async Task 目標找不到時ExecuteCliAsync回64()
    {
        Assert.Equal(CliExitCode.Usage, (await _env.Run("up nope")).ExitCode);
        Assert.Equal(CliExitCode.Usage, (await _env.Run("service start alpha/zzz")).ExitCode);
        Assert.Equal(CliExitCode.Usage, (await _env.Run("service start nope")).ExitCode);
        Assert.Equal(CliExitCode.Usage, (await _env.Run("frontend stop nope")).ExitCode);
    }

    [Fact]
    public async Task 只寫服務名且全域唯一時可直接指名()
    {
        var response = await _env.Run("service stop web");

        Assert.Equal(CliExitCode.Ok, response.ExitCode);
    }
}
