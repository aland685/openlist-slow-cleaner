using OpenList.Core.Api;
using OpenList.Core.Models;

namespace OpenList.Core.Safety;

public sealed class Governor
{
    private readonly object _sync = new();
    private readonly string _statePath;
    private readonly AppConfig _config;
    private readonly AppLogger _log;
    private readonly RuntimeState _state;
    private int _deletedThisRun;

    public Governor(string statePath, AppConfig config, AppLogger log)
    {
        _statePath = statePath;
        _config = config;
        _log = log;
        _state = JsonFile.Load<RuntimeState>(statePath) ?? new RuntimeState();
        RefreshKeysUnlocked(DateTimeOffset.Now);
        SaveUnlocked();
    }

    public bool IsPaused
    {
        get { lock (_sync) return _state.Paused; }
    }

    public string? PauseReason
    {
        get { lock (_sync) return _state.PauseReason; }
    }

    public DateTimeOffset? CooldownUntil
    {
        get { lock (_sync) return _state.CooldownUntil; }
    }

    public string? CooldownReason
    {
        get { lock (_sync) return _state.CooldownReason; }
    }

    public bool HardRisk
    {
        get { lock (_sync) { RefreshKeysUnlocked(DateTimeOffset.Now); return _state.HardRisk; } }
    }

    public int DeletedToday
    {
        get { lock (_sync) { RefreshKeysUnlocked(DateTimeOffset.Now); return _state.DeletedToday; } }
    }

    public int DeletedThisHour
    {
        get { lock (_sync) { RefreshKeysUnlocked(DateTimeOffset.Now); return _state.DeletedThisHour; } }
    }

    public int DeletedThisRun
    {
        get { lock (_sync) return _deletedThisRun; }
    }

    public long TotalDeleted
    {
        get { lock (_sync) return _state.TotalDeleted; }
    }

    public DateTimeOffset? LastScanAt
    {
        get { lock (_sync) return _state.LastScanAt; }
    }

    public void SetLastScan(DateTimeOffset value)
    {
        lock (_sync)
        {
            _state.LastScanAt = value;
            SaveUnlocked();
        }
    }

    public TimeSpan? CooldownRemaining(DateTimeOffset now)
    {
        lock (_sync)
        {
            if (_state.CooldownUntil == null) return null;
            var remaining = _state.CooldownUntil.Value - now;
            return remaining > TimeSpan.Zero ? remaining : null;
        }
    }

    public bool IsWithinActiveHours(DateTimeOffset now)
    {
        return IsWithinActiveHours(_config.Delete.ActiveHours, now.LocalDateTime);
    }

    public static bool IsWithinActiveHours(IReadOnlyList<string> ranges, DateTime localNow)
    {
        if (ranges == null || ranges.Count == 0) return true;
        var t = localNow.TimeOfDay;
        foreach (var raw in ranges)
        {
            var range = (raw ?? "").Trim();
            var parts = range.Split('-', StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;
            if (!TimeSpan.TryParse(parts[0], out var start)) continue;
            if (!TimeSpan.TryParse(parts[1], out var end)) continue;

            if (start <= end)
            {
                if (t >= start && t < end) return true;
            }
            else
            {
                // 跨午夜，如 22:00-03:00
                if (t >= start || t < end) return true;
            }
        }
        return false;
    }

    /// <summary>当前还能删除多少项（综合本次/小时/日/请求上限）。</summary>
    public int AvailableSlots(DateTimeOffset now)
    {
        lock (_sync)
        {
            RefreshKeysUnlocked(now);
            if (_state.Paused || !IsWithinActiveHours(now)) return 0;
            if (_state.CooldownUntil != null && _state.CooldownUntil > now) return 0;

            var run = Math.Max(0, _config.Delete.MaxItemsPerRun - _deletedThisRun);
            var hour = Math.Max(0, _config.Delete.MaxItemsPerHour - _state.DeletedThisHour);
            var day = Math.Max(0, _config.Delete.MaxItemsPerDay - _state.DeletedToday);
            var requests = Math.Max(0, _config.Delete.MaxRequestsPerHour - _state.RequestsThisHour);
            return Math.Min(Math.Min(run, hour), Math.Min(day, requests));
        }
    }

    public bool CanStartDelete(DateTimeOffset now, int itemCount, out string reason)
    {
        lock (_sync)
        {
            RefreshKeysUnlocked(now);
            reason = "";

            if (_state.Paused)
            {
                reason = "已手动暂停" + (string.IsNullOrWhiteSpace(_state.PauseReason) ? "" : $"：{_state.PauseReason}");
                return false;
            }

            if (_state.CooldownUntil != null && _state.CooldownUntil > now)
            {
                reason = $"冷却中，剩余 {(int)(_state.CooldownUntil.Value - now).TotalMinutes} 分钟" +
                         (string.IsNullOrWhiteSpace(_state.CooldownReason) ? "" : $"（{_state.CooldownReason}）");
                return false;
            }

            if (!IsWithinActiveHours(now))
            {
                reason = "不在执行时段 " + string.Join(", ", _config.Delete.ActiveHours);
                return false;
            }

            if (_deletedThisRun + itemCount > _config.Delete.MaxItemsPerRun)
            {
                reason = $"达到本次运行上限 {_config.Delete.MaxItemsPerRun}";
                return false;
            }

            if (_state.DeletedThisHour + itemCount > _config.Delete.MaxItemsPerHour)
            {
                reason = $"达到每小时上限 {_config.Delete.MaxItemsPerHour}";
                return false;
            }

            if (_state.DeletedToday + itemCount > _config.Delete.MaxItemsPerDay)
            {
                reason = $"达到每日上限 {_config.Delete.MaxItemsPerDay}";
                return false;
            }

            if (_state.RequestsThisHour + 1 > _config.Delete.MaxRequestsPerHour)
            {
                reason = $"达到每小时请求上限 {_config.Delete.MaxRequestsPerHour}";
                return false;
            }

            return true;
        }
    }

    public void RecordRequest(DateTimeOffset now)
    {
        lock (_sync)
        {
            RefreshKeysUnlocked(now);
            _state.RequestsThisHour++;
            SaveUnlocked();
        }
    }

    public void RecordDeletion(int count, DateTimeOffset now)
    {
        lock (_sync)
        {
            RefreshKeysUnlocked(now);
            _state.DeletedToday += count;
            _state.DeletedThisHour += count;
            _state.TotalDeleted += count;
            _deletedThisRun += count;
            _state.ConsecutiveRiskHits = 0;
            SaveUnlocked();
        }
    }

    public void TriggerCooldown(RiskControlException risk, DateTimeOffset now)
    {
        TimeSpan duration;
        lock (_sync)
        {
            _state.ConsecutiveRiskHits++;
            duration = risk.Level == RiskLevel.Soft
                ? TimeSpan.FromMinutes(Math.Min(30, 5 + _state.ConsecutiveRiskHits * 5))
                : risk.SuggestedCooldown;

            _state.CooldownUntil = now + duration;
            _state.CooldownReason = $"{risk.Level}: {risk.Message}";
            _state.HardRisk = risk.Level == RiskLevel.Hard;
            SaveUnlocked();
        }

        _log.Warn($"进入冷却 {duration.TotalMinutes:0} 分钟（{risk.Level}）：{risk.Message}");
    }

    public void TriggerCooldown(string reason, TimeSpan duration, bool hard, DateTimeOffset now)
    {
        lock (_sync)
        {
            _state.CooldownUntil = now + duration;
            _state.CooldownReason = reason;
            _state.HardRisk = hard;
            SaveUnlocked();
        }
        _log.Warn($"进入冷却 {duration.TotalMinutes:0} 分钟：{reason}");
    }

    public void ClearCooldown()
    {
        lock (_sync)
        {
            _state.CooldownUntil = null;
            _state.CooldownReason = null;
            _state.HardRisk = false;
            _state.ConsecutiveRiskHits = 0;
            SaveUnlocked();
        }
        _log.Info("冷却已手动清除");
    }

    public void Pause(string reason)
    {
        lock (_sync)
        {
            _state.Paused = true;
            _state.PauseReason = reason;
            SaveUnlocked();
        }
        _log.Info("已暂停: " + reason);
    }

    public void Resume()
    {
        lock (_sync)
        {
            _state.Paused = false;
            _state.PauseReason = null;
            SaveUnlocked();
        }
        _log.Info("已继续运行");
    }

    public void ResetDailyCounters()
    {
        lock (_sync)
        {
            _state.DeletedToday = 0;
            _state.DayKey = DateTimeOffset.Now.ToString("yyyy-MM-dd");
            _state.DeletedThisHour = 0;
            _state.HourKey = DateTimeOffset.Now.ToString("yyyy-MM-dd HH");
            SaveUnlocked();
        }
    }

    private void RefreshKeysUnlocked(DateTimeOffset now)
    {
        var local = now.LocalDateTime;
        var dayKey = local.ToString("yyyy-MM-dd");
        var hourKey = local.ToString("yyyy-MM-dd HH");

        if (_state.DayKey != dayKey)
        {
            _state.DayKey = dayKey;
            _state.DeletedToday = 0;
        }
        if (_state.HourKey != hourKey)
        {
            _state.HourKey = hourKey;
            _state.DeletedThisHour = 0;
            _state.RequestsThisHour = 0;
        }
        if (_state.RequestHourKey != hourKey)
        {
            _state.RequestHourKey = hourKey;
            _state.RequestsThisHour = 0;
        }

        // 冷却结束后保留原因文本，便于面板显示“上次冷却”。
        if (_state.CooldownUntil != null && _state.CooldownUntil <= now)
            _state.HardRisk = false;
    }

    private void SaveUnlocked()
    {
        _state.UpdatedAt = DateTimeOffset.Now;
        JsonFile.Save(_statePath, _state);
    }
}
