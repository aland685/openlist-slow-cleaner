using OpenList.Core;

var runtime = AppRuntime.Create();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    runtime.Logger.Warn("收到 Ctrl+C，正在停止...");
    cts.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();

try
{
    await runtime.Engine.RunAsync(cts.Token);
}
finally
{
    runtime.Dispose();
}
