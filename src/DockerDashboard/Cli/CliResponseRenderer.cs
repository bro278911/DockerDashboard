using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DockerDashboard.Cli;

public static class CliResponseRenderer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Render(CliResponse response, bool json) =>
        json ? RenderJson(response) : RenderText(response);

    private static string RenderJson(CliResponse r) => JsonSerializer.Serialize(new
    {
        r.ExitCode,
        r.Status,
        r.Message,
        r.Suggestions,
        r.Data,
    }, JsonOptions);

    private static string RenderText(CliResponse r)
    {
        var sb = new StringBuilder();
        sb.Append(StatusPrefix(r.Status)).Append('：').Append(r.Message);

        if (r.Data is IReadOnlyList<CliItemResult> { Count: > 1 } items)
        {
            foreach (var item in items)
                sb.Append("\n  ").Append(item.Target).Append("  ").Append(item.Status).Append("  ").Append(item.Message);
        }

        if (r.Suggestions.Count > 0)
        {
            sb.Append("\n建議：");
            foreach (var s in r.Suggestions)
            {
                sb.Append("\n  ");
                if (s.Command is null) sb.Append(s.Note);
                else sb.Append(s.Command).Append("        # ").Append(s.Note);
            }
        }

        return sb.ToString();
    }

    private static string StatusPrefix(string status) => status switch
    {
        "ok" => "完成",
        "failed" => "失敗",
        "cancelled" => "已取消",
        "rejected" => "拒絕",
        "usage" => "用法錯誤",
        _ => status,
    };
}
