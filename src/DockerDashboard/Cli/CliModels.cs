namespace DockerDashboard.Cli;

public static class CliExitCode
{
    public const int Ok = 0, Failed = 1, Rejected = 2, NotRunning = 3, Usage = 64;
}

public enum CliCommandKind
{
    Status, Up, Down, ServiceStart, ServiceStop, ServiceRestart, ServiceRebuild, ServiceApply,
    Pull, Branch, Env, FrontendStart, FrontendStop, FrontendPull, FrontendBranch, Cancel, Help,
    LeaseTake, LeaseRelease, LeaseStatus, Import, FrontendImport, Remove, FrontendRemove
}

public sealed record CliCommand(
    CliCommandKind Kind, string? Target, string? Value,   // Value = 分支或環境名稱
    bool All, bool Json, IReadOnlySet<string> Flags, IReadOnlyList<string> RawArgs);

public sealed record CliParseResult(CliCommand? Command, string? UsageError);

public enum CliConflict
{
    Busy, DialogOpen, FrontendGroupOccupied, PortConflict, BatchOverridesFastDev,
    RebuildLeavesFastDev, Production, DirtyOnSwitch, FrontendRunning, DirtyOnPull, DockerUnavailable,
    FrontendBusy, Other
}

public sealed record CliSuggestion(string? Command, string Note);

/// <summary>Status：ok|failed|cancelled|rejected</summary>
public sealed record CliItemResult(string Target, string Status, string Message);

/// <summary>Status：ok|failed|cancelled|rejected|usage</summary>
public sealed record CliResponse(int ExitCode, string Status, string Message,
    IReadOnlyList<CliSuggestion> Suggestions, object? Data);
