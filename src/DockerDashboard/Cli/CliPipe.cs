using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DockerDashboard.Cli;

/// <summary>
/// 用戶端與伺服器共用的 pipe 協定。此檔同時編進 dd.exe，只能用 BCL，不得引用主專案其他型別。
/// </summary>
public static class CliPipe
{
    // 與 CliExitCode.NotRunning／Usage 同值；本檔不引用主專案型別，故自帶常數
    internal const int NotRunningExitCode = 3;
    internal const int UsageExitCode = 64;
    internal const string NotRunningMessage = "Docker Dashboard 未執行，請先開啟";

    private const int ConnectTimeoutMs = 500;

    internal static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static string DefaultName { get; } = "DockerDashboard.cli." + WindowsIdentity.GetCurrent().User!.Value;

    /// <summary>連不上或連上後斷線都回 NotRunning；ct 取消時拋 OperationCanceledException。</summary>
    public static async Task<(int ExitCode, string Output)> SendAsync(string pipeName, string[] args, CancellationToken ct)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(ConnectTimeoutMs, ct);

            await using var writer = new StreamWriter(client, Utf8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Utf8, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { args }).AsMemory(), ct);

            var line = await reader.ReadLineAsync(ct);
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
