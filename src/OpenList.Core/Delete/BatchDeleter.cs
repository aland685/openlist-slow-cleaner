using OpenList.Core.Api;
using OpenList.Core.Index;
using OpenList.Core.Models;
using OpenList.Core.Safety;
using OpenList.Core.Services;

namespace OpenList.Core.Delete;

public enum DeleteOutcome { Deleted, Cooldown, Blocked, Failed }

public sealed record BatchDeleteResult(DeleteOutcome Outcome, int Deleted, string Message);

public sealed class BatchDeleter
{
    private readonly AppConfig _config;
    private readonly OpenListClient _client;
    private readonly DeleteQueue _queue;
    private readonly IndexStore _index;
    private readonly Governor _governor;
    private readonly Journal _journal;
    private readonly AppLogger _log;
    private readonly StatusService _status;
    private readonly Random _random = new();

    public BatchDeleter(AppConfig config, OpenListClient client, DeleteQueue queue, IndexStore index,
        Governor governor, Journal journal, AppLogger log, StatusService status)
    {
        _config = config;
        _client = client;
        _queue = queue;
        _index = index;
        _governor = governor;
        _journal = journal;
        _log = log;
        _status = status;
    }

    public async Task<BatchDeleteResult> ExecuteAsync(string parent, List<QueueItem> batch,
        CancellationToken ct)
    {
        var now = DateTimeOffset.Now;
        if (!_governor.CanStartDelete(now, batch.Count, out var reason))
            return new BatchDeleteResult(DeleteOutcome.Blocked, 0, reason);

        var names = batch
            .Select(i => i.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n) && !n.Contains('/') && !n.Contains('\\'))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (names.Count == 0)
            return new BatchDeleteResult(DeleteOutcome.Failed, 0, "批次中没有可删除的文件名");

        var desc = $"{parent} [{names.Count} 项: {string.Join(", ", names.Take(5))}" +
                   (names.Count > 5 ? " ..." : "") + "]";
        _status.SetCurrentBatch(desc);
        _log.Info($"DELETE 批次开始: {desc}");
        var started = DateTimeOffset.Now;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _governor.RecordRequest(DateTimeOffset.Now);
                await _client.RemoveAsync(parent, names, ct).ConfigureAwait(false);
                return await CompleteAsync(batch, names, started, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (OpenListTimeoutException timeoutEx)
            {
                _status.SetCurrentBatch($"{desc}（请求超时，核对结果）");
                _log.Warn($"删除请求超时，15 秒后核对实际结果: {parent}");
                await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

                List<FsItem>? after = null;
                try
                {
                    after = await _client.ListDirectoryAsync(parent, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Warn($"超时后核对目录失败: {ex.Message}");
                }

                if (after != null)
                {
                    var left = new HashSet<string>(after.Select(x => x.Name), StringComparer.Ordinal);
                    var gone = batch.Where(i => !left.Contains(i.Name)).ToList();
                    var still = batch.Where(i => left.Contains(i.Name)).ToList();

                    if (still.Count == 0)
                    {
                        _log.Info($"超时核对：{batch.Count} 项已实际删除");
                        return await CompleteAsync(batch, names, started, ct, verified: true).ConfigureAwait(false);
                    }

                    if (gone.Count > 0)
                    {
                        MarkItemsDone(gone, "超时后核对：已删除");
                        _log.Info($"超时核对：{gone.Count} 项已删除，{still.Count} 项仍存在");
                    }

                    _journal.Write("DELETE", parent, "timeout", still.Count, timeoutEx.Message);
                    MarkItemsFailed(still, "删除请求超时，稍后重试");
                    _status.SetCurrentBatch(null);
                    return new BatchDeleteResult(DeleteOutcome.Failed, gone.Count, "删除请求超时，部分项已安排重试");
                }

                _journal.Write("DELETE", parent, "timeout", batch.Count, timeoutEx.Message);
                MarkItemsFailed(batch, timeoutEx.Message);
                _status.SetCurrentBatch(null);
                return new BatchDeleteResult(DeleteOutcome.Failed, 0, timeoutEx.Message);
            }
            catch (RiskControlException risk) when (risk.AsyncLock && attempt < 3)
            {
                // 115 的删除是异步的：上一批还在处理时返回 990019。
                // 短等待后重试同一批，避免因为异步锁直接停 5~30 分钟。
                var wait = TimeSpan.FromSeconds(45 + attempt * 45);
                _status.SetCurrentBatch($"{desc}（115 处理中，{wait.TotalSeconds:0}s 后重试）");
                _log.Warn($"115 异步锁未完成，{wait.TotalSeconds:0}s 后重试本批（{attempt + 1}/3）: {risk.Message}");
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (RiskControlException risk)
            {
                _governor.TriggerCooldown(risk, DateTimeOffset.Now);
                _journal.Write("DELETE", parent, "risk", batch.Count, risk.Message);
                _status.SetCurrentBatch(null);
                _log.Warn($"DELETE 遇到风控，停止本批: {risk.Message}");
                return new BatchDeleteResult(DeleteOutcome.Cooldown, 0, risk.Message);
            }
            catch (Exception ex)
            {
                _journal.Write("DELETE", parent, "error", batch.Count, ex.Message);
                MarkItemsFailed(batch, ex.Message);
                _status.SetCurrentBatch(null);
                return new BatchDeleteResult(DeleteOutcome.Failed, 0, ex.Message);
            }
        }
    }

    private async Task<BatchDeleteResult> CompleteAsync(List<QueueItem> batch, List<string> names,
        DateTimeOffset started, CancellationToken ct, bool verified = false)
    {
        MarkItemsDone(batch, verified ? "超时后核对：已删除" : "删除成功");

        var elapsed = (DateTimeOffset.Now - started).TotalSeconds;
        _log.Info($"DELETE 成功: {names.Count} 项, 耗时 {elapsed:0.0}s, 剩余 pending={_queue.PendingCount}" +
                  (verified ? "（超时核对）" : ""));

        _status.SetCurrentBatch(null);
        var pause = _config.Delete.PauseSeconds +
                    (_config.Delete.JitterSeconds > 0 ? _random.Next(0, _config.Delete.JitterSeconds + 1) : 0);
        _log.Info($"批次间歇 {pause}s");
        await Task.Delay(TimeSpan.FromSeconds(pause), ct).ConfigureAwait(false);

        return new BatchDeleteResult(DeleteOutcome.Deleted, batch.Count, "删除成功");
    }

    private void MarkItemsDone(List<QueueItem> items, string note)
    {
        if (items.Count == 0) return;

        _queue.MarkDoneBatch(items.Select(i => i.Path), note);

        var dirs = items.Where(i => i.IsDir).Select(i => i.Path).ToList();
        if (dirs.Count > 0)
            _queue.MarkDescendantsDoneBatch(dirs, "随父目录删除");

        _index.EvictMany(items.Select(i => i.Path));

        foreach (var item in items)
            _journal.Write("DELETE", item.Path, "ok", items.Count, item.IsDir ? "整夹删除" : null);

        _governor.RecordDeletion(items.Count, DateTimeOffset.Now);
    }

    private void MarkItemsFailed(List<QueueItem> items, string error)
    {
        var maxAttempts = _config.Delete.MaxAttempts;
        foreach (var item in items)
        {
            var attempts = item.Attempts + 1;
            var finalFailure = attempts >= maxAttempts;
            var backoff = TimeSpan.FromSeconds(Math.Min(3600,
                30 * Math.Pow(2, Math.Min(10, attempts))));
            _queue.MarkFailed(item.Path, error, DateTimeOffset.Now + backoff, finalFailure);
            _log.Warn(finalFailure
                ? $"DELETE 失败，已标记 failed: {item.Path} | {error}"
                : $"DELETE 失败，{backoff.TotalSeconds:0}s 后重试 ({attempts}/{maxAttempts}): {item.Path} | {error}");
        }
    }
}
