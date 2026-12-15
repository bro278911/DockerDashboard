using System;
using System.Runtime.InteropServices;
using Application = System.Windows.Application;
using System.Windows.Interop;
using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;

namespace DockerDashboard.ViewModels;

// CLI 來源的確認點改道：GUI 照舊跳框，CLI 記拒絕與建議、不跳框
public partial class MainViewModel
{
    // GUI 來源：執行 askGui；CLI 來源：帶 requiredFlag 即放行，否則記拒絕並回 false
    internal bool ConfirmOrReject(CliConflict conflict, string message, string? requiredFlag,
        Func<bool> askGui, params CliSuggestion[] fixes)
    {
        var cli = CliScope.Current;
        if (cli == null) return askGui();
        if (requiredFlag != null && cli.HasFlag(requiredFlag)) return true;

        cli.Reject(conflict, message, requiredFlag, fixes);
        return false;
    }

    // CLI 指令入口：先擋「還在啟動／對話框開著／Docker 不通」，再在 CLI 來源標記內執行對應的既有操作。
    internal async Task<CliResponse> ExecuteCliAsync(CliCommand command)
    {
        if (command.Kind == CliCommandKind.Help)
            return new CliResponse(CliExitCode.Ok, "ok", CliCommandParser.HelpText, [], null);

        var ctx = new CliContext(command);
        if (!_dockerProjectsLoaded)
        {
            ctx.Reject(CliConflict.Other, "專案清單尚未載入完成", null,
                new CliSuggestion(null, "程式仍在啟動，稍後重試"));
            return ctx.ToResponse(StatusMessage);
        }

        if (IsModalDialogOpen())
        {
            ctx.Reject(CliConflict.DialogOpen, "畫面上有對話框開著", null,
                new CliSuggestion(null, "請先在畫面上關閉對話框"));
            return ctx.ToResponse(StatusMessage);
        }

        var needsDocker = command.Kind is CliCommandKind.Up or CliCommandKind.Down
            or CliCommandKind.ServiceStart or CliCommandKind.ServiceStop or CliCommandKind.ServiceRestart
            or CliCommandKind.ServiceRebuild or CliCommandKind.ServiceApply
            || command is { Kind: CliCommandKind.Env } && command.Flags.Contains("--restart");
        // 用即時結果判斷：IsDockerAvailable 只在啟動時賦值，GUI 先於 Docker Desktop 啟動時會一直是 false
        if (needsDocker && !await _dockerCli.IsDockerAvailableAsync())
        {
            ctx.Reject(CliConflict.DockerUnavailable, "Docker 未連線", null,
                new CliSuggestion(null, "請在畫面上處理"));
            return ctx.ToResponse(StatusMessage);
        }

        using (CliScope.Enter(ctx))
            await DispatchBackendCliAsync(ctx, command);
        return ctx.ToResponse(StatusMessage);
    }

    private async Task DispatchBackendCliAsync(CliContext ctx, CliCommand command)
    {
        switch (command.Kind)
        {
            case CliCommandKind.Up when command.All:
                await StartScopeAsync(AllServices());
                break;
            case CliCommandKind.Down when command.All:
                await AllDownAsync();
                break;
            case CliCommandKind.Up or CliCommandKind.Down:
                var target = CliTargetResolver.Project(Projects, command.Target!);
                if (target.Error != null) ctx.Usage(target.Error);
                else if (command.Kind == CliCommandKind.Up) await ProjectUpAsync(target.Value!);
                else await ProjectDownAsync(target.Value!);
                break;
            case CliCommandKind.ServiceStart or CliCommandKind.ServiceStop or CliCommandKind.ServiceRestart
                or CliCommandKind.ServiceRebuild or CliCommandKind.ServiceApply:
                var serviceTarget = CliTargetResolver.Service(Projects, command.Target!);
                if (serviceTarget.Error != null)
                {
                    ctx.Usage(serviceTarget.Error);
                    break;
                }
                var service = serviceTarget.Value.Service;
                await (command.Kind switch
                {
                    CliCommandKind.ServiceStart => StartServiceAsync(service),
                    CliCommandKind.ServiceStop => StopServiceAsync(service),
                    CliCommandKind.ServiceRestart => RestartServiceAsync(service),
                    CliCommandKind.ServiceRebuild => RebuildRestartServiceAsync(service),
                    _ => ApplyLatestCodeServiceAsync(service),
                });
                break;
            case CliCommandKind.Pull or CliCommandKind.Branch or CliCommandKind.Env:
                var gitTarget = CliTargetResolver.Project(Projects, command.Target!);
                if (gitTarget.Error != null)
                {
                    ctx.Usage(gitTarget.Error);
                    break;
                }
                var gitProject = gitTarget.Value!;
                if (command.Kind == CliCommandKind.Env)
                    await CliSelectEnvironmentAsync(gitProject, command.Value!);
                else if (!gitProject.IsGitRepo)
                    ctx.Report(gitProject.Name, "failed", $"{gitProject.Name} 不是 git 專案");
                else if (command.Kind == CliCommandKind.Branch)
                    await CliSwitchBranchAsync(gitProject, command.Value!);
                else
                    await PullBackendAsync(gitProject);
                break;
            case CliCommandKind.FrontendStart or CliCommandKind.FrontendStop
                or CliCommandKind.FrontendPull or CliCommandKind.FrontendBranch:
                await DispatchFrontendCliAsync(ctx, command);
                break;
            case CliCommandKind.Status:
                ReportStatusForCli(ctx);
                break;
            case CliCommandKind.Cancel:
                // 切分支、pull 只亮 IsOperating 沒有 CTS，送出取消也不會生效，不能回 ok
                if (_operationCts != null)
                {
                    CancelOperation();
                    ctx.Report("cancel", "ok", "已送出取消");
                }
                else if (IsOperating)
                    ctx.Report("cancel", "failed", "目前的操作無法取消");
                else
                    ctx.Report("cancel", "failed", "目前沒有進行中的操作");
                break;
            default:
                ctx.Usage("此指令尚未支援");
                break;
        }
    }

    // 前端指令：不經後端忙碌鎖，專案自身忙碌由各操作自行拒絕
    private async Task DispatchFrontendCliAsync(CliContext ctx, CliCommand command)
    {
        var target = CliTargetResolver.Frontend(InternalProjects.Concat(ExternalProjects), command.Target!);
        if (target.Error != null)
        {
            ctx.Usage(target.Error);
            return;
        }
        var project = target.Value!;

        switch (command.Kind)
        {
            case CliCommandKind.FrontendStart:
                if (project.IsStarting || project.IsGitBusy || project.IsOneShotRunning)
                    RejectFrontendBusyForCli(project);
                else
                    await StartFrontendAsync(project);
                break;
            case CliCommandKind.FrontendStop:
                await StopFrontendAsync(project);
                break;
            case CliCommandKind.FrontendPull or CliCommandKind.FrontendBranch:
                if (!project.IsGitRepo)
                    ctx.Report(project.Name, "failed", $"{project.Name} 不是 git 專案");
                else if (command.Kind == CliCommandKind.FrontendBranch)
                    await CliSwitchFrontendBranchAsync(project, command.Value!);
                else
                    await PullFrontendAsync(project);
                break;
        }
    }

    // 前端切分支：與 CliSwitchBranchAsync 同規則；兩個確認點都先判定再決定中止，回應才列得出全部衝突
    private async Task CliSwitchFrontendBranchAsync(FrontendProject project, string branch)
    {
        if (project.IsGitBusy || project.IsOneShotRunning || project.IsStarting)
        {
            RejectFrontendBusyForCli(project);
            return;
        }

        project.IsGitBusy = true;
        try
        {
            var local = await _gitService.GetLocalBranchesAsync(project.FolderPath);
            var remote = await _gitService.GetRemoteBranchesAsync(project.FolderPath);
            var known = local.Union(remote).ToList();
            if (!known.Contains(branch, StringComparer.Ordinal))
            {
                CliScope.Current?.Usage($"找不到分支：{branch}。可用分支：{string.Join(", ", known)}");
                return;
            }

            var runningOk = !project.IsDevRunning || ConfirmFrontendRunning(project, "切換分支");
            var dirtyOk = !project.IsDirty || ConfirmFrontendDirtySwitch(project);
            if (!runningOk || !dirtyOk) return;

            await CheckoutFrontendBranchAsync(project, branch);
        }
        catch (Exception ex)
        {
            StatusMessage = $"⚠ {project.Name} 分支切換失敗";
            CliScope.Current?.Report(project.Name, "failed", StatusMessage);
            AppendFrontendLog(project, $"[例外] {ex.Message}");
        }
        finally
        {
            project.IsGitBusy = false;
        }
    }

    private void RejectFrontendBusyForCli(FrontendProject project) =>
        CliScope.Current?.Reject(CliConflict.FrontendBusy, $"前端專案「{project.Name}」有操作進行中", null,
            new CliSuggestion(null, "稍後重試"));

    // 切分支：名稱必須與本地／遠端清單其中一項完全相等才接受（同時擋掉以 - 開頭的參數注入）；不開選擇視窗
    private async Task CliSwitchBranchAsync(DockerProject project, string branch)
    {
        if (IsBusy)
        {
            RejectBusyForCli();
            return;
        }

        // 抓分支清單就開始 await，先佔住旗標，避免這段期間其他操作插隊並行
        IsOperating = true;
        try
        {
            var local = await _gitService.GetLocalBranchesAsync(project.FolderPath);
            var remote = await _gitService.GetRemoteBranchesAsync(project.FolderPath);
            var known = local.Union(remote).ToList();
            if (!known.Contains(branch, StringComparer.Ordinal))
            {
                CliScope.Current?.Usage($"找不到分支：{branch}。可用分支：{string.Join(", ", known)}");
                return;
            }

            if (project.IsDirty && !ConfirmDirtySwitch(project)) return;

            await CheckoutBackendBranchAsync(project, branch);
        }
        catch (Exception ex)
        {
            StatusMessage = $"⚠ {project.Name} 分支切換失敗";
            CliScope.Current?.Report(project.Name, "failed", StatusMessage);
            AppendLog($"[例外] {ex.Message}");
        }
        finally
        {
            IsOperating = false;
        }
    }

    // 切環境：Production 一律拒絕；其餘必須是該專案可選的環境
    private async Task CliSelectEnvironmentAsync(DockerProject project, string environmentName)
    {
        if (environmentName.Equals(ProjectEnvironment.Production, StringComparison.OrdinalIgnoreCase))
        {
            CliScope.Current?.Reject(CliConflict.Production, $"「{project.Name}」切換至 Production 只能在畫面上確認。", null,
                new CliSuggestion(null, "請在畫面上操作"));
            return;
        }

        var name = project.AvailableEnvironments.FirstOrDefault(e => e.Equals(environmentName, StringComparison.OrdinalIgnoreCase));
        if (name == null)
        {
            CliScope.Current?.Usage($"找不到環境：{environmentName}。可用環境：{string.Join(", ", project.AvailableEnvironments)}");
            return;
        }

        await SelectProjectEnvironmentAsync(project.EnvironmentChoices.First(c => c.Name == name));
    }

    // status：不受忙碌與 Docker 狀態影響，直接回報目前畫面上的狀態
    private void ReportStatusForCli(CliContext ctx)
    {
        var operation = IsOperating ? StatusMessage : null;
        var frontends = InternalProjects.Concat(ExternalProjects).ToList();

        var lease = _cliLease.Snapshot();
        var lines = new List<string> { CliLeaseReport.StatusLine(lease) };
        if (lease.Queue.Count > 0) lines.Add(CliLeaseReport.QueueLine(lease));
        if (operation != null) lines.Add($"進行中：{operation}");
        foreach (var project in Projects)
        {
            lines.Add($"{project.Name}  {project.SelectedEnvironment}  {project.CurrentBranch}"
                + (project.EnvironmentPendingRestart ? "  待重啟" : ""));
            lines.AddRange(ProjectServices(project)
                .Select(s => $"  {s.Name}  {s.Status}" + (s.IsFastDev ? "  FastDev" : "")));
        }
        lines.AddRange(frontends.Select(f => $"前端 {f.Name}@{f.FolderName}  {f.Group}  {f.Status}  {f.CurrentBranch}"));

        ctx.Succeed(string.Join('\n', lines), new
        {
            lease = CliLeaseReport.Data(lease),
            operation,
            projects = Projects.Select(p => new
            {
                name = p.Name,
                environment = p.SelectedEnvironment,
                pendingRestart = p.EnvironmentPendingRestart,
                branch = p.CurrentBranch,
                services = ProjectServices(p).Select(s => new
                {
                    name = s.Name,
                    status = s.Status.ToString(),
                    fastDev = s.IsFastDev,
                }).ToList(),
            }).ToList(),
            frontends = frontends.Select(f => new
            {
                name = f.Name,
                folderName = f.FolderName,
                group = f.Group.ToString(),
                status = f.Status.ToString(),
                branch = f.CurrentBranch,
            }).ToList(),
        });
    }

    // 忙碌出口在覆寫 StatusMessage 之前呼叫，訊息才帶得到目前在跑什麼
    private void RejectBusyForCli() =>
        CliScope.Current?.Reject(CliConflict.Busy, "後端有操作進行中：" + StatusMessage, null,
            new CliSuggestion("dd cancel", "取消進行中的操作，或稍後重試"));

    // 主視窗被模態對話框擋住時為 true（模態視窗開啟時 WPF 會停用擁有者視窗）
    internal Func<bool> IsModalDialogOpen { get; set; } = () =>
        Application.Current?.Dispatcher.Invoke(() =>
        {
            var main = Application.Current.MainWindow;
            if (main == null) return false;
            var handle = new WindowInteropHelper(main).Handle;
            return handle != IntPtr.Zero && !IsWindowEnabled(handle);
        }) ?? false;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);
}
