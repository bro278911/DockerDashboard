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

    [Theory]
    [InlineData("lease take", CliCommandKind.LeaseTake, null)]
    [InlineData("lease release", CliCommandKind.LeaseRelease, null)]
    [InlineData("lease status", CliCommandKind.LeaseStatus, null)]
    [InlineData("import D:/work/Meso", CliCommandKind.Import, "D:/work/Meso")]
    [InlineData("remove Meso", CliCommandKind.Remove, "Meso")]
    [InlineData("frontend remove Strato-B", CliCommandKind.FrontendRemove, "Strato-B")]
    public void 佔用匯入與移除指令解析出種類與目標(string line, CliCommandKind kind, string? target)
    {
        var result = Parse(line);

        Assert.Null(result.UsageError);
        Assert.Equal(kind, result.Command!.Kind);
        Assert.Equal(target, result.Command.Target);
        Assert.Null(result.Command.Value);
    }

    [Fact]
    public void lease_take加wait時旗標存入Flags()
    {
        var result = Parse("lease take --wait");

        Assert.Null(result.UsageError);
        Assert.Equal(new[] { "--wait" }, result.Command!.Flags);
    }

    [Theory]
    [InlineData("frontend import D:/work/S --internal", "--internal")]
    [InlineData("frontend import D:/work/S --external", "--external")]
    public void frontend_import解析路徑並把組別存入Flags(string line, string group)
    {
        var result = Parse(line);

        Assert.Null(result.UsageError);
        Assert.Equal(CliCommandKind.FrontendImport, result.Command!.Kind);
        Assert.Equal("D:/work/S", result.Command.Target);
        Assert.Equal(new[] { group }, result.Command.Flags);
    }

    [Fact]
    public void 路徑含空白時原樣保留為Target()
    {
        var result = CliCommandParser.Parse(["import", @"D:\a b\c"]);

        Assert.Null(result.UsageError);
        Assert.Equal(@"D:\a b\c", result.Command!.Target);
    }

    [Theory]
    [InlineData("lease")]
    [InlineData("lease foo")]
    [InlineData("lease release extra")]
    [InlineData("lease status extra")]
    [InlineData("lease take extra")]
    [InlineData("lease release --wait")]
    [InlineData("frontend import x")]
    [InlineData("frontend import x --internal --external")]
    [InlineData("frontend import --internal")]
    [InlineData("import")]
    [InlineData("import a b")]
    [InlineData("import a --internal")]
    [InlineData("remove")]
    [InlineData("remove a b")]
    [InlineData("frontend remove")]
    [InlineData("frontend remove a --internal")]
    public void 佔用匯入與移除指令的錯誤用法回傳UsageError(string line)
    {
        var result = Parse(line);

        Assert.Null(result.Command);
        Assert.False(string.IsNullOrWhiteSpace(result.UsageError));
    }

    [Fact]
    public void 說明文字列出新指令旗標與環境變數()
    {
        foreach (var token in new[] { "dd lease take", "dd lease release", "dd lease status", "dd import", "dd remove",
                     "dd frontend import", "dd frontend remove", "--wait", "--internal", "--external", "環境變數：", "DD_OWNER" })
            Assert.Contains(token, CliCommandParser.HelpText);
    }
}
