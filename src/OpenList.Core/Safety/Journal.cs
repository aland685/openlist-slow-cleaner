using System.Text;
using System.Text.Json;

namespace OpenList.Core.Safety;

public sealed class Journal
{
    private readonly object _sync = new();
    private readonly string _path;
    private const long MaxBytes = 8L * 1024 * 1024;

    public Journal(string path)
    {
        _path = path;
    }

    public void Write(string op, string path, string result, int batch, string? message = null)
    {
        var entry = new
        {
            time = DateTimeOffset.Now,
            op,
            path,
            result,
            batch,
            message
        };

        lock (_sync)
        {
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                RotateIfNeeded();
                var line = JsonSerializer.Serialize(entry, JsonFile.Options) + Environment.NewLine;
                File.AppendAllText(_path, line, new UTF8Encoding(false));
            }
            catch
            {
                // 审计日志失败不阻断删除流程。
            }
        }
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length < MaxBytes) return;
        var old = _path + ".1";
        if (File.Exists(old)) File.Delete(old);
        File.Move(_path, old);
    }
}
