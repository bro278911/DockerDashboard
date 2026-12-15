using DockerDashboard.Cli;
using DockerDashboard.Services;
using DockerDashboard.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace DockerDashboard;

public partial class App : System.Windows.Application
{
    private ServiceProvider? _serviceProvider;

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        mainWindow.Show();

        // pipe 被另一個 GUI 佔用時 Start 回 false，本實例照常運作，只是不提供 dd 指令
        _serviceProvider.GetRequiredService<CliServer>().Start();
    }

    // 需要佔用檢查的寫入指令；status／help／cancel／lease 不在內（測試列舉全部 CliCommandKind 強制新指令要分類）
    internal static bool IsWriteCommand(CliCommandKind kind) => kind is
        CliCommandKind.Up or CliCommandKind.Down
        or CliCommandKind.ServiceStart or CliCommandKind.ServiceStop or CliCommandKind.ServiceRestart
        or CliCommandKind.ServiceRebuild or CliCommandKind.ServiceApply
        or CliCommandKind.Pull or CliCommandKind.Branch or CliCommandKind.Env
        or CliCommandKind.FrontendStart or CliCommandKind.FrontendStop
        or CliCommandKind.FrontendPull or CliCommandKind.FrontendBranch
        or CliCommandKind.Import or CliCommandKind.FrontendImport
        or CliCommandKind.Remove or CliCommandKind.FrontendRemove
        or CliCommandKind.Cancel;

    // lease 指令與佔用檢查不經 Dispatcher，所以不受對話框與忙碌檢查影響；等待中 ct 被取消會拋 OperationCanceledException
    internal static async Task<(int ExitCode, string Output)> RouteCliAsync(
        CliRequest request, CancellationToken ct, CliLease lease, Func<CliCommand, Task<CliResponse>> execute)
    {
        var parsed = CliCommandParser.Parse(request.Args);
        if (parsed.Command is not { } command)
        {
            var usage = new CliResponse(CliExitCode.Usage, "usage", parsed.UsageError!, [], null);
            return (usage.ExitCode, CliResponseRenderer.Render(usage, request.Args.Contains("--json")));
        }

        CliResponse response;
        switch (command.Kind)
        {
            case CliCommandKind.LeaseTake or CliCommandKind.LeaseRelease when request.Owner is null:
                response = new CliResponse(CliExitCode.Usage, "usage", "請設定 DD_OWNER 環境變數作為身分", [], null);
                break;
            case CliCommandKind.LeaseTake when command.Flags.Contains("--wait"):
                response = LeaseOk(await lease.TakeWaitAsync(request.Owner!, ct), "已取得佔用");
                break;
            case CliCommandKind.LeaseTake:
                var (takeOutcome, takeHolder) = lease.TryTake(request.Owner!);
                response = takeOutcome == CliLeaseOutcome.HeldByOther
                    ? CliLeaseReport.HeldByOther(takeHolder!)
                    : LeaseOk(takeHolder!, "已取得佔用");
                break;
            case CliCommandKind.LeaseRelease:
                var (releaseOutcome, releaseBlocking) = lease.Release(request.Owner!);
                response = releaseOutcome switch
                {
                    CliLeaseOutcome.NotHolder => new CliResponse(CliExitCode.Rejected, "rejected",
                        CliLeaseReport.RejectMessage(releaseBlocking!), [], null),
                    CliLeaseOutcome.NotHeld => new CliResponse(CliExitCode.Ok, "ok", "目前無人佔用", [], null),
                    _ => new CliResponse(CliExitCode.Ok, "ok", "已釋放佔用", [], null),
                };
                break;
            case CliCommandKind.LeaseStatus:
                var snapshot = lease.Snapshot();
                response = new CliResponse(CliExitCode.Ok, "ok", CliLeaseReport.StatusText(snapshot), [],
                    CliLeaseReport.Data(snapshot));
                break;
            case var kind when IsWriteCommand(kind) && !lease.CheckWrite(request.Owner, out var blocking):
                response = CliLeaseReport.HeldByOther(blocking!);
                break;
            default:
                return await ExecuteAndRenderAsync(command, execute);
        }
        return (response.ExitCode, CliResponseRenderer.Render(response, command.Json));
    }

    private static CliResponse LeaseOk(CliLeaseHolder holder, string message) =>
        new(CliExitCode.Ok, "ok", $"{message}，到 {CliLeaseReport.Time(holder.ExpiresAt)}", [], null);

    // ExecuteCliAsync 讀 ObservableCollection 並仰賴 UI 執行緒的忙碌檢查，必須在 Dispatcher 上跑
    private static Task<(int ExitCode, string Output)> HandleCliAsync(
        MainViewModel vm, CliLease lease, CliRequest request, CancellationToken ct) =>
        RouteCliAsync(request, ct, lease,
            async c => await await Current.Dispatcher.InvokeAsync(() => vm.ExecuteCliAsync(c)));

    // 執行拋例外時也走同一條渲染路徑，--json 呼叫端才拿得到合法 JSON 與 exit code 1
    internal static async Task<(int ExitCode, string Output)> ExecuteAndRenderAsync(
        CliCommand command, Func<CliCommand, Task<CliResponse>> execute)
    {
        CliResponse response;
        try
        {
            response = await execute(command);
        }
        catch (Exception ex)
        {
            response = new CliResponse(CliExitCode.Failed, "failed", ex.Message, [], null);
        }
        return (response.ExitCode, CliResponseRenderer.Render(response, command.Json));
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<UpdateService>();
        services.AddSingleton<DockerCliService>();
        services.AddSingleton<IDockerCliService>(sp => sp.GetRequiredService<DockerCliService>());
        services.AddSingleton<IGitService, GitService>();
        services.AddSingleton<ScanCacheService>();
        services.AddSingleton<ComposeFileScanner>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ContainerMonitorService>();
        services.AddSingleton<HostBuildService>();
        services.AddSingleton<FastDevReloadService>();
        services.AddSingleton<NodeProcessService>();
        services.AddSingleton<FrontendProcessManager>();
        services.AddSingleton(new CliLease(TimeProvider.System));
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        services.AddSingleton(sp =>
        {
            var vm = sp.GetRequiredService<MainViewModel>();
            var lease = sp.GetRequiredService<CliLease>();
            return new CliServer(CliPipe.DefaultName, (req, ct) => HandleCliAsync(vm, lease, req, ct),
                message => vm.AppendLog(message));
        });
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }
}
