using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using DockerDashboard.Cli;

namespace DockerDashboard.Tests;

public class CliPipeTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(10);

    private static string NewName() => "dd-test-" + Guid.NewGuid().ToString("N");

    private static CliServer StartServer(string name, Func<string[], Task<(int ExitCode, string Output)>> handler)
    {
        var server = new CliServer(name, handler, _ => { });
        Assert.True(server.Start());
        return server;
    }

    [Fact]
    public async Task 請求的args原樣送達且回應的exitCode與output原樣返回()
    {
        var name = NewName();
        string[]? received = null;
        using var server = StartServer(name, args =>
        {
            received = args;
            return Task.FromResult((7, "第一行\n第二行 \"引號\""));
        });

        var (exitCode, output) = await CliPipe.SendAsync(name, ["up", "我的 專案"], CancellationToken.None)
            .WaitAsync(HangGuard);

        Assert.Equal(["up", "我的 專案"], received!);
        Assert.Equal(7, exitCode);
        Assert.Equal("第一行\n第二行 \"引號\"", output);
    }

    [Fact]
    public async Task 沒有伺服器時回3與未執行訊息()
    {
        var (exitCode, output) = await CliPipe.SendAsync(NewName(), ["status"], CancellationToken.None)
            .WaitAsync(HangGuard);

        Assert.Equal(CliExitCode.NotRunning, exitCode);
        Assert.Equal("Docker Dashboard 未執行，請先開啟", output);
    }

    [Fact]
    public async Task 兩個連線可同時等待各自的回應()
    {
        var name = NewName();
        var firstArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = StartServer(name, async args =>
        {
            if (args[0] == "first")
            {
                firstArrived.SetResult();
                await firstGate.Task;
            }
            return (0, args[0]);
        });

        var first = CliPipe.SendAsync(name, ["first"], CancellationToken.None);
        await firstArrived.Task.WaitAsync(HangGuard);

        var second = await CliPipe.SendAsync(name, ["second"], CancellationToken.None).WaitAsync(HangGuard);
        Assert.Equal((0, "second"), second);
        Assert.False(first.IsCompleted);

        firstGate.SetResult();
        Assert.Equal((0, "first"), await first.WaitAsync(HangGuard));
    }

    [Fact]
    public async Task handler拋例外時回1且伺服器繼續服務下一個請求()
    {
        var name = NewName();
        using var server = StartServer(name, args => args[0] == "boom"
            ? throw new InvalidOperationException("爆了")
            : Task.FromResult((0, "ok")));

        var failed = await CliPipe.SendAsync(name, ["boom"], CancellationToken.None).WaitAsync(HangGuard);
        var next = await CliPipe.SendAsync(name, ["fine"], CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal((1, "爆了"), failed);
        Assert.Equal((0, "ok"), next);
    }

    [Fact]
    public async Task 用戶端在等待中斷線後伺服器仍能服務下一個請求()
    {
        var name = NewName();
        var slowArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = StartServer(name, async args =>
        {
            if (args[0] == "slow")
            {
                slowArrived.SetResult();
                await slowGate.Task;
            }
            return (0, args[0]);
        });

        using var cts = new CancellationTokenSource();
        var slow = CliPipe.SendAsync(name, ["slow"], cts.Token);
        await slowArrived.Task.WaitAsync(HangGuard);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.WaitAsync(HangGuard));

        slowGate.SetResult();
        var next = await CliPipe.SendAsync(name, ["next"], CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal((0, "next"), next);
    }

    [Fact]
    public async Task 伺服器關閉時等待中的用戶端回3()
    {
        var name = NewName();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverReleased = new TaskCompletionSource();
        var server = StartServer(name, async _ =>
        {
            arrived.SetResult();
            await neverReleased.Task;
            return (0, "不會到這裡");
        });

        var waiting = CliPipe.SendAsync(name, ["status"], CancellationToken.None);
        await arrived.Task.WaitAsync(HangGuard);
        server.Dispose();

        var (exitCode, output) = await waiting.WaitAsync(HangGuard);
        Assert.Equal(CliExitCode.NotRunning, exitCode);
        Assert.Equal("Docker Dashboard 未執行，請先開啟", output);
    }

    [Fact]
    public void 同名pipe已被佔用時Start回false並記一行警告()
    {
        var name = NewName();
        var warnings = new List<string>();
        using var first = new CliServer(name, _ => Task.FromResult((0, "")), warnings.Add);
        using var second = new CliServer(name, _ => Task.FromResult((0, "")), warnings.Add);

        Assert.True(first.Start());
        Assert.False(second.Start());

        Assert.Single(warnings);
    }

    [Fact]
    public async Task 非JSON的請求回64()
    {
        var name = NewName();
        using var server = StartServer(name, _ => Task.FromResult((0, "不該被呼叫")));

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync((int)HangGuard.TotalMilliseconds);
        var utf8 = new UTF8Encoding(false);
        await using var writer = new StreamWriter(client, utf8, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, utf8, leaveOpen: true);
        await writer.WriteLineAsync("garbage");
        var reply = await reader.ReadLineAsync().WaitAsync(HangGuard);

        using var doc = JsonDocument.Parse(reply!);
        Assert.Equal(CliExitCode.Usage, doc.RootElement.GetProperty("exitCode").GetInt32());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"args\":\"up\"}")]
    [InlineData("{\"args\":[1]}")]
    public async Task 合法JSON但不是帶args字串陣列的物件時回64(string request)
    {
        var name = NewName();
        using var server = StartServer(name, _ => Task.FromResult((0, "不該被呼叫")));

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync((int)HangGuard.TotalMilliseconds);
        var utf8 = new UTF8Encoding(false);
        await using var writer = new StreamWriter(client, utf8, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, utf8, leaveOpen: true);
        await writer.WriteLineAsync(request);
        var reply = await reader.ReadLineAsync().WaitAsync(HangGuard);

        Assert.NotNull(reply);
        using var doc = JsonDocument.Parse(reply);
        Assert.Equal(CliExitCode.Usage, doc.RootElement.GetProperty("exitCode").GetInt32());
    }
}
