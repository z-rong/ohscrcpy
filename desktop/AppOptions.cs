using System;
using System.Diagnostics;

namespace OhScrcpyDesktop;

/// <summary>
/// 运行配置。
///
/// 交互全部走 UI：界面上的「+」下拉选择设备、标签切换、点击画面即可操作。
/// 正常使用**不需要任何命令行参数**，这里的字段只服务于两个场景：
///   1. 内部诊断（--verbose / --log 写日志文件）
///   2. 高级调优（--server-args 调画质、--decode-threads 调解码线程）
/// 其余都有合理默认值，普通用户永远不会碰到。
/// </summary>
public sealed class AppOptions
{
    /// <summary>设备端 ohscrcpy 的追加参数（调画质用，例如 "-b 20000000 -i 500"）。</summary>
    public string ServerArgs { get; set; } = "";

    /// <summary>ffmpeg 解码线程数。</summary>
    public int DecodeThreads { get; set; } = 1;

    /// <summary>虚拟屏设备上是否自动重启 SystemUI / 桌面补齐 UI。</summary>
    public bool RestartUi { get; set; } = true;

    /// <summary>hdc 可执行文件（默认走 PATH）。</summary>
    public string HdcPath { get; set; } = "hdc";

    /// <summary>自定义设备端二进制（默认用内嵌资源）。</summary>
    public string? ServerBinaryPath { get; set; }

    /// <summary>是否把 Esc 发给设备（默认 Esc 关闭窗口）。</summary>
    public bool KeepEscForDevice { get; set; }

    /// <summary>详细日志。</summary>
    public bool Verbose { get; set; }

    public const string Usage = """
        ohscrcpy Desktop —— OpenHarmony 投屏客户端

        直接在界面上操作：点击左上角「+」选择设备即可开始投屏，无需任何参数。

        日志默认只留在内存里，不写文件。
        投屏失败时会自动把执行日志显示在画面窗口里，排查时点「导出日志」即可保存。

        可选参数（一般用不到）：
          -v, --verbose          输出更详细的日志（含每帧/每条命令）
              --log <file>       启动时就开始写日志文件（默认不写）
              --log-dir <dir>    同上，写到指定目录（文件名仍为 ohscrcpy.log）
              --no-log           兼容旧用法：关闭文件日志（现在本就是默认）
              --server-args <s>  追加设备端编码参数，例如 "-b 20000000 -i 500"
              --decode-threads <n>
                                 ffmpeg 解码线程数（默认 1）
              --no-ui-restart    虚拟屏设备上也【不】自动重启 SystemUI/桌面
              --hdc <path>       指定 hdc 路径（默认走 PATH）
              --server-bin <p>   指定设备端二进制（默认用内嵌资源）
              --keep-esc         把 Esc 发给设备（否则 Esc 关闭窗口）
          -h, --help             显示本帮助

        快捷键：
          Ctrl+T  新建标签（选设备）      Ctrl+W  关闭当前标签
          Ctrl+Tab 切换标签               Ctrl+1..9 跳到第 N 个标签
          Ctrl+S  截图  Ctrl+L 导出日志   Esc     关闭窗口
        """;

    /// <summary>解析命令行；返回 null 表示只需打印帮助。</summary>
    public static AppOptions? Parse(string[] args)
    {
        var o = new AppOptions();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Need(string name)
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    throw new OhScrcpyException($"选项 {name} 需要一个参数值\n\n{Usage}");
                return args[++i];
            }

            switch (a)
            {
                case "-h":
                case "--help":
                case "/?":
                    Console.WriteLine(Usage);
                    return null;

                case "-v":
                case "--verbose":
                case "--debug":
                    o.Verbose = true;
                    break;

                case "--log":
                    // 覆盖默认日志路径（默认已经是 exe 同目录的 ohscrcpy.log）
                    Log.Startup(System.IO.Path.GetFullPath(Need(a)));
                    break;

                case "--no-log":
                    // 关闭文件日志（默认是开启的）
                    Log.Startup(Log.DisableFile);
                    break;

                case "--log-dir":
                    // 指定日志目录，文件名仍用 ohscrcpy.log
                    var dir = System.IO.Path.GetFullPath(Need(a));
                    Log.Startup(System.IO.Path.Combine(dir, Log.DefaultFileName));
                    break;

                case "--server-args":
                    o.ServerArgs = Need(a);
                    break;

                case "--decode-threads":
                    o.DecodeThreads = Math.Max(1, ParseInt(Need(a), a));
                    break;

                case "--no-ui-restart":
                case "--no-restart-launcher":
                    o.RestartUi = false;
                    break;

                case "--hdc":
                    o.HdcPath = Need(a);
                    break;

                case "--server-bin":
                    o.ServerBinaryPath = Need(a);
                    break;

                case "--keep-esc":
                    o.KeepEscForDevice = true;
                    break;

                default:
                    // 不认识的参数只提示、不中断 —— 界面本身不需要任何参数，
                    // 误传一个不该让程序直接退出。
                    Log.Warn($"忽略未知参数: {a}");
                    break;
            }
        }

        return o;
    }

    private static int ParseInt(string text, string option)
    {
        if (int.TryParse(text, out int v)) return v;
        throw new OhScrcpyException($"选项 {option} 需要一个整数，收到: {text}");
    }
}

/// <summary>轻量性能计数：CPU 占用与工作集，供状态栏显示。</summary>
internal static class PerformanceCounter
{
    private static DateTime _lastSample = DateTime.MinValue;
    private static TimeSpan _lastCpu = TimeSpan.Zero;

    public readonly record struct Snapshot(double CpuPercent, double WorkingSetMb);

    public static Snapshot Capture()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var now = DateTime.UtcNow;
            var cpuTime = proc.TotalProcessorTime;

            double cpu = 0;
            if (_lastSample != DateTime.MinValue)
            {
                double wall = (now - _lastSample).TotalSeconds;
                double busy = (cpuTime - _lastCpu).TotalSeconds;
                if (wall > 0)
                    cpu = Math.Clamp(busy / (wall * Environment.ProcessorCount) * 100.0, 0, 100);
            }

            _lastSample = now;
            _lastCpu = cpuTime;

            return new Snapshot(cpu, proc.WorkingSet64 / (1024.0 * 1024.0));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            return new Snapshot(0, 0);
        }
    }
}
