using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OhScrcpyDesktop;

/// <summary>
/// 无边框窗口的窗口行为：拖动、双击最大化、边缘缩放、阴影。
///
/// WPF 的 WindowStyle=None 会丢掉全部原生窗口行为（拖动、Aero Snap、缩放、
/// 阴影），必须自己补。缩放这块最省事的做法不是手工算鼠标位置，而是把
/// 「非客户区命中测试」交还给系统 —— 用 WM_NCHITTEST 返回 HTLEFT/HTTOP 等，
/// 缩放、贴边、双击最大化全部由 DWM 原生完成，行为与普通窗口完全一致。
/// </summary>
internal sealed class WindowChromeHelper
{
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_NCACTIVATE = 0x0086;

    private const int HTCLIENT = 1;
    private const int HTCAPTION = 2;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;

    /// <summary>边缘可拖拽缩放的宽度（物理像素）。</summary>
    private const int ResizeBorder = 6;

    /// <summary>标题栏高度（物理像素），由 XAML 布局决定后回填。</summary>
    public double CaptionHeight { get; set; } = 36;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT pt);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    /// <summary>把窗口挂上消息钩子，接管命中测试。</summary>
    public void Attach(Window window)
    {
        var source = (HwndSource?)PresentationSource.FromVisual(window);
        if (source is null)
        {
            // 窗口还没创建句柄，等 SourceInitialized
            window.SourceInitialized += (_, _) =>
            {
                var s = (HwndSource?)PresentationSource.FromVisual(window);
                s?.AddHook(WndProc);
                EnableShadow(s);
            };
            return;
        }
        source.AddHook(WndProc);
        EnableShadow(source);
    }

    /// <summary>
    /// <summary>
    /// 让 DWM 接管边框并画阴影。
    ///
    /// 关键：margins 全部设为 -1（"sheet of glass"），表示整个客户区交给 DWM 合成。
    /// 配合 WM_NCCALCSIZE 把非客户区压成 0，就能得到「无边框但仍有 DWM 阴影 +
    /// Aero Snap」的窗口。
    ///
    /// 之前这里传的是 1（只延伸 1 像素），DWM 会在四周保留一圈**不可见边框**，
    /// 在窗口背景为深色时会被合成成 ~12px 的纯白边 —— 这就是用户反复看到的
    /// 「顶部白边」。改成 -1 后那圈边框彻底消失。
    /// </summary>
    private static void EnableShadow(HwndSource? source)
    {
        if (source is null) return;
        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        try { DwmExtendFrameIntoClientArea(source.Handle, ref margins); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_NCCALCSIZE:
                // 让非客户区为 0：整块窗口都是客户区，没有系统标题栏、没有边框，
                // 也就没有那条白边。缩放热区仍由下面的 WM_NCHITTEST 提供。
                //
                // ⚠ Windows 10 与 11 的行为差异（实测 Win10 上标题栏会多出一截）：
                //   返回 0 只是告诉系统「用默认的客户区矩形」，而默认矩形已经
                //   扣掉了标题栏高度。Win11 的 DWM 对无边框窗口更宽容，看起来
                //   正常；Win10 则会真的留出那段高度，导致内容被往下推。
                //
                //   正确做法是手动把客户区设为整个窗口矩形（wParam=TRUE 时
                //   lParam 指向 NCCALCSIZE_PARAMS，其 rgrc[0] 是建议客户区，
                //   改成整窗矩形后再返回 0 表示「我改过了，别再动」）。
                if (wParam != IntPtr.Zero)
                {
                    var ps = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(lParam);
                    // 保留系统给的位置（Left/Top），把右下角推到窗口边界
                    int keepLeft = ps.rgrc0.Left;
                    int keepTop = ps.rgrc0.Top;

                    if (GetWindowRect(hwnd, out var wr))
                    {
                        ps.rgrc0.Left = wr.Left;
                        ps.rgrc0.Top = wr.Top;
                        ps.rgrc0.Right = wr.Right;
                        ps.rgrc0.Bottom = wr.Bottom;
                    }
                    else
                    {
                        ps.rgrc0.Left = keepLeft;
                        ps.rgrc0.Top = keepTop;
                    }

                    Marshal.StructureToPtr(ps, lParam, false);
                    handled = true;
                    return IntPtr.Zero;
                }
                break;

            case WM_NCACTIVATE:
                // 防止窗口激活/失活时 DWM 重画非客户区（会闪一下标题栏）
                handled = true;
                return new IntPtr(1);

            case WM_NCHITTEST:
                var hit = HitTest(hwnd, lParam);
                if (hit != HTCLIENT)
                {
                    handled = true;
                    return new IntPtr(hit);
                }
                break;

            case WM_GETMINMAXINFO:
                // 无边框窗口最大化时会盖住任务栏，并让内容顶出屏幕 —— 按工作区修正
                FixMaximizedBounds(hwnd, lParam);
                handled = true;
                break;
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NCCALCSIZE_PARAMS
    {
        public RECT rgrc0;
        public RECT rgrc1;
        public RECT rgrc2;
        public IntPtr lppos;
    }

    private int HitTest(IntPtr hwnd, IntPtr lParam)
    {
        // lParam 低 16 位 = x，高 16 位 = y（屏幕坐标，有符号）
        int screenX = unchecked((short)(long)lParam);
        int screenY = unchecked((short)((long)lParam >> 16));

        if (!GetWindowRect(hwnd, out var windowRect)) return HTCLIENT;

        int x = screenX - windowRect.Left;
        int y = screenY - windowRect.Top;
        int width = windowRect.Right - windowRect.Left;
        int height = windowRect.Bottom - windowRect.Top;

        // 先判边缘（角优先，判定顺序影响角的可用性）
        bool left = x < ResizeBorder;
        bool right = x >= width - ResizeBorder;
        bool top = y < ResizeBorder;
        bool bottom = y >= height - ResizeBorder;

        if (top && left) return HTTOPLEFT;
        if (top && right) return HTTOPRIGHT;
        if (bottom && left) return HTBOTTOMLEFT;
        if (bottom && right) return HTBOTTOMRIGHT;
        if (left) return HTLEFT;
        if (right) return HTRIGHT;
        if (top) return HTTOP;
        if (bottom) return HTBOTTOM;

        // 标题栏区域：默认交给系统做拖动 / 双击最大化 / Aero Snap。
        // 但落在标签或按钮上时必须返回 HTCLIENT，否则这些控件点不动。
        double scale = GetDpiScale(hwnd);
        int captionPx = (int)Math.Round(CaptionHeight * scale);
        if (y < captionPx)
        {
            // 询问宿主：该点是否落在交互控件上（由 MainWindow 判断）
            if (IsInteractivePoint?.Invoke(screenX, screenY) == true)
                return HTCLIENT;
            return HTCAPTION;
        }

        return HTCLIENT;
    }

    /// <summary>
    /// 由宿主提供的回调：判断某个屏幕坐标是否落在标题栏的可交互控件（标签/按钮）上。
    /// 返回 true 时命中测试放行给 WPF，false 时按标题栏处理（可拖动窗口）。
    /// </summary>
    public Func<int, int, bool>? IsInteractivePoint { get; set; }

    private static double GetDpiScale(IntPtr hwnd)
    {
        try
        {
            var source = HwndSource.FromHwnd(hwnd);
            return source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        }
        catch { return 1.0; }
    }

    private void FixMaximizedBounds(IntPtr hwnd, IntPtr lParam)
    {
        var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);

        IntPtr monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (monitor == IntPtr.Zero) return;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref mi)) return;

        // 因为我们用 WM_NCCALCSIZE 把非客户区压成了 0，窗口没有系统边框，
        // 最大化时直接铺满工作区即可，不需要再补偿边框宽度（补偿反而会溢出）。
        info.ptMaxPosition.X = mi.rcWork.Left - mi.rcMonitor.Left;
        info.ptMaxPosition.Y = mi.rcWork.Top - mi.rcMonitor.Top;
        info.ptMaxSize.X = mi.rcWork.Right - mi.rcWork.Left;
        info.ptMaxSize.Y = mi.rcWork.Bottom - mi.rcWork.Top;

        Marshal.StructureToPtr(info, lParam, true);
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    /// <summary>切换最大化/还原。</summary>
    public static void ToggleMaximize(Window window)
    {
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    /// <summary>拖动窗口（标题栏非按钮区域按下时调用）。</summary>
    public static void DragMove(Window window)
    {
        try { window.DragMove(); }
        catch (InvalidOperationException)
        {
            // 鼠标已经松开（极快点击）时会抛，忽略即可
        }
    }
}
