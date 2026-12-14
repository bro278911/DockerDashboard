namespace DockerDashboard.Cli;

/// <summary>一次 CLI 指令執行期間的回報收集器：確認點記拒絕、各項目記結果，最後轉成回應</summary>
public sealed class CliContext(CliCommand command)
{
    private readonly object _gate = new();
    private readonly List<(string Message, string? RequiredFlag, CliSuggestion[] Fixes)> _rejects = [];
    private readonly List<CliItemResult> _reports = [];
    private readonly List<CliSuggestion> _suggestions = [];
    private string? _usage;
    private (string Message, object Data)? _success;

    public CliCommand Command { get; } = command;

    public bool HasFlag(string flag) => Command.Flags.Contains(flag);

    public void Reject(CliConflict conflict, string message, string? requiredFlag, params CliSuggestion[] fixes)
    {
        lock (_gate) _rejects.Add((message, requiredFlag, fixes));
    }

    /// <summary>status：ok|failed|cancelled</summary>
    public void Report(string target, string status, string message)
    {
        lock (_gate) _reports.Add(new CliItemResult(target, status, message));
    }

    /// <summary>查詢類指令：直接以此訊息與資料成功回應</summary>
    public void Succeed(string message, object data)
    {
        lock (_gate) _success = (message, data);
    }

    public void Usage(string message)
    {
        lock (_gate) _usage = message;
    }

    public void Suggest(CliSuggestion suggestion)
    {
        lock (_gate) _suggestions.Add(suggestion);
    }

    public CliResponse ToResponse(string fallbackMessage)
    {
        lock (_gate)
        {
            if (_usage != null)
                return new CliResponse(CliExitCode.Usage, "usage", _usage, [.. _suggestions], null);

            if (_success is { } success)
                return new CliResponse(CliExitCode.Ok, "ok", success.Message, [.. _suggestions], success.Data);

            if (_rejects.Count > 0)
            {
                List<CliSuggestion> suggestions = [.. _rejects.SelectMany(r => r.Fixes), .. _suggestions];
                var missingFlags = _rejects
                    .Select(r => r.RequiredFlag)
                    .OfType<string>()
                    .Where(f => !Command.RawArgs.Contains(f))
                    .Distinct()
                    .ToList();
                if (_rejects.Any(r => r.RequiredFlag != null))
                {
                    var rerun = "dd " + string.Join(' ', Command.RawArgs.Concat(missingFlags));
                    suggestions.Add(new CliSuggestion(rerun, "帶旗標重下同一指令"));
                }
                return new CliResponse(CliExitCode.Rejected, "rejected",
                    string.Join('\n', _rejects.Select(r => r.Message)), suggestions,
                    _reports.Count > 0 ? _reports.ToList() : null);
            }

            if (_reports.Count == 0)
                return new CliResponse(CliExitCode.Failed, "failed", fallbackMessage, [.. _suggestions], null);

            var notOk = _reports.Where(r => r.Status != "ok").ToList();
            if (notOk.Count == 0)
                return new CliResponse(CliExitCode.Ok, "ok",
                    string.Join('\n', _reports.Select(r => r.Message)), [.. _suggestions], _reports.ToList());

            var status = notOk.All(r => r.Status == "cancelled") ? "cancelled" : "failed";
            return new CliResponse(CliExitCode.Failed, status,
                string.Join('\n', notOk.Select(r => r.Message)), [.. _suggestions], _reports.ToList());
        }
    }
}

/// <summary>指令來源標記：存在 AsyncLocal，只有 CLI 呼叫鏈看得到；GUI 來源為 null</summary>
public static class CliScope
{
    private static readonly AsyncLocal<CliContext?> Slot = new();

    public static CliContext? Current => Slot.Value;

    public static IDisposable Enter(CliContext context) => Swap(context);

    /// <summary>讓後續工作以 GUI 來源執行</summary>
    public static IDisposable Suppress() => Swap(null);

    private static Restorer Swap(CliContext? value)
    {
        var previous = Slot.Value;
        Slot.Value = value;
        return new Restorer(previous);
    }

    private sealed class Restorer(CliContext? previous) : IDisposable
    {
        public void Dispose() => Slot.Value = previous;
    }
}
