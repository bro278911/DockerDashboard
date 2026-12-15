using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace DockerDashboard.Cli;

/// <summary>
/// 在 named pipe 上接 dd.exe 的請求。一連線一請求；不認得 WPF，只呼叫 handler。
/// </summary>
public sealed class CliServer : IDisposable
{
    private readonly string _pipeName;
    private readonly Func<CliRequest, CancellationToken, Task<(int ExitCode, string Output)>> _handler;
    private readonly Action<string> _logWarning;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly HashSet<NamedPipeServerStream> _pipes = [];
    private bool _disposed;

    public CliServer(string pipeName, Func<CliRequest, CancellationToken, Task<(int ExitCode, string Output)>> handler, Action<string> logWarning)
    {
        _pipeName = pipeName;
        _handler = handler;
        _logWarning = logWarning;
    }

    /// <summary>pipe 已被另一個實例佔用時回 false 並記一行警告。</summary>
    public bool Start()
    {
        NamedPipeServerStream first;
        try
        {
            // FirstPipeInstance：同名 pipe 已存在就拋例外，否則兩個 GUI 會搶同一個 pipe 的請求
            first = CreateInstance(PipeOptions.FirstPipeInstance);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            _logWarning($"[{DateTime.Now:HH:mm:ss}] CLI 通道已被另一個 Docker Dashboard 佔用，此實例不提供 dd 指令");
            return false;
        }

        _ = ListenAsync(first);
        return true;
    }

    public void Dispose()
    {
        NamedPipeServerStream[] open;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            open = [.. _pipes];
            _pipes.Clear();
        }

        _cts.Cancel();
        // 關掉仍在等 handler 的連線，用戶端會讀到斷線而回 NotRunning；不等 handler 結束
        foreach (var pipe in open) pipe.Dispose();
        _cts.Dispose();
    }

    private NamedPipeServerStream CreateInstance(PipeOptions extra = PipeOptions.None)
    {
        var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | extra);
        lock (_lock)
        {
            if (!_disposed)
            {
                _pipes.Add(pipe);
                return pipe;
            }
        }

        pipe.Dispose();
        throw new ObjectDisposedException(nameof(CliServer));
    }

    private void Release(NamedPipeServerStream pipe)
    {
        lock (_lock) _pipes.Remove(pipe);
        pipe.Dispose();
    }

    private async Task ListenAsync(NamedPipeServerStream pipe)
    {
        try
        {
            await pipe.WaitForConnectionAsync(_cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            Release(pipe);
            return;
        }
        catch (IOException)
        {
            // 用戶端連上後立刻斷線（ERROR_NO_DATA）：這個實例作廢，換一個新的繼續等，否則之後的 dd 都連不上
            Release(pipe);
            ListenWithNewInstance();
            return;
        }

        // 先補一個等待中的實例，才能在服務這個連線時繼續接新連線；補不上就釋放已接受的連線，讓用戶端看到斷線
        if (!ListenWithNewInstance())
        {
            Release(pipe);
            return;
        }

        await ServeAsync(pipe);
    }

    private bool ListenWithNewInstance()
    {
        try
        {
            _ = ListenAsync(CreateInstance());
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (IOException ex)
        {
            _logWarning($"[{DateTime.Now:HH:mm:ss}] ⚠ CLI 通道建立失敗，dd 指令暫停服務，請重開程式：{ex.Message}");
            return false;
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        try
        {
            using var reader = new StreamReader(pipe, CliPipe.Utf8, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, CliPipe.Utf8, leaveOpen: true) { AutoFlush = true };

            var line = await reader.ReadLineAsync();
            if (line is null) return;

            var (exitCode, output) = await HandleAsync(pipe, line, () => writer.WriteLineAsync(CliPipe.AcceptedLine));
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { exitCode, output }));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 用戶端已先斷線（例如使用者在 dd 等待時按 Ctrl+C）或伺服器正在關閉，屬正常情境，繼續監聽
        }
        finally
        {
            Release(pipe);
        }
    }

    // accept 在請求合法、交給 handler 之前呼叫：讓用戶端知道程式還活著，之後不再限時
    private async Task<(int ExitCode, string Output)> HandleAsync(
        NamedPipeServerStream pipe, string requestLine, Func<Task> accept)
    {
        string[] args;
        string? owner = null;
        try
        {
            using var doc = JsonDocument.Parse(requestLine);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("args", out var argsElement)
                || argsElement.ValueKind != JsonValueKind.Array
                || argsElement.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.String))
                return (CliPipe.UsageExitCode, "請求缺少 args 字串陣列");
            args = [.. argsElement.EnumerateArray().Select(a => a.GetString()!)];

            if (doc.RootElement.TryGetProperty("owner", out var ownerElement))
            {
                if (ownerElement.ValueKind != JsonValueKind.String)
                    return (CliPipe.UsageExitCode, "請求的 owner 必須是字串");
                owner = ownerElement.GetString() is { Length: > 0 } s ? s : null;
            }
        }
        catch (JsonException)
        {
            return (CliPipe.UsageExitCode, "請求不是合法的 JSON");
        }

        await accept();

        // 用戶端送完請求行後不會再送任何資料，所以背景讀到任何結果（EOF 或例外）都代表斷線
        using var handlerCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        using var watchCts = new CancellationTokenSource();
        var watch = WatchDisconnectAsync(pipe, handlerCts, watchCts.Token);
        try
        {
            return await _handler(new CliRequest(args, owner), handlerCts.Token);
        }
        catch (Exception ex)
        {
            return (1, ex.Message);
        }
        finally
        {
            // 先停掉背景讀取並等它結束，才能放掉 handlerCts，也避免之後寫回應時與讀取互相干擾
            await watchCts.CancelAsync();
            await watch;
        }
    }

    private async Task WatchDisconnectAsync(
        NamedPipeServerStream pipe, CancellationTokenSource handlerCts, CancellationToken stop)
    {
        try
        {
            _ = await pipe.ReadAsync(new byte[1], stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // 斷線或伺服器關閉：視同用戶端離開
        }

        // handlerCts 在 watch 結束前不會被釋放（見 HandleAsync 的 finally）。
        // 取消回呼（例如 CliLease 的 Changed 處理常式）拋例外時只記警告，不能蓋掉 handler 的結果
        try
        {
            await handlerCts.CancelAsync();
        }
        catch (Exception ex)
        {
            _logWarning($"[{DateTime.Now:HH:mm:ss}] ⚠ CLI 取消回呼拋例外：{ex.Message}");
        }
    }
}
