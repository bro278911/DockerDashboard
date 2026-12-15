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

    private static CliServer StartServer(string name, Func<CliRequest, CancellationToken, Task<(int ExitCode, string Output)>> handler)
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
        using var server = StartServer(name, (req, _) =>
        {
            received = req.Args;
            return Task.FromResult((7, "第一行\n第二行 \"引號\""));
        });

        var (exitCode, output) = await CliPipe.SendAsync(name, ["up", "我的 專案"], null, CancellationToken.None)
            .WaitAsync(HangGuard);

        Assert.Equal(["up", "我的 專案"], received!);
        Assert.Equal(7, exitCode);
        Assert.Equal("第一行\n第二行 \"引號\"", output);
    }

    [Fact]
    public async Task 沒有伺服器時回3與未執行訊息()
    {
        var (exitCode, output) = await CliPipe.SendAsync(NewName(), ["status"], null, CancellationToken.None)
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
        using var server = StartServer(name, async (req, _) =>
        {
            if (req.Args[0] == "first")
            {
                firstArrived.SetResult();
                await firstGate.Task;
            }
            return (0, req.Args[0]);
        });

        var first = CliPipe.SendAsync(name, ["first"], null, CancellationToken.None);
        await firstArrived.Task.WaitAsync(HangGuard);

        var second = await CliPipe.SendAsync(name, ["second"], null, CancellationToken.None).WaitAsync(HangGuard);
        Assert.Equal((0, "second"), second);
        Assert.False(first.IsCompleted);

        firstGate.SetResult();
        Assert.Equal((0, "first"), await first.WaitAsync(HangGuard));
    }

    [Fact]
    public async Task handler拋例外時回1且伺服器繼續服務下一個請求()
    {
        var name = NewName();
        using var server = StartServer(name, (req, _) => req.Args[0] == "boom"
            ? throw new InvalidOperationException("爆了")
            : Task.FromResult((0, "ok")));

        var failed = await CliPipe.SendAsync(name, ["boom"], null, CancellationToken.None).WaitAsync(HangGuard);
        var next = await CliPipe.SendAsync(name, ["fine"], null, CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal((1, "爆了"), failed);
        Assert.Equal((0, "ok"), next);
    }

    [Fact]
    public async Task 用戶端在等待中斷線後伺服器仍能服務下一個請求()
    {
        var name = NewName();
        var slowArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = StartServer(name, async (req, _) =>
        {
            if (req.Args[0] == "slow")
            {
                slowArrived.SetResult();
                await slowGate.Task;
            }
            return (0, req.Args[0]);
        });

        using var cts = new CancellationTokenSource();
        var slow = CliPipe.SendAsync(name, ["slow"], null, cts.Token);
        await slowArrived.Task.WaitAsync(HangGuard);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.WaitAsync(HangGuard));

        slowGate.SetResult();
        var next = await CliPipe.SendAsync(name, ["next"], null, CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal((0, "next"), next);
    }

    [Fact]
    public async Task 伺服器關閉時等待中的用戶端回3()
    {
        var name = NewName();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverReleased = new TaskCompletionSource();
        var server = StartServer(name, async (_, _) =>
        {
            arrived.SetResult();
            await neverReleased.Task;
            return (0, "不會到這裡");
        });

        var waiting = CliPipe.SendAsync(name, ["status"], null, CancellationToken.None);
        await arrived.Task.WaitAsync(HangGuard);
        server.Dispose();

        var (exitCode, output) = await waiting.WaitAsync(HangGuard);
        Assert.Equal(CliExitCode.NotRunning, exitCode);
        Assert.Equal("Docker Dashboard 未執行，請先開啟", output);
    }

    [Fact]
    public async Task 連上後伺服器遲遲不受理時逾時回3與沒有回應訊息()
    {
        var name = NewName();
        var time = new ManualTime();
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var connected = server.WaitForConnectionAsync();

        var sending = CliPipe.SendAsync(name, ["status"], null, CancellationToken.None, time);
        await connected.WaitAsync(HangGuard);
        using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
        await reader.ReadLineAsync().WaitAsync(HangGuard);
        await time.TimerCreated.Task.WaitAsync(HangGuard);
        time.Fire();

        var (exitCode, output) = await sending.WaitAsync(HangGuard);
        Assert.Equal(CliExitCode.NotRunning, exitCode);
        Assert.Equal("Docker Dashboard 沒有回應（可能正在關閉或卡住）", output);
    }

    [Fact]
    public async Task 已受理的請求不受受理逾時限制_等到結果為止()
    {
        var name = NewName();
        var time = new ManualTime();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = StartServer(name, async (req, _) =>
        {
            arrived.SetResult();
            await gate.Task;
            return (0, "完成");
        });

        var sending = CliPipe.SendAsync(name, ["up"], null, CancellationToken.None, time);
        await arrived.Task.WaitAsync(HangGuard);
        // 收到受理後計時器即被釋放；之後時間再怎麼走都不會逾時
        await time.TimerDisposed.Task.WaitAsync(HangGuard);
        time.Fire();
        Assert.False(sending.IsCompleted);

        gate.SetResult();
        Assert.Equal((0, "完成"), await sending.WaitAsync(HangGuard));
    }

    [Fact]
    public async Task owner會傳到handler()
    {
        var name = NewName();
        string? owner = "未設定";
        using var server = StartServer(name, (req, _) =>
        {
            owner = req.Owner;
            return Task.FromResult((0, "ok"));
        });

        await CliPipe.SendAsync(name, ["status"], "S1", CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal("S1", owner);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task 未帶或空owner時handler收到null(string? sent)
    {
        var name = NewName();
        string? owner = "未設定";
        using var server = StartServer(name, (req, _) =>
        {
            owner = req.Owner;
            return Task.FromResult((0, "ok"));
        });

        await CliPipe.SendAsync(name, ["status"], sent, CancellationToken.None).WaitAsync(HangGuard);

        Assert.Null(owner);
    }

    [Theory]
    [InlineData("{\"args\":[],\"owner\":5}")]
    [InlineData("{\"args\":[],\"owner\":null}")]
    [InlineData("{\"args\":[],\"owner\":[\"x\"]}")]
    public async Task owner不是字串時回64(string request)
    {
        var name = NewName();
        using var server = StartServer(name, (_, _) => Task.FromResult((0, "不該被呼叫")));

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync((int)HangGuard.TotalMilliseconds);
        var utf8 = new UTF8Encoding(false);
        await using var writer = new StreamWriter(client, utf8, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, utf8, leaveOpen: true);
        await writer.WriteLineAsync(request);
        var reply = await reader.ReadLineAsync().WaitAsync(HangGuard);

        using var doc = JsonDocument.Parse(reply!);
        Assert.Equal(CliExitCode.Usage, doc.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Contains("owner", doc.RootElement.GetProperty("output").GetString());
    }

    [Fact]
    public async Task 用戶端斷線時handler的ct被取消()
    {
        var name = NewName();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = StartServer(name, async (_, ct) =>
        {
            arrived.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
            }
            return (1, "已取消");
        });

        using var cts = new CancellationTokenSource();
        var sending = CliPipe.SendAsync(name, ["up"], null, cts.Token);
        await arrived.Task.WaitAsync(HangGuard);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(HangGuard));

        await cancelled.Task.WaitAsync(HangGuard);
    }

    [Fact]
    public async Task 取消回呼拋例外時記警告且伺服器繼續服務()
    {
        var name = NewName();
        var warned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var server = new CliServer(name, async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return (0, "ok");
            using var registration = ct.Register(() => throw new InvalidOperationException("回呼炸了"));
            arrived.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                finished.SetResult();
            }
            return (1, "已取消");
        }, message => warned.TrySetResult(message));
        Assert.True(server.Start());

        using var cts = new CancellationTokenSource();
        var sending = CliPipe.SendAsync(name, ["up"], null, cts.Token);
        await arrived.Task.WaitAsync(HangGuard);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(HangGuard));
        await finished.Task.WaitAsync(HangGuard);

        var next = await CliPipe.SendAsync(name, ["status"], null, CancellationToken.None).WaitAsync(HangGuard);
        Assert.Equal((0, "ok"), next);
        Assert.Contains("回呼炸了", await warned.Task.WaitAsync(HangGuard));
    }

    [Fact]
    public async Task handler正常結束時ct不被取消且回應照常送達()
    {
        var name = NewName();
        var wasCancelled = true;
        using var server = StartServer(name, async (_, ct) =>
        {
            await Task.Yield();
            wasCancelled = ct.IsCancellationRequested;
            return (0, "ok");
        });

        var result = await CliPipe.SendAsync(name, ["status"], null, CancellationToken.None).WaitAsync(HangGuard);

        Assert.Equal((0, "ok"), result);
        Assert.False(wasCancelled);
    }

    // 手動推進的時鐘：只支援 CancellationTokenSource 逾時用到的單次計時器
    private sealed class ManualTime : TimeProvider
    {
        private Timer? _timer;
        public TaskCompletionSource TimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TimerDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new Timer(callback, state, this);
            TimerCreated.TrySetResult();
            return _timer;
        }

        public void Fire() => _timer?.Fire();

        private sealed class Timer(TimerCallback callback, object? state, ManualTime owner) : ITimer
        {
            private bool _disposed;
            public void Fire() { if (!_disposed) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !_disposed;
            public void Dispose() { _disposed = true; owner.TimerDisposed.TrySetResult(); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Fact]
    public void pipe名稱含使用者SID與登入session()
    {
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;

        Assert.Equal($"DockerDashboard.cli.{sid}.{session}", CliPipe.DefaultName);
    }

    [Fact]
    public void 同名pipe已被佔用時Start回false並記一行警告()
    {
        var name = NewName();
        var warnings = new List<string>();
        using var first = new CliServer(name, (_, _) => Task.FromResult((0, "")), warnings.Add);
        using var second = new CliServer(name, (_, _) => Task.FromResult((0, "")), warnings.Add);

        Assert.True(first.Start());
        Assert.False(second.Start());

        Assert.Single(warnings);
    }

    [Fact]
    public async Task 非JSON的請求回64()
    {
        var name = NewName();
        using var server = StartServer(name, (_, _) => Task.FromResult((0, "不該被呼叫")));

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
        using var server = StartServer(name, (_, _) => Task.FromResult((0, "不該被呼叫")));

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
