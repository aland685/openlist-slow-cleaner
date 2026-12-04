using OpenList.Core;

namespace OpenList.Web;

public sealed class CleanerHostedService : BackgroundService
{
    private readonly AppRuntime _runtime;
    private readonly ILogger<CleanerHostedService> _logger;

    public CleanerHostedService(AppRuntime runtime, ILogger<CleanerHostedService> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("清理常驻服务启动，数据目录: {DataDir}", _runtime.Paths.DataDir);
        try
        {
            await _runtime.Engine.RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常停机
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清理常驻服务异常退出");
        }
    }
}
