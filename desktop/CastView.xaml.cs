using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OhScrcpyDesktop;

/// <summary>
/// 单个投屏标签的画面视图：显示解码帧，并把鼠标/键盘转发到这台设备。
/// 每个标签页持有一个实例，互不干扰（各自的按键状态、按下状态）。
/// </summary>
public partial class CastView : UserControl
{
    private CastSession? _session;

    // 输入状态（按标签独立）
    private bool _mousePressed;
    private readonly Dictionary<Key, int> _pressedKeys = new();
    private readonly HashSet<int> _deviceMods = new();

    public event Action<CastView>? RetryRequested;

    public CastView()
    {
        InitializeComponent();

        InputLayer.MouseMove += OnMouseMove;
        InputLayer.MouseLeftButtonDown += OnMouseDown;
        InputLayer.MouseLeftButtonUp += OnMouseUp;
        InputLayer.MouseWheel += OnMouseWheel;
        InputLayer.MouseRightButtonUp += OnRightButtonUp;

        // 日志面板开着时，新日志进来就刷新（限流，避免每帧都重排文本）
        Log.Written += OnLogWritten;
        Unloaded += (_, _) => Log.Written -= OnLogWritten;
    }

    private DateTime _lastLogRefresh = DateTime.MinValue;

    private void OnLogWritten(Log.LogEntry entry)
    {
        // 面板没开就不做任何事（绝大多数时间处于此状态）
        if (!_logExpanded || LogPanel.Visibility != Visibility.Visible) return;

        // 最多每 250ms 刷新一次：失败排查时日志量很小，但连接过程中
        // hdc 命令会连续产生多条，逐条刷新会让界面发卡。
        var now = DateTime.UtcNow;
        if ((now - _lastLogRefresh).TotalMilliseconds < 250) return;
        _lastLogRefresh = now;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefreshLogText));
            return;
        }
        RefreshLogText();
    }

    public CastSession? Session => _session;

    /// <summary>绑定到某个会话。传入 null 表示空标签。UI 线程调用。</summary>
    public void Attach(CastSession? session)    {
        if (ReferenceEquals(_session, session)) return;

        DetachCurrent();

        _session = session;
        if (session is null) return;

        session.PropertyChanged += OnSessionPropertyChanged;
        session.BitmapChanged += OnBitmapChanged;

        // 位图可能已经存在（切换标签回来时）
        if (session.Renderer.Bitmap is not null)
            ScreenImage.Source = session.Renderer.Bitmap;

        UpdateOverlay();
    }

    private void DetachCurrent()
    {
        if (_session is null) return;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        _session.BitmapChanged -= OnBitmapChanged;
        _session = null;
    }

    /// <summary>标签被关闭时调用：解绑并释放输入状态。</summary>
    public void Release()
    {
        ReleaseAllDeviceKeys();
        DetachCurrent();
        ScreenImage.Source = null;
    }

    // ── 会话事件 ─────────────────────────────────────────────────────────────
    private void OnBitmapChanged(WriteableBitmap bitmap)
    {
        // DecoderReady 从后台线程触发，这里统一切回 UI 线程
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ScreenImage.Source = bitmap);
            return;
        }
        ScreenImage.Source = bitmap;
    }

    private void OnSessionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnSessionPropertyChanged(sender, e));
            return;
        }

        if (e.PropertyName is nameof(CastSession.State)
            or nameof(CastSession.StatusText)
            or nameof(CastSession.ErrorDetail))
        {
            UpdateOverlay();
        }
    }

    private void UpdateOverlay()
    {
        var s = _session;
        if (s is null)
        {
            Overlay.Visibility = Visibility.Collapsed;
            LogPanel.Visibility = Visibility.Collapsed;
            return;
        }

        switch (s.State)
        {
            case SessionState.Streaming:
                Overlay.Visibility = Visibility.Collapsed;
                LogPanel.Visibility = Visibility.Collapsed;
                break;

            case SessionState.Error:
                Overlay.Visibility = Visibility.Visible;
                OverlayTitle.Text = "连接失败";
                OverlayDetail.Text = s.ErrorDetail ?? "";
                OverlayDetail.Visibility = string.IsNullOrEmpty(s.ErrorDetail)
                    ? Visibility.Collapsed : Visibility.Visible;
                OverlayProgress.Visibility = Visibility.Collapsed;
                RetryButton.Visibility = Visibility.Visible;
                // 失败时把执行日志摊开，用户不用再去翻文件
                ShowLogPanel();
                break;

            case SessionState.Closed:
                Overlay.Visibility = Visibility.Visible;
                OverlayTitle.Text = "会话已关闭";
                OverlayDetail.Visibility = Visibility.Collapsed;
                OverlayProgress.Visibility = Visibility.Collapsed;
                RetryButton.Visibility = Visibility.Collapsed;
                LogPanel.Visibility = Visibility.Collapsed;
                break;

            default: // Connecting
                Overlay.Visibility = Visibility.Visible;
                OverlayTitle.Text = s.StatusText;
                OverlayDetail.Visibility = Visibility.Collapsed;
                OverlayProgress.Visibility = Visibility.Visible;
                RetryButton.Visibility = Visibility.Collapsed;
                LogPanel.Visibility = Visibility.Collapsed;
                break;
        }
    }

    // ── 执行日志面板 ─────────────────────────────────────────────────────────
    private bool _logExpanded = true;

    private void ShowLogPanel()
    {
        _logExpanded = true;
        LogPanel.Visibility = Visibility.Visible;
        LogScroll.Visibility = Visibility.Visible;
        ToggleLogButton.Content = "隐藏";
        RefreshLogText();
    }

    /// <summary>
    /// 把内存日志渲染到面板里。
    ///
    /// 只取**本次会话相关**的条目：全局日志混着其它设备的连接记录（多标签并用时
    /// 会互相干扰），把别人的日志显示在当前标签上只会造成误导。判据是
    /// `[session:<serial>]` 前缀，外加不带 session 前缀的通用条目（[app]/[hdc]/[video]）。
    /// </summary>
    private void RefreshLogText()
    {
        var s = _session;
        if (s is null) return;

        string tag = $"[session:{s.Serial}]";
        var entries = Log.Snapshot();

        var sb = new System.Text.StringBuilder(entries.Count * 48);
        foreach (var e in entries)
        {
            // Debug 级噪音很大（每帧/每条 hdc），失败排查时反而碍事：
            // 只有 -v 模式才显示。Info 及以上始终显示。
            if (e.Level == LogLevel.Debug && !Log.Verbose) continue;

            bool mine = e.Message.Contains(tag, StringComparison.Ordinal);
            bool generic = !e.Message.Contains("[session:", StringComparison.Ordinal);
            if (!mine && !generic) continue;

            sb.AppendLine(e.ToString());
        }

        if (sb.Length == 0)
            sb.AppendLine("（没有可显示的执行日志）");

        LogText.Text = sb.ToString();

        // 自动滚到最新一行，用户看到的就是「最后错在哪」
        LogScroll.ScrollToEnd();
    }

    private void OnToggleLogClick(object sender, RoutedEventArgs e)
    {
        _logExpanded = !_logExpanded;
        LogScroll.Visibility = _logExpanded ? Visibility.Visible : Visibility.Collapsed;
        ToggleLogButton.Content = _logExpanded ? "隐藏" : "展开";
    }

    private void OnExportLogClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 ohscrcpy 日志",
            FileName = _session is null
                ? $"ohscrcpy-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
                : $"ohscrcpy-{_session.Serial}-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
            DefaultExt = ".txt",
            AddExtension = true
        };

        if (dialog.ShowDialog() != true) return;

        string? error = Log.ExportTo(dialog.FileName, _session?.Serial);
        // 用 Window.GetWindow(this) 而不是直接传 this：MessageBox.Show 的
        // 带 owner 重载要的是 Window，UserControl 不是。
        var owner = Window.GetWindow(this);

        if (error is null)
        {
            Log.Info($"[ui] 日志已导出: {dialog.FileName}");
            if (owner is not null)
                MessageBox.Show(owner, "日志已保存到：\n" + dialog.FileName, "导出成功",
                                MessageBoxButton.OK, MessageBoxImage.Information);
            else
                MessageBox.Show("日志已保存到：\n" + dialog.FileName, "导出成功",
                                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            if (owner is not null)
                MessageBox.Show(owner, "导出失败：" + error, "导出失败",
                                MessageBoxButton.OK, MessageBoxImage.Error);
            else
                MessageBox.Show("导出失败：" + error, "导出失败",
                                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnRetryClick(object sender, RoutedEventArgs e)
    {
        RetryButton.Visibility = Visibility.Collapsed;
        RetryRequested?.Invoke(this);
    }

    // ── 鼠标 ─────────────────────────────────────────────────────────────────
    private (int X, int Y)? Map(Point pos)
        => _session?.MapToDevice(pos.X, pos.Y, InputLayer.ActualWidth, InputLayer.ActualHeight);

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_mousePressed) return;
        var ctrl = _session?.Ctrl;
        if (ctrl is null) return;
        var p = Map(e.GetPosition(InputLayer));
        if (p is null) return;
        ctrl.TouchMove(0, p.Value.X, p.Value.Y);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        InputLayer.CaptureMouse();
        InputLayer.Focus();
        Focus();

        var ctrl = _session?.Ctrl;
        if (ctrl is null) return;

        var p = Map(e.GetPosition(InputLayer));
        if (p is null) return;

        _mousePressed = true;
        // 触摸事件是设备端最可靠的注入路径（等价手指按下）
        ctrl.Touch(0, p.Value.X, p.Value.Y, down: true);
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        InputLayer.ReleaseMouseCapture();

        var ctrl = _session?.Ctrl;
        if (ctrl is null || !_mousePressed) return;
        _mousePressed = false;

        var p = Map(e.GetPosition(InputLayer));
        if (p is null) return;

        ctrl.Touch(0, p.Value.X, p.Value.Y, down: false);
        e.Handled = true;
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var ctrl = _session?.Ctrl;
        if (ctrl is null) return;
        var p = Map(e.GetPosition(InputLayer));
        if (p is null) return;

        ctrl.MouseScroll(p.Value.X, p.Value.Y, e.Delta > 0 ? 120 : -120);
        e.Handled = true;
    }

    /// <summary>右键 = 从屏幕左缘向内滑（返回手势）。</summary>
    private void OnRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var session = _session;
        var ctrl = session?.Ctrl;
        if (ctrl is null || session is null) return;

        int w = session.DeviceWidth, h = session.DeviceHeight;
        if (w <= 0 || h <= 0) return;

        _ = Task.Run(() => ctrl.Swipe(2, h / 2, (int)(w * 0.5), h / 2, 0.12, 6));
        e.Handled = true;
    }

    // ── 键盘 ─────────────────────────────────────────────────────────────────
    public void HandleKeyDown(KeyEventArgs e)
    {
        var ctrl = _session?.Ctrl;
        if (ctrl is null) return;

        var modifiers = Keyboard.Modifiers;
        bool caps = Keyboard.IsKeyToggled(Key.CapsLock);
        var mapped = KeyMap.Map(e.Key, modifiers, caps);

        if (mapped is null)
        {
            // 修饰键 / CapsLock：只同步修饰状态，不单独注入
            SyncModifiers(modifiers);
            e.Handled = true;
            return;
        }

        var (code, _) = mapped.Value;

        if (e.IsRepeat || _pressedKeys.ContainsKey(e.Key))
        {
            // 长按重复：重触发一次 DOWN/UP，让设备持续响应
            SyncModifiers(modifiers);
            ctrl.Key(code, false);
            ctrl.Key(code, true);
        }
        else
        {
            SyncModifiers(modifiers);
            ctrl.Key(code, true);
            _pressedKeys[e.Key] = code;
        }

        e.Handled = true;
    }

    public void HandleKeyUp(KeyEventArgs e)
    {
        if (_pressedKeys.Remove(e.Key, out int code))
        {
            _session?.Ctrl?.Key(code, false);
            SyncModifiers(Keyboard.Modifiers);
        }
        e.Handled = true;
    }

    private void SyncModifiers(ModifierKeys modifiers)
    {
        var ctrl = _session?.Ctrl;
        if (ctrl is null) return;

        var want = KeyMap.RequiredModifiers(modifiers);
        foreach (var m in new List<int>(_deviceMods))
        {
            if (want.Contains(m)) continue;
            ctrl.Key(m, false);
            _deviceMods.Remove(m);
        }
        foreach (var m in want)
        {
            if (_deviceMods.Contains(m)) continue;
            ctrl.Key(m, true);
            _deviceMods.Add(m);
        }
    }

    public void ReleaseAllDeviceKeys()
    {
        var ctrl = _session?.Ctrl;
        if (ctrl is not null)
        {
            foreach (var code in _pressedKeys.Values)
            {
                try { ctrl.Key(code, false); } catch { }
            }
            foreach (var m in _deviceMods)
            {
                try { ctrl.Key(m, false); } catch { }
            }
        }
        _pressedKeys.Clear();
        _deviceMods.Clear();
        _mousePressed = false;
    }

    /// <summary>该视图当前是否持有键盘焦点（用于窗口判断要不要转发按键）。</summary>
    public bool HasInputFocus => InputLayer.IsKeyboardFocusWithin || IsKeyboardFocusWithin;

    public void FocusInput() => InputLayer.Focus();
}
