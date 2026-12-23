using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DockerDashboard.Cli;
using DockerDashboard.Models;
using DockerDashboard.Services;
using Application = System.Windows.Application;
using Forms = System.Windows.Forms;

namespace DockerDashboard.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IDockerCliService _dockerCli;
    private readonly IGitService _gitService;
    private readonly ComposeFileScanner _scanner;
    private readonly SettingsService _settingsService;
    private readonly ContainerMonitorService _monitor;
    private readonly HostBuildService _hostBuild;
    private readonly FastDevReloadService _fastDevReload;
    private readonly UpdateService _updateService;
    private readonly FrontendProcessManager _frontendProcesses;
    private readonly CliLease _cliLease;
    private Forms.NotifyIcon? _notifyIcon;
    // 兩份清單各自的「內容是否可信」旗標，供 SaveSettingsAsync 判斷可否覆寫對應設定欄位。
    // 載入中或重新掃描中集合會是空的或不完整，此時存檔會把設定寫成空清單
    internal bool _dockerProjectsLoaded;
    internal bool _frontendProjectsLoaded;
    internal bool _dotnetSdkChecked;
    internal bool _dotnetSdkAvailable;
    internal CancellationTokenSource? _operationCts;

    public ObservableCollection<DockerProject> Projects { get; } = [];
    public LogBuffer BackendLog { get; } = new();
    public ObservableCollection<string> RecentlyRemovedFolders { get; } = [];

    [ObservableProperty]
    private bool _fastDevAutoReloadEnabled = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartButtonText))]
    private DockerService? _selectedService;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartButtonText))]
    [NotifyPropertyChangedFor(nameof(SelectedProjectIsProduction))]
    private DockerProject? _selectedProject;

    [ObservableProperty]
    private ComposeFile? _selectedComposeFile;

    // 傳統操作模式開關（設定持久化）：false 只露 Fast Dev，true 才顯示舊操作
    [ObservableProperty]
    private bool _showClassicControls;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAllUp))]
    [NotifyPropertyChangedFor(nameof(CanAllDown))]
    [NotifyPropertyChangedFor(nameof(CanRebuild))]
    [NotifyPropertyChangedFor(nameof(CanCancelOperation))]
    [NotifyPropertyChangedFor(nameof(CanRemoveProject))]
    private bool _isOperating;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCancelOperation))]
    private bool _isCancelling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAllUp))]
    [NotifyPropertyChangedFor(nameof(CanAllDown))]
    private int _runningCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAllUp))]
    [NotifyPropertyChangedFor(nameof(CanAllDown))]
    [NotifyPropertyChangedFor(nameof(CanRebuild))]
    private int _totalCount;

    [ObservableProperty]
    private int _stoppedCount;

    [ObservableProperty]
    private string _runningProjectsSummary = string.Empty;

    public bool CanAllUp => !IsOperating && TotalCount > 0 && RunningCount < TotalCount;

    // 上方啟動鈕字：跟左側選取範圍走，讓「按下會起什麼」一眼看得出來，不會誤以為都是全部
    public string StartButtonText =>
        SelectedService != null ? $"啟動 {SelectedService.Name}"
        : SelectedProject != null ? $"啟動 {SelectedProject.Name}"
        : "全部啟動";
    public bool CanRebuild => !IsOperating && TotalCount > 0;
    public bool CanAllDown => !IsOperating && RunningCount > 0;
    public bool CanCancelOperation => IsOperating && !IsCancelling;
    public bool CanRemoveProject => !IsOperating;

    [ObservableProperty]
    private string _statusMessage = "就緒";

    [ObservableProperty]
    private bool _isDockerAvailable;

    [ObservableProperty]
    private string _dockerModeLabel = "Docker Desktop";

    public MainViewModel(
        IDockerCliService dockerCli,
        IGitService gitService,
        ComposeFileScanner scanner,
        SettingsService settingsService,
        ContainerMonitorService monitor,
        HostBuildService hostBuild,
        FastDevReloadService fastDevReload,
        UpdateService updateService,
        FrontendProcessManager frontendProcesses,
        CliLease cliLease)
    {
        _dockerCli = dockerCli;
        _gitService = gitService;
        _scanner = scanner;
        _settingsService = settingsService;
        _monitor = monitor;
        _hostBuild = hostBuild;
        _fastDevReload = fastDevReload;
        _updateService = updateService;
        _frontendProcesses = frontendProcesses;
        _cliLease = cliLease;

        _scanner.Log = message => AppendLog($"[{DateTime.Now:HH:mm:ss}] {message}");

        _monitor.ContainersUpdated += OnContainersUpdated;
        _monitor.ContainerCrashed += OnContainerCrashed;
        // watcher 從背景執行緒回呼，handler 會讀 Projects 並改 UI 狀態，須切回 UI 執行緒
        _fastDevReload.OnSolutionChanged = dir => RunOnUiThreadAsync(() => OnFastDevSolutionChangedAsync(dir));
        _frontendProcesses.OutputReceived += OnFrontendOutput;
        _frontendProcesses.StateChanged += OnFrontendStateChanged;
        _cliLease.Changed += OnCliLeaseChanged;
    }

    public void SetNotifyIcon(Forms.NotifyIcon? icon)
    {
        _notifyIcon = icon;
    }

    public async Task InitializeAsync()
    {
        // Job Object 不可用時，「App 結束必連帶回收子行程」的保證就不成立，Release 組態沒有
        // Debug.WriteLine 可看，必須在這裡明確告知使用者
        if (ProcessLauncher.JobUnavailableReason is { } jobUnavailableReason)
            AppendLog($"⚠ 行程回收保證不可用（{jobUnavailableReason}），App 異常結束時可能殘留子行程");

        var settings = await _settingsService.LoadAsync();

        // 盡早載入：SaveSettingsAsync 會整包覆寫 settings.json，若視窗在下面 Docker 連線等待
        // 期間仍可互動、使用者恰好觸發存檔，載入太晚會把尚未還原的 FrontendProjects 存成空清單
        LoadFrontendProjects(settings);

        ApplyDockerModeSettings(settings);

        // WSL2 模式：[boot] 的 service docker start 可能需數秒才完成，
        // 最多等 12 秒讓 daemon 就緒再判斷失敗
        IsDockerAvailable = await TryConnectDockerAsync(settings.DockerMode);

        if (!IsDockerAvailable)
        {
            var currentMode = settings.DockerMode == DockerMode.Wsl2 ? "WSL2" : "Docker Desktop";
            var altMode = settings.DockerMode == DockerMode.Wsl2 ? "Docker Desktop" : "WSL2";

            var result = System.Windows.MessageBox.Show(
                $"目前模式「{currentMode}」無法連線到 Docker。\n\n" +
                $"是否要切換到「{altMode}」模式重試？\n\n" +
                "（可在「設定」中隨時切換模式）",
                "Docker 連線失敗",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);

            if (result == System.Windows.MessageBoxResult.Yes)
            {
                settings.DockerMode = settings.DockerMode == DockerMode.Wsl2
                    ? DockerMode.DockerDesktop
                    : DockerMode.Wsl2;
                await _settingsService.SaveAsync(settings);
                ApplyDockerModeSettings(settings);

                IsDockerAvailable = await TryConnectDockerAsync(settings.DockerMode);
            }

            // Docker 不可用仍繼續：掃描有快取與 YAML fallback，清單不依賴 daemon
        }

        foreach (var folder in settings.RecentlyRemovedFolders)
            RecentlyRemovedFolders.Add(folder);

        var loaded = await Task.WhenAll(
            settings.ImportedFolders
                .Where(System.IO.Directory.Exists)
                .Select(async folder =>
                {
                    try { return await BuildProjectAsync(folder); }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[Init] 載入 {folder} 失敗: {ex.Message}");
                        return null;
                    }
                }));

        var removedFolders = RecentlyRemovedFolders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var project in loaded.OfType<DockerProject>())
        {
            if (removedFolders.Contains(project.FolderPath))
                continue;
            if (Projects.Any(p => p.FolderPath.Equals(project.FolderPath, StringComparison.OrdinalIgnoreCase)))
                continue;
            Projects.Add(project);
            if (project.ComposeFiles.Count == 0)
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ⚠ {project.Name} 未偵測到服務（docker compose config 可能失敗）");
        }

        _monitor.Start(TimeSpan.FromSeconds(settings.PollIntervalSeconds));
        var statusConfirmed = await _monitor.ForceRefreshAsync();

        ApplySettings(settings);
        _ = RefreshAvailableEnvironmentsAsync();
        RestoreFastDevStateFromSettings(settings, statusConfirmed);
        _dockerProjectsLoaded = true; // 環境與 Fast Dev 旗標都還原完才放行 CLI（目前唯一讀取者）

        StatusMessage = IsDockerAvailable ? "就緒" : "⚠ Docker 未連線（顯示快取清單，連線恢復後自動更新）";

        // 背景靜默檢查更新，不阻塞啟動
        if (settings.AutoCheckUpdate)
            _ = CheckUpdateAsync();

        // 背景暖機 dotnet SDK 檢查：按下全部啟動(Fast Dev)時就不必等 dotnet 冷啟動
        _ = IsDotnetSdkAvailableAsync();
    }

    private async Task<bool> TryConnectDockerAsync(DockerMode mode)
    {
        if (mode != DockerMode.Wsl2)
            return await _dockerCli.IsDockerAvailableAsync();

        // WSL2 mode: [boot] command 需要時間啟動 daemon，最多等 12 秒
        const int maxAttempts = 8;
        for (int i = 0; i < maxAttempts; i++)
        {
            if (i > 0)
            {
                StatusMessage = $"⏳ 等待 Docker daemon 就緒… ({i}/{maxAttempts - 1})";
                await Task.Delay(1500);
            }

            if (await _dockerCli.IsDockerAvailableAsync())
                return true;
        }

        return false;
    }

    internal void ApplySettings(AppSettings settings)
    {
        _fastDevReload.IsEnabled = settings.FastDevAutoReloadEnabled;
        FastDevAutoReloadEnabled = settings.FastDevAutoReloadEnabled;
        ShowClassicControls = settings.ClassicControlsEnabled;
        ApplyProjectEnvironments(settings);
    }

    internal void RestoreFastDevStateFromSettings(AppSettings settings, bool statusConfirmed)
    {
        // 殘留旗標會讓啟動鈕把服務誤判為「已在 Fast Dev」而整個跳過啟動，故只還原沒被確認停掉的服務。
        // statusConfirmed=false（docker 沒連上、refresh 被 suspend）時分不出「沒在跑」與「不知道」，
        // 照舊全還原 — 寧可留殘留旗標，也不把在跑的 Fast Dev 誤清（誤清連熱重載 watcher 都會一起消失）
        var staleCount = 0;
        foreach (var service in Projects.SelectMany(p => p.ComposeFiles).SelectMany(c => c.Services))
        {
            var persisted = settings.FastDevEnabledServiceKeys.Contains(service.WatchKey);
            var confirmedDown = statusConfirmed &&
                service.Status is ContainerStatus.Stopped or ContainerStatus.Exited or ContainerStatus.Dead;
            service.IsFastDev = persisted && !confirmedDown;
            if (persisted && confirmedDown) staleCount++;
            service.AppliedEnvironment = settings.AppliedEnvironments.GetValueOrDefault(
                service.WatchKey, ProjectEnvironment.Development);
        }
        foreach (var project in Projects)
            RefreshEnvironmentPending(project);
        if (staleCount > 0)
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 🧹 清除 {staleCount} 個殘留 Fast Dev 標記（容器未在執行）");

        foreach (var dir in Projects.SelectMany(p => p.ComposeFiles).SelectMany(c => c.Services)
                     .Where(s => s.IsFastDev)
                     .Select(s => s.WorkingDirectory)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
            _fastDevReload.Watch(dir);
    }

    internal void ApplyDockerModeSettings(AppSettings settings)
    {
        _dockerCli.UseComposeV2 = settings.UseComposeV2;
        _dockerCli.DockerMode = settings.DockerMode;
        _dockerCli.WslDistroName = settings.WslDistroName;
        _dockerCli.BuildKitParallelism = settings.BuildKitParallelism;
        _scanner.DockerMode = settings.DockerMode;
        _scanner.WslDistroName = settings.WslDistroName;
        DockerModeLabel = settings.DockerMode == DockerMode.Wsl2
            ? $"WSL2 ({settings.WslDistroName})"
            : "Docker Desktop";
    }

    private async Task<DockerProject> BuildProjectAsync(string folderPath, bool useCache = true)
    {
        var project = new DockerProject
        {
            Name = System.IO.Path.GetFileName(folderPath),
            FolderPath = folderPath
        };

        var composeFiles = await _scanner.ScanFolderAsync(folderPath, useCache);
        foreach (var cf in composeFiles)
            project.ComposeFiles.Add(cf);

        if (_gitService.IsGitRepository(folderPath))
        {
            project.IsGitRepo = true;
            var branchTask = _gitService.GetCurrentBranchAsync(folderPath);
            var dirtyTask = _gitService.IsDirtyAsync(folderPath);
            await Task.WhenAll(branchTask, dirtyTask);
            project.CurrentBranch = branchTask.Result;
            project.IsDirty = dirtyTask.Result;
        }

        return project;
    }

    // 掃不到任何 compose 檔就不匯入，並回傳失敗原因：
    // 資料夾選取對話框「點進資料夾後才按選擇」會回傳子資料夾、或不存在的重複路徑（…\X\X），
    // 匯進來只會變成一個沒有服務的空專案，還會寫進設定，下次啟動才被 Directory.Exists 濾掉
    internal async Task<string?> AddProjectFromFolderAsync(string folderPath)
    {
        if (!System.IO.Directory.Exists(folderPath))
            return "資料夾不存在";

        var project = await BuildProjectAsync(folderPath);
        // 兩種情況都會是 0：真的沒有 compose 檔、或有但解析全失敗（後者掃描時已寫入操作紀錄）
        if (project.ComposeFiles.Count == 0)
            return "此資料夾及其子目錄找不到可用的 docker compose 檔（沒有 compose 檔，或 compose 解析失敗，詳見操作紀錄）";

        Projects.Add(project);
        _ = RefreshAvailableEnvironmentsAsync([project]);
        // 事件串流正常時定期輪詢間隔是 30 秒，不立刻查一次新專案的服務狀態要等到下一輪
        if (IsDockerAvailable)
            await _monitor.ForceRefreshAsync();
        return null;
    }

    internal void RemoveRecentFolder(string folder)
    {
        var existing = RecentlyRemovedFolders.FirstOrDefault(
            f => f.Equals(folder, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            RecentlyRemovedFolders.Remove(existing);
    }

    internal void TrackRecentlyRemovedFolder(string folder)
    {
        RemoveRecentFolder(folder);
        RecentlyRemovedFolders.Add(folder);
        if (RecentlyRemovedFolders.Count > 10)
            RecentlyRemovedFolders.RemoveAt(0);
    }

    internal Task SaveSettingsAsync()
    {
        // 變更與序列化都在 SettingsService 的臨界區內完成，避免共用的 cached 物件在序列化途中被改
        return _settingsService.UpdateAsync(settings =>
        {
            // Docker 專案清單在載入/重掃空窗期可能不完整，且單一路徑載入失敗不應被覆寫遺失；
            // 一律以「設定既有值 + 記憶體清單」聯集，再排除近期移除項目，避免遺失/復活/重複
            settings.RecentlyRemovedFolders = [.. RecentlyRemovedFolders];
            var removed = settings.RecentlyRemovedFolders.ToHashSet(StringComparer.OrdinalIgnoreCase);
            settings.ImportedFolders =
            [
                .. MergeFolders(settings.ImportedFolders, Projects.Select(p => p.FolderPath))
                    .Where(folder => !removed.Contains(folder))
            ];

            var frontendConfigs = InternalProjects.Concat(ExternalProjects).Select(p => p.ToConfig()).ToList();
            if (_frontendProjectsLoaded)
            {
                settings.FrontendProjects = frontendConfigs;
            }
            else
            {
                var existingPaths = settings.FrontendProjects
                    .Select(c => c.FolderPath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                settings.FrontendProjects =
                    [.. settings.FrontendProjects,
                     .. frontendConfigs.Where(c => !existingPaths.Contains(c.FolderPath))];
            }
        });
    }

    private static List<string> MergeFolders(IEnumerable<string> persisted, IEnumerable<string> current)
    {
        var merged = new List<string>(persisted);
        var seen = merged.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in current)
        {
            if (seen.Add(folder)) merged.Add(folder);
        }
        return merged;
    }

    // 組出狀態列的「執行中：<資料夾> (<分支>)」摘要；需先對各專案 RefreshRunningCounts
    internal static string BuildRunningProjectsSummary(IEnumerable<DockerProject> projects)
    {
        var items = projects
            .Where(p => p.RunningServiceCount > 0)
            .Select(p => p.IsGitRepo && !string.IsNullOrWhiteSpace(p.CurrentBranch)
                ? $"{p.Name} ({p.CurrentBranch})"
                : p.Name)
            .ToList();
        return items.Count == 0 ? string.Empty : $"執行中：{string.Join("、", items)}";
    }

    private void UpdateCounts()
    {
        foreach (var project in Projects) project.RefreshRunningCounts();

        var allServices = Projects
            .SelectMany(p => p.ComposeFiles)
            .SelectMany(c => c.Services)
            .ToList();

        TotalCount = allServices.Count;
        RunningCount = allServices.Count(s => s.Status == ContainerStatus.Running);
        StoppedCount = TotalCount - RunningCount;
        RefreshRunningProjectsSummary();
    }

    private void RefreshRunningProjectsSummary() => RunningProjectsSummary = BuildRunningProjectsSummary(Projects);

    private (ContainerMatcher Matcher, HashSet<string> AmbiguousNames) CreateMatcher(
        IEnumerable<ContainerInfo> containers)
    {
        var importedDirs = Projects
            .SelectMany(p => p.ComposeFiles)
            .Select(f => f.DirectoryPath)
            .Where(d => !string.IsNullOrEmpty(d));
        var matcher = new ContainerMatcher(containers, importedDirs);

        // 同名 service 出現在多個資料夾（同專案不同分支）時，禁用不分資料夾的寬鬆比對
        var ambiguousNames = Projects
            .SelectMany(p => p.ComposeFiles)
            .SelectMany(f => f.Services)
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(s => s.WorkingDirectory).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (matcher, ambiguousNames);
    }

    private void OnContainersUpdated(List<ContainerInfo> containers)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            var (matcher, ambiguousNames) = CreateMatcher(containers);

            foreach (var project in Projects)
            {
                foreach (var compose in project.ComposeFiles)
                {
                    foreach (var service in compose.Services)
                    {
                        var match = matcher.Resolve(
                            service.Name, service.ContainerName, service.WorkingDirectory,
                            compose.ProjectName, ambiguousNames);

                        if (match != null)
                        {
                            service.Status = ContainerMonitorService.ParseStatus(match.State);
                            service.ContainerId = match.ID;
                            if (string.IsNullOrEmpty(service.Ports) && !string.IsNullOrEmpty(match.Ports))
                                service.Ports = match.Ports;
                        }
                        else
                        {
                            service.Status = ContainerStatus.Stopped;
                        }
                    }
                }
            }

            foreach (var project in Projects)
                RefreshEnvironmentPending(project);
            UpdateCounts();
        });
    }

    private void OnContainerCrashed(string containerName, ContainerStatus status)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] ⚠️ 容器崩潰: {containerName} → {status}");
            try
            {
                _notifyIcon?.ShowBalloonTip(
                    3000,
                    "容器崩潰警告",
                    $"{containerName} 已停止運行 ({status})",
                    Forms.ToolTipIcon.Warning);
            }
            catch (ObjectDisposedException) { }
        });

        _ = FetchCrashLogsAsync(containerName);
    }

    private async Task FetchCrashLogsAsync(string containerName)
    {
        try
        {
            var logs = await _dockerCli.GetContainerLogsAsync(containerName, tail: 30);
            if (string.IsNullOrWhiteSpace(logs)) return;

            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ── {containerName} 最後 30 行日誌 ──");
                foreach (var line in logs.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    AppendLog($"  {line.TrimEnd()}");
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ── 日誌結束 ──");
            });
        }
        catch (Exception ex)
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
                AppendLog($"[{DateTime.Now:HH:mm:ss}] ⚠️ 無法取得 {containerName} 日誌: {ex.Message}"));
        }
    }

    // 測試用觀察點：驗證日誌內容（單元測試環境下 BackendLog 會丟棄訊息）
    internal Action<string>? LogObserver { get; set; }

    internal void AppendLog(string message)
    {
        LogObserver?.Invoke(message);
        BackendLog.Append(message);
    }

    public List<string> ParsePortLinks(string? ports)
    {
        if (string.IsNullOrWhiteSpace(ports)) return [];

        var links = new List<string>();
        var matches = Regex.Matches(ports, @"(?:[\[\]0-9a-fA-F.:]+:)?(\d+)->");
        foreach (Match m in matches)
            links.Add($"http://localhost:{m.Groups[1].Value}");

        return links.Distinct().ToList();
    }

    // 忙碌 = 有人持有 CTS 或已亮起操作旗標：部分操作（Fast Dev 偵測階段、git 切分支）只設旗標未建 CTS，兩者都要看
    private bool IsBusy => _operationCts != null || IsOperating;

    // _operationCts 同時只能被一個操作持有，搶佔前先判斷是否已被佔用，避免後續操作把前一個還在用的 CTS Dispose 掉
    private bool TryBeginOperation()
    {
        if (IsBusy)
        {
            RejectBusyForCli();
            StatusMessage = "⚠ 已有操作進行中，請稍候";
            return false;
        }
        _operationCts = new CancellationTokenSource();
        return true;
    }

    // 批次／多步驟流程的最外層持有者：確認框、設定存取、Port 衝突詢問期間也要鎖住，不能讓別的操作插隊。
    // 取得後 IsOperating 全程維持 true（直到 EndHeldOperation），內層步驟靠 heldCts 參數知道鎖已被持有，
    // 不自行查忙碌、搶鎖或放鎖。回傳 null = 已有操作進行中（已回報拒絕）
    private CancellationTokenSource? BeginHeldOperation()
    {
        if (!TryBeginOperation()) return null;
        IsOperating = true;
        IsCancelling = false;
        return _operationCts;
    }

    // 最外層持有者必須在 finally 呼叫；IsOperating 轉 false 會觸發排隊中的熱重載補跑
    private void EndHeldOperation(CancellationTokenSource held)
    {
        if (ReferenceEquals(_operationCts, held))
            _operationCts = null;
        held.Dispose();
        IsCancelling = false;
        IsOperating = false;
    }

    [RelayCommand]
    private void CancelOperation()
    {
        if (!IsOperating) return;
        IsCancelling = true;
        StatusMessage = "⏹ 正在取消操作...";
        _operationCts?.Cancel();
    }

    public void Dispose()
    {
        _operationCts?.Cancel();
        _operationCts?.Dispose();
        StopLogStream();
        _frontendProcesses.OutputReceived -= OnFrontendOutput;
        _frontendProcesses.StateChanged -= OnFrontendStateChanged;
        _frontendProcesses.StopAll();
        _cliLease.Changed -= OnCliLeaseChanged;
        _monitor.ContainersUpdated -= OnContainersUpdated;
        _monitor.ContainerCrashed -= OnContainerCrashed;
        _monitor.Dispose();
        _fastDevReload.Dispose();
        GC.SuppressFinalize(this);
    }
}
