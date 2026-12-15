using System.Text.Json;
using DockerDashboard.Cli;
using Microsoft.Extensions.Time.Testing;

namespace DockerDashboard.Tests;

// App 的 CLI 處理：執行階段拋例外時仍要回約定的格式與 exit code
public class CliAppHandlerTests
{
    private static Task<CliResponse> Throw(CliCommand _) => throw new InvalidOperationException("炸了");

    [Fact]
    public async Task 執行拋例外時json模式仍回合法JSON且exitCode為1()
    {
        var command = CliCommandParser.Parse(["status", "--json"]).Command!;

        var (exitCode, output) = await App.ExecuteAndRenderAsync(command, Throw);

        Assert.Equal(CliExitCode.Failed, exitCode);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(CliExitCode.Failed, doc.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("failed", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("炸了", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task 執行拋例外時文字模式帶失敗前綴()
    {
        var command = CliCommandParser.Parse(["status"]).Command!;

        var (exitCode, output) = await App.ExecuteAndRenderAsync(command, Throw);

        Assert.Equal(CliExitCode.Failed, exitCode);
        Assert.StartsWith("失敗：炸了", output);
    }

    private sealed class Env
    {
        public FakeTimeProvider Time { get; } = new();
        public CliLease Lease { get; }
        public int Executed { get; private set; }
        public Env() => Lease = new CliLease(Time);

        public Task<CliResponse> Execute(CliCommand _)
        {
            Executed++;
            return Task.FromResult(new CliResponse(CliExitCode.Ok, "ok", "執行了", [], null));
        }

        public Task<(int ExitCode, string Output)> Route(string line, string? owner, CancellationToken ct = default) =>
            App.RouteCliAsync(new CliRequest(line.Split(' '), owner), ct, Lease, Execute);
    }

    [Fact]
    public async Task 他人佔用時匿名寫入指令回2並列出持有者()
    {
        var env = new Env();
        env.Lease.TryTake("A");

        var (exitCode, output) = await env.Route("up p", null);

        Assert.Equal(CliExitCode.Rejected, exitCode);
        Assert.Contains("佔用中：A（取得 ", output);
        Assert.Contains("dd lease take --wait", output);
        Assert.Contains("DD_OWNER", output);
        Assert.Equal(0, env.Executed);
    }

    [Fact]
    public async Task 他人佔用時cancel回2且不取消操作()
    {
        var env = new Env();
        env.Lease.TryTake("A");

        var (exitCode, output) = await env.Route("cancel", "B");

        Assert.Equal(CliExitCode.Rejected, exitCode);
        Assert.Contains("佔用中：A（取得 ", output);
        Assert.Equal(0, env.Executed);
    }

    [Fact]
    public async Task 他人佔用時其他owner的寫入指令也回2()
    {
        var env = new Env();
        env.Lease.TryTake("A");

        var (exitCode, _) = await env.Route("up p", "B");

        Assert.Equal(CliExitCode.Rejected, exitCode);
        Assert.Equal(0, env.Executed);
    }

    [Fact]
    public async Task 持有者寫入指令執行並續約()
    {
        var env = new Env();
        env.Lease.TryTake("A");
        env.Time.Advance(TimeSpan.FromHours(1));

        var (exitCode, _) = await env.Route("up p", "A");

        Assert.Equal(CliExitCode.Ok, exitCode);
        Assert.Equal(1, env.Executed);
        Assert.Equal(env.Time.GetUtcNow() + CliLease.Duration, env.Lease.Snapshot().Holder!.ExpiresAt);
    }

    [Fact]
    public async Task 無人佔用時寫入指令照常執行()
    {
        var env = new Env();

        var (exitCode, _) = await env.Route("up p", null);

        Assert.Equal(CliExitCode.Ok, exitCode);
        Assert.Equal(1, env.Executed);
    }

    [Theory]
    [InlineData("import C:\\x")]
    [InlineData("remove p")]
    [InlineData("frontend remove fe")]
    [InlineData("frontend import C:\\x --internal")]
    public async Task 匯入與移除也是寫入指令需通過佔用檢查(string line)
    {
        var env = new Env();
        env.Lease.TryTake("A");

        var (exitCode, _) = await env.Route(line, "B");

        Assert.Equal(CliExitCode.Rejected, exitCode);
        Assert.Equal(0, env.Executed);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("help")]
    public async Task 非寫入指令不受佔用限制(string line)
    {
        var env = new Env();
        env.Lease.TryTake("A");

        var (exitCode, _) = await env.Route(line, null);

        Assert.Equal(CliExitCode.Ok, exitCode);
        Assert.Equal(1, env.Executed);
    }

    [Theory]
    [InlineData("lease take")]
    [InlineData("lease release")]
    [InlineData("lease take --wait")]
    public async Task 未設DD_OWNER時lease寫入類指令回64(string line)
    {
        var env = new Env();

        var (exitCode, output) = await env.Route(line, null);

        Assert.Equal(CliExitCode.Usage, exitCode);
        Assert.Contains("DD_OWNER", output);
    }

    [Fact]
    public async Task lease_take取得後他人take回2()
    {
        var env = new Env();

        var (first, _) = await env.Route("lease take", "A");
        var (renew, _) = await env.Route("lease take", "A");
        var (other, output) = await env.Route("lease take", "B");

        Assert.Equal(CliExitCode.Ok, first);
        Assert.Equal(CliExitCode.Ok, renew);
        Assert.Equal(CliExitCode.Rejected, other);
        Assert.Contains("佔用中：A", output);
        Assert.Equal(0, env.Executed);
    }

    // 取得後、組回應前佔用被解除（Changed 事件在鎖外觸發，handler 內即可重現）：回應要用判定當下的持有者，不得再讀快照
    [Theory]
    [InlineData("lease take")]
    [InlineData("lease take --wait")]
    public async Task 取得後立刻被強制解除仍回成功且json合法(string line)
    {
        var env = new Env();
        env.Lease.Changed += () => env.Lease.ForceRelease("A");

        var (exitCode, output) = await env.Route(line + " --json", "A");

        Assert.Equal(CliExitCode.Ok, exitCode);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void 所有指令種類都分類為寫入或明確免檢查()
    {
        var noCheck = new[]
        {
            CliCommandKind.Status, CliCommandKind.Help,
            CliCommandKind.LeaseTake, CliCommandKind.LeaseRelease, CliCommandKind.LeaseStatus,
        };

        foreach (var kind in Enum.GetValues<CliCommandKind>())
            Assert.True(App.IsWriteCommand(kind) ^ noCheck.Contains(kind),
                $"{kind} 必須恰好屬於寫入指令或免檢查集合其一");
    }

    [Fact]
    public async Task lease_release依持有者無人佔用與非持有者回對應碼()
    {
        var env = new Env();
        Assert.Equal(CliExitCode.Ok, (await env.Route("lease release", "A")).ExitCode);

        env.Lease.TryTake("A");
        Assert.Equal(CliExitCode.Rejected, (await env.Route("lease release", "B")).ExitCode);
        Assert.Equal(CliExitCode.Ok, (await env.Route("lease release", "A")).ExitCode);
        Assert.Null(env.Lease.Snapshot().Holder);
    }

    [Fact]
    public async Task lease_take加wait在釋放後回0()
    {
        var env = new Env();
        env.Lease.TryTake("A");

        var waiting = env.Route("lease take --wait", "B");

        // 排隊登記在呼叫當下同步完成，所以此時一定已在佇列且尚未完成
        Assert.Equal("B", Assert.Single(env.Lease.Snapshot().Queue).Owner);
        Assert.False(waiting.IsCompleted);

        env.Lease.Release("A");
        var (exitCode, _) = await waiting;

        Assert.Equal(CliExitCode.Ok, exitCode);
        Assert.Equal("B", env.Lease.Snapshot().Holder!.Owner);
    }

    [Fact]
    public async Task lease_take加wait等待中取消時自佇列移除()
    {
        var env = new Env();
        env.Lease.TryTake("A");
        using var cts = new CancellationTokenSource();

        var waiting = env.Route("lease take --wait", "B", cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Empty(env.Lease.Snapshot().Queue);
    }

    [Fact]
    public async Task lease_status的json含holder與queue()
    {
        var env = new Env();
        env.Lease.TryTake("A");
        var waiting = env.Route("lease take --wait", "B");

        var (exitCode, output) = await env.Route("lease status --json", null);

        Assert.Equal(CliExitCode.Ok, exitCode);
        using var doc = JsonDocument.Parse(output);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal("A", data.GetProperty("holder").GetString());
        Assert.True(data.TryGetProperty("acquiredAt", out _));
        Assert.True(data.TryGetProperty("expiresAt", out _));
        Assert.Equal("B", Assert.Single(data.GetProperty("queue").EnumerateArray()).GetProperty("owner").GetString());

        env.Lease.Release("A");
        await waiting;
    }

    [Fact]
    public async Task lease_status無人佔用時文字為佔用無且holder為null()
    {
        var env = new Env();

        var (_, text) = await env.Route("lease status", null);
        var (_, json) = await env.Route("lease status --json", null);

        Assert.Contains("佔用：無", text);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("data").GetProperty("holder").ValueKind);
    }

    [Fact]
    public async Task 解析失敗仍回64()
    {
        var env = new Env();

        var (exitCode, _) = await env.Route("bogus", null);

        Assert.Equal(CliExitCode.Usage, exitCode);
    }
}
