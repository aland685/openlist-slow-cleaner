using OpenList.Core.Api;
using OpenList.Core.Delete;
using OpenList.Core.Index;
using OpenList.Core.Models;
using OpenList.Core.Safety;
using OpenList.Core.Services;

namespace OpenList.Core;

public sealed class CleanerEngine
{
    private readonly AppConfig _config;
    private readonly Scanner _scanner;
    private readonly Reviewer _reviewer;
    private readonly BatchDeleter _deleter;
    private readonly Renamer _renamer;
    private readonly DeleteQueue _queue;
    private readonly Governor _governor;
    private readonly IndexStore _index;
    private readonly StatusService _status;
    private readonly AppLogger _log;
    private DateTimeOffset _lastFirstRunNotice = DateTimeOffset.MinValue;
    private DateTimeOffset _lastLimitNotice = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRenameAt = DateTimeOffset.MinValue;

    public CleanerEngine(AppConfig config, Scanner scanner, Reviewer reviewer, BatchDeleter deleter,
        Renamer renamer, DeleteQueue queue, Governor governor, IndexStore index, StatusService status, AppLogger log)
    {
        _config = config;
        _scanner = scanner;
        _reviewer = reviewer;
        _deleter = deleter;
        _renamer = renamer;
        _queue = queue;
        _governor = governor;
        _index = index;
        _status = status;
        _log = log;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _log.Info("常驻循环已启动。首次运行只建立快照，不会立即删除。");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.Now;

                // 冷却优先于一切请求：扫描、复核、删除都不应在冷却期间发起。
                var cooldownNow = _governor.CooldownRemaining(now);
                if (cooldownNow != null)
                {
                    if (_status.ConsumeScanRequest())
                        _log.Warn("冷却期间忽略手动扫描请求");
                    _status.SetPhase("COOLDOWN");
                    _status.SetNextWake(now + Min(cooldownNow.Value, TimeSpan.FromMinutes(5)));
                    await WaitAsync(Min(cooldownNow.Value, TimeSpan.FromMinutes(5)), ct).ConfigureAwait(false);
                    continue;
                }

                if (_status.ConsumeReviewRequest())
                {
                    if (_index.Current == null)
                    {
                        _log.Warn("收到重算队列请求，但还没有快照，已忽略");
                    }
                    else
                    {
                        _status.SetPhase("REVIEW");
                        _log.Info("收到重算队列请求（使用现有快照，不重新扫盘）");
                        await _reviewer.ReviewAsync(ct).ConfigureAwait(false);
                        await MaybeRenameAsync(ct).ConfigureAwait(false);
                        _status.SetPhase("IDLE");
                    }
                }

                var manual = _status.ConsumeScanRequest();
                var interval = TimeSpan.FromHours(_config.Scan.ScanIntervalHours);
                var lastScan = _governor.LastScanAt;
                var due = manual ||
                          _index.Current == null ||
                          lastScan == null ||
                          now - lastScan.Value >= interval;

                if (due)
                {
                    _status.SetPhase("SNAPSHOT");
                    _status.SetScanStarted();
                    _log.Info("开始 SNAPSHOT（只读扫描）");
                    var snapshot = await _scanner.ScanAsync(ct).ConfigureAwait(false);
                    _governor.SetLastScan(snapshot.CreatedAt);

                    _status.SetPhase("REVIEW");
                    _log.Info("开始 REVIEW（根据快照生成待删队列）");
                    await _reviewer.ReviewAsync(ct).ConfigureAwait(false);
                    await MaybeRenameAsync(ct).ConfigureAwait(false);
                    _status.SetPhase("IDLE");
                }

                if (!_config.Delete.Enabled)
                {
                    await MaybeRenameAsync(ct).ConfigureAwait(false);
                    _status.SetPhase("IDLE");
                    await WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    continue;
                }

                if (_governor.IsPaused)
                {
                    _status.SetPhase("IDLE");
                    await WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                    continue;
                }

                now = DateTimeOffset.Now;
                var cooldown = _governor.CooldownRemaining(now);
                if (cooldown != null)
                {
                    _status.SetPhase("COOLDOWN");
                    _status.SetNextWake(now + Min(cooldown.Value, TimeSpan.FromMinutes(5)));
                    await WaitAsync(Min(cooldown.Value, TimeSpan.FromMinutes(5)), ct).ConfigureAwait(false);
                    continue;
                }

                if (!_governor.IsWithinActiveHours(now))
                {
                    _status.SetPhase("IDLE");
                    if (now - _lastLimitNotice > TimeSpan.FromMinutes(30))
                    {
                        _log.Info("当前不在执行时段，等待窗口开启: " +
                                  string.Join(", ", _config.Delete.ActiveHours));
                        _lastLimitNotice = now;
                    }
                    await WaitAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                    continue;
                }

                var snapshotAge = _index.CreatedAt == null ? TimeSpan.MaxValue : now - _index.CreatedAt.Value;
                var minAge = TimeSpan.FromMinutes(_config.Safety.SnapshotMinAgeMinutes);
                if (_config.Safety.RequireSnapshotBeforeDelete && snapshotAge < minAge)
                {
                    _status.SetPhase("IDLE");
                    if (now - _lastFirstRunNotice > TimeSpan.FromMinutes(5))
                    {
                        _log.Info($"快照年龄 {snapshotAge.TotalMinutes:0.0} 分钟，不足 {minAge.TotalMinutes:0} 分钟，先不做删除。");
                        _lastFirstRunNotice = now;
                    }
                    await WaitAsync(Min(minAge - snapshotAge, TimeSpan.FromMinutes(5)), ct).ConfigureAwait(false);
                    continue;
                }

                if (_queue.PendingCount == 0)
                {
                    await MaybeRenameAsync(ct).ConfigureAwait(false);
                    _status.SetPhase("IDLE");
                    await WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    continue;
                }

                _status.SetPhase("DELETE");
                await DeleteLoopAsync(ct).ConfigureAwait(false);
                await MaybeRenameAsync(ct).ConfigureAwait(false);
                _status.SetPhase("IDLE");
                await WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (RiskControlException risk)
            {
                _governor.TriggerCooldown(risk, DateTimeOffset.Now);
                _status.SetPhase("COOLDOWN");
                _status.SetError(risk.Message);
                _log.Warn("扫描/复核遇到风控，进入冷却: " + risk.Message);
                await WaitAsync(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _status.SetError(ex.Message);
                _status.SetPhase("IDLE");
                _log.Error("主循环异常，60 秒后继续", ex);
                await WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            }
        }

        _status.SetPhase("STOPPED");
        _log.Info("常驻循环已停止");
    }

    private async Task DeleteLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!_config.Delete.Enabled)
            {
                _log.Info("删除开关已关闭，停止本轮删除");
                return;
            }

            if (_status.ConsumeReviewRequest())
            {
                _log.Info("收到重算队列请求，中止本轮删除");
                _status.RequestReview(); // 保留请求，让外层循环先重算队列
                return;
            }

            if (_status.ConsumeScanRequest())
            {
                _log.Info("收到手动扫描请求，中止本轮删除");
                _status.RequestScan(); // 保留请求，让外层循环立即执行扫描
                return;
            }

            var now = DateTimeOffset.Now;
            var slots = _governor.AvailableSlots(now);
            if (slots <= 0)
            {
                var cooldown = _governor.CooldownRemaining(now);
                if (cooldown != null)
                {
                    _status.SetPhase("COOLDOWN");
                }
                else if (now - _lastLimitNotice > TimeSpan.FromMinutes(10))
                {
                    _log.Info("达到本次/小时/日上限或不在执行时段，本轮删除结束");
                    _lastLimitNotice = now;
                }
                return;
            }

            var take = Math.Min(_config.Delete.BatchSize, slots);
            var batch = _queue.TakeBatch(now, take, out var parent);
            if (batch.Count == 0 || parent == null) return;

            var result = await _deleter.ExecuteAsync(parent, batch, ct).ConfigureAwait(false);
            switch (result.Outcome)
            {
                case DeleteOutcome.Deleted:
                    continue;

                case DeleteOutcome.Cooldown:
                    _status.SetPhase("COOLDOWN");
                    return;

                case DeleteOutcome.Blocked:
                    if (DateTimeOffset.Now - _lastLimitNotice > TimeSpan.FromMinutes(10))
                    {
                        _log.Info("暂停删除: " + result.Message);
                        _lastLimitNotice = DateTimeOffset.Now;
                    }
                    return;

                case DeleteOutcome.Failed:
                    _status.SetError(result.Message);
                    await WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    return;
            }
        }
    }

    private async Task MaybeRenameAsync(CancellationToken ct)
    {
        if (!_config.Safety.RenameLargeFiles) return;
        var now = DateTimeOffset.Now;
        if (_governor.IsPaused || _governor.CooldownRemaining(now) != null || !_governor.IsWithinActiveHours(now))
            return;
        if (now - _lastRenameAt < TimeSpan.FromMinutes(10)) return;

        _lastRenameAt = now;
        var result = await _renamer.RunAsync(ct, maxItems: 20).ConfigureAwait(false);
        if (result.Renamed > 0)
            _log.Info($"自动净化文件名: {result.Renamed} 项");
    }

    private async Task WaitAsync(TimeSpan duration, CancellationToken ct)
    {
        if (duration < TimeSpan.FromSeconds(1)) duration = TimeSpan.FromSeconds(1);
        _status.SetNextWake(DateTimeOffset.Now + duration);
        await _status.WaitAsync(duration, ct).ConfigureAwait(false);
        _status.SetNextWake(null);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
