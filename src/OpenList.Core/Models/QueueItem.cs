namespace OpenList.Core.Models;

public static class QueueStatus
{
    public const string Pending = "pending";
    public const string PendingReview = "pending_review";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

public sealed class QueueItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Path { get; set; } = "";
    public string Parent { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDir { get; set; }
    public long Size { get; set; }
    public string FileType { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Status { get; set; } = QueueStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset? NextAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? DeletedAt { get; set; }
    public string? LastError { get; set; }

    public QueueItem Clone() => (QueueItem)MemberwiseClone();
}

public sealed class QueueFile
{
    public int Version { get; set; } = 1;
    public List<QueueItem> Items { get; set; } = new();
}

public sealed class QueueCounts
{
    public int Pending { get; set; }
    public int PendingReview { get; set; }
    public int Done { get; set; }
    public int Failed { get; set; }
    public int Skipped { get; set; }
    public int Total => Pending + PendingReview + Done + Failed + Skipped;
}
