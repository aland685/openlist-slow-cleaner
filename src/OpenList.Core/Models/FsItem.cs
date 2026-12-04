namespace OpenList.Core.Models;

public sealed class FsItem
{
    public string Path { get; set; } = "";
    public string Parent { get; set; } = "";
    public string Name { get; set; } = "";
    public string RootPath { get; set; } = "";
    public bool IsDir { get; set; }
    public long Size { get; set; }
    public DateTimeOffset? Modified { get; set; }

    /// <summary>该目录是否已经成功列出过。false 表示深度超限或读取失败，不能当作空目录处理。</summary>
    public bool Scanned { get; set; }

    /// <summary>因扫描深度限制而没有继续列出；这是预期行为，不算读取失败。</summary>
    public bool Truncated { get; set; }

    /// <summary>快照时该文件是否命中广告规则。</summary>
    public bool IsAd { get; set; }

    public List<FsItem> ToList() => new() { this };
}

public sealed class SnapshotFile
{
    public int Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public int Depth { get; set; }
    public List<string> Roots { get; set; } = new();
    public List<FsItem> Items { get; set; } = new();
}
