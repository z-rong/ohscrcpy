using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;

namespace OhScrcpyDesktop;

/// <summary>解码模式：决定 ffmpeg 的输出像素格式。</summary>
public enum DecodeMode
{
    /// <summary>NV12（YUV420p 半平面）：原生解码输出，不做颜色转换，最省 CPU。</summary>
    Nv12,
    /// <summary>BGRA：让 ffmpeg 完成 YUV→RGB，WPF 可直接喂 BitmapSource。</summary>
    Bgra
}

/// <summary>
/// ffmpeg 解码管道：
///   TCP NALU → 本类 stdin → ffmpeg → stdout 原始帧 → 帧队列
///
/// 设计要点：
///  · 只保留「最新」帧：解码快于渲染时旧帧直接丢弃，保证低延迟、不累积。
///  · 先试 NV12（原生格式），若 ffmpeg 报错则自动降级为 bgra 重试；
///    两条路都失败才算失败。这样在硬解/软解、不同 ffmpeg 构建间都能工作。
///  · 硬件加速由 ffmpeg 自行协商（-hwaccel auto），失败会自动回退软解，
///    不需要我们判断；日志里解析 pix_fmt 仅供 UI 展示实际解码方式。
/// </summary>
public sealed class FfmpegDecoder : IDisposable
{
    public sealed record DecodedFrame(byte[] Buffer, int Width, int Height, int Stride, DecodeMode Mode, long PtsMs);

    private readonly string _ffmpegPath;
    private readonly int _decodeThreads;
    private readonly int _hangTimeoutMs;

    private Process? _proc;
    private Thread? _stdoutThread;
    private Thread? _stderrThread;
    private volatile bool _running;
    private long _framesDecoded;
    private long _framesDropped;
    private DateTime _lastFrameAt = DateTime.UtcNow;

    /// <summary>解码器真实输出分辨率（编码帧方向）。</summary>
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }
    public int FrameStride { get; private set; }
    public DecodeMode Mode { get; private set; } = DecodeMode.Nv12;
    public bool IsHardwareAccelerated { get; private set; }
    public string PixelFormat { get; private set; } = "";

    public long FramesDecoded => Interlocked.Read(ref _framesDecoded);
    public long FramesDropped => Interlocked.Read(ref _framesDropped);

    /// <summary>最新一帧（渲染线程取走后置空，实现「只保留最新」）。</summary>
    public DecodedFrame? TakeLatest()
    {
        lock (_frameGate)
        {
            var f = _latest;
            _latest = null;
            return f;
        }
    }

    public bool HasFreshFrame => _latest is not null;

    private readonly object _frameGate = new();
    private DecodedFrame? _latest;

    /// <summary>ffmpeg 启动失败/进程退出时触发（参数：是否用户主动停止）。</summary>
    public event Action<string>? Failed;

    public FfmpegDecoder(string ffmpegPath, int decodeThreads = 1, int hangTimeoutMs = 5000)
    {
        _ffmpegPath = ffmpegPath;
        _decodeThreads = Math.Max(1, decodeThreads);
        _hangTimeoutMs = hangTimeoutMs;
    }

    /// <summary>
    /// 启动 ffmpeg。codedWidth/codedHeight 来自首个 NALU 的帧头，
    /// 提前告诉 ffmpeg 可以省掉探测阶段，显著降低首帧延迟。
    /// </summary>
    public void Start(int codedWidth, int codedHeight, int fps, DecodeMode mode = DecodeMode.Nv12)
    {
        Mode = mode;
        FrameWidth = codedWidth;
        FrameHeight = codedHeight;
        FrameStride = 0;

        string? lastError = null;

        // 依次尝试：请求的模式 → 另一个模式。
        // NV12 优先（原生、省 CPU）；若 ffmpeg 不支持/输出异常则退到 bgra。
        foreach (var attempt in new[] { mode, mode == DecodeMode.Nv12 ? DecodeMode.Bgra : DecodeMode.Nv12 })
        {
            try
            {
                StartCore(codedWidth, codedHeight, fps, attempt);
                // 给 ffmpeg 一点时间初始化；若立刻退出说明参数/格式不被支持
                if (_proc is not null && !_proc.HasExited)
                    return;

                lastError = _stderrTail.Length > 0 ? _stderrTail.ToString().Trim() : "ffmpeg 立即退出";
                Log.Warn($"[ffmpeg] {attempt} 模式启动失败：{FirstLine(lastError)}");
                DisposeProcess();
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                Log.Warn($"[ffmpeg] {attempt} 模式启动异常：{ex.Message}");
                DisposeProcess();
            }
        }

        throw new OhScrcpyException(
            $"ffmpeg 无法启动解码器。\n  {FirstLine(lastError ?? "未知错误")}\n" +
            $"  路径: {_ffmpegPath}");
    }

    private static string FirstLine(string text)
    {
        int i = text.IndexOf('\n');
        var line = i >= 0 ? text[..i] : text;
        return line.Trim().TrimEnd('\r');
    }

    private readonly StringBuilder _stderrTail = new();

    private void StartCore(int codedWidth, int codedHeight, int fps, DecodeMode mode)
    {
        string pixFmt = mode == DecodeMode.Nv12 ? "nv12" : "bgra";
        int outW = codedWidth & ~1;   // NV12 要求偶数宽高
        int outH = codedHeight & ~1;
        if (outW <= 0) outW = 2;
        if (outH <= 0) outH = 2;

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        var a = psi.ArgumentList;
        a.Add("-hide_banner");
        a.Add("-loglevel"); a.Add(Log.Verbose ? "verbose" : "error");
        a.Add("-nostats");
        // 低延迟输入：不做探测、不做缓冲、按 h264 裸流解析
        a.Add("-fflags"); a.Add("nobuffer");
        a.Add("-flags"); a.Add("low_delay");
        a.Add("-flags2"); a.Add("+fast");
        a.Add("-analyzeduration"); a.Add("0");
        a.Add("-probesize"); a.Add("32");
        // 硬件加速：自动协商，失败会退回软解
        a.Add("-hwaccel"); a.Add("auto");
        a.Add("-threads"); a.Add(_decodeThreads.ToString());
        a.Add("-f"); a.Add("h264");
        a.Add("-i"); a.Add("pipe:0");
        // 输出控制：不限帧率（-r 不设），由读取侧丢弃旧帧来控制延迟
        a.Add("-pix_fmt"); a.Add(pixFmt);
        a.Add("-f"); a.Add("rawvideo");
        a.Add("pipe:1");

        var sb = new StringBuilder(_ffmpegPath);
        foreach (var arg in a) sb.Append(' ').Append(arg);
        Log.Debug("[ffmpeg] 命令行: " + sb);

        _stderrTail.Clear();
        _proc = new Process { StartInfo = psi };
        _proc.Start();
        _running = true;
        _framesDecoded = 0;
        _framesDropped = 0;
        _lastFrameAt = DateTime.UtcNow;
        PixelFormat = pixFmt;
        FrameWidth = outW;
        FrameHeight = outH;
        // 行步长（Stride）只描述一行像素的字节数：
        //   NV12 → Y 平面一行 outW 字节；BGRA → outW*4 字节
        // 整帧大小另算（NV12 额外多出半高的一整行 UV，共 1.5 倍）。
        FrameStride = mode == DecodeMode.Nv12 ? outW : outW * 4;

        Log.Info($"[ffmpeg] 已启动 pid={_proc.Id}，解码 {codedWidth}x{codedHeight} → " +
                 $"{ModeLabel(mode)}（线程 {_decodeThreads}）");

        // 注意：这里不能用 -fps_mode passthrough / vsync 0。
        // 设备端是动态帧率（静态画面甚至不出帧），保持时间戳会让 ffmpeg 卡在
        // 等待"到点"而不向下游输出，表现为画面不动。用默认的 CFR 输出、
        // 由我们只取最新帧来保证低延迟（旧帧直接丢弃）。

        _stdoutThread = new Thread(() => ReadFramesLoop(mode, outW, outH))
        {
            IsBackground = true,
            Name = "ffmpeg-stdout",
            Priority = ThreadPriority.AboveNormal
        };
        _stdoutThread.Start();

        _stderrThread = new Thread(ReadStderrLoop)
        {
            IsBackground = true,
            Name = "ffmpeg-stderr"
        };
        _stderrThread.Start();
    }

    private static string ModeLabel(DecodeMode mode) => mode == DecodeMode.Nv12 ? "NV12" : "BGRA";

    private void ReadStderrLoop()
    {
        var proc = _proc;
        if (proc is null) return;
        try
        {
            string? line;
            while ((line = proc.StandardError.ReadLine()) is not null)
            {
                if (line.Length == 0) continue;
                if (_stderrTail.Length < 8192) _stderrTail.AppendLine(line);
                if (Log.Verbose) Log.Debug("[ffmpeg] " + line);
                ParseDiagnostics(line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 进程被关闭时正常发生
        }
    }

    private static readonly HashSet<string> HwPixelFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "d3d11", "d3d11_vld", "dxva2_vld", "cuda", "qsv", "vaapi", "vaapi_vld",
        "vdpau", "videotoolbox", "mediacodec", "opencl", "vulkan", "drm_prime"
    };

    private void ParseDiagnostics(string line)
    {
        // "Reinit context to WxH, pix_fmt: xxx" —— ffmpeg 每次重配解码上下文都会打这行。
        //
        // 注意：启用 -hwaccel auto 时，ffmpeg 会先按软件解码初始化一次
        // （pix_fmt: yuv420p），随后探测到可用的硬件加速再「Reinit」一次
        // （pix_fmt: dxva2_vld）。两次日志间隔只有 ~0.1 秒。
        // 所以不能看到第一行就下结论，否则界面/日志会先闪出「软件解码」，
        // 让用户误以为在用软解 —— 实际最终是硬解。
        //
        // 处理方式：软解结果先延迟确认；一旦出现硬解格式就立即确定，且不再回退。
        int idx = line.IndexOf("pix_fmt:", StringComparison.Ordinal);
        if (idx >= 0)
        {
            var fmt = line[(idx + 8)..].Trim().TrimEnd(',', ' ');
            int space = fmt.IndexOf(' ');
            if (space > 0) fmt = fmt[..space];
            if (fmt.Length > 0 && fmt != PixelFormat)
            {
                bool hw = HwPixelFormats.Contains(fmt);

                // 已经是硬解就不再被后续的软解日志覆盖（避免误判回退）
                if (IsHardwareAccelerated && !hw) return;

                if (hw)
                {
                    // 硬解确定：立刻生效并取消待确认的软解
                    _pendingSoftwareFmt = null;
                    IsHardwareAccelerated = true;
                    PixelFormat = fmt;
                    Log.Info($"[ffmpeg] 解码方式: 硬件加速 (pix_fmt={fmt})");
                }
                else
                {
                    // 软解先挂起，等硬解探测结果；由 ConfirmDecodeMode 最终落定
                    _pendingSoftwareFmt = fmt;
                    PixelFormat = fmt;
                }
            }
        }

        if (line.Contains("Using auto hwaccel type", StringComparison.Ordinal))
            Log.Debug("[ffmpeg] " + line.Trim());

        if (line.Contains("Failed setup for format", StringComparison.Ordinal))
            Log.Warn("[ffmpeg] 硬件加速初始化失败（已回退软解）: " + line.Trim());
    }

    /// <summary>待确认的软件解码格式（等硬解探测结束后再落定）。</summary>
    private string? _pendingSoftwareFmt;

    /// <summary>
    /// 解码启动后的确认阶段：给 ffmpeg 一点时间完成 hwaccel 探测。
    /// 若始终没有出现硬解格式，才最终认定为软件解码。
    /// </summary>
    public void ConfirmDecodeMode()
    {
        if (IsHardwareAccelerated) return;
        if (_pendingSoftwareFmt is null) return;

        PixelFormat = _pendingSoftwareFmt;
        IsHardwareAccelerated = false;
        _pendingSoftwareFmt = null;
        Log.Info($"[ffmpeg] 解码方式: 软件解码 (pix_fmt={PixelFormat})");
    }

    /// <summary>读 rawvideo 帧循环：阻塞读满一帧，替换「最新帧」。</summary>
    private void ReadFramesLoop(DecodeMode mode, int width, int height)
    {
        var proc = _proc;
        if (proc is null) return;
        var stream = proc.StandardOutput.BaseStream;

        // 整帧字节数：NV12 = w*h*1.5（Y 平面 w*h + UV 平面 w*h/2）；BGRA = w*h*4
        int bytesPerPixelTimes2 = mode == DecodeMode.Nv12 ? 3 : 8;
        int frameSize = width * height * bytesPerPixelTimes2 / 2;
        // 读缓冲按 4 字节对齐，避免非标准尺寸下 Read 到半平面
        frameSize = (frameSize + 3) & ~3;
        int yStride = width;
        int bgraStride = width * 4;
        if (frameSize <= 0)
        {
            Failed?.Invoke("解码器输出尺寸非法");
            return;
        }

        var buffer = new byte[frameSize];
        // 双缓冲：读满一帧后把它交给渲染，自己继续读下一个缓冲，避免渲染拷贝阻塞读
        var spare = new byte[frameSize];

        try
        {
            while (_running)
            {
                int pos = 0;
                while (pos < frameSize)
                {
                    int n = stream.Read(buffer, pos, frameSize - pos);
                    if (n <= 0)
                    {
                        if (_running) OnDecoderEnded("ffmpeg stdout 结束");
                        return;
                    }
                    pos += n;
                }

                Interlocked.Increment(ref _framesDecoded);
                _lastFrameAt = DateTime.UtcNow;
                var frame = new DecodedFrame(
                    buffer, width, height,
                    mode == DecodeMode.Nv12 ? yStride : bgraStride,
                    mode, 0);
                lock (_frameGate)
                {
                    if (_latest is not null) Interlocked.Increment(ref _framesDropped);
                    _latest = frame;
                }

                (buffer, spare) = (spare, buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (_running) OnDecoderEnded($"读帧异常: {ex.Message}");
        }
    }

    private void OnDecoderEnded(string reason)
    {
        if (!_running) return;
        _running = false;
        string detail = _stderrTail.Length > 0 ? FirstLine(_stderrTail.ToString().Trim()) : "";
        Log.Warn($"[ffmpeg] {reason}" + (detail.Length > 0 ? $"：{detail}" : ""));
        Failed?.Invoke(reason + (detail.Length > 0 ? "：" + detail : ""));
    }

    /// <summary>把一段 NALU（Annex-B，含起始码）写进 ffmpeg stdin。</summary>
    public void Write(ReadOnlySpan<byte> nalu)
    {
        var proc = _proc;
        if (proc is null || !_running) return;
        try
        {
            proc.StandardInput.BaseStream.Write(nalu);
            proc.StandardInput.BaseStream.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (_running) OnDecoderEnded($"写入解码器失败: {ex.Message}");
        }
    }

    /// <summary>解码器是否还活着（写不进去或太久没出帧）。</summary>
    public bool IsHealthy(int noFrameTimeoutMs = 15000)
    {
        var proc = _proc;
        if (proc is null || !_running) return false;
        if (proc.HasExited) return false;
        return (DateTime.UtcNow - _lastFrameAt).TotalMilliseconds < noFrameTimeoutMs
            || FramesDecoded == 0;   // 还没出过帧时给它时间
    }

    private void DisposeProcess()
    {
        _running = false;
        var proc = _proc;
        _proc = null;
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                try { proc.StandardInput.BaseStream.Close(); } catch { }
                if (!proc.WaitForExit(1500)) proc.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }

    public void Stop()
    {
        _running = false;
        var proc = _proc;
        if (proc is not null)
        {
            try { proc.StandardInput.BaseStream.Close(); } catch { }
        }
        DisposeProcess();
    }

    public void Dispose() => Stop();
}
