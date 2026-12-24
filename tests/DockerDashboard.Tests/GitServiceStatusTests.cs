using System;
using System.Diagnostics;
using System.IO;
using DockerDashboard.Models;
using DockerDashboard.Services;

namespace DockerDashboard.Tests;

/// <summary>
/// GitService.GetStatusAsync 與 porcelain v2 解析；真實暫存 repo 用來比對舊的兩個查詢方法。
/// </summary>
public class GitServiceStatusTests : IDisposable
{
    private readonly string _root;
    private readonly GitService _sut = new();

    public GitServiceStatusTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "git-status-test-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            // git 物件檔是唯讀的，不先清屬性 Windows 上會刪不掉
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 暫存測試目錄清理失敗不影響測試結果，忽略即可
        }
    }

    [Fact]
    public void ParseStatusV2_一般分支乾淨()
        => Assert.Equal(new GitStatus("feat/x", false),
            GitService.ParseStatusV2("# branch.oid 1748a8b\n# branch.head feat/x\n# branch.upstream origin/feat/x\n# branch.ab +0 -0\n"));

    [Fact]
    public void ParseStatusV2_有修改或未追蹤檔即dirty()
    {
        Assert.True(GitService.ParseStatusV2("# branch.oid 1748a8b\n# branch.head main\n1 .M N... 100644 100644 100644 aaa bbb a.txt\n").IsDirty);
        Assert.True(GitService.ParseStatusV2("# branch.oid 1748a8b\n# branch.head main\n? 新 檔案.txt\n").IsDirty);
    }

    [Fact]
    public void ParseStatusV2_detached回HEAD()
        => Assert.Equal("HEAD", GitService.ParseStatusV2("# branch.oid 1748a8b\n# branch.head (detached)\n").Branch);

    [Fact]
    public void ParseStatusV2_尚無commit回空字串()
        => Assert.Equal("", GitService.ParseStatusV2("# branch.oid (initial)\n# branch.head main\n").Branch);

    [Fact]
    public void ParseStatusV2_CRLF換行照樣解析()
        => Assert.Equal(new GitStatus("main", false), GitService.ParseStatusV2("# branch.oid 1748a8b\r\n# branch.head main\r\n"));

    // index 損毀時 git status 會失敗，但目前分支仍查得到；分支名不能跟著消失
    [Fact]
    public async System.Threading.Tasks.Task GetStatusAsync_status失敗時仍回分支名()
    {
        RunGit(_root, "init", "-b", "main");
        RunGit(_root, "config", "user.email", "test@example.com");
        RunGit(_root, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(_root, "a.txt"), "base\n");
        RunGit(_root, "add", "a.txt");
        RunGit(_root, "commit", "-m", "init");
        File.WriteAllText(Path.Combine(_root, ".git", "index"), "corrupt");

        var status = await _sut.GetStatusAsync(_root);

        Assert.Equal("main", status.Branch);
    }

    [Fact]
    public async System.Threading.Tasks.Task GetStatusAsync_與舊方法結果一致()
    {
        RunGit(_root, "init", "-b", "main");
        RunGit(_root, "config", "user.email", "test@example.com");
        RunGit(_root, "config", "user.name", "Test");

        // 尚無 commit：空 repo 與有未追蹤檔各比一次
        await AssertSameAsOldMethodsAsync();
        File.WriteAllText(Path.Combine(_root, "a.txt"), "base\n");
        await AssertSameAsOldMethodsAsync();

        RunGit(_root, "add", "a.txt");
        RunGit(_root, "commit", "-m", "init");

        await AssertSameAsOldMethodsAsync();

        File.WriteAllText(Path.Combine(_root, "a.txt"), "changed\n");
        await AssertSameAsOldMethodsAsync();

        RunGit(_root, "checkout", "--detach");
        await AssertSameAsOldMethodsAsync();
    }

    [Fact]
    public async System.Threading.Tasks.Task GetStatusAsync_非git目錄回空且不dirty()
        => Assert.Equal(new GitStatus("", false), await _sut.GetStatusAsync(_root));

    // 分支切換視窗用字串比對標示目前分支，兩邊的分支名格式必須一致
    [Fact]
    public async System.Threading.Tasks.Task GetLocalBranchesAsync_有同名tag時仍包含目前分支()
    {
        RunGit(_root, "init", "-b", "main");
        RunGit(_root, "config", "user.email", "test@example.com");
        RunGit(_root, "config", "user.name", "Test");
        RunGit(_root, "commit", "--allow-empty", "-m", "init");
        RunGit(_root, "tag", "main");

        var status = await _sut.GetStatusAsync(_root);

        Assert.Contains(status.Branch, await _sut.GetLocalBranchesAsync(_root));
    }

    private async System.Threading.Tasks.Task AssertSameAsOldMethodsAsync()
    {
        var status = await _sut.GetStatusAsync(_root);

        Assert.Equal(await _sut.GetCurrentBranchAsync(_root), status.Branch);
        Assert.Equal(await _sut.IsDirtyAsync(_root), status.IsDirty);
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi)!;
        process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        Assert.True(process.ExitCode == 0, stderr);
    }
}
