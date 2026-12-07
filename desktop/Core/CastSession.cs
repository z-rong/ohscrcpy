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
    private DeviceWatcher? _watcher;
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

    /// <summary>
    /// 设备消失（重启 / 拔线 / 断电）——上层应据此关掉这个标签。
    ///
    /// 触发后本会话仍在 <see cref="SessionState.Error"/>，但不再自动重连：
    /// 设备可能换了地址（TCP 场景），也可能已经关机，继续重试只会刷日志。
    /// 用户重新接上设备后从「+」里再开一个标签即可。
    /// </summary>
    public event Action<CastSession>? DeviceLost;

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

            // 1.5) 设备在线监视：设备重启/拔线后链路会「安静地断掉」，
            //      视频侧只会无限重连、画面定格，界面上看不出设备已经没了。
            //      这里起一个独立探测器，连续失联判定离线后通知上层关标签。
            var watcher = new DeviceWatcher(Serial);
            watcher.Offline += () => OnDeviceLost();
            _watcher = watcher;
            watcher.Start();
            Log.Info($"[session:{Serial}] 设备在线监视已启动" +
                     $"（{DeviceWatcher.DefaultOfflineAfterMs} ms 无响应即判定离线）");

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
            receiver.Failed += OnReceiverFailed;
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

            // 4) 屏幕方向：优先用帧头下发的 rotation，DMS 轮询只在帧头为 0 时兜底
            StartRotationPolling(token);
        }
        catch (OperationCanceledException)
        {
            // 用户关掉了标签
        }
        catch (Exception ex)
        {
            // 只记 ex.Message 在排查时经常不够：像「Access to the path ... is denied」
            // 这类消息看不出是 CreateDirectory、FileStream 还是 File.Move 失败。
            // 完整类型 + 堆栈才能定位到具体那一行。
            Log.Error($"[session:{Serial}] 连接失败: {ex.GetType().Name}: {ex.Message}");
            Log.Debug($"[session:{Serial}] 失败堆栈:{Environment.NewLine}{ex.StackTrace}");
            if (ex.InnerException is not null)
                Log.Debug($"[session:{Serial}] 内部异常: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
            ErrorDetail = ex.Message;
            SetState("连接失败", SessionState.Error);
        }
    }

    /// <summary>
    /// 屏幕方向来源。
    ///
    /// 首选**帧头里的 rotation**：设备端每帧都下发这个字段（server.cpp 的
    /// NaluHeader），它已经是服务端根据 DMS 算好的「相对正立方向的角度」，
    /// 比客户端自己推断可靠得多。
    ///
    /// DMS 轮询保留为兜底：老版本设备端二进制可能下发 0，这时只能问系统。
    /// </summary>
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

                    int rot;
                    string source;

                    // 优先用帧头下发的 rotation（已经在 _headerRotation 里）
                    int headerRot = _headerRotation;
                    if (headerRot != 0)
                    {
                        rot = headerRot;
                        source = "帧头";
                    }
                    else
                    {
                        // 帧头没给（老版本二进制）：退化为查询 DMS
                        var display = device.QueryDisplay();
                        rot = DeviceSession.ResolveRotation(CodedWidth, CodedHeight, display);
                        source = $"DMS Rotation={display.Rotation}";
                    }

                    if (rot != _rotation)
                    {
                        _rotation = rot;
                        Log.Info($"[session:{Serial}] 画面方向: {rot}° " +
                                 $"(来源 {source}, 编码 {CodedWidth}x{CodedHeight})");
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

    /// <summary>最近一次从帧头收到的旋转角（0/90/180/270）。</summary>
    private volatile int _headerRotation;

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
            try
            {
                decoder.ConfirmDecodeMode();
                decoder.ReportHardwareStatus();
            }
            catch (ObjectDisposedException) { /* 解码器已关闭，忽略 */ }
        }, null, 1200, System.Threading.Timeout.Infinite);

        // 持有引用，避免 GC 提前回收定时器
        _decodeModeTimer?.Dispose();
        _decodeModeTimer = timer;
    }

    private System.Threading.Timer? _decodeModeTimer;

    /// <summary>
    /// 接收线程报上来的无法恢复错误（如找不到 ffmpeg）。
    ///
    /// 这类错误以前会作为未捕获异常让线程静默死亡：日志停在「编码分辨率」，
    /// 界面永远是黑的，用户完全不知道发生了什么。现在改成把错误显示在标签上，
    /// 至少能看出「是缺 ffmpeg」而不是「程序坏了」。
    /// </summary>
    private void OnReceiverFailed(string message)
    {
        // 可能来自后台线程，切到 UI 线程更新绑定属性
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => OnReceiverFailed(message)));
            return;
        }

        ErrorDetail = message;
        SetState(message, SessionState.Error);
    }

    private void OnResolutionChanged(RotationState state)
    {
        CodedWidth = state.CodedWidth;
        CodedHeight = state.CodedHeight;

        // 设备端每帧下发的旋转角，优先于 DMS 轮询的结果
        _headerRotation = state.Rotation;

        // 帧头给了非零旋转角时立刻采用，不用等下一轮 DMS 轮询
        if (state.Rotation != 0 && state.Rotation != _rotation)
        {
            _rotation = state.Rotation;
            Log.Info($"[session:{Serial}] 画面方向: {state.Rotation}° (来源 帧头, " +
                     $"编码 {state.CodedWidth}x{state.CodedHeight})");
            OnPropertyChanged(nameof(Rotation));
        }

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

    /// <summary>
    /// 设备判定为离线：停掉所有后台工作、标记为「设备已断开」，并通知窗口关标签。
    ///
    /// 关键点是 **cancel _cts**：它同时中断方向轮询和视频接收的重连循环，
    /// 否则 VideoReceiver 会继续尝试连一个已经不在的端口，日志无限刷。
    ///
    /// <para><b>线程划分（重要）：</b></para>
    /// 本方法由 <see cref="DeviceWatcher"/> 的后台线程调用。收尾动作
    /// （<see cref="VideoReceiver.Stop"/> 内部会 Join 2 秒、<see cref="CtrlClient.Dispose"/>
    /// 会走 socket 关闭）必须留在后台线程做；只有状态属性变更需要回 UI 线程，
    /// 因为它们会触发 PropertyChanged，而订阅方（MainWindow）会去改窗口标题。
    /// 如果整段都搬到 UI 线程，设备刚断时界面会卡住最长 2 秒。
    /// </summary>
    private void OnDeviceLost()
    {
        if (_state == SessionState.Closed) return;

        Log.Warn($"[session:{Serial}] 设备已断开，停止投屏并请求关闭标签");

        // ── 收尾：留在当前（后台）线程 ────────────────────────────────────
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _receiver?.Stop(); } catch (Exception ex) { Log.Debug("[session] 停止接收器: " + ex.Message); }
        try { _ctrl?.Dispose(); } catch { }
        _ctrl = null;

        // ── 状态与通知：切回 UI 线程 ──────────────────────────────────────
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => FinishDeviceLost()));
            return;
        }
        FinishDeviceLost();
    }

    /// <summary>离线收尾的 UI 部分：更新状态并通知窗口。必须在 UI 线程执行。</summary>
    private void FinishDeviceLost()
    {
        if (_state == SessionState.Closed) return;

        SetState("设备已断开", SessionState.Error);
        ErrorDetail = $"设备 {Serial} 已离线（重启、拔线或关机）。\n重新连接后请从「+」重新打开投屏。";

        // 交给窗口处理：它会关掉这个标签
        try { DeviceLost?.Invoke(this); }
        catch (Exception ex) { Log.Error("[session] 设备离线回调异常", ex); }
    }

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

        // 先停监视器：它会周期性跑 hdc，会话都关了就没必要再探测
        var watcher = _watcher;
        _watcher = null;
        if (watcher is not null)
        {
            try { watcher.Dispose(); } catch (Exception ex) { Log.Debug("[session] 释放设备监视: " + ex.Message); }
        }

        var receiver = _receiver;
        _receiver = null;
        if (receiver is not null)
        {
            receiver.FirstDataReceived -= OnFirstData;
            receiver.DecoderReady -= OnDecoderReady;
            receiver.ResolutionChanged -= OnResolutionChanged;
            receiver.Failed -= OnReceiverFailed;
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
