using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace OhScrcpyDesktop;

/// <summary>
/// 主窗口：Windows Terminal 风格的标签式投屏。
///
/// 交互模型（纯 UI，不依赖命令行参数）：
///   · 左上角「+」→ 下拉列出在线设备 → 选中即新建一个标签并开始投屏
///   · 每个标签 = 一台设备；点标签切换，点「✕」关闭并清理设备端
///   · 下方大区域显示当前标签的投屏画面
///   · 键盘/鼠标直接转发到当前标签对应的设备
/// </summary>
public partial class MainWindow : Window
{
    private readonly AppOptions _options;
    private readonly ObservableCollection<CastSession> _sessions = new();
    private readonly Dictionary<CastSession, CastView> _views = new();

    private CastSession? _active;
    private DispatcherTimer? _renderTimer;
    private bool _devicesRefreshing;
    /// <summary>正在按 16:9 精修窗口，抑制 SizeChanged 里的重复处理。</summary>

    public MainWindow(AppOptions options)
    {
        _options = options;
        InitializeComponent();

        ApplyWindowIcon();

        TabItems.ItemsSource = _sessions;

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
        StateChanged += OnWindowStateChanged;

        PreviewKeyDown += OnWindowKeyDown;
        PreviewKeyUp += OnWindowKeyUp;
        Deactivated += (_, _) =>
        {
            ActiveView?.ReleaseAllDeviceKeys();
            // 窗口失活时收起设备下拉，避免它一直浮在其他程序上面
            if (DevicePopup is not null) DevicePopup.IsOpen = false;
        };

        // 点窗口任意位置都收起设备下拉（点 Popup 内部不会走到这里，
        // 因为 Popup 有独立的内容宿主；它是 StaysOpen=True 的）
        PreviewMouseDown += (_, e) =>
        {
            if (DevicePopup is not { IsOpen: true }) return;
            if (e.OriginalSource is not DependencyObject d) return;
            if (IsInsidePopup(d)) return;
            // 点「+」按钮时交给 Click 做「再点一次关掉」的切换，这里不插手
            var button = FindAncestor<Button>(d);
            if (button is not null && ReferenceEquals(button, NewTabButton)) return;
            DevicePopup.IsOpen = false;
        };

        // 无边框窗口：接管边缘缩放 + 标题栏拖动 + DWM 阴影
        _chrome = new WindowChromeHelper
        {
            // 标题栏拖动交给系统（HTCAPTION），这样拖动、双击最大化、Aero Snap
            // 全部由 DWM 原生处理，比在 WPF 里调 DragMove 可靠得多。
            // 但必须让宿主管住「哪些点属于交互控件」，否则标签和按钮点不动。
            IsInteractivePoint = IsOverInteractiveCaptionElement
        };
        _chrome.Attach(this);
    }

    private readonly WindowChromeHelper _chrome;

    /// <summary>
    /// 屏幕坐标点是否落在标题栏的可交互控件（标签 / 加号 / 窗口按钮）上。
    /// 由 WindowChromeHelper 的 WM_NCHITTEST 调用，返回值决定是给系统拖动
    /// 还是放行给 WPF 做命中测试。
    /// </summary>
    private bool IsOverInteractiveCaptionElement(int screenX, int screenY)
    {
        if (TitleBar is null) return false;

        try
        {
            var clientPoint = PointFromScreen(new Point(screenX, screenY));

            // 标题栏里的所有按钮（含 +、✕、窗口按钮）
            foreach (var button in FindAllButtons(TitleBar))
            {
                if (!button.IsVisible) continue;
                var p = button.TranslatePoint(new Point(0, 0), this);
                if (clientPoint.X >= p.X && clientPoint.X <= p.X + button.ActualWidth &&
                    clientPoint.Y >= p.Y && clientPoint.Y <= p.Y + button.ActualHeight)
                    return true;
            }

            // 标签本体（点它要切换，不能拖窗口）
            if (TabItems is not null)
            {
                var p = TabItems.TranslatePoint(new Point(0, 0), this);
                if (clientPoint.X >= p.X && clientPoint.X <= p.X + TabItems.ActualWidth &&
                    clientPoint.Y >= p.Y && clientPoint.Y <= p.Y + TabItems.ActualHeight)
                    return true;
            }
        }
        catch (InvalidOperationException)
        {
            // 窗口尚未完成布局，按标题栏处理
        }

        return false;
    }

    private static IEnumerable<Button> FindAllButtons(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b) yield return b;
            foreach (var nested in FindAllButtons(child)) yield return nested;
        }
    }

    /// <summary>
    /// 设置窗口图标。
    ///
    /// exe 的图标由 csproj 的 ApplicationIcon 提供（资源管理器/任务栏用），
    /// 但窗口自己（标题栏、Alt+Tab）还要单独给 Window.Icon，否则会显示默认的
    /// 白纸图标。这里从程序集资源加载 256px 版本。
    /// </summary>
    private void ApplyWindowIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app-256.png", UriKind.Absolute);
            var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                uri,
                System.Windows.Media.Imaging.BitmapCreateOptions.None,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count > 0)
                Icon = decoder.Frames[0];
        }
        catch (Exception ex)
        {
            Log.Debug("[ui] 加载窗口图标失败: " + ex.Message);
        }
    }

    // ── 自定义标题栏 ─────────────────────────────────────────────────────────
    /// <summary>
    /// 标题栏拖动窗口；双击切换最大化。
    ///
    /// 注意事件源：标题栏里叠了 Border → Grid → StackPanel → 标签/按钮，
    /// 点在哪个元素上 OriginalSource 就是哪个。所以不能用 e.OriginalSource 判类型，
    /// 必须向上遍历可视树找到最近的「可交互控件」（Button / 标签 Border），
    /// 只有确实点在空白处才启动拖动 —— 否则点标签、点 + 都会被当成拖窗口。
    /// </summary>
    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 点在按钮上：交给按钮自己处理
        if (e.OriginalSource is DependencyObject src && FindAncestor<Button>(src) is not null)
            return;

        // 点在标签上：交给标签自己处理（切换/关闭）
        if (e.OriginalSource is DependencyObject src2 && FindAncestorByName(src2, "tab") is not null)
            return;

        if (e.ClickCount == 2)
        {
            WindowChromeHelper.ToggleMaximize(this);
            e.Handled = true;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed) return;

        try
        {
            // 最大化状态下拖动应先还原（Windows 惯例）
            if (WindowState == WindowState.Maximized)
            {
                // 记录鼠标在窗口中的相对位置，还原后让标题栏仍停在鼠标下
                var pos = e.GetPosition(this);
                WindowState = WindowState.Normal;
                // 还原后窗口变小，需要把窗口挪到鼠标所在位置
                Left = PointToScreen(new Point(0, 0)).X - (pos.X * VisualTreeHelper.GetDpi(this).DpiScaleX);
                Top = PointToScreen(new Point(0, 0)).Y - (pos.Y * VisualTreeHelper.GetDpi(this).DpiScaleY);
            }
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标已经松开（极快点击）时会抛，忽略
        }
    }

    /// <summary>向上查找指定名字的元素（标签用的是 Border x:Name="tab"）。</summary>
    private static FrameworkElement? FindAncestorByName(DependencyObject? node, string name)
    {
        while (node is not null)
        {
            if (node is FrameworkElement fe && fe.Name == name) return fe;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
        => WindowChromeHelper.ToggleMaximize(this);

    private void OnCloseWindowClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>最大化时换成「还原」图标，并去掉外圈边框。</summary>
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == WindowState.Maximized;
        if (MaximizeButton is not null)
            MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        if (RootBorder is not null)
            RootBorder.BorderThickness = maximized ? new Thickness(0) : new Thickness(1);
    }

    /// <summary>判断某个元素是否位于设备下拉内部。</summary>
    private bool IsInsidePopup(DependencyObject node)
    {
        if (DeviceListPanel is null) return false;
        while (node is not null)
        {
            if (ReferenceEquals(node, DeviceListPanel)) return true;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return false;
    }

    private void ToggleDevicePopup()
    {
        if (DevicePopup.IsOpen)
        {
            DevicePopup.IsOpen = false;
            return;
        }
        _ = ShowDeviceMenuAsync();
    }

    private CastView? ActiveView
        => _active is not null && _views.TryGetValue(_active, out var v) ? v : null;

    // ── 生命周期 ─────────────────────────────────────────────────────────────
    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(8)   // ~120Hz 轮询，有帧就画
        };
        _renderTimer.Tick += OnRenderTick;
        _renderTimer.Start();


        UpdateEmptyState();

        // 窗口尺寸：粗算一次立刻生效，布局完成后按实测客户区多轮精修到 16:9
        ScheduleWindowFit();
    }

    /// <summary>
    /// 窗口初始尺寸：让**画面区**严格保持 16:9（1920x1080 正好铺满、无黑边），
    /// 同时装得进屏幕。
    ///
    /// 关键点：Window.Width/Height 是**整个窗口**的尺寸（逻辑像素），而标题栏还占
    /// 34 DIP。所以不能直接把窗口设成 16:9 —— 那样画面区会比 16:9 更扁。
    /// 正确做法：以「画面区 16:9」为目标解方程
    ///     Width  = contentW
    ///     Height = contentW * 9/16 + captionH
    /// 再按工作区上限收敛。
    /// </summary>
    /// <summary>
    /// 打开时把窗口调成「画面区正好 16:9」并居中。
    ///
    /// 为什么需要多轮：WPF 的 Window.Width/Height 是窗口外框尺寸，而
    /// 画面区 = 客户区 − 标题栏，客户区 = 外框 − 边框。边框宽度随 DPI 和
    /// 无边框窗口的实现方式变化，硬算容易差几个像素。这里用「量一次 → 修正一次」
    /// 迭代两轮，实测能把画面区比例收到 16:9 的千分位以内。
    /// </summary>
    private void ScheduleWindowFit()
    {
        // 首轮：粗算（不依赖实测值，保证窗口一出现就在合理大小）
        FitWindowToScreen();

        // 第二/三轮：等布局完成后按实测客户区精修
        Dispatcher.BeginInvoke(() => RefineTo169(iterations: 2), DispatcherPriority.Background);
    }

    private void FitWindowToScreen()
    {
        var work = SystemParameters.WorkArea;   // 逻辑像素
        if (work.Width <= 0 || work.Height <= 0) return;

        const double captionH = 34;
        const double frameH = 2;

        double maxW = work.Width * 0.94;
        double maxH = work.Height * 0.94;

        // 高度优先，再按 16:9 推宽度
        double contentH = maxH - captionH - frameH;
        if (contentH < 120) contentH = 120;
        double contentW = contentH * 16.0 / 9.0;

        if (contentW > maxW)
        {
            contentW = maxW;
            contentH = contentW * 9.0 / 16.0;
        }

        Width = Math.Max(MinWidth, contentW);
        Height = Math.Max(MinHeight, contentH + captionH + frameH);

        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top + (work.Height - Height) / 2;
    }

    /// <summary>
    /// 按实测客户区把画面区精修到 16:9。每轮量一次、改一次，多轮收敛。
    ///
    /// 用 Win32 SetWindowPos 而不是 WPF 的 Width/Height：无边框窗口下 WPF 的
    /// Width/Height 会再经过一层 DPI 换算，赋值后实际客户区往往差几十像素。
    /// GetClientRect / GetWindowRect / SetWindowPos 三者都工作在**物理像素**，
    /// 单位一致，不会出现「算出来 2350 实际变 1175」这种二次缩放问题。
    /// </summary>
    private void RefineTo169(int iterations)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (!GetClientRect(hwnd, out var client) || client.Right <= 0 || client.Bottom <= 0) return;
        if (!GetWindowRect(hwnd, out var windowRect)) return;

        int frameW = (windowRect.Right - windowRect.Left) - client.Right;
        int frameH = (windowRect.Bottom - windowRect.Top) - client.Bottom;

        // 标题栏物理高度 = 34 DIP × DPI。GetClientRect 给的是物理像素，
        // 这里必须换算成物理像素，否则比例会差一个 DPI 倍数。
        double scale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        int captionPx = (int)Math.Round(34 * scale);

        int areaH = client.Bottom - captionPx;
        if (areaH <= 0) return;

        int wantAreaW = (int)Math.Round(areaH * 16.0 / 9.0);

        // 不超过工作区（工作区是逻辑像素，换算成物理再比）
        var work = SystemParameters.WorkArea;
        int workW = (int)Math.Round(work.Width * scale);
        int workH = (int)Math.Round(work.Height * scale);

        if (wantAreaW + frameW > workW)
        {
            wantAreaW = workW - frameW;
            areaH = (int)Math.Round(wantAreaW * 9.0 / 16.0);
        }
        if (areaH + captionPx + frameH > workH)
        {
            areaH = workH - captionPx - frameH;
            wantAreaW = (int)Math.Round(areaH * 16.0 / 9.0);
        }

        int newW = wantAreaW + frameW;
        int newH = areaH + captionPx + frameH;

        // 居中（全部物理像素）
        int workLeftPx = (int)Math.Round(work.Left * scale);
        int workTopPx = (int)Math.Round(work.Top * scale);
        int x = workLeftPx + (workW - newW) / 2;
        int y = workTopPx + (workH - newH) / 2;

        // 关键：SetWindowPos 只改 Win32 尺寸，WPF 的 Width/Height 仍是旧值，
        // 下次布局会把它改回去（实测紧接着就弹回 1187x707）。
        // 所以两处一起设：WPF 属性（逻辑像素）+ SetWindowPos（物理像素），
        // 两者数值等价，避免互相抵消。
        Width = newW / scale;
        Height = newH / scale;
        SetWindowPos(hwnd, IntPtr.Zero, x, y, newW, newH,
                     SWP_NOZORDER | SWP_NOACTIVATE);

        // 立刻验证是否生效（SetWindowPos 是同步的）
        GetWindowRect(hwnd, out var after);
        Log.Debug($"[ui] Refine({iterations}): 目标 {newW}x{newH} @ ({x},{y}) " +
                  $"实际 {after.Right - after.Left}x{after.Bottom - after.Top} " +
                  $"rect=({after.Left},{after.Top})");

        if (iterations > 1)
            Dispatcher.BeginInvoke(() => RefineTo169(iterations - 1), DispatcherPriority.Background);
        else
            Log.Info($"[ui] 窗口已收敛到 16:9（画面区 {wantAreaW}x{areaH} 物理像素）");
    }

    private const int SWP_NOZORDER = 0x0004;
    private const int SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _renderTimer?.Stop();

        foreach (var view in _views.Values) view.Release();
        _views.Clear();

        // 每个会话的 Dispose 内部会把设备端清理丢到后台线程，这里只做解绑
        foreach (var s in _sessions.ToArray()) s.Dispose();
        _sessions.Clear();

        Log.Shutdown();
    }

    // ── 新建标签 / 设备下拉 ──────────────────────────────────────────────────
    private async void OnNewTabClick(object sender, RoutedEventArgs e)
    {
        // 再点一次收起
        if (DevicePopup.IsOpen)
        {
            DevicePopup.IsOpen = false;
            return;
        }
        Log.Debug("[ui] 点击 +，刷新设备列表");
        await ShowDeviceMenuAsync();
    }
    /// <summary>
    /// 弹出设备选择下拉。
    ///
    /// 用 Popup + 手工构建列表项，而不是 ContextMenu：ContextMenu 是独立弹出窗口，
    /// 会抢键盘焦点、和「按键转发给设备」互相打架；把 MenuItem 样式套到 Separator
    /// 上还会直接抛异常导致菜单弹不出来。自己搭 Popup 最可控。
    /// </summary>
    private async Task ShowDeviceMenuAsync()
    {
        if (_devicesRefreshing) return;
        _devicesRefreshing = true;

        BuildPopupContent_Loading();
        DevicePopup.IsOpen = true;

        try
        {
            SetStatusLeft("正在刷新设备列表…");

            List<DeviceInfo> devices;
            try
            {
                devices = await Task.Run(SafeListDevices);
            }
            catch (Exception ex)
            {
                Log.Error("[devices] 枚举失败: " + ex.Message);
                BuildPopupContent_Message("hdc 不可用：" + FirstLine(ex.Message), offerRescan: true);
                SetStatusLeft("hdc 不可用");
                return;
            }

            if (devices.Count == 0)
            {
                BuildPopupContent_Message("未发现在线设备", offerRescan: true);
                SetStatusLeft("未发现在线设备 · 请确认已连接（hdc list targets）");
                return;
            }

            BuildPopupContent_Devices(devices);
            SetStatusLeft($"发现 {devices.Count} 台设备，选择一台开始投屏");
        }
        finally
        {
            _devicesRefreshing = false;
        }
    }

    private void BuildPopupContent_Loading()
    {
        DeviceListPanel.Children.Clear();
        DeviceListPanel.Children.Add(MakePopupLabel("正在刷新设备列表…"));
    }

    private void BuildPopupContent_Message(string message, bool offerRescan)
    {
        DeviceListPanel.Children.Clear();
        DeviceListPanel.Children.Add(MakePopupLabel(message));
        if (offerRescan)
        {
            DeviceListPanel.Children.Add(MakeSeparator());
            DeviceListPanel.Children.Add(MakePopupButton("重新扫描", () => _ = ShowDeviceMenuAsync()));
        }
    }

    private void BuildPopupContent_Devices(List<DeviceInfo> devices)
    {
        DeviceListPanel.Children.Clear();

        var opened = new HashSet<string>(_sessions.Select(s => s.Serial), StringComparer.Ordinal);

        foreach (var d in devices)
        {
            bool already = opened.Contains(d.Serial);
            string serial = d.Serial;
            var row = MakePopupButton(
                serial + (already ? "   （已打开）" : ""),
                already ? null : () => OpenSession(serial),
                statusColor: already ? "#FF3DD56C" : "#FF8A8A8A");
            DeviceListPanel.Children.Add(row);
        }

        DeviceListPanel.Children.Add(MakeSeparator());
        DeviceListPanel.Children.Add(MakePopupButton("重新扫描", () => _ = ShowDeviceMenuAsync(), statusColor: null));
    }

    private static TextBlock MakePopupLabel(string text)
    {
        return new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x8A, 0x8A)),
            FontSize = 12,
            Margin = new Thickness(12, 10, 12, 10),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
    }

    private static Border MakeSeparator()
    {
        return new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
            Margin = new Thickness(8, 4, 8, 4)
        };
    }

    /// <summary>下拉里的一行：状态点 + 文本，整行可点，悬停高亮。</summary>
    private Border MakePopupButton(string text, Action? onClick, string? statusColor = "#FF8A8A8A")
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (statusColor is not null)
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                Margin = new Thickness(0, 0, 9, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = (Brush)new BrushConverter().ConvertFromString(statusColor)!
            };
            Grid.SetColumn(dot, 0);
            grid.Children.Add(dot);
        }

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(onClick is null
                ? Color.FromRgb(0x6A, 0x6A, 0x6A)
                : Color.FromRgb(0xCC, 0xCC, 0xCC))
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        var border = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 8, 12, 8),
            Background = Brushes.Transparent,
            Child = grid,
            Cursor = onClick is null ? Cursors.Arrow : Cursors.Hand
        };

        if (onClick is not null)
        {
            border.MouseEnter += (_, _) =>
                border.Background = new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D));
            border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
            border.MouseLeftButtonUp += (_, _) =>
            {
                DevicePopup.IsOpen = false;
                onClick();
            };
        }

        return border;
    }

    private static List<DeviceInfo> SafeListDevices()
    {
        try
        {
            return DeviceSession.ListDevices();
        }
        catch (OhScrcpyException) when (!DeviceSession.IsHdcAvailable())
        {
            throw new OhScrcpyException("找不到 hdc，请确认已安装并在 PATH 中");
        }
    }

    // ── 会话管理 ─────────────────────────────────────────────────────────────
    private CastSession OpenSession(string serial)
    {
        // 同一设备已经有标签就只切换过去
        var existing = _sessions.FirstOrDefault(s => s.Serial == serial);
        if (existing is not null)
        {
            Activate(existing);
            return existing;
        }

        var session = new CastSession(serial, _options);
        _sessions.Add(session);

        var view = new CastView();
        view.Attach(session);
        view.RetryRequested += v =>
        {
            if (v.Session is not null) _ = RestartSessionAsync(v.Session);
        };
        _views[session] = view;

        // 视图叠放：只显示活动页
        view.Visibility = Visibility.Collapsed;
        ViewHost.Children.Add(view);

        session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CastSession.State) && session.State == SessionState.Error)
                SetStatusLeft($"{session.Serial} 连接失败");
        };

        // 设备重启/拔线/关机 → 自动关掉这个标签（否则画面定格、后台无限重连）
        session.DeviceLost += s => OnSessionDeviceLost(s);

        Activate(session);
        UpdateEmptyState();

        Log.Info($"[ui] 新建标签: {serial}");
        _ = session.ConnectAsync();
        return session;
    }

    private void Activate(CastSession session)
    {
        if (ReferenceEquals(_active, session))
        {
            ActiveView?.FocusInput();
            return;
        }

        ActiveView?.ReleaseAllDeviceKeys();
        if (_active is not null) _active.IsActive = false;

        _active = session;
        session.IsActive = true;

        foreach (var (s, v) in _views)
            v.Visibility = ReferenceEquals(s, session) ? Visibility.Visible : Visibility.Collapsed;

        ActiveView?.FocusInput();
        UpdateEmptyState();
    }

    private async Task RestartSessionAsync(CastSession session)
    {
        Log.Info($"[ui] 重试连接: {session.Serial}");
        SetStatusLeft($"正在重连 {session.Serial}…");
        await session.ConnectAsync();
    }

    /// <summary>
    /// 某个会话报告设备已离线：自动关掉它的标签。
    ///
    /// 为什么要自动关而不是留着显示「设备已断开」：
    ///   · 设备重启后抽象的 socket 名字会换，旧标签永远连不回来，留着只会误导；
    ///   · 用户重新接上设备后从「+」再开一个标签是明确、可预期的动作。
    ///
    /// 事件可能来自后台线程（DeviceWatcher 的循环），必须切回 UI 线程；
    /// 并且用 BeginInvoke 延后一拍 —— 直接在事件回调里拆标签，
    /// 有可能和该会话自己正在收尾的调用栈（Dispose → 清理线程）交叉。
    /// </summary>
    private void OnSessionDeviceLost(CastSession session)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => OnSessionDeviceLost(session)));
            return;
        }

        if (!_sessions.Contains(session)) return;   // 已经被用户手工关掉了

        Log.Info($"[ui] {session.Serial} 已离线，自动关闭标签");
        SetStatusLeft($"{session.Serial} 已断开，标签已自动关闭");

        CloseSession(session);

        // 没有标签剩下了：把「设备已断开」这个结果留在标题上几秒，
        // 让用户知道标签是被系统关掉的，而不是自己手滑点没的。
        if (_sessions.Count == 0)
            SetStatusLeft($"设备 {session.Serial} 已断开 · 点击 + 重新连接");
    }

    private void OnCloseTabClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not CastSession session) return;
        CloseSession(session);
    }

    private void CloseSession(CastSession session)
    {
        Log.Info($"[ui] 关闭标签: {session.Serial}");

        if (_views.Remove(session, out var view))
        {
            view.Release();
            ViewHost.Children.Remove(view);
        }

        int index = _sessions.IndexOf(session);
        _sessions.Remove(session);

        if (ReferenceEquals(_active, session))
        {
            _active = null;
            // 优先选原位置的下一个，没有就选上一个
            if (_sessions.Count > 0)
            {
                int next = Math.Min(index, _sessions.Count - 1);
                Activate(_sessions[next]);
            }
        }

        session.Dispose();
        UpdateEmptyState();
    }

    private void OnTabMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) is not null) return;
        if (sender is FrameworkElement fe && fe.DataContext is CastSession session)
        {
            Activate(session);
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T t) return t;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private void UpdateEmptyState()
    {
        bool empty = _sessions.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty) SetStatusLeft("就绪 · 点击 + 选择设备");
    }

    // ── 渲染循环 ─────────────────────────────────────────────────────────────
    private void OnRenderTick(object? sender, EventArgs e)
    {
        // 只渲染当前活动标签，后台标签不占 CPU
        var view = ActiveView;
        if (view?.Session is not { } session) return;
        session.TryRender();
    }

    // ── 状态提示 ─────────────────────────────────────────────────────────────
    // 不再有底部状态栏：设备的实时数据（分辨率/解码方式/CPU/内存）不再常驻显示，
    // 需要的日志里都有。这里只把一次性提示反映到窗口标题上，不占布局空间。
    private void SetStatusLeft(string text)
    {
        string title = string.IsNullOrWhiteSpace(text) ? "ohscrcpy" : $"ohscrcpy — {text}";
        if (Title != title) Title = title;
        Log.Debug("[ui] " + text);
    }

    // ── 键盘（窗口级，转发给当前标签）─────────────────────────────────────
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        // 快捷键：Ctrl+T 新设备、Ctrl+W 关标签、Ctrl+Tab 切换、Ctrl+S 截图
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            switch (e.Key)
            {
                case Key.T:
                    _ = ShowDeviceMenuAsync();
                    e.Handled = true;
                    return;
                case Key.W:
                    if (_active is not null) CloseSession(_active);
                    e.Handled = true;
                    return;
                case Key.Tab:
                    CycleTab((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
                    e.Handled = true;
                    return;
                case Key.S:
                    _ = SaveScreenshotAsync();
                    e.Handled = true;
                    return;
                case Key.L:
                    ExportLog();
                    e.Handled = true;
                    return;
            }
        }

        // Ctrl+数字 跳到第 N 个标签
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
            e.Key is >= Key.D1 and <= Key.D9)
        {
            int idx = e.Key - Key.D1;
            if (idx < _sessions.Count)
            {
                Activate(_sessions[idx]);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape && !_options.KeepEscForDevice)
        {
            Close();
            e.Handled = true;
            return;
        }

        ActiveView?.HandleKeyDown(e);
    }

    private void OnWindowKeyUp(object sender, KeyEventArgs e)
    {
        ActiveView?.HandleKeyUp(e);
    }

    private void CycleTab(int delta)
    {
        if (_sessions.Count < 2) return;
        int i = _active is null ? 0 : _sessions.IndexOf(_active);
        int next = ((i + delta) % _sessions.Count + _sessions.Count) % _sessions.Count;
        Activate(_sessions[next]);
    }

    // ── 导出日志 ─────────────────────────────────────────────────────────────
    /// <summary>
    /// 导出内存日志到用户选定的文件。标题栏按钮和 Ctrl+L 都走这里。
    ///
    /// 日志平时只在内存里（不主动写盘），所以「导出」是唯一的落盘途径 ——
    /// 路径交给保存对话框，用户自己决定放哪，不用猜默认位置。
    /// </summary>
    private void OnExportLogClick(object sender, RoutedEventArgs e) => ExportLog();

    private void ExportLog()
    {
        // 导出当前标签对应的设备日志；没有标签时导出全部
        string? serial = _active?.Serial;

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 ohscrcpy 日志",
            FileName = serial is null
                ? $"ohscrcpy-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
                : $"ohscrcpy-{serial}-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            DefaultExt = ".txt",
            AddExtension = true
        };

        if (dialog.ShowDialog() != true) return;

        string? error = Log.ExportTo(dialog.FileName, serial);
        if (error is null)
        {
            Log.Info($"[ui] 日志已导出: {dialog.FileName}");
            SetStatusLeft("日志已导出: " + dialog.FileName);
            MessageBox.Show(this, "日志已保存到：\n" + dialog.FileName, "导出成功",
                            MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            Log.Error("[ui] 导出日志失败: " + error);
            MessageBox.Show(this, "导出失败：" + error, "导出失败",
                            MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── 截图 ─────────────────────────────────────────────────────────────────
    private async Task SaveScreenshotAsync()
    {
        var bitmap = _active?.Renderer.Bitmap;
        if (bitmap is null)
        {
            SetStatusLeft("当前没有画面可保存");
            return;
        }

        string dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ohscrcpy");
        System.IO.Directory.CreateDirectory(dir);
        string path = System.IO.Path.Combine(dir,
            $"ohscrcpy-{_active!.Serial}-{DateTime.Now:yyyyMMdd-HHmmss}.png");

        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));

            await Task.Run(() =>
            {
                using var fs = new System.IO.FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write);
                encoder.Save(fs);
            });

            Log.Info($"[shot] 已保存 {path}");
            SetStatusLeft($"截图已保存: {path}");
        }
        catch (Exception ex)
        {
            Log.Error($"[shot] 保存失败: {ex.Message}");
            SetStatusLeft("截图保存失败: " + ex.Message);
        }
    }

    // ── 状态提示 ─────────────────────────────────────────────────────────────
    private static string FirstLine(string s)
    {
        int i = s.IndexOf('\n');
        return (i >= 0 ? s[..i] : s).Trim();
    }
}
