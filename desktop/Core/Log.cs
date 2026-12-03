using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace OhScrcpyDesktop;

internal enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// 全局日志：同时写内存环形缓冲（供 UI 日志面板读取）、控制台、日志文件。
/// 线程安全，任意线程可调用。
/// </summary>
internal static class Log
{
    private const int Capacity = 2000;

    private static readonly ConcurrentQueue<LogEntry> _queue = new();
    private static readonly object _fileGate = new();
    private static StreamWriter? _writer;

    public sealed record LogEntry(DateTime Time, LogLevel Level, string Message)
    {
        public override string ToString()
            => $"{Time:HH:mm:ss.fff} [{Level.ToString().ToUpperInvariant()[0]}] {Message}";
    }

    /// <summary>是否输出 Debug 级（-v/--verbose）。</summary>
    public static bool Verbose { get; set; }

    /// <summary>新日志写入时触发（可能在任意线程）。</summary>
    public static event Action<LogEntry>? Written;

    public static void Startup(string? logFilePath)
    {
        if (string.IsNullOrWhiteSpace(logFilePath)) return;
        try
        {
            var dir = Path.GetDirectoryName(logFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var fs = new FileStream(logFilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[log] 无法打开日志文件 {logFilePath}: {ex.Message}");
        }
    }

    public static void Shutdown()
    {
        lock (_fileGate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);
    public static void Error(string message) => Write(LogLevel.Error, message);

    public static void Error(string message, Exception ex)
        => Write(LogLevel.Error, $"{message}: {ex.GetType().Name}: {ex.Message}");

    public static IReadOnlyList<LogEntry> Snapshot() => _queue.ToArray();

    private static void Write(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        _queue.Enqueue(entry);
        while (_queue.Count > Capacity && _queue.TryDequeue(out _)) { }

        if (level != LogLevel.Debug || Verbose)
            Console.WriteLine(entry.ToString());

        lock (_fileGate)
        {
            try { _writer?.WriteLine(entry.ToString()); }
            catch (IOException) { /* 日志文件写失败不应影响主流程 */ }
        }

        try { Written?.Invoke(entry); }
        catch { /* 订阅方异常不得冒泡到业务线程 */ }
    }
}
