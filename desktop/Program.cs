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

        Log.Startup(null);

        AppOptions? options;
        try
        {
            options = AppOptions.Parse(args);
        }
        catch (OhScrcpyException ex)
        {
            Console.Error.WriteLine(ex.Message);
            ShowFatal(ex.Message);
            return 2;
        }

        if (options is null) return 0;   // --help

        Log.Verbose = options.Verbose;
        HdcRunner.Executable = options.HdcPath;
        EmbeddedAssets.CleanupStale();

        var app = new Application
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose
        };

        var window = new MainWindow(options);
        app.MainWindow = window;

        app.Startup += (_, _) =>
        {
            window.Show();
            window.Activate();
        };

        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Error("[app] 未处理异常: " + e.Exception);
            e.Handled = true;
            ShowFatal("程序遇到未处理的错误：\n" + e.Exception.Message + "\n\n详细信息见日志。");
        };

        try
        {
            return app.Run();
        }
        catch (Exception ex)
        {
            Log.Error("[app] 致命错误: " + ex);
            return 1;
        }
        finally
        {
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
