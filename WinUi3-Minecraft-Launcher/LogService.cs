using System;
using System.IO;
using System.Linq;
using System.Text;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 启动器运行日志：每次启动新建一份，落在 系统盘\WML\Logs\wml-yyyyMMdd-HHmmss.log。
    /// 只保留最近 20 份，旧的自动删除（别把盘塞满）。
    /// 这里只记启动器自身的事，游戏日志在 .minecraft\logs，两回事。
    /// </summary>
    public static class LogService
    {
        private const int MaxKeep = 20;
        private const string FilePrefix = "wml-";

        private static readonly object Lock = new();
        private static readonly Encoding Utf8 = new UTF8Encoding(true);

        private static string? _currentFile;
        private static bool _initialized;

        public static string LogDirectory => Path.Combine(AppPaths.Root, "Logs");

        /// <summary>本次运行的日志文件；Init 之前是 null。</summary>
        public static string? CurrentLogFile => _currentFile;

        public static void Init()
        {
            lock (Lock)
            {
                if (_initialized) return;
                _initialized = true;

                try
                {
                    Directory.CreateDirectory(LogDirectory);
                    CleanupOldLogs();

                    _currentFile = Path.Combine(LogDirectory, $"{FilePrefix}{DateTime.Now:yyyyMMdd-HHmmss}.log");

                    var sb = new StringBuilder();
                    sb.AppendLine("================ WML 启动器日志 ================");
                    sb.AppendLine($"启动时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                    sb.AppendLine($"版本：{CurrentVersion()}");
                    sb.AppendLine($"系统：{Environment.OSVersion} / {(Environment.Is64BitProcess ? "x64" : "x86")}");
                    sb.AppendLine($"日志目录：{LogDirectory}");
                    sb.AppendLine("================================================");

                    File.AppendAllText(_currentFile, sb.ToString(), Utf8);
                }
                catch
                {
                    // 日志写不出来不能拖垮启动器，静默降级
                    _currentFile = null;
                }
            }
        }

        public static void Info(string message) => Write("INFO", message);

        public static void Warn(string message) => Write("WARN", message);

        public static void Error(string message, Exception? ex = null)
        {
            Write("ERROR", message);
            if (ex != null)
                Write("ERROR", ex.ToString());
        }

        private static void Write(string level, string message)
        {
            if (string.IsNullOrEmpty(_currentFile)) return;

            var line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";

            lock (Lock)
            {
                try
                {
                    File.AppendAllText(_currentFile!, line, Utf8);
                }
                catch { }
            }
        }

        /// <summary>只删本目录下自己生成的 wml-*.log，按写入时间留最新 20 份。</summary>
        private static void CleanupOldLogs()
        {
            try
            {
                var files = Directory.GetFiles(LogDirectory, FilePrefix + "*.log")
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Skip(MaxKeep)
                    .ToList();

                foreach (var f in files)
                {
                    try { f.Delete(); } catch { }
                }
            }
            catch { }
        }

        private static string CurrentVersion()
        {
            try
            {
                var v = typeof(App).Assembly.GetName().Version;
                return v?.ToString() ?? "unknown";
            }
            catch
            {
                return "unknown";
            }
        }
    }
}
