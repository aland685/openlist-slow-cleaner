namespace OpenList.Core.Models;

public sealed class RuntimeState
{
    public bool Paused { get; set; }
    public string? PauseReason { get; set; }
    public DateTimeOffset? CooldownUntil { get; set; }
    public string? CooldownReason { get; set; }
    public bool HardRisk { get; set; }
    public DateTimeOffset? LastScanAt { get; set; }
    public int DeletedToday { get; set; }
    public string DayKey { get; set; } = "";
    public int DeletedThisHour { get; set; }
    public string HourKey { get; set; } = "";
    public int RequestsThisHour { get; set; }
    public string RequestHourKey { get; set; } = "";
    public int ConsecutiveRiskHits { get; set; }
    public long TotalDeleted { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}
