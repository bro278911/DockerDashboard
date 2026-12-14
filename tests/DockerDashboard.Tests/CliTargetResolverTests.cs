using DockerDashboard.Cli;
using DockerDashboard.Models;

namespace DockerDashboard.Tests;

// 目標解析：純函式，不認識 CliContext；Error 已含候選清單
public class CliTargetResolverTests
{
    private static DockerProject Project(string name, string folder, params string[] services)
    {
        var compose = new ComposeFile { DirectoryPath = folder, FileName = "docker-compose.yml" };
        foreach (var s in services) compose.Services.Add(new DockerService { Name = s });
        var project = new DockerProject { Name = name, FolderPath = folder };
        project.ComposeFiles.Add(compose);
        return project;
    }

    private static FrontendProject Frontend(string name, string folder) =>
        new() { Name = name, FolderPath = folder };

    [Fact]
    public void 專案名稱不分大小寫()
    {
        var alpha = Project("Alpha", @"C:\a", "api");

        var result = CliTargetResolver.Project([alpha, Project("beta", @"C:\b")], "aLPHa");

        Assert.Same(alpha, result.Value);
        Assert.Null(result.Error);
    }

    [Fact]
    public void 找不到專案時錯誤訊息列出所有專案()
    {
        var result = CliTargetResolver.Project([Project("alpha", @"C:\a"), Project("beta", @"C:\b")], "gamma");

        Assert.Null(result.Value);
        Assert.Contains("gamma", result.Error);
        Assert.Contains("alpha", result.Error);
        Assert.Contains("beta", result.Error);
    }

    [Fact]
    public void 專案名稱重複時列出各自的FolderPath()
    {
        var result = CliTargetResolver.Project(
            [Project("alpha", @"C:\one\alpha"), Project("ALPHA", @"C:\two\alpha")], "alpha");

        Assert.Null(result.Value);
        Assert.Contains(@"C:\one\alpha", result.Error);
        Assert.Contains(@"C:\two\alpha", result.Error);
    }

    [Fact]
    public void 服務以專案斜線服務指名()
    {
        var alpha = Project("alpha", @"C:\a", "api", "orders");
        var beta = Project("beta", @"C:\b", "api");

        var result = CliTargetResolver.Service([alpha, beta], "BETA/API");

        Assert.Same(beta, result.Value.Project);
        Assert.Equal("api", result.Value.Service.Name);
    }

    [Fact]
    public void 斜線寫法的專案找不到時回專案的錯誤()
    {
        var result = CliTargetResolver.Service([Project("alpha", @"C:\a", "api")], "nope/api");

        Assert.Contains("nope", result.Error);
        Assert.Contains("alpha", result.Error);
    }

    [Fact]
    public void 斜線寫法的服務找不到時列出該專案的服務()
    {
        var result = CliTargetResolver.Service([Project("alpha", @"C:\a", "api", "orders")], "alpha/zzz");

        Assert.Contains("zzz", result.Error);
        Assert.Contains("alpha/api", result.Error);
        Assert.Contains("alpha/orders", result.Error);
    }

    [Fact]
    public void 只寫服務名且全域唯一時接受()
    {
        var result = CliTargetResolver.Service(
            [Project("alpha", @"C:\a", "api", "orders"), Project("beta", @"C:\b", "web")], "WEB");

        Assert.Null(result.Error);
        Assert.Equal("beta", result.Value.Project.Name);
    }

    [Fact]
    public void 只寫服務名但兩個專案都有時列出兩個完整寫法()
    {
        var result = CliTargetResolver.Service(
            [Project("alpha", @"C:\a", "api"), Project("beta", @"C:\b", "api")], "api");

        Assert.Contains("alpha/api", result.Error);
        Assert.Contains("beta/api", result.Error);
    }

    [Fact]
    public void 不同專案的同名服務候選維持不帶目錄()
    {
        var alpha = Project("alpha", @"C:\a", "api");
        alpha.ComposeFiles[0].Services[0].WorkingDirectory = @"C:\a\svc";
        var beta = Project("beta", @"C:\b", "api");
        beta.ComposeFiles[0].Services[0].WorkingDirectory = @"C:\b\svc";

        var result = CliTargetResolver.Service([alpha, beta], "api");

        Assert.Null(result.Value.Project);
        Assert.DoesNotContain(@"C:\a\svc", result.Error);
        Assert.DoesNotContain(@"C:\b\svc", result.Error);
        Assert.DoesNotContain("CLI 無法區分", result.Error);
    }

    [Fact]
    public void 同專案內服務重名時拒絕並列出各自的目錄()
    {
        var alpha = Project("alpha", @"C:\a", "db");
        alpha.ComposeFiles[0].Services[0].WorkingDirectory = @"C:\a\one";
        var second = new ComposeFile { DirectoryPath = @"C:\a\two", FileName = "docker-compose.yml" };
        second.Services.Add(new DockerService { Name = "db", WorkingDirectory = @"C:\a\two" });
        alpha.ComposeFiles.Add(second);

        var result = CliTargetResolver.Service([alpha], "alpha/db");

        Assert.Null(result.Value.Project);
        Assert.Contains(@"C:\a\one", result.Error);
        Assert.Contains(@"C:\a\two", result.Error);
        Assert.Contains("同一專案內有同名服務，CLI 無法區分，請在 GUI 操作。", result.Error);
        var lines = result.Error!.Split('\n').Where(l => l.StartsWith("  alpha/db")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.NotEqual(lines[0], lines[1]);
        Console.WriteLine(result.Error);
    }

    [Fact]
    public void 只寫服務名找不到時列出所有完整寫法()
    {
        var result = CliTargetResolver.Service(
            [Project("alpha", @"C:\a", "api"), Project("beta", @"C:\b", "web")], "zzz");

        Assert.Contains("alpha/api", result.Error);
        Assert.Contains("beta/web", result.Error);
    }

    [Fact]
    public void 前端同名不同資料夾時列出Name加FolderName的寫法()
    {
        var result = CliTargetResolver.Frontend(
            [Frontend("Strato", @"C:\x\one"), Frontend("strato", @"C:\y\two")], "Strato");

        Assert.Null(result.Value);
        Assert.Contains("Strato@one", result.Error);
        Assert.Contains("strato@two", result.Error);
    }

    [Fact]
    public void 前端可用FolderName或Name加FolderName指名()
    {
        var one = Frontend("Strato", @"C:\x\one");
        var two = Frontend("Strato", @"C:\y\two");
        var other = Frontend("Meso", @"C:\z\meso");
        List<FrontendProject> all = [one, two, other];

        Assert.Same(two, CliTargetResolver.Frontend(all, "TWO").Value);
        Assert.Same(one, CliTargetResolver.Frontend(all, "strato@ONE").Value);
        Assert.Same(other, CliTargetResolver.Frontend(all, "meso").Value);
    }

    [Fact]
    public void 前端找不到時列出所有候選()
    {
        var result = CliTargetResolver.Frontend([Frontend("Strato", @"C:\x\one"), Frontend("Meso", @"C:\z\meso")], "nope");

        Assert.Contains("Strato@one", result.Error);
        Assert.Contains("Meso@meso", result.Error);
    }
}
