namespace DockerDashboard.Models;

/// <summary>一次 git 查詢取得的目前分支與是否有未提交變更</summary>
public readonly record struct GitStatus(string Branch, bool IsDirty);
