using DockerDashboard.Models;

namespace DockerDashboard.Cli;

/// <summary>Error 已含候選清單，可直接當用法錯誤訊息</summary>
public sealed record CliResolveResult<T>(T? Value, string? Error);

/// <summary>CLI 目標名稱解析：全部不分大小寫；找不到或不唯一時回錯誤並列出候選的完整寫法</summary>
public static class CliTargetResolver
{
    private static readonly StringComparison Cmp = StringComparison.OrdinalIgnoreCase;

    public static CliResolveResult<DockerProject> Project(IEnumerable<DockerProject> projects, string name)
    {
        var all = projects.ToList();
        var hits = all.Where(p => p.Name.Equals(name, Cmp)).ToList();
        return hits.Count switch
        {
            1 => new(hits[0], null),
            0 => new(null, $"找不到專案：{name}。可用專案：{string.Join(", ", all.Select(p => p.Name))}"),
            _ => new(null, $"專案名稱不唯一：{name}。候選資料夾：\n" +
                           string.Join('\n', hits.Select(p => "  " + p.FolderPath))),
        };
    }

    /// <summary>接受 &lt;專案&gt;/&lt;服務&gt;，或全域唯一的 &lt;服務&gt;</summary>
    public static CliResolveResult<(DockerProject Project, DockerService Service)> Service(
        IEnumerable<DockerProject> projects, string name)
    {
        var all = projects.ToList();
        var scope = all;
        var serviceName = name;

        var slash = name.IndexOf('/');
        if (slash >= 0)
        {
            var project = Project(all, name[..slash]);
            if (project.Error != null) return new(default, project.Error);
            scope = [project.Value!];
            serviceName = name[(slash + 1)..];
        }

        var hits = scope
            .SelectMany(p => p.ComposeFiles.SelectMany(c => c.Services).Select(s => (Project: p, Service: s)))
            .Where(x => x.Service.Name.Equals(serviceName, Cmp))
            .ToList();
        if (hits.Count == 1) return new(hits[0], null);

        if (hits.Count > 1)
        {
            // 同專案內重名時各行寫法相同、指名語法無法區分：附上 compose 目錄並提示改用 GUI
            var duplicated = hits
                .GroupBy(x => $"{x.Project.Name}/{x.Service.Name}", StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lines = hits.Select(x =>
            {
                var full = $"{x.Project.Name}/{x.Service.Name}";
                return duplicated.Contains(full) ? $"  {full}（{x.Service.WorkingDirectory}）" : $"  {full}";
            });
            var message = $"服務名稱不唯一：{name}。候選：\n" + string.Join('\n', lines);
            if (duplicated.Count > 0) message += "\n同一專案內有同名服務，CLI 無法區分，請在 GUI 操作。";
            return new(default, message);
        }

        var available = all.SelectMany(p => p.ComposeFiles.SelectMany(c => c.Services).Select(s => $"{p.Name}/{s.Name}"));
        return new(default, $"找不到服務：{name}。可用服務：{string.Join(", ", available)}");
    }

    /// <summary>依序比對 Name、FolderName、Name@FolderName，各步驟唯一命中才接受</summary>
    public static CliResolveResult<FrontendProject> Frontend(IEnumerable<FrontendProject> frontends, string name)
    {
        var all = frontends.ToList();
        List<FrontendProject>? ambiguous = null;

        foreach (var hits in new[]
        {
            all.Where(f => f.Name.Equals(name, Cmp)).ToList(),
            all.Where(f => f.FolderName.Equals(name, Cmp)).ToList(),
            all.Where(f => FullName(f).Equals(name, Cmp)).ToList(),
        })
        {
            if (hits.Count == 1) return new(hits[0], null);
            if (hits.Count > 1) ambiguous ??= hits;
        }

        if (ambiguous != null)
            return new(null, $"前端名稱不唯一：{name}。候選：\n" +
                             string.Join('\n', ambiguous.Select(f => "  " + FullName(f))));

        return new(null, $"找不到前端專案：{name}。可用前端：{string.Join(", ", all.Select(FullName))}");
    }

    private static string FullName(FrontendProject f) => $"{f.Name}@{f.FolderName}";
}
