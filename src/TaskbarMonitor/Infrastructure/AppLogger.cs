using System.Globalization;
using System.IO;
using System.Text;

namespace TaskbarMonitor.Infrastructure;

/// <summary>
/// 零外部依赖的轻量本地滚动日志，默认保存在 %LocalAppData%\TaskbarMonitor\logs\app.log。
/// 双进程模式下高权限采集代理应通过 ConfigureProcessLogFile 切换到独立文件，避免跨进程并发写同一文件产生锁冲突。
/// 超过单文件上限时自动保留一份 .prev 备份并截断，避免常驻程序无限写满磁盘。
/// </summary>
public static class AppLogger
{
    private const long MaxFileBytes = 512 * 1024; // 单文件上限 512 KB
    private static readonly object WriteLock = new();
    private static string _logFileName = "app.log";

    // 供单元测试在刻意触发错误分支（如损坏 JSON）时静默屏蔽落盘，避免污染本机生产日志
    internal static bool SuppressFileWriteForTests { get; set; }

    public static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskbarMonitor",
        "logs");

    public static string LogFilePath
    {
        get
        {
            lock (WriteLock)
            {
                return Path.Combine(LogDirectory, _logFileName);
            }
        }
    }

    /// <summary>
    /// 在进程入口尽早指定当前进程专属日志文件名（如 UI 用 app.log，采集代理用 sensor-agent.log）。
    /// </summary>
    public static void ConfigureProcessLogFile(string fileName)
    {
        string safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "app.log";
        }

        lock (WriteLock)
        {
            _logFileName = safeName;
        }
    }

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        if (SuppressFileWriteForTests) return;

        try
        {
            lock (WriteLock)
            {
                Directory.CreateDirectory(LogDirectory);
                string filePath = Path.Combine(LogDirectory, _logFileName);
                RotateIfNeeded(filePath);

                var sb = new StringBuilder();
                sb.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("] ");
                sb.Append('[').Append(level).Append("] ");
                sb.AppendLine(message);
                if (ex is not null)
                {
                    sb.AppendLine(ex.ToString());
                }

                File.AppendAllText(filePath, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写入失败不应影响监控主流程
        }
    }

    private static void RotateIfNeeded(string filePath)
    {
        if (!File.Exists(filePath)) return;
        var info = new FileInfo(filePath);
        if (info.Length < MaxFileBytes) return;

        string baseName = Path.GetFileNameWithoutExtension(filePath);
        string ext = Path.GetExtension(filePath);
        string prevPath = Path.Combine(LogDirectory, $"{baseName}.prev{ext}");
        File.Move(filePath, prevPath, overwrite: true);
    }
}
