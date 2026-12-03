using System;
using System.Runtime.InteropServices;

namespace OhScrcpyDesktop;

/// <summary>
/// WPF 在高 DPI 缩放下默认按逻辑像素渲染，投屏画面会被系统放大 1.5 倍而发虚。
/// 必须在窗口创建前声明 Per-Monitor DPI Aware，才能拿到物理像素。
/// </summary>
internal static class DpiHelper
{
    [DllImport("shcore.dll")]
    private static extern int SetProcessDpiAwareness(int value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    public static void EnablePerMonitorDpiAwareness()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // 2 = PROCESS_PER_MONITOR_DPI_AWARE
            if (SetProcessDpiAwareness(2) == 0) return;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        try { SetProcessDPIAware(); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}
