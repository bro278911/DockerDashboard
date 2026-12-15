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

    private static async Task<(int ExitCode, string Output)> HandleCliAsync(MainViewModel vm, string[] args)
    {
        var parsed = CliCommandParser.Parse(args);
        if (parsed.Command is not { } command)
        {
            var usage = new CliResponse(CliExitCode.Usage, "usage", parsed.UsageError!, [], null);
            return (usage.ExitCode, CliResponseRenderer.Render(usage, args.Contains("--json")));
        }

        // ExecuteCliAsync 讀 ObservableCollection 並仰賴 UI 執行緒的忙碌檢查，必須在 Dispatcher 上跑
        return await ExecuteAndRenderAsync(command,
            async c => await await Current.Dispatcher.InvokeAsync(() => vm.ExecuteCliAsync(c)));
    }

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
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
        services.AddSingleton(sp =>
        {
            var vm = sp.GetRequiredService<MainViewModel>();
            return new CliServer(CliPipe.DefaultName, (req, ct) => HandleCliAsync(vm, req.Args),
                message => vm.AppendLog(message));
        });
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        _serviceProvider?.Dispose();
        base.OnExit(e);
    }
}
