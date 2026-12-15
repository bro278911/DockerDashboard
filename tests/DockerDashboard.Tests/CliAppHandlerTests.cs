using System.Text.Json;
using DockerDashboard.Cli;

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
}
