using System.Text.Json;
using DockerDashboard.Cli;

namespace DockerDashboard.Tests;

public class CliResponseRendererTests
{
    private static CliResponse 拒絕範例() => new(
        CliExitCode.Rejected, "rejected",
        "同組已有「Strato-A」（Strato-A / feat/x）執行中。",
        [
            new CliSuggestion("dd frontend stop Strato-A", "先停掉，再重下原指令"),
            new CliSuggestion("dd frontend start Strato-B --replace", "停掉 Strato-A 並啟動 Strato-B"),
        ],
        null);

    [Fact]
    public void 文字輸出含前綴與建議指令()
    {
        var text = CliResponseRenderer.Render(拒絕範例(), json: false);

        Assert.StartsWith("拒絕：同組已有", text);
        Assert.Contains("建議：", text);
        Assert.Contains("dd frontend start Strato-B --replace", text);
        Assert.Contains("# 停掉 Strato-A 並啟動 Strato-B", text);
    }

    [Fact]
    public void 建議沒有指令時只印說明()
    {
        var response = new CliResponse(CliExitCode.Rejected, "rejected", "Docker 無法連線。",
            [new CliSuggestion(null, "請在畫面上處理")], null);

        var lines = CliResponseRenderer.Render(response, json: false).Split('\n');

        Assert.Equal("  請在畫面上處理", lines[^1]);
    }

    [Fact]
    public void 沒有建議時不印建議標題()
    {
        var response = new CliResponse(CliExitCode.Ok, "ok", "已啟動。", [], null);

        var text = CliResponseRenderer.Render(response, json: false);

        Assert.Equal("完成：已啟動。", text);
    }

    [Theory]
    [InlineData("ok", "完成：")]
    [InlineData("failed", "失敗：")]
    [InlineData("cancelled", "已取消：")]
    [InlineData("rejected", "拒絕：")]
    [InlineData("usage", "用法錯誤：")]
    public void 各狀態對應中文前綴(string status, string prefix)
    {
        var response = new CliResponse(0, status, "訊息", [], null);

        Assert.StartsWith(prefix + "訊息", CliResponseRenderer.Render(response, json: false));
    }

    [Fact]
    public void 多筆逐項結果逐行列出()
    {
        IReadOnlyList<CliItemResult> items =
        [
            new CliItemResult("Meso", "ok", "已啟動"),
            new CliItemResult("Strato", "failed", "build 失敗"),
        ];
        var response = new CliResponse(CliExitCode.Failed, "failed", "1 項失敗。", [], items);

        var lines = CliResponseRenderer.Render(response, json: false).Split('\n');

        Assert.Equal("失敗：1 項失敗。", lines[0]);
        Assert.Equal("  Meso  ok  已啟動", lines[1]);
        Assert.Equal("  Strato  failed  build 失敗", lines[2]);
    }

    [Fact]
    public void 只有一筆逐項結果時文字輸出不列出()
    {
        IReadOnlyList<CliItemResult> items = [new CliItemResult("Meso", "ok", "已啟動")];
        var response = new CliResponse(CliExitCode.Ok, "ok", "完成。", [], items);

        Assert.Equal("完成：完成。", CliResponseRenderer.Render(response, json: false));
    }

    [Fact]
    public void Json輸出為設計稿形狀且中文不跳脫()
    {
        var raw = CliResponseRenderer.Render(拒絕範例(), json: true);

        Assert.Contains("同組", raw);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("exitCode").GetInt32());
        Assert.Equal("rejected", root.GetProperty("status").GetString());
        Assert.Equal("dd frontend start Strato-B --replace",
            root.GetProperty("suggestions")[1].GetProperty("command").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);
    }

    [Fact]
    public void Json輸出的逐項結果使用camelCase屬性()
    {
        IReadOnlyList<CliItemResult> items = [new CliItemResult("Meso", "ok", "已啟動")];
        var response = new CliResponse(CliExitCode.Ok, "ok", "完成。", [], items);

        using var doc = JsonDocument.Parse(CliResponseRenderer.Render(response, json: true));
        var item = doc.RootElement.GetProperty("data")[0];

        Assert.Equal("Meso", item.GetProperty("target").GetString());
        Assert.Equal("ok", item.GetProperty("status").GetString());
    }
}
