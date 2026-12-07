using System;
using System.IO;
using System.Windows;

namespace OhScrcpyDesktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 必须在任何 Window 创建前声明 Per-Monitor DPI 感知，
        // 否则画面会被系统按 150% 放大而发虚
        DpiHelper.EnablePerMonitorDpiAwareness();

        // ── 日志：默认就开，写在 exe 同目录的 ohscrcpy.log ──────────────────
        //
        // 这里只**开始缓冲**，不立刻建文件。理由：用户可能加 --no-log / --log-dir，
        // 若此刻就在默认位置建文件，会留下一个多余的空日志（实测确实如此）。
        // 参数解析完再调用 Log.Startup 决定最终目标，然后把缓冲一次性写进去。
        Log.BeginBuffered();

        Log.Info($"[app] 启动，参数 {args.Length} 个" + (args.Length > 0 ? ": " + string.Join(' ', args) : ""));

        AppOptions? options;
        bool parseFailed = false;
        try
        {
            options = AppOptions.Parse(args);
        }
        catch (Exception ex)
        {
            // 参数错误也要进日志 —— 这类问题最容易被用户忽略
            Log.Error("[app] 参数解析失败", ex);
            parseFailed = true;
            options = null;

            // 解析失败：用默认路径落盘，保证这次失败有记录
            try
            {
                Log.Startup(null);
                Log.FlushBufferedTo();
            }
            catch (Exception) { }

            Console.Error.WriteLine(ex.Message);
            ShowFatal(ex.Message + "\n\n详细日志：" + (Log.CurrentFile ?? "（无法写入文件）"));
            Log.Shutdown();
            return 2;
        }

        if (options is null) return 0;   // --help

        // 日志默认**不写文件**：只留内存 + 控制台。
        // 需要落盘时由用户主动「导出日志」（Ctrl+L / 画面上的按钮），或
        // 显式加 --log / --log-dir 在启动时就开始写。
        //
        // 无论有没有文件都要结束缓冲：缓冲期的条目只进了 _buffer，没进
        // 文件但也**已经进了内存队列**（Write 里两者都写），所以这里必须调用
        // 一次让 _buffering 归位，否则后续日志会一直往 _buffer 里堆。
        try { Log.FlushBufferedTo(); } catch (Exception) { }

        Log.Verbose = options.Verbose;
        Log.Info(Log.CurrentFile is not null
            ? $"[app] 日志文件: {Log.CurrentFile}"
            : "[app] 日志仅保存在内存中（需要时用「导出日志」保存）");

        HdcRunner.Executable = options.HdcPath;

        // 资源自检：确认 exe 同目录里有 ohscrcpy / ffmpeg.exe。
        // 放在这里而不是等首次连接，是为了让「缺文件」在日志开头就暴露，
        // 而不是伪装成一条难懂的连接失败。
        try
        {
            EmbeddedAssets.VerifyLayout();
        }
        catch (Exception ex)
        {
            Log.Warn("[app] 资源自检异常: " + ex.Message);
        }

        var app = new Application
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose
        };

        MainWindow window;
        try
        {
            window = new MainWindow(options);
        }
        catch (Exception ex)
        {
            // 构造主窗口失败（缺资源、XAML 问题等）—— 这类失败以前只会弹一个
            // 没有上下文的框，现在连堆栈都进日志。
            Log.Error("[app] 创建主窗口失败", ex);
            ShowFatal("程序初始化失败：\n" + ex.Message +
                      "\n\n详细日志：" + (Log.CurrentFile ?? "（无法写入文件）"));
            Log.Shutdown();
            return 3;
        }

        app.MainWindow = window;

        app.Startup += (_, _) =>
        {
            try
            {
                window.Show();
                window.Activate();
                Log.Info("[app] 主窗口已显示");
            }
            catch (Exception ex)
            {
                Log.Error("[app] 显示主窗口失败", ex);
                ShowFatal("无法显示窗口：\n" + ex.Message +
                          "\n\n详细日志：" + (Log.CurrentFile ?? "（无法写入文件）"));
            }
        };

        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Error("[app] 未处理异常", e.Exception);
            e.Handled = true;
            ShowFatal("程序遇到未处理的错误：\n" + e.Exception.Message +
                      "\n\n详细日志：" + (Log.CurrentFile ?? "（无法写入文件）"));
        };

        // 非 UI 线程的未处理异常（接收/解码线程）—— 后台线程崩掉时
        // 界面上只会表现为「画面不动」，没有这条日志根本查不出来。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("[app] 后台线程未处理异常",
                      e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "unknown"));
            if (e.IsTerminating)
            {
                ShowFatal("程序因未处理的错误而终止。\n\n详细日志：" +
                          (Log.CurrentFile ?? "（无法写入文件）"));
                Log.Shutdown();
            }
        };

        // 任务里未观察到的异常，至少记一笔
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("[app] 未观察的任务异常", e.Exception);
            e.SetObserved();
        };

        try
        {
            return app.Run();
        }
        catch (Exception ex)
        {
            Log.Error("[app] 致命错误", ex);
            ShowFatal("程序异常退出：\n" + ex.Message +
                      "\n\n详细日志：" + (Log.CurrentFile ?? "（无法写入文件）"));
            return 1;
        }
        finally
        {
            Log.Info("[app] 退出");
            Log.Shutdown();
        }
    }

    private static void ShowFatal(string message)
    {
        try
        {
            MessageBox.Show(message, "ohscrcpy", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // 无 GUI 环境时忽略
        }
    }
}
