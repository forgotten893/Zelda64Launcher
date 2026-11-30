namespace Zelda64.Platform;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// Timestamped log lines to the console and, once <see cref="FilePath"/> is set, to a file (appended, flushed per
/// line so a crash keeps everything). Thread-safe.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;
    private static string? _path;
    private static readonly DateTime Start = DateTime.Now;

    /// <summary>Lines below this level are dropped.</summary>
    public static LogLevel MinLevel { get; set; } = LogLevel.Info;

    /// <summary>Echo lines to the console (default on).</summary>
    public static bool Console { get; set; } = true;

    /// <summary>The log file; setting it opens (appends to) the file, null closes it.</summary>
    public static string? FilePath
    {
        get => _path;
        set
        {
            lock (Gate)
            {
                _file?.Dispose();
                _file = null;
                _path = value;
                if (value is null) return;
                var dir = Path.GetDirectoryName(Path.GetFullPath(value));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                _file = new StreamWriter(new FileStream(value, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
            }
        }
    }

    /// <summary>Optional extra sink (e.g. an in-game console).</summary>
    public static event Action<LogLevel, string>? LineWritten;

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);
    public static void Error(string message) => Write(LogLevel.Error, message);
    public static void Error(string message, Exception e) => Write(LogLevel.Error, $"{message}: {e}");

    public static void Write(LogLevel level, string message)
    {
        if (level < MinLevel) return;
        var now = DateTime.Now;
        string tag = level switch { LogLevel.Debug => "DBG", LogLevel.Info => "INF", LogLevel.Warn => "WRN", _ => "ERR" };
        string line = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{tag}] {message}";
        lock (Gate)
        {
            if (Console)
            {
                if (level >= LogLevel.Warn) System.Console.Error.WriteLine(line);
                else System.Console.WriteLine(line);
            }
            _file?.WriteLine(line);
        }
        LineWritten?.Invoke(level, line);
    }

    /// <summary>Seconds since the process started logging (handy for timing lines).</summary>
    public static double Uptime => (DateTime.Now - Start).TotalSeconds;
}
