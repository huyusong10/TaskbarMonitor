using System.Globalization;
using System.IO;
using System.Text;

namespace TaskbarMonitor.Infrastructure;

/// <summary>
/// 零外部依赖的轻量本地滚动日志，保存在 %LocalAppData%\TaskbarMonitor\logs\app.log。
/// 超过单文件上限时自动保留一份 .prev 备份并截断，避免常驻程序无限写满磁盘。
/// </summary>
public static class AppLogger
{
    private const long MaxFileBytes = 512 * 1024; // 单文件上限 512 KB
    private static readonly object WriteLock = new();

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMonitor",
        "logs");

    public static string LogFilePath => Path.Combine(LogDirectory, "app.log");

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            lock (WriteLock)
            {
                Directory.CreateDirectory(LogDirectory);
                RotateIfNeeded();

                var sb = new StringBuilder();
                sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("] ");
                sb.Append('[').Append(level).Append("] ");
                sb.AppendLine(message);
                if (ex is not null)
                {
                    sb.AppendLine(ex.ToString());
                }

                File.AppendAllText(LogFilePath, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写入失败不应影响监控主流程
        }
    }

    private static void RotateIfNeeded()
    {
        if (!File.Exists(LogFilePath)) return;
        var info = new FileInfo(LogFilePath);
        if (info.Length < MaxFileBytes) return;

        string prevPath = Path.Combine(LogDirectory, "app.prev.log");
        File.Move(LogFilePath, prevPath, overwrite: true);
    }
}
