using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DockerDashboard.Cli;

/// <summary>dd 送出的請求；Owner 來自環境變數 DD_OWNER，未設定為 null。</summary>
public sealed record CliRequest(string[] Args, string? Owner);

/// <summary>
/// 用戶端與伺服器共用的 pipe 協定。此檔同時編進 dd.exe，只能用 BCL，不得引用主專案其他型別。
/// </summary>
public static class CliPipe
{
    // 與 CliExitCode.NotRunning／Usage 同值；本檔不引用主專案型別，故自帶常數
    internal const int NotRunningExitCode = 3;
    internal const int UsageExitCode = 64;
    internal const string NotRunningMessage = "Docker Dashboard 未執行，請先開啟";
    internal const string NotRespondingMessage = "Docker Dashboard 沒有回應（可能正在關閉或卡住）";
    public const string OwnerEnvironmentVariable = "DD_OWNER";
    internal const string AcceptedLine = "{\"accepted\":true}";

    private const int ConnectTimeoutMs = 500;
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(5);

    internal static readonly Encoding Utf8 = new UTF8Encoding(false);

    // named pipe 是跨登入 session 的全域命名空間：加上 session ID，同一使用者開兩個 RDP session 時 dd 才不會操作到另一個畫面的 GUI
    public static string DefaultName { get; } =
        $"DockerDashboard.cli.{WindowsIdentity.GetCurrent().User!.Value}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    /// <summary>連不上或連上後斷線都回 NotRunning；ct 取消時拋 OperationCanceledException。</summary>
    public static Task<(int ExitCode, string Output)> SendAsync(
        string pipeName, string[] args, string? owner, CancellationToken ct) =>
        SendAsync(pipeName, args, owner, ct, TimeProvider.System);

    internal static async Task<(int ExitCode, string Output)> SendAsync(
        string pipeName, string[] args, string? owner, CancellationToken ct, TimeProvider time)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(ConnectTimeoutMs, ct);

            await using var writer = new StreamWriter(client, Utf8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Utf8, leaveOpen: true);
            // owner 空值不寫入欄位，伺服器端視為未帶
            var request = string.IsNullOrEmpty(owner)
                ? JsonSerializer.Serialize(new { args })
                : JsonSerializer.Serialize(new { args, owner });
            await writer.WriteLineAsync(request.AsMemory(), ct);

            // 伺服器收到合法請求會先回一行受理，再回結果。受理前逾時 = 程式卡住或正在關閉；
            // 受理後不限時，因為 up 等長操作本來就可能跑好幾分鐘
            string? line;
            using (var ack = new CancellationTokenSource(AckTimeout, time))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, ack.Token))
            {
                try
                {
                    line = await reader.ReadLineAsync(linked.Token);
                }
                catch (OperationCanceledException) when (ack.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    return (NotRunningExitCode, NotRespondingMessage);
                }
            }
            if (line == AcceptedLine) line = await reader.ReadLineAsync(ct);
            if (line is null) return (NotRunningExitCode, NotRunningMessage);

            using var doc = JsonDocument.Parse(line);
            return (doc.RootElement.GetProperty("exitCode").GetInt32(),
                doc.RootElement.GetProperty("output").GetString() ?? "");
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return (NotRunningExitCode, NotRunningMessage);
        }
    }
}
