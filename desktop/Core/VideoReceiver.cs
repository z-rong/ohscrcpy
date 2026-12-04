using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace OhScrcpyDesktop;

/// <summary>屏幕方向状态：编码帧方向 ≠ 显示方向，需要按 rotation 转正。</summary>
internal sealed record RotationState(int Rotation, int DeviceWidth, int DeviceHeight, int CodedWidth, int CodedHeight, int RotationSeq)
{
    /// <summary>把编码帧转正需要顺时针旋转的角度。</summary>
    public int QuartTurns => ((Rotation / 90) % 4 + 4) % 4;

    public static RotationState Create(int codedW, int codedH, int rotation)
    {
        bool swap = rotation is 90 or 270;
        return new RotationState(
            Rotation: rotation,
            DeviceWidth: swap ? codedH : codedW,
            DeviceHeight: swap ? codedW : codedH,
            CodedWidth: codedW,
            CodedHeight: codedH,
            RotationSeq: 0);
    }
}

/// <summary>
/// 视频接收器：连上设备端视频端口，按协议拆帧，把 NALU 喂给 ffmpeg，
/// 同时维护分辨率 / 旋转状态供 UI 与坐标映射使用。
///
/// 与 Python 版一致的关键行为：
///  · 设备是动态帧率，静态画面不编码、不出帧。等待首帧超时要靠反控注入滑动
///    触发编码器吐帧（最多两次），否则界面会一直空白。
///  · 断线自动重连（3 秒退避）。
///  · rotation 变化要实时反映（服务端 DMS 旋转监听会实时更新帧头）。
/// </summary>
internal sealed class VideoReceiver : IDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly Func<CtrlClient?> _ctrlProvider;
    private readonly int _decodeThreads;

    private Thread? _thread;
    private volatile bool _running;
    private Socket? _socket;
    private FfmpegDecoder? _decoder;

    private readonly ManualResetEventSlim _firstData = new(false);
    private volatile bool _firstDataReceived;

    private RotationState _rotation;
    private readonly object _rotGate = new();

    /// <summary>编码分辨率 / 旋转变化时触发。</summary>
    public event Action<RotationState>? ResolutionChanged;
    /// <summary>首个 NALU 到达（可据此关掉启动提示页）。</summary>
    public event Action? FirstDataReceived;
    /// <summary>解码器就绪（可以开始渲染）。</summary>
    public event Action<FfmpegDecoder>? DecoderReady;
    /// <summary>
    /// 无法恢复的错误（如找不到 ffmpeg）。参数是给用户看的说明。
    /// 与普通网络错误不同 —— 那类会自动重连，这类必须显式告知用户。
    /// </summary>
    public event Action<string>? Failed;

    public FfmpegDecoder? Decoder => _decoder;
    public RotationState CurrentRotation => _rotation;
    public bool HasFirstData => _firstDataReceived;

    /// <summary>设备端传上来的编码帧宽高（未经旋转）。</summary>
    public int CodedWidth { get; private set; }
    public int CodedHeight { get; private set; }

    /// <summary>录制目标文件（原始 H.264 Annex-B）；为空则关闭录制。</summary>
    public string? RecordPath { get; set; }

    public VideoReceiver(string host, int port, Func<CtrlClient?> ctrlProvider, int decodeThreads = 1)
    {
        _host = host;
        _port = port;
        _ctrlProvider = ctrlProvider;
        _decodeThreads = decodeThreads;
        _rotation = new RotationState(0, 0, 0, 0, 0, 0);
    }

    public void Start()
    {
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "video-receiver" };
        _thread.Start();
    }

    /// <summary>
    /// 由于对端不可达而失败（设备重启 / 关机 / 端口转发被撤），此时重连毫无意义。
    ///
    /// 只认这几类「对方不存在」的 errno。<see cref="SocketError.ConnectionReset"/> 与
    /// EOF 不算——它们也可能是设备侧重建编码器、服务端重启，重连还有救。
    /// </summary>
    private static bool IsUnreachable(Exception ex)
        => ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
        || ex is SocketException { SocketErrorCode: SocketError.HostUnreachable }
        || ex is SocketException { SocketErrorCode: SocketError.NetworkUnreachable }
        || ex is SocketException { SocketErrorCode: SocketError.TimedOut };

    private void Run()
    {
        while (_running)
        {
            try
            {
                ConnectAndPump();
            }
            catch (Exception ex) when (ex is SocketException or ConnectionError or IOException)
            {
                if (_running)
                {
                    // 对端不可达（连接被拒 / 主机不可达 / 超时）意味着设备侧的
                    // 服务端已经不在了：重启、关机，或端口转发被撤。
                    // 这时 3 秒一次的无限重连毫无意义 —— 判定离线和关标签由
                    // CastSession 的 DeviceWatcher 负责（6 秒），这里直接结束
                    // 接收线程，避免在设备消失后继续空转、刷日志、占端口。
                    if (IsUnreachable(ex))
                    {
                        Log.Warn($"[video] 设备不可达（{ex.Message}），停止接收；不再自动重连");
                        break;
                    }

                    Log.Warn($"[video] {ex.Message}，3 秒后重试...");
                    SleepInterruptible(3000);
                }
            }
            catch (OhScrcpyException ex)
            {
                // 配置类错误（最常见：找不到 ffmpeg）。这类问题重试也不会好，
                // 必须让用户看见 —— 之前这里没有 catch，异常直接穿透线程，
                // 线程静默死亡：日志停在「编码分辨率」一行，界面上永远黑屏，
                // 也没有任何错误提示，非常难排查。
                Log.Error($"[video] {ex.Message}");
                Failed?.Invoke(ex.Message);
                if (_running)
                {
                    // 不退出循环：用户装好 ffmpeg 后仍有机会恢复（每 5 秒重试）
                    SleepInterruptible(5000);
                }
            }
            catch (Exception ex)
            {
                // 其他未预料的异常也要记下来，不能让线程无声消失
                Log.Error($"[video] 接收线程异常终止: {ex.GetType().Name}: {ex.Message}");
                Failed?.Invoke(ex.Message);
                if (_running) SleepInterruptible(5000);
            }
            finally
            {
                CleanupConnection();
            }
        }
    }

    private void ConnectAndPump()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true,
            ReceiveBufferSize = 4 * 1024 * 1024
        };
        socket.Connect(_host, _port);
        _socket = socket;
        Log.Info($"[video] 已连接 {_host}:{_port}");

        // ── 读首个 NALU：拿分辨率与旋转角 ──────────────────────────────────
        var hdrBuf = new byte[Proto.HeaderSize];
        Proto.ReadExact(socket, hdrBuf);
        var header = Proto.ParseHeader(hdrBuf);

        if (header.Magic != Proto.FrameMagic)
            throw new ConnectionError($"帧头 magic 错误: 0x{header.Magic:X8}");
        if (header.Size <= 0 || header.Size > Proto.MaxNaluSize)
            throw new ConnectionError($"NALU 长度异常: {header.Size}");

        var firstNalu = Proto.ReadExact(socket, header.Size);

        CodedWidth = header.Width;
        CodedHeight = header.Height;
        UpdateRotation(header.Width, header.Height, header.Rotation);

        _firstDataReceived = true;
        _firstData.Set();
        FirstDataReceived?.Invoke();

        Log.Info($"[video] 编码分辨率 {header.Width}x{header.Height}");

        // ── 启动解码器并喂首个 NALU ────────────────────────────────────────
        var decoder = new FfmpegDecoder(FfmpegLocator.Resolve(), _decodeThreads);
        _decoder = decoder;
        decoder.Start(header.Width, header.Height, fps: 30);
        DecoderReady?.Invoke(decoder);

        FileStream? recordFile = null;
        if (!string.IsNullOrWhiteSpace(RecordPath))
        {
            try
            {
                recordFile = new FileStream(RecordPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                Log.Info($"[video] 录制到文件: {RecordPath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"[video] 打开录制文件失败: {ex.Message}");
            }
        }

        try
        {
            decoder.Write(firstNalu);
            recordFile?.Write(firstNalu);

            // ── 持续接收 ────────────────────────────────────────────────
            long count = 1;
            while (_running)
            {
                Proto.ReadExact(socket, hdrBuf);
                header = Proto.ParseHeader(hdrBuf);
                if (header.Magic != Proto.FrameMagic || header.Size <= 0 || header.Size > Proto.MaxNaluSize)
                    throw new ConnectionError($"NALU 异常（magic=0x{header.Magic:X8} size={header.Size}），重连");

                // 编码分辨率或旋转角可能在运行中变化（服务端重建编码器 / 设备转屏时）
                if (header.Width > 0 && header.Height > 0 &&
                    (header.Width != _rotation.CodedWidth ||
                     header.Height != _rotation.CodedHeight ||
                     header.Rotation != _rotation.Rotation))
                {
                    Log.Info($"[video] 编码参数变化: " +
                             $"{_rotation.CodedWidth}x{_rotation.CodedHeight}@{_rotation.Rotation}°" +
                             $" -> {header.Width}x{header.Height}@{header.Rotation}°");
                    UpdateRotation(header.Width, header.Height, header.Rotation);
                }
                CodedWidth = header.Width;
                CodedHeight = header.Height;

                var nalu = Proto.ReadExact(socket, header.Size);
                decoder.Write(nalu);
                recordFile?.Write(nalu);

                count++;
                if (count <= 10 || count % 30 == 0)
                    Log.Debug($"[video] NALU #{count} size={header.Size} key={header.IsKeyFrame} pts={header.Pts}");

                // 解码器健康检查：进程挂死或长时间无输出则重连
                if (count % 120 == 0 && !decoder.IsHealthy())
                    throw new ConnectionError("解码器无响应，重连");
            }
        }
        finally
        {
            recordFile?.Dispose();
        }
    }

    private void UpdateRotation(int codedW, int codedH, int rotation)
    {
        lock (_rotGate)
        {
            int seq = _rotation.RotationSeq + 1;
            _rotation = RotationState.Create(codedW, codedH, rotation) with { RotationSeq = seq };
            var state = _rotation;
            ResolutionChanged?.Invoke(state);
        }
    }

    private void CleanupConnection()
    {
        try { _socket?.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket?.Dispose(); } catch { }
        _socket = null;

        var decoder = _decoder;
        _decoder = null;
        if (decoder is not null)
        {
            try { decoder.Stop(); } catch { }
            decoder.Dispose();
        }
    }

    private void SleepInterruptible(int ms)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        while (_running && DateTime.UtcNow < deadline)
            Thread.Sleep(100);
    }

    /// <summary>等待首个视频数据；超时返回 false。</summary>
    public bool WaitFirstData(TimeSpan timeout) => _firstData.Wait(timeout);

    /// <summary>
    /// 触发设备出帧：OH 动态帧率下静态画面编码器不出帧会一直无数据，
    /// 迟迟等不到时反控注入滑动触发出帧（实测一次可能不够，最多两次）。
    /// </summary>
    public bool PrimeEncoder()
    {
        var ctrl = _ctrlProvider();
        if (ctrl is null) return false;
        try
        {
            Log.Info("[video] 未收到视频数据，反控注入滑动触发出帧");
            ctrl.Swipe(200, 200, 400, 200);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[video] 触发注入失败: {ex.Message}");
            return false;
        }
    }

    public void Stop()
    {
        _running = false;
        try { _socket?.Shutdown(SocketShutdown.Both); } catch { }
        try { _socket?.Dispose(); } catch { }
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    public void Dispose()
    {
        Stop();
        CleanupConnection();
        _firstData.Dispose();
    }
}

/// <summary>
/// ffmpeg 可执行文件定位。
///
/// 查找顺序（越靠前优先级越高）：
///   0. 内嵌资源 —— 构建时带了 ffmpeg 就直接用，目标机器零配置
///   1. OHSCRCPY_FFMPEG 环境变量 —— 便于调试时替换别的版本
///   2. exe 同目录的 ffmpeg.exe —— 分发时想单独更新 ffmpeg 也方便
///   3. PATH
///   4. 常见安装位置
/// </summary>
internal static class FfmpegLocator
{
    private static string? _cached;

    public static string Resolve()
    {
        if (_cached is not null) return _cached;

        // 0) 内嵌 ffmpeg（随 exe 分发，新机器开箱即用）
        var embedded = EmbeddedAssets.ExtractFfmpeg();
        if (embedded is not null) return _cached = embedded;

        // 1) 可配置路径优先（设置里指定）
        var configured = Environment.GetEnvironmentVariable("OHSCRCPY_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return _cached = configured;

        // 2) exe 同目录（便于分发时自带 ffmpeg.exe）
        // 用 AppPaths.ExeDir 而不是 AppContext.BaseDirectory ——
        // 单文件发布时后者是解压临时目录，用户放旁边的 ffmpeg 永远找不到。
        string local = Path.Combine(AppPaths.ExeDir, "ffmpeg.exe");
        if (File.Exists(local)) return _cached = local;

        // 3) PATH
        var onPath = FindOnPath("ffmpeg.exe") ?? FindOnPath("ffmpeg");
        if (onPath is not null) return _cached = onPath;

        // 4) 常见安装位置（含本机已验证可用的位置）
        foreach (var candidate in new[]
                 {
                     @"C:\ffmpeg\bin\ffmpeg.exe",
                     @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos", "ffmpeg", "ffmpeg.exe")
                 })
        {
            if (File.Exists(candidate)) return _cached = candidate;
        }

        throw new OhScrcpyException(
            "找不到 ffmpeg，无法解码画面。\n\n" +
            "这个版本没有内嵌 ffmpeg（精简构建）。任选一种方式解决：\n" +
            "  1. 把 ffmpeg.exe 放到本程序同目录（最简单）\n" +
            "  2. 把 ffmpeg 所在目录加入系统 PATH\n" +
            "  3. 设置环境变量 OHSCRCPY_FFMPEG 指向 ffmpeg.exe\n\n" +
            "或者改用内嵌 ffmpeg 的完整版（体积较大但零配置）。\n" +
            "下载：https://www.gyan.dev/ffmpeg/builds/ （选 release-essentials）");
    }

    private static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim('"'), fileName);
                if (File.Exists(full)) return full;
            }
            catch (ArgumentException) { /* 非法路径片段，跳过 */ }
        }
        return null;
    }
}
