using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace OhScrcpyDesktop;

internal enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// 全局日志：同时写内存环形缓冲、控制台、日志文件。
/// 线程安全，任意线程可调用。
///
/// 默认行为：**启动即写日志文件**，路径是 exe 同目录的 <c>ohscrcpy.log</c>。
/// 这样用户遇到「打不开 / 黑屏 / 闪退」时不用事先加参数，直接把那个文件发过来即可。
/// 可用 <c>--log &lt;路径&gt;</c> 覆盖，或用 <c>--no-log</c> 关掉。
///
/// 写入策略：
///  · **追加**而不是覆盖 —— 保留上一次运行的内容，便于对比「上次正常、这次不行」。
///  · 每次启动写一行分隔头（时间、版本、系统），方便定位是哪一次运行。
///  · exe 目录不可写（例如装在 Program Files）时自动退到
///    <c>%LOCALAPPDATA%\ohscrcpy\ohscrcpy.log</c>，并在日志里说明。
///  · 日志文件本身打不开也不能影响主流程 —— 失败时只在内存里记一笔。
/// </summary>
internal static class Log
{
    private const int Capacity = 4000;

    /// <summary>默认日志文件名（放在 exe 同目录）。</summary>
    public const string DefaultFileName = "ohscrcpy.log";

    private static readonly ConcurrentQueue<LogEntry> _queue = new();
    private static readonly object _fileGate = new();
    private static StreamWriter? _writer;

    /// <summary>当前实际写入的日志文件路径（null 表示没有写文件）。</summary>
    public static string? CurrentFile { get; private set; }

    /// <summary>打开日志文件时的错误（若发生）。用于在 UI 上提示。</summary>
    public static string? OpenError { get; private set; }

    public sealed record LogEntry(DateTime Time, LogLevel Level, string Message)
    {
        public override string ToString()
            => $"{Time:HH:mm:ss.fff} [{Level.ToString().ToUpperInvariant()[0]}] {Message}";
    }

    /// <summary>是否输出 Debug 级（-v/--verbose）。</summary>
    public static bool Verbose { get; set; }

    /// <summary>新日志写入时触发（可能在任意线程）。</summary>
    public static event Action<LogEntry>? Written;

    /// <summary>
    /// 默认日志路径：exe 同目录的 ohscrcpy.log。
    ///
    /// ⚠ 不能用 <see cref="AppContext.BaseDirectory"/>：单文件发布时它指向
    /// **解压出来的临时目录**（%TEMP%\.net\...），日志会写进那里、程序退出
    /// 就被删掉，用户根本找不到。必须用 <see cref="Environment.ProcessPath"/>
    /// 拿到真正的 exe 路径。
    /// </summary>
    public static string DefaultPath
    {
        get
        {
            try
            {
                return Path.Combine(AppPaths.ExeDir, DefaultFileName);
            }
            catch (Exception)
            {
                return DefaultFileName;
            }
        }
    }

    /// <summary>
    /// 启动日志。
    /// </summary>
    /// <param name="logFilePath">
    /// 显式指定的路径；为 null/空 时用 <see cref="DefaultPath"/>。
    /// 特殊值 <see cref="DisableFile"/> 表示**不写文件**（--no-log）。
    /// </param>
    /// <remarks>
    /// 可以被重复调用：Program 一开始先用默认路径打开，之后解析到
    /// --log / --log-dir / --no-log 再改道。每次调用都会先关闭旧句柄，
    /// 否则文件锁不释放、新路径也不生效。
    /// </remarks>
    public static void Startup(string? logFilePath)
    {
        // 先关掉可能已打开的旧文件（重复调用时改道）
        CloseWriter();

        // 明确的「关闭文件日志」信号
        if (logFilePath == DisableFile)
        {
            _fileDisabled = true;
            return;
        }

        _fileDisabled = false;
        var target = string.IsNullOrWhiteSpace(logFilePath) ? DefaultPath : logFilePath;

        if (!TryOpen(target))
        {
            // exe 目录不可写（装在 Program Files、只读介质等）——
            // 退到用户目录，别让用户拿不到日志。
            try
            {
                var fallback = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ohscrcpy", DefaultFileName);
                if (TryOpen(fallback))
                {
                    Info($"[log] 无法写入 {target}，已改写到 {fallback}");
                }
            }
            catch (Exception) { /* 彻底失败，只留内存日志 */ }
        }

        if (_writer is not null)
        {
            // 每次启动写一行分隔，便于在追加的文件里区分不同次运行
            WriteRaw($"===== ohscrcpy {AppInfo.Version} · {DateTime.Now:yyyy-MM-dd HH:mm:ss} · " +
                     $"{Environment.OSVersion} · {Environment.ProcessPath} =====\n");
        }
        else if (OpenError is not null)
        {
            Info($"[log] 日志文件不可用（{OpenError}），本次仅记录到内存/控制台");
        }
    }

    /// <summary>
    /// 延迟打开默认日志。
    ///
    /// 为什么需要它：Program 要在**解析参数之前**就能记录错误（比如参数本身
    /// 写错），但如果这时就打开默认文件，用户加 <c>--no-log</c> 或
    /// <c>--log-dir</c> 时会先留下一个空/半截的默认日志文件 —— 实测就是这样。
    ///
    /// 折中方案：启动时只在内存里缓存日志，等参数解析完（或确认解析失败）
    /// 再调用 <see cref="FlushBufferedTo"/> 一次性把缓存写进最终目标。
    /// </summary>
    public static void BeginBuffered() => _buffering = true;

    private static bool _buffering;
    private static readonly List<LogEntry> _buffer = new();

    /// <summary>结束缓冲，把之前缓存的条目写进当前目标（通常是 Startup 之后的文件）。</summary>
    public static void FlushBufferedTo()
    {
        List<LogEntry> pending;
        lock (_buffer) { pending = new List<LogEntry>(_buffer); _buffer.Clear(); }
        _buffering = false;

        foreach (var e in pending)
        {
            lock (_fileGate)
            {
                try { _writer?.WriteLine(e.ToString()); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// 传 <see cref="DisableFile"/> 表示关闭文件日志。
    /// </summary>
    public const string DisableFile = "\0no-log\0";

    private static bool _fileDisabled;

    /// <summary>用户是否用 --no-log 明确关闭了文件日志。</summary>
    public static bool FileDisabled => _fileDisabled;

    private static void CloseWriter()
    {
        lock (_fileGate)
        {
            try { _writer?.Flush(); } catch (IOException) { } catch (ObjectDisposedException) { }
            _writer?.Dispose();
            _writer = null;
            CurrentFile = null;
        }
    }

    /// <summary>尝试打开指定路径用于追加写入。失败返回 false 并记下原因。</summary>
    private static bool TryOpen(string path)
    {
        lock (_fileGate)
        {
            if (_writer is not null) return true;
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                // FileMode.Append：保留历史，便于对比「上次正常、这次不行」。
                // FileShare.ReadWrite 允许用户/编辑器在程序运行时读取日志 ——
                // 现场排查经常会一边跑一边看。
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
                CurrentFile = path;
                OpenError = null;
                return true;
            }
            catch (Exception ex)
            {
                OpenError = $"{path}: {ex.GetType().Name}: {ex.Message}";
                CurrentFile = null;
                return false;
            }
        }
    }

    public static void Shutdown() => CloseWriter();

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);
    public static void Error(string message) => Write(LogLevel.Error, message);

    public static void Error(string message, Exception ex)
        => Write(LogLevel.Error, $"{message}: {ex.GetType().Name}: {ex.Message}" +
                                   (ex.StackTrace is { Length: > 0 } st ? "\n" + st : ""));

    public static IReadOnlyList<LogEntry> Snapshot() => _queue.ToArray();

    /// <summary>直接写一行原始文本（不加时间戳前缀）。</summary>
    private static void WriteRaw(string text)
    {
        lock (_fileGate)
        {
            try { _writer?.Write(text); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// 把内存里的日志导出到指定文件（用户主动触发，例如问题排查时点「导出日志」）。
    ///
    /// 为什么是「主动导出」而不是「一直写文件」：日志文件会带来一堆副作用 ——
    /// exe 目录不可写时要回退、要处理追加/滚动、用户还得知道文件在哪。
    /// 改成只在需要时落盘，路径由用户在保存对话框里自己选，最直观。
    ///
    /// 包含两段内容：本次运行的完整日志 + 导出瞬间的环境信息（版本/系统/exe 路径），
    /// 后者在跨机器复现问题时往往比日志本身还关键。
    /// </summary>
    /// <param name="path">目标文件路径。</param>
    /// <param name="serialFilter">
    /// 只导出与这台设备相关的条目（含不带 session 前缀的通用条目）。
    /// 为空则导出全部。多标签并用时，这样导出的文件才对应界面上看到的那个失败。
    /// </param>
    /// <returns>写成功返回 null，失败返回给用户看的错误说明。</returns>
    public static string? ExportTo(string path, string? serialFilter = null)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var w = new StreamWriter(fs, new UTF8Encoding(false));

            w.WriteLine($"===== ohscrcpy {AppInfo.Version} · 日志导出 {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
            w.WriteLine($"系统   : {Environment.OSVersion}");
            w.WriteLine($"进程   : {Environment.ProcessPath}");
            w.WriteLine($"版本   : .NET {Environment.Version}");
            w.WriteLine($"hdc    : {HdcRunner.Executable}");
            w.WriteLine($"详细日志(-v): {(Verbose ? "是" : "否")}");
            w.WriteLine($"设备   : {serialFilter ?? "（全部）"}");
            w.WriteLine($"条目数 : {_queue.Count}（内存上限 {Capacity}）");
            w.WriteLine("=========================================================");
            w.WriteLine();

            string tag = string.IsNullOrEmpty(serialFilter) ? "" : $"[session:{serialFilter}]";
            foreach (var e in _queue.ToArray())
            {
                if (tag.Length > 0)
                {
                    bool mine = e.Message.Contains(tag, StringComparison.Ordinal);
                    bool generic = !e.Message.Contains("[session:", StringComparison.Ordinal);
                    if (!mine && !generic) continue;
                }
                w.WriteLine(e.ToString());
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException or DirectoryNotFoundException)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static void Write(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        _queue.Enqueue(entry);
        while (_queue.Count > Capacity && _queue.TryDequeue(out _)) { }

        if (level != LogLevel.Debug || Verbose)
            Console.WriteLine(entry.ToString());

        // 缓冲阶段只进内存：此时还没确定最终日志路径，
        // 直接写文件会在默认位置留下半截文件（--log-dir 时尤其明显）
        if (_buffering)
        {
            lock (_buffer) { _buffer.Add(entry); }
        }
        else
        {
            lock (_fileGate)
            {
                try { _writer?.WriteLine(entry.ToString()); }
                catch (IOException) { /* 日志文件写失败不应影响主流程 */ }
                catch (ObjectDisposedException) { }
            }
        }

        try { Written?.Invoke(entry); }
        catch { /* 订阅方异常不得冒泡到业务线程 */ }
    }
}

/// <summary>
/// 程序自身路径相关的工具。
///
/// 单文件发布时 <see cref="AppContext.BaseDirectory"/> 指向**解压出来的临时目录**
/// （%TEMP%\.net\OhScrcpyDesktop\...），而不是 exe 真正所在的目录。任何
/// 「找 exe 同目录的文件 / 往 exe 同目录写文件」的代码都必须用
/// <see cref="ExeDir"/>，否则用户会找不到自己放的文件、也找不到日志。
/// </summary>
internal static class AppPaths
{
    private static string? _exeDir;

    /// <summary>exe 实际所在目录。</summary>
    public static string ExeDir
    {
        get
        {
            if (_exeDir is not null) return _exeDir;
            try
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    var dir = Path.GetDirectoryName(exe);
                    if (!string.IsNullOrEmpty(dir)) return _exeDir = dir;
                }
            }
            catch (Exception) { /* 退化到下面 */ }

            return _exeDir = AppContext.BaseDirectory;
        }
    }
}

/// <summary>版本等静态信息，日志头和「关于」都用。</summary>
internal static class AppInfo
{
    public static string Version =>
        typeof(AppInfo).Assembly.GetName().Version is { } v
            ? $"v{v.Major}.{v.Minor}.{v.Build}"
            : "unknown";
}
