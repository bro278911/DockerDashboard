using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DockerDashboard.Models;

namespace DockerDashboard.Services;

public class GitService : IGitService
{
    public bool IsGitRepository(string folderPath)
    {
        return Directory.Exists(Path.Combine(folderPath, ".git"));
    }

    public async Task<string> GetCurrentBranchAsync(string folderPath)
    {
        var (exitCode, output) = await RunGitAsync(folderPath, "rev-parse", "--abbrev-ref", "HEAD");
        return exitCode == 0 ? output.Trim() : string.Empty;
    }

    public async Task<List<string>> GetLocalBranchesAsync(string folderPath)
    {
        var (exitCode, output) = await RunGitAsync(folderPath, "branch", "--format=%(refname:lstrip=2)");
        if (exitCode != 0) return [];

        return output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(b => b.Trim())
            .Where(b => !string.IsNullOrEmpty(b))
            .ToList();
    }

    public async Task<List<string>> GetRemoteBranchesAsync(string folderPath)
    {
        var (exitCode, output) = await RunGitAsync(folderPath, "branch", "-r", "--format=%(refname:short)");
        if (exitCode != 0) return [];

        return output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(b => b.Trim())
            .Where(b => !string.IsNullOrEmpty(b) && !b.Contains("HEAD"))
            .ToList();
    }

    public async Task<bool> IsDirtyAsync(string folderPath)
    {
        var (exitCode, output) = await RunGitAsync(folderPath, "status", "--porcelain");
        return exitCode == 0 && !string.IsNullOrWhiteSpace(output);
    }

    public async Task<GitStatus> GetStatusAsync(string folderPath)
    {
        // --no-ahead-behind：不算領先／落後 commit 數，分支差距大的 repo 省下一半以上時間
        var (exitCode, output) = await RunGitAsync(folderPath, "status", "--porcelain=v2", "--branch", "--no-ahead-behind");
        if (exitCode == 0) return ParseStatusV2(output);

        // status 失敗（如 index 損毀）時分支仍查得到，不讓分支名跟著消失
        return new GitStatus(await GetCurrentBranchAsync(folderPath), false);
    }

    /// <summary>解析 `git status --porcelain=v2 --branch`；尚無 commit 時分支名為空字串、detached 時為 HEAD</summary>
    internal static GitStatus ParseStatusV2(string output)
    {
        const string oidPrefix = "# branch.oid ";
        const string headPrefix = "# branch.head ";

        var branch = string.Empty;
        var unborn = false;
        var isDirty = false;

        foreach (var line in output.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith(oidPrefix, StringComparison.Ordinal))
            {
                unborn = line[oidPrefix.Length..] == "(initial)";
            }
            else if (line.StartsWith(headPrefix, StringComparison.Ordinal))
            {
                var head = line[headPrefix.Length..];
                branch = head == "(detached)" ? "HEAD" : head;
            }
            else if (line.Length > 0 && !line.StartsWith("# ", StringComparison.Ordinal))
            {
                isDirty = true;
            }
        }

        return new GitStatus(unborn ? string.Empty : branch, isDirty);
    }

    public async Task<(bool Success, string Output)> CheckoutAsync(string folderPath, string branchName)
    {
        // 本地分支名本身就可能含斜線（feat/x），先比對本地清單；
        // 選遠端分支時本地已有同名分支就直接切過去，不重設（-B 會丟掉未推送的 commit）
        var local = await GetLocalBranchesAsync(folderPath);
        (int exitCode, string output) result;
        if (!local.Contains(branchName) && (await GetRemoteBranchesAsync(folderPath)).Contains(branchName))
        {
            var localName = branchName[(branchName.IndexOf('/') + 1)..];
            result = local.Contains(localName)
                ? await RunGitAsync(folderPath, "checkout", localName)
                : await RunGitAsync(folderPath, "checkout", "-b", localName, "--track", branchName);
        }
        else
        {
            result = await RunGitAsync(folderPath, "checkout", branchName);
        }

        return (result.exitCode == 0, result.output);
    }

    public async Task<GitPullResult> PullAsync(string folderPath, string remoteBranch)
    {
        if (await IsDirtyAsync(folderPath))
            return new GitPullResult(false, string.Empty, BlockedByDirty: true, Restored: false, RestoreError: null, PreviousSha: null);

        var slashIndex = remoteBranch.IndexOf('/');
        var remote = slashIndex > 0 ? remoteBranch[..slashIndex] : "origin";
        var branch = slashIndex > 0 ? remoteBranch[(slashIndex + 1)..] : remoteBranch;

        var originalSha = (await RunGitAsync(folderPath, "rev-parse", "HEAD")).Output.Trim();

        var pullResult = await RunGitAsync(folderPath, "pull", "--no-edit", remote, branch);
        if (pullResult.ExitCode == 0)
            return new GitPullResult(true, pullResult.Output, false, false, null, null);

        // pull 失敗，嘗試還原到 pull 前的狀態
        string? restoreError = null;

        var mergeHeadCheck = await RunGitAsync(folderPath, "rev-parse", "-q", "--verify", "MERGE_HEAD");
        if (mergeHeadCheck.ExitCode == 0)
        {
            var abortResult = await RunGitAsync(folderPath, "merge", "--abort");
            if (abortResult.ExitCode != 0)
                restoreError = $"merge --abort 失敗: {abortResult.Output}";
        }

        var restored = false;
        if (restoreError == null)
        {
            var currentSha = (await RunGitAsync(folderPath, "rev-parse", "HEAD")).Output.Trim();
            if (currentSha == originalSha)
            {
                restored = true;
            }
            else
            {
                var resetResult = await RunGitAsync(folderPath, "reset", "--keep", originalSha);
                if (resetResult.ExitCode == 0)
                    restored = true;
                else
                    restoreError = $"reset --keep 失敗: {resetResult.Output}";
            }
        }

        return new GitPullResult(false, pullResult.Output, false, restored, restoreError, restored ? originalSha : null);
    }

    private static async Task<(int ExitCode, string Output)> RunGitAsync(string workingDirectory, params string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = ProcessLauncher.Start(psi);

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        await Task.WhenAll(stdoutTask, stderrTask);
        await process.WaitForExitAsync();

        var output = await stdoutTask;
        var error = await stderrTask;
        if (string.IsNullOrEmpty(output))
            output = error;
        // 失敗時 stdout 常只有進度文字，真正原因在 stderr，一併附上
        else if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(error))
            output = $"{output.TrimEnd()}\n{error}";

        return (process.ExitCode, output);
    }
}
