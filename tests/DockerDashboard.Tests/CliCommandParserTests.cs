using DockerDashboard.Cli;

namespace DockerDashboard.Tests;

public class CliCommandParserTests
{
    private static CliParseResult Parse(string line) =>
        CliCommandParser.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    [Theory]
    [InlineData("status", CliCommandKind.Status, null, null)]
    [InlineData("up Meso", CliCommandKind.Up, "Meso", null)]
    [InlineData("service rebuild Meso/api", CliCommandKind.ServiceRebuild, "Meso/api", null)]
    [InlineData("branch Meso feat/x", CliCommandKind.Branch, "Meso", "feat/x")]
    [InlineData("env Meso Stage", CliCommandKind.Env, "Meso", "Stage")]
    [InlineData("frontend start Strato-B", CliCommandKind.FrontendStart, "Strato-B", null)]
    [InlineData("frontend branch Strato-B dev", CliCommandKind.FrontendBranch, "Strato-B", "dev")]
    [InlineData("cancel", CliCommandKind.Cancel, null, null)]
    public void 每個指令解析出種類與目標(string line, CliCommandKind kind, string? target, string? value)
    {
        var result = Parse(line);

        Assert.Null(result.UsageError);
        Assert.NotNull(result.Command);
        Assert.Equal(kind, result.Command.Kind);
        Assert.Equal(target, result.Command.Target);
        Assert.Equal(value, result.Command.Value);
    }

    [Fact]
    public void up加all時All為真且沒有目標()
    {
        var result = Parse("up --all");

        Assert.Null(result.UsageError);
        Assert.True(result.Command!.All);
        Assert.Null(result.Command.Target);
        Assert.Empty(result.Command.Flags);
    }

    [Fact]
    public void Flags只存放不含json與all的旗標原文()
    {
        var result = Parse("frontend start B --replace --json");

        Assert.Null(result.UsageError);
        Assert.True(result.Command!.Json);
        Assert.Equal(new[] { "--replace" }, result.Command.Flags);
        Assert.Equal(new[] { "frontend", "start", "B", "--replace", "--json" }, result.Command.RawArgs);
    }

    [Fact]
    public void 旗標放在目標前面也接受()
    {
        var result = Parse("service rebuild --exit-fastdev Meso/api");

        Assert.Null(result.UsageError);
        Assert.Equal("Meso/api", result.Command!.Target);
        Assert.Contains("--exit-fastdev", result.Command.Flags);
    }

    [Fact]
    public void 無引數等同help()
    {
        var result = CliCommandParser.Parse([]);

        Assert.Null(result.UsageError);
        Assert.Equal(CliCommandKind.Help, result.Command!.Kind);
    }

    [Theory]
    [InlineData("foo")]
    [InlineData("up")]
    [InlineData("up Meso --all")]
    [InlineData("down")]
    [InlineData("service start")]
    [InlineData("branch Meso")]
    [InlineData("down Meso --stop-conflicts")]
    [InlineData("up Meso --force")]
    [InlineData("up Meso --exit-fastdev")]
    [InlineData("service bogus x")]
    [InlineData("service")]
    [InlineData("frontend")]
    [InlineData("status extra")]
    [InlineData("service stop Meso/api --stop-conflicts")]
    public void 不合法的輸入回傳用法錯誤(string line)
    {
        var result = Parse(line);

        Assert.Null(result.Command);
        Assert.False(string.IsNullOrWhiteSpace(result.UsageError));
    }

    [Theory]
    [InlineData("up Meso --stop-conflicts")]
    [InlineData("down Meso --exit-fastdev")]
    [InlineData("env Meso Stage --restart --stop-conflicts")]
    [InlineData("branch Meso dev --allow-dirty")]
    [InlineData("frontend pull B --allow-running")]
    [InlineData("frontend branch B dev --allow-dirty --allow-running")]
    [InlineData("service restart Meso/api --stop-conflicts")]
    public void 旗標屬於該指令時接受(string line)
    {
        Assert.Null(Parse(line).UsageError);
    }
}
