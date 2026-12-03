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
            return;
        }

        switch (s.State)
        {
            case SessionState.Streaming:
                Overlay.Visibility = Visibility.Collapsed;
                break;

            case SessionState.Error:
                Overlay.Visibility = Visibility.Visible;
                OverlayTitle.Text = "连接失败";
                OverlayDetail.Text = s.ErrorDetail ?? "";
                OverlayDetail.Visibility = string.IsNullOrEmpty(s.ErrorDetail)
                    ? Visibility.Collapsed : Visibility.Visible;
                OverlayProgress.Visibility = Visibility.Collapsed;
                RetryButton.Visibility = Visibility.Visible;
                break;

            case SessionState.Closed:
                Overlay.Visibility = Visibility.Visible;
                OverlayTitle.Text = "会话已关闭";
                OverlayDetail.Visibility = Visibility.Collapsed;
                OverlayProgress.Visibility = Visibility.Collapsed;
                RetryButton.Visibility = Visibility.Collapsed;
                break;

            default: // Connecting
                Overlay.Visibility = Visibility.Visible;
                OverlayTitle.Text = s.StatusText;
                OverlayDetail.Visibility = Visibility.Collapsed;
                OverlayProgress.Visibility = Visibility.Visible;
                RetryButton.Visibility = Visibility.Collapsed;
                break;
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
