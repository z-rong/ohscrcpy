using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace OhScrcpyDesktop;

public enum SessionState
{
    /// <summary>正在准备设备/等待首帧。</summary>
    Connecting,
    /// <summary>已出画面。</summary>
    Streaming,
    /// <summary>连接失败。</summary>
    Error,
    /// <summary>已关闭。</summary>
    Closed
}

/// <summary>
/// 一个投屏会话 = 一个标签页。
///
/// 负责这台设备的完整生命周期：hdc 自动化（推二进制、端口转发、起服务端）→
/// 控制通道 → 视频接收 → 解码 → 渲染。UI 只关心它的状态与最新一帧。
///
/// 所有事件都可能从后台线程触发，订阅方（窗口）自行切回 UI 线程。
/// </summary>
public sealed class CastSession : INotifyPropertyChanged, IDisposable
{
    private readonly AppOptions _options;

    private DeviceSession? _device;
    private VideoReceiver? _receiver;
    private CtrlClient? _ctrl;
    private CancellationTokenSource? _cts;
    private int _rotationWorkerRunning;

    private SessionState _state = SessionState.Connecting;
    private string _statusText = "正在连接…";
    private string? _errorDetail;
    private bool _isActive;
    private int _rotation;
    private long _lastRenderedAt;

    public CastSession(string serial, AppOptions options)
    {
        Serial = serial;
        _options = options;

        Renderer = new FrameRenderer();
        // 位图对象重建时（首次出图、旋转导致尺寸变化）通知视图换 Source
        Renderer.BitmapChanged += bmp => BitmapChanged?.Invoke(bmp);
    }

    // ── 基本信息 ─────────────────────────────────────────────────────────────
    public string Serial { get; }
    public string Title => Serial;
    public FrameRenderer Renderer { get; }

    /// <summary>位图对象重建（视图需要重新绑定 Image.Source）。</summary>
    public event Action<WriteableBitmap>? BitmapChanged;

    /// <summary>任一状态属性变化。</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    // ── 状态（供 UI 绑定）─────────────────────────────────────────────────────
    public SessionState State
    {
        get => _state;
        private set => SetField(ref _state, value, nameof(State), nameof(StatusColor), nameof(HasError));
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetField(ref _statusText, value, nameof(StatusText));
    }

    public string? ErrorDetail
    {
        get => _errorDetail;
        private set => SetField(ref _errorDetail, value, nameof(ErrorDetail));
    }

    public bool HasError => _state == SessionState.Error;

    /// <summary>标签是否是当前选中页（用于标签样式）。</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            OnPropertyChanged(nameof(IsActive));
        }
    }

    /// <summary>状态灯颜色（绑定到标签/状态栏的小圆点）。</summary>
    public string StatusColor => _state switch
    {
        SessionState.Streaming => "#FF3DD56C",
        SessionState.Error => "#FFFF6B6B",
        SessionState.Closed => "#FF666F80",
        _ => "#FFFFC14D"
    };

    public int Rotation => _rotation;
    public int DeviceWidth { get; private set; }
    public int DeviceHeight { get; private set; }

    /// <summary>编码帧的原始宽高（未旋转）。</summary>
    public int CodedWidth { get; private set; }
    public int CodedHeight { get; private set; }

    public FfmpegDecoder? Decoder => _receiver?.Decoder;
    public CtrlClient? Ctrl => _ctrl;
    public bool HasPicture { get; private set; }

    // ── 连接 ─────────────────────────────────────────────────────────────────
    public async Task ConnectAsync()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            SetStatus("正在准备设备…");

            // 1) hdc 自动化：推二进制、建端口转发、起服务端、必要时补齐虚拟屏 UI
            var device = await Task.Run(() =>
            {
                var d = new DeviceSession(Serial)
                {
                    RestartUi = _options.RestartUi,
                    ServerArgs = _options.ServerArgs,
                    ServerBinaryPath = _options.ServerBinaryPath
                };
                d.Setup();
                return d;
            }, token);

            if (token.IsCancellationRequested) { device.Dispose(); return; }
            _device = device;

            // 2) 控制通道：失败不致命，退化为只读投屏
            SetStatus("正在连接控制通道…");
            try
            {
                _ctrl = await Task.Run(() => new CtrlClient("127.0.0.1", device.CtrlPort), token);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OhScrcpyException)
            {
                Log.Warn($"[ctrl] 连接失败: {ex.Message}，以只读模式运行");
                _ctrl = null;
            }

            if (token.IsCancellationRequested) return;

            // 3) 视频接收
            SetStatus("等待设备出帧…");
            var receiver = new VideoReceiver("127.0.0.1", device.VideoPort, () => _ctrl, _options.DecodeThreads);
            receiver.FirstDataReceived += OnFirstData;
            receiver.DecoderReady += OnDecoderReady;
            receiver.ResolutionChanged += OnResolutionChanged;
            _receiver = receiver;
            receiver.Start();

            // 设备动态帧率：静态画面可能一直不出帧，用反控注入滑动触发（最多两次）
            for (int i = 0; i < 2 && !token.IsCancellationRequested; i++)
            {
                if (await Task.Run(() => receiver.WaitFirstData(TimeSpan.FromSeconds(2)), token)) break;
                if (!receiver.PrimeEncoder())
                {
                    Log.Warn("[video] 反控不可用，无法主动触发设备出帧");
                    break;
                }
            }

            if (token.IsCancellationRequested) return;

            // 4) 屏幕方向：设备端帧头里没有 rotation 字段，只能问系统
            StartRotationPolling(token);
        }
        catch (OperationCanceledException)
        {
            // 用户关掉了标签
        }
        catch (Exception ex)
        {
            Log.Error($"[session:{Serial}] 连接失败: {ex.Message}");
            ErrorDetail = ex.Message;
            SetState("连接失败", SessionState.Error);
        }
    }

    private void StartRotationPolling(CancellationToken token)
    {
        if (Interlocked.Exchange(ref _rotationWorkerRunning, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var device = _device;
                    if (device is null) break;

                    var display = device.QueryDisplay();
                    // 只有「编码帧方向与屏幕方向真的不一致」时才旋转。
                    // 不能直接套 Rotation 字段：nantiandev1 的 Rotation=3 但画面本来
                    // 就是正的，套上去会把画面转倒并缩小（见 DeviceSession.QueryDisplay 注释）。
                    int rot = DeviceSession.ResolveRotation(CodedWidth, CodedHeight, display);

                    if (rot != _rotation)
                    {
                        _rotation = rot;
                        Log.Info($"[session:{Serial}] 画面方向: {rot}° " +
                                 $"(编码 {CodedWidth}x{CodedHeight}, 屏幕 {display.Width}x{display.Height}, " +
                                 $"Rotation={display.Rotation})");
                        OnPropertyChanged(nameof(Rotation));
                    }

                    await Task.Delay(3000, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Debug($"[session:{Serial}] 方向轮询结束: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _rotationWorkerRunning, 0); }
        }, token);
    }

    // ── 接收器事件 ───────────────────────────────────────────────────────────
    private void OnFirstData()
    {
        if (_state == SessionState.Connecting) SetStatus("正在启动解码器…");
    }

    private void OnDecoderReady(FfmpegDecoder decoder)
    {
        Log.Info($"[session:{Serial}] 解码器就绪（{decoder.FrameWidth}x{decoder.FrameHeight}）");

        // ffmpeg 启用 -hwaccel auto 时会先按软解初始化、再重配成硬解，
        // 两次日志相隔约 0.1 秒。这里延迟确认，避免过早把「软件解码」写死，
        // 让日志/界面误报解码方式。
        var timer = new System.Threading.Timer(_ =>
        {
            try { decoder.ConfirmDecodeMode(); }
            catch (ObjectDisposedException) { /* 解码器已关闭，忽略 */ }
        }, null, 1200, System.Threading.Timeout.Infinite);

        // 持有引用，避免 GC 提前回收定时器
        _decodeModeTimer?.Dispose();
        _decodeModeTimer = timer;
    }

    private System.Threading.Timer? _decodeModeTimer;

    private void OnResolutionChanged(RotationState state)
    {
        CodedWidth = state.CodedWidth;
        CodedHeight = state.CodedHeight;

        // 只有在还没出过画面时才用「编码尺寸推测值」兜底；
        // 一旦开始渲染，DeviceWidth/Height 会由 TryRender 按实际显示尺寸校正，
        // 那才是坐标映射该用的值（裁剪+旋转之后）。
        if (!HasPicture)
        {
            DeviceWidth = state.DeviceWidth;
            DeviceHeight = state.DeviceHeight;
            OnPropertyChanged(nameof(DeviceWidth));
            OnPropertyChanged(nameof(DeviceHeight));
        }
    }

    // ── 渲染 ─────────────────────────────────────────────────────────────────
    /// <summary>
    /// 取最新一帧渲染到内部位图。返回是否真的画了一帧。
    /// 必须在 UI 线程调用（WriteableBitmap 有线程亲和性）。
    /// </summary>
    public bool TryRender()
    {
        var decoder = _receiver?.Decoder;
        if (decoder is null) return false;

        var frame = decoder.TakeLatest();
        if (frame is null) return false;

        try
        {
            Renderer.Render(frame, _rotation);
        }
        catch (Exception ex)
        {
            Log.Error($"[session:{Serial}] 渲染失败: {ex.Message}");
            return false;
        }

        if (!HasPicture)
        {
            HasPicture = true;
            SetState("投屏中", SessionState.Streaming);
        }

        // 坐标映射必须用「裁剪+旋转后的实际显示尺寸」，否则点到设备的坐标会偏。
        // 例如 nantiandev1 原始帧 1920x1200 但内容只有 748x1198，
        // 转正后是 1198x748 —— 用 1920x1200 算映射整体会错位。
        int dw = Renderer.DisplayWidth, dh = Renderer.DisplayHeight;
        if (dw > 0 && dh > 0 && (dw != DeviceWidth || dh != DeviceHeight))
        {
            DeviceWidth = dw;
            DeviceHeight = dh;
            OnPropertyChanged(nameof(DeviceWidth));
            OnPropertyChanged(nameof(DeviceHeight));
        }

        _lastRenderedAt = Environment.TickCount64;
        return true;
    }

    /// <summary>最近一次渲染距今的毫秒数（用于判断画面是否还在更新）。</summary>
    public long MillisecondsSinceLastRender
        => _lastRenderedAt == 0 ? long.MaxValue : Environment.TickCount64 - _lastRenderedAt;

    // ── 状态设置 ─────────────────────────────────────────────────────────────
    private void SetStatus(string status)
    {
        if (_statusText == status) return;
        _statusText = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private void SetState(string status, SessionState state)
    {
        _statusText = status;
        _state = state;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(StatusColor));
        OnPropertyChanged(nameof(HasError));
    }

    // ── 输入转发 ─────────────────────────────────────────────────────────────
    /// <summary>把窗口坐标映射成设备坐标（letterbox 感知）。</summary>
    public (int X, int Y)? MapToDevice(double px, double py, double viewWidth, double viewHeight)
    {
        if (DeviceWidth <= 0 || DeviceHeight <= 0) return null;
        if (viewWidth <= 0 || viewHeight <= 0) return null;

        double dw = DeviceWidth, dh = DeviceHeight;
        double scale = Math.Min(viewWidth / dw, viewHeight / dh);
        double dispW = dw * scale, dispH = dh * scale;
        double ox = (viewWidth - dispW) / 2, oy = (viewHeight - dispH) / 2;

        double lx = px - ox, ly = py - oy;
        int dx = (int)(lx * dw / dispW);
        int dy = (int)(ly * dh / dispH);
        return (Math.Clamp(dx, 0, (int)dw - 1), Math.Clamp(dy, 0, (int)dh - 1));
    }

    // ── 释放 ─────────────────────────────────────────────────────────────────
    public void Dispose()
    {
        _state = SessionState.Closed;

        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        _cts?.Dispose();
        _cts = null;

        var receiver = _receiver;
        _receiver = null;
        if (receiver is not null)
        {
            receiver.FirstDataReceived -= OnFirstData;
            receiver.DecoderReady -= OnDecoderReady;
            receiver.ResolutionChanged -= OnResolutionChanged;
            try { receiver.Dispose(); } catch (Exception ex) { Log.Debug("[session] 释放接收器: " + ex.Message); }
        }

        try { _ctrl?.Dispose(); } catch { }
        _ctrl = null;

        // 设备端清理（killall / fport rm / rm 文件）比较慢，放后台，不阻塞 UI
        var device = _device;
        _device = null;
        if (device is not null)
        {
            var t = new Thread(() =>
            {
                try { device.Dispose(); }
                catch (Exception ex) { Log.Debug("[session] 释放设备会话: " + ex.Message); }
            })
            { IsBackground = true, Name = $"cleanup-{Serial}" };
            t.Start();
        }
    }

    // ── INotifyPropertyChanged ───────────────────────────────────────────────
    private void SetField<T>(ref T field, T value, params string[] names)
    {
        if (Equals(field, value)) return;
        field = value;
        foreach (var n in names) OnPropertyChanged(n);
    }

    private void OnPropertyChanged(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
