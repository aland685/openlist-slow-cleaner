using System.Text;

namespace OpenList.Core;

public sealed class AppLogger
{
    private readonly object _sync = new();
    private readonly Queue<string> _recent = new();
    private readonly string _logFile;
    private const int MaxRecent = 200;
    private const long MaxLogBytes = 8 * 1024 * 1024;

    public AppLogger(string dataDir)
    {
        Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
        _logFile = Path.Combine(dataDir, "logs", "openlist.log");
    }

    public IReadOnlyList<string> Recent
    {
        get { lock (_sync) return _recent.ToArray(); }
    }

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    public void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        lock (_sync)
        {
            _recent.Enqueue(line);
            while (_recent.Count > MaxRecent) _recent.Dequeue();
            try
            {
                RotateIfNeeded();
                File.AppendAllText(_logFile, line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch
            {
                // 日志失败绝不能影响主流程。
            }
        }
        Console.WriteLine(line);
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_logFile);
        if (!info.Exists || info.Length < MaxLogBytes) return;
        var old = _logFile + ".1";
        if (File.Exists(old)) File.Delete(old);
        File.Move(_logFile, old);
    }
}
