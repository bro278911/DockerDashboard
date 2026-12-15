namespace DockerDashboard.Cli;

/// <summary>佔用狀態的文字與 JSON 呈現，lease 指令、寫入拒絕與 status 共用。</summary>
public static class CliLeaseReport
{
    public static string Time(DateTimeOffset value) => value.ToLocalTime().ToString("HH:mm");

    public static string RejectMessage(CliLeaseHolder holder) =>
        $"佔用中：{holder.Owner}（取得 {Time(holder.AcquiredAt)}，到期 {Time(holder.ExpiresAt)}）";

    public static CliResponse HeldByOther(CliLeaseHolder holder) =>
        new(CliExitCode.Rejected, "rejected", RejectMessage(holder),
            [new CliSuggestion("dd lease take --wait", "排隊等待輪到你（須先設定環境變數 DD_OWNER）")], null);

    public static string StatusLine(CliLeaseSnapshot snapshot) =>
        snapshot.Holder is { } holder
            ? $"佔用：{holder.Owner}（取得 {Time(holder.AcquiredAt)}，到期 {Time(holder.ExpiresAt)}）"
            : "佔用：無";

    public static string QueueLine(CliLeaseSnapshot snapshot) =>
        $"排隊：{string.Join(", ", snapshot.Queue.Select(q => $"{q.Owner}（{Time(q.QueuedAt)} 起）"))}";

    public static string StatusText(CliLeaseSnapshot snapshot) =>
        snapshot.Queue.Count == 0 ? StatusLine(snapshot) : StatusLine(snapshot) + "\n" + QueueLine(snapshot);

    public static object Data(CliLeaseSnapshot snapshot) => new
    {
        holder = snapshot.Holder?.Owner,
        acquiredAt = snapshot.Holder?.AcquiredAt,
        expiresAt = snapshot.Holder?.ExpiresAt,
        queue = snapshot.Queue.Select(q => new { owner = q.Owner, queuedAt = q.QueuedAt }).ToList(),
    };
}
