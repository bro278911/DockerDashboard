namespace DockerDashboard.Cli;

public static class CliCommandParser
{
    public const string HelpText = """
        用法：dd <指令> [引數] [旗標]

        指令：
          dd status                                 顯示專案、服務、前端與進行中的操作
          dd up   <專案> | --all                    啟動專案（或全部）
          dd down <專案> | --all                    停止專案（或全部）
          dd service start|stop|restart|rebuild|apply <服務>
                                                    操作單一服務（服務寫法：<專案>/<服務>）
          dd pull <專案>                            Pull 後端專案
          dd branch <專案> <分支>                   切換後端專案分支
          dd env <專案> <環境>                      切換專案環境（Development／Stage）
          dd frontend start <前端>                  啟動前端 dev server
          dd frontend stop  <前端>                  停止前端 dev server
          dd frontend pull  <前端>                  Pull 前端專案
          dd frontend branch <前端> <分支>          切換前端專案分支
          dd import <路徑>                          匯入後端專案資料夾
          dd remove <專案>                          移除已匯入的後端專案
          dd frontend import <路徑> --internal|--external
                                                    匯入前端專案（須指定組別）
          dd frontend remove <前端>                 移除已匯入的前端專案
          dd lease take [--wait]                    佔用環境（--wait：被佔用時排隊等候）
          dd lease release                          釋放佔用
          dd lease status                           顯示目前佔用者與排隊情形
          dd cancel                                 取消 GUI 進行中的後端操作
          dd help                                   顯示本說明

        旗標：
          --json              以 JSON 輸出（所有指令）
          --all               對全部專案執行（up、down）
          --stop-conflicts    自動停止佔用 Port 的服務（up、service start／restart／rebuild／apply、env）
          --exit-fastdev      允許離開 Fast Dev（down、service rebuild）
          --allow-dirty       允許有未提交變更時切換分支（branch、frontend branch）
          --restart           切換環境後立即重啟（env）
          --replace           停掉同組已在跑的前端再啟動（frontend start）
          --allow-running     允許 dev server 執行中時操作（frontend pull、frontend branch）
          --wait              被佔用時排隊等候（lease take）
          --internal          前端歸入內部組（frontend import）
          --external          前端歸入外部組（frontend import）

        環境變數：
          DD_OWNER            佔用身分（lease 與寫入指令用）

        exit code：
          0   成功
          1   已執行但失敗，或被取消
          2   因衝突被拒絕（輸出含原因與建議指令）
          3   連不上 Docker Dashboard（未開啟）
          64  用法錯誤
        """;

    private static readonly IReadOnlySet<string> NoFlags = new HashSet<string>();

    private static readonly Dictionary<CliCommandKind, string[]> AllowedFlags = new()
    {
        [CliCommandKind.Up] = ["--all", "--stop-conflicts"],
        [CliCommandKind.Down] = ["--all", "--exit-fastdev"],
        [CliCommandKind.ServiceStart] = ["--stop-conflicts"],
        [CliCommandKind.ServiceRestart] = ["--stop-conflicts"],
        [CliCommandKind.ServiceApply] = ["--stop-conflicts"],
        [CliCommandKind.ServiceRebuild] = ["--stop-conflicts", "--exit-fastdev"],
        [CliCommandKind.Branch] = ["--allow-dirty"],
        [CliCommandKind.Env] = ["--restart", "--stop-conflicts"],
        [CliCommandKind.FrontendStart] = ["--replace"],
        [CliCommandKind.FrontendPull] = ["--allow-running"],
        [CliCommandKind.FrontendBranch] = ["--allow-dirty", "--allow-running"],
        [CliCommandKind.LeaseTake] = ["--wait"],
        [CliCommandKind.FrontendImport] = ["--internal", "--external"],
    };

    private static readonly Dictionary<string, CliCommandKind> ServiceVerbs = new()
    {
        ["start"] = CliCommandKind.ServiceStart,
        ["stop"] = CliCommandKind.ServiceStop,
        ["restart"] = CliCommandKind.ServiceRestart,
        ["rebuild"] = CliCommandKind.ServiceRebuild,
        ["apply"] = CliCommandKind.ServiceApply,
    };

    private static readonly Dictionary<string, CliCommandKind> FrontendVerbs = new()
    {
        ["start"] = CliCommandKind.FrontendStart,
        ["stop"] = CliCommandKind.FrontendStop,
        ["pull"] = CliCommandKind.FrontendPull,
        ["branch"] = CliCommandKind.FrontendBranch,
        ["import"] = CliCommandKind.FrontendImport,
        ["remove"] = CliCommandKind.FrontendRemove,
    };

    private static readonly Dictionary<string, CliCommandKind> LeaseVerbs = new()
    {
        ["take"] = CliCommandKind.LeaseTake,
        ["release"] = CliCommandKind.LeaseRelease,
        ["status"] = CliCommandKind.LeaseStatus,
    };

    public static CliParseResult Parse(string[] args)
    {
        var flags = args.Where(a => a.StartsWith("--", StringComparison.Ordinal)).ToList();
        var words = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();

        if (words.Count == 0)
        {
            // 無引數等同 help；只有旗標沒有指令則視為用法錯誤
            return args.Length == 0
                ? Ok(new CliCommand(CliCommandKind.Help, null, null, false, false, NoFlags, args))
                : Usage("缺少指令。執行 dd help 查看用法。");
        }

        // 解析指令種類與其後的位置引數
        CliCommandKind kind;
        int skip;
        switch (words[0])
        {
            case "status": kind = CliCommandKind.Status; skip = 1; break;
            case "up": kind = CliCommandKind.Up; skip = 1; break;
            case "down": kind = CliCommandKind.Down; skip = 1; break;
            case "pull": kind = CliCommandKind.Pull; skip = 1; break;
            case "branch": kind = CliCommandKind.Branch; skip = 1; break;
            case "env": kind = CliCommandKind.Env; skip = 1; break;
            case "import": kind = CliCommandKind.Import; skip = 1; break;
            case "remove": kind = CliCommandKind.Remove; skip = 1; break;
            case "lease":
                if (words.Count < 2 || !LeaseVerbs.TryGetValue(words[1], out kind))
                    return Usage("lease 需接 take|release|status。");
                skip = 2;
                break;
            case "cancel": kind = CliCommandKind.Cancel; skip = 1; break;
            case "help": kind = CliCommandKind.Help; skip = 1; break;
            case "service":
                if (words.Count < 2 || !ServiceVerbs.TryGetValue(words[1], out kind))
                    return Usage("service 需接 start|stop|restart|rebuild|apply。");
                skip = 2;
                break;
            case "frontend":
                if (words.Count < 2 || !FrontendVerbs.TryGetValue(words[1], out kind))
                    return Usage("frontend 需接 start|stop|pull|branch|import|remove。");
                skip = 2;
                break;
            default:
                return Usage($"未知指令：{words[0]}。執行 dd help 查看用法。");
        }

        // 旗標驗證：--json 全部指令可用，其餘依指令清單
        var allowed = AllowedFlags.GetValueOrDefault(kind) ?? [];
        foreach (var f in flags)
        {
            if (f != "--json" && !allowed.Contains(f))
                return Usage($"此指令不接受旗標 {f}。");
        }

        var json = flags.Contains("--json");
        var all = flags.Contains("--all");
        var extraFlags = flags.Where(f => f != "--json" && f != "--all").ToHashSet();

        var positional = words.Skip(skip).ToList();
        var needTarget = kind is not (CliCommandKind.Status or CliCommandKind.Cancel or CliCommandKind.Help
            or CliCommandKind.LeaseTake or CliCommandKind.LeaseRelease or CliCommandKind.LeaseStatus);
        var needValue = kind is CliCommandKind.Branch or CliCommandKind.Env or CliCommandKind.FrontendBranch;

        string? target = null, value = null;
        int expected;
        if (kind is CliCommandKind.Up or CliCommandKind.Down)
        {
            expected = all ? 0 : 1;
            if (all && positional.Count > 0) return Usage("--all 不能再指定目標。");
            if (!all && positional.Count == 0) return Usage("需指定一個目標或 --all。");
        }
        else
        {
            expected = (needTarget ? 1 : 0) + (needValue ? 1 : 0);
            if (positional.Count < expected)
                return Usage(needValue && positional.Count >= 1
                    ? kind == CliCommandKind.Env ? "缺少環境名稱。" : "缺少分支名稱。"
                    : "缺少目標。");
        }

        if (positional.Count > expected) return Usage($"多餘的引數：{positional[expected]}。");

        if (kind == CliCommandKind.FrontendImport && extraFlags.Count != 1)
            return Usage("frontend import 須且僅能指定 --internal 或 --external 其中之一。");

        if (positional.Count > 0) target = positional[0];
        if (needValue) value = positional[1];

        return Ok(new CliCommand(kind, target, value, all, json, extraFlags, args));
    }

    private static CliParseResult Ok(CliCommand command) => new(command, null);

    private static CliParseResult Usage(string error) => new(null, error);
}
