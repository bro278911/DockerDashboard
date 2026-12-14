using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using DockerDashboard.Cli;
using DockerDashboard.Models;
using Application = System.Windows.Application;

namespace DockerDashboard.ViewModels;

public partial class MainViewModel
{
    [RelayCommand]
    private async Task SwitchBranchAsync(DockerProject? project)
    {
        if (project == null || !project.IsGitRepo) return;
        if (IsBusy)
        {
            RejectBusyForCli();
            StatusMessage = "⚠ 已有操作進行中，請稍候";
            return;
        }

        if (project.IsDirty && !ConfirmDirtySwitch(project)) return;

        // 抓分支清單就開始 await，先佔住旗標，避免這段期間其他操作插隊並行
        IsOperating = true;
        try
        {
            var localBranches = await _gitService.GetLocalBranchesAsync(project.FolderPath);
            var remoteBranches = await _gitService.GetRemoteBranchesAsync(project.FolderPath);

            var selector = new Views.BranchSelectorWindow(
                project.Name, project.CurrentBranch, localBranches, remoteBranches);
            selector.Owner = Application.Current.MainWindow;

            if (selector.ShowDialog() != true || string.IsNullOrEmpty(selector.SelectedBranch))
                return;

            await CheckoutBackendBranchAsync(project, selector.SelectedBranch);
        }
        catch (Exception ex)
        {
            StatusMessage = $"⚠ {project.Name} 分支切換失敗";
            AppendLog($"[例外] {ex.Message}");
        }
        finally
        {
            IsOperating = false;
        }
    }

    // 未提交變更確認：GUI 跳框，CLI 帶 --allow-dirty 才放行
    private bool ConfirmDirtySwitch(DockerProject project) => ConfirmOrReject(
        CliConflict.DirtyOnSwitch, $"專案 {project.Name} 有未提交的變更，切換分支可能導致衝突。", "--allow-dirty",
        () => System.Windows.MessageBox.Show(
            $"專案 {project.Name} 有未提交的變更，切換分支可能導致衝突。\n\n確定要繼續嗎？",
            "未提交變更警告",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning) == System.Windows.MessageBoxResult.Yes,
        new CliSuggestion(null, "先 commit 或 stash 再切換分支"));

    // 選好目標分支之後的切換與狀態刷新；GUI（選擇視窗）與 CLI（直接指定）共用，呼叫端負責佔住 IsOperating
    private async Task CheckoutBackendBranchAsync(DockerProject project, string targetBranch)
    {
        StatusMessage = $"正在切換 {project.Name} 到分支 {targetBranch}...";
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 🔀 切換 {project.Name} → {targetBranch}");

        var (success, output) = await _gitService.CheckoutAsync(project.FolderPath, targetBranch);

        if (success)
        {
            project.CurrentBranch = await _gitService.GetCurrentBranchAsync(project.FolderPath);
            // 分支變了，狀態列摘要要立即重算，不等下次輪詢
            RefreshRunningProjectsSummary();
            project.IsDirty = await _gitService.IsDirtyAsync(project.FolderPath);
            StatusMessage = $"✅ {project.Name} 已切換到 {project.CurrentBranch}";
            CliScope.Current?.Report(project.Name, "ok", StatusMessage);
            AppendLog($"[{DateTime.Now:HH:mm:ss}] ✅ 分支切換成功: {project.CurrentBranch}");
        }
        else
        {
            StatusMessage = $"⚠ {project.Name} 分支切換失敗";
            CliScope.Current?.Report(project.Name, "failed", StatusMessage);
            AppendLog($"[{DateTime.Now:HH:mm:ss}] ❌ 分支切換失敗: {output}");
        }
    }

    [RelayCommand]
    private async Task RefreshGitStatusAsync(DockerProject? project)
    {
        if (project == null || !project.IsGitRepo) return;

        project.CurrentBranch = await _gitService.GetCurrentBranchAsync(project.FolderPath);
        RefreshRunningProjectsSummary();
        project.IsDirty = await _gitService.IsDirtyAsync(project.FolderPath);
    }

    [RelayCommand]
    private async Task PullBackendAsync(DockerProject? project)
    {
        if (project == null || !project.IsGitRepo) return;
        if (IsBusy)
        {
            RejectBusyForCli();
            StatusMessage = "⚠ 已有操作進行中，請稍候";
            return;
        }

        IsOperating = true;
        try
        {
            var remoteBranches = await _gitService.GetRemoteBranchesAsync(project.FolderPath);

            string remoteBranch;
            if (CliScope.Current is { } cli)
            {
                // CLI 不開選擇視窗：pull 目前分支對應的遠端分支
                var current = await _gitService.GetCurrentBranchAsync(project.FolderPath);
                var matched = FindRemoteOfBranch(remoteBranches, current);
                if (matched == null)
                {
                    StatusMessage = $"⚠ {project.Name} 找不到目前分支「{current}」對應的遠端分支";
                    cli.Report(project.Name, "failed", StatusMessage);
                    return;
                }
                remoteBranch = matched;
            }
            else
            {
                var selector = new Views.BranchSelectorWindow(
                    project.Name, project.CurrentBranch, [], remoteBranches, isPullMode: true);
                selector.Owner = Application.Current.MainWindow;

                if (selector.ShowDialog() != true || string.IsNullOrEmpty(selector.SelectedBranch))
                    return;

                remoteBranch = selector.SelectedBranch;
            }
            StatusMessage = $"正在 pull {project.Name}（{remoteBranch}）...";
            AppendLog($"[{DateTime.Now:HH:mm:ss}] ⬇ Pull {project.Name} ← {remoteBranch}");

            var result = await _gitService.PullAsync(project.FolderPath, remoteBranch);

            if (result.BlockedByDirty)
            {
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ⚠ 有未提交變更，請先 commit 或 stash");
                StatusMessage = $"⚠ {project.Name} 有未提交變更，請先 commit 或 stash";
                ConfirmOrReject(CliConflict.DirtyOnPull, $"專案 {project.Name} 有未提交的變更，無法 Pull。", null,
                    () =>
                    {
                        System.Windows.MessageBox.Show(
                            $"專案 {project.Name} 有未提交的變更，請先 commit 或 stash 後再 Pull。",
                            "有未提交變更",
                            System.Windows.MessageBoxButton.OK,
                            System.Windows.MessageBoxImage.Warning);
                        return false;
                    },
                    new CliSuggestion(null, "先 commit 或 stash 再 Pull"));
                return;
            }

            if (!string.IsNullOrWhiteSpace(result.Output))
                AppendLog($"[{DateTime.Now:HH:mm:ss}] {result.Output.Trim()}");

            project.CurrentBranch = await _gitService.GetCurrentBranchAsync(project.FolderPath);
            RefreshRunningProjectsSummary();
            project.IsDirty = await _gitService.IsDirtyAsync(project.FolderPath);

            if (result.Success)
            {
                StatusMessage = $"✅ {project.Name} pull 成功";
                CliScope.Current?.Report(project.Name, "ok", StatusMessage);
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ✔ Pull 成功");
            }
            else if (result.Restored)
            {
                var shortSha = result.PreviousSha is { Length: >= 7 } sha ? sha[..7] : result.PreviousSha;
                StatusMessage = $"❌ {project.Name} pull 失敗，已還原至 {shortSha}";
                CliScope.Current?.Report(project.Name, "failed", StatusMessage);
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ✖ Pull 失敗，已還原至 {shortSha}");
            }
            else
            {
                StatusMessage = $"❌ {project.Name} pull 失敗，還原失敗: {result.RestoreError}";
                CliScope.Current?.Report(project.Name, "failed", StatusMessage);
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ✖ Pull 失敗，還原失敗: {result.RestoreError}");
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"⚠ {project.Name} pull 失敗";
            CliScope.Current?.Report(project.Name, "failed", StatusMessage);
            AppendLog($"[例外] {ex.Message}");
        }
        finally
        {
            IsOperating = false;
        }
    }

    // 遠端分支名稱為 <remote>/<branch>（git branch -r --format=%(refname:short)）；找分支名相同的項目，多個 remote 時 origin 優先
    private static string? FindRemoteOfBranch(IEnumerable<string> remoteBranches, string branch) =>
        string.IsNullOrEmpty(branch) ? null : remoteBranches
            .Where(r => r.IndexOf('/') is var i and > 0 && r[(i + 1)..] == branch)
            .OrderByDescending(r => r.StartsWith("origin/", StringComparison.Ordinal))
            .FirstOrDefault();
}
