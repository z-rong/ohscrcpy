using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OhScrcpyDesktop;

/// <summary>
/// 把解码出的原始帧转成 WPF 可渲染的位图。
/// 为保证流畅度，复用同一个 <see cref="WriteableBitmap"/>：尺寸不变时原地覆写像素，
/// 只在尺寸变化（首次出图、屏幕旋转）时重建。
/// </summary>
public sealed class FrameRenderer : IDisposable
{
    private WriteableBitmap? _bitmap;
    private int _width;
    private int _height;
    private byte[]? _scratch;

    /// <summary>
    /// 上一帧检测到的内容区。
    ///
    /// 注意：**不能只检测一次就永久缓存**。实测发现首帧常常是设备启动过程中的
    /// 过渡画面（黑屏 / 锁屏 / 开机动画），此时检测出来的裁剪区域是错的，
    /// 而按帧尺寸缓存后这个错误结果会被一直沿用 —— 表现为「偶尔画面被裁坏」，
    /// 概率取决于首帧到达瞬间设备屏幕的内容。
    ///
    /// 现在的策略：前若干帧持续检测，连续 <see cref="StableHits"/> 次结果一致
    /// 才锁定；锁定后再隔一段时间复核一次，若发现长期不一致就重新学习。
    /// </summary>
    private LetterboxDetector.CropRect _lastCrop;
    private int _cropFrameW;
    private int _cropFrameH;

    /// <summary>候选裁剪区（尚未稳定）。</summary>
    private LetterboxDetector.CropRect _candidateCrop;
    /// <summary>候选区连续命中次数。</summary>
    private int _candidateHits;

    /// <summary>连续多少次结果一致才认为稳定、可以锁定。</summary>
    private const int StableHits = 3;

    /// <summary>锁定后经过多少帧复核一次（尺寸变化时立即重新学习）。</summary>
    private const int RecheckInterval = 120;

    private int _framesSinceLock;

    /// <summary>裁剪区是否已稳定锁定。</summary>
    private bool _cropLocked;

    public WriteableBitmap? Bitmap => _bitmap;

    /// <summary>位图对象重建时触发（UI 需重新绑定 Image.Source）。</summary>
    public event Action<WriteableBitmap>? BitmapChanged;

    /// <summary>
    /// 把一帧转正后写入位图。必须在 UI 线程调用。
    ///
    /// 处理顺序很关键：
    ///   1) 先在**原始帧坐标系**里检测并裁掉四周黑边 —— 有些设备（实测 nantiandev1）
    ///      把竖屏内容等比放进横画布，两侧留大片黑边；不裁就旋转会把黑边一起转过去，
    ///      画面看起来缩成一小块。
    ///   2) 再按 <paramref name="rotationDegrees"/>（需要顺时针旋转的角度）把裁剪结果转正。
    ///
    /// 真机验证：nantiandev1（DMS Rotation=3 → 270°）的原始帧是 1920x1200 画布，
    /// 内容只有中间 748x1198 的竖条且上下颠倒；裁出该区域后顺时针转 270°，
    /// 得到 1198x748 的正立画面，文字方向与设备原生截图一致。
    /// </summary>
    public void Render(FfmpegDecoder.DecodedFrame frame, int rotationDegrees)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return;

        // 1) 检测黑边（YUV 系列都能直接扫 Y 平面；BGRA 走保守路径不裁）
        var crop = new LetterboxDetector.CropRect(0, 0, frame.Width, frame.Height);
        if (frame.Mode == DecodeMode.Yuv420p || frame.Mode == DecodeMode.Nv12)
        {
            crop = ResolveCrop(frame);
        }

        // 2) 旋转裁剪后的内容
        int rot = NormalizeRotation(rotationDegrees);
        bool swap = rot is 90 or 270;
        int displayW = swap ? crop.Height : crop.Width;
        int displayH = swap ? crop.Width : crop.Height;
        if (displayW <= 0 || displayH <= 0) return;

        EnsureBitmap(displayW, displayH);
        if (_bitmap is null) return;

        byte[] bgra = frame.Mode switch
        {
            DecodeMode.Yuv420p => Yuv420pToBgra(frame, crop, rot, displayW, displayH),
            DecodeMode.Nv12 => Nv12ToBgra(frame, crop, rot, displayW, displayH),
            _ => RotateBgra(frame, rot, displayW, displayH)
        };

        _bitmap.WritePixels(new Int32Rect(0, 0, displayW, displayH), bgra, displayW * 4, 0);
    }

    private static int NormalizeRotation(int deg)
    {
        int r = deg % 360;
        if (r < 0) r += 360;
        return r is 90 or 180 or 270 ? r : 0;
    }

    /// <summary>
    /// 决定本帧该用的裁剪区域。
    ///
    /// 为什么不能「检测一次就永久缓存」：首帧经常是设备启动过程中的过渡画面
    /// （黑屏 / 锁屏 / 开机动画），那时检测出的黑边是假的；一旦按帧尺寸缓存，
    /// 这个错误结果会被一直沿用，于是「偶尔画面被裁坏」—— 概率取决于首帧
    /// 到达瞬间设备屏幕上是什么。
    ///
    /// 现在的做法：
    ///   · 未锁定时每帧都检测，连续 <see cref="StableHits"/> 次结果一致才锁定；
    ///   · 锁定时立刻生效（用最新候选），不会因为等待稳定而不出画面；
    ///   · 锁定后每 <see cref="RecheckInterval"/> 帧复核一次，
    ///     若连续多次与锁定值不同（例如设备旋转、进入全屏应用），重新学习；
    ///   · 帧尺寸一变立刻丢弃旧结论，从头学习。
    /// </summary>
    private LetterboxDetector.CropRect ResolveCrop(FfmpegDecoder.DecodedFrame frame)
    {
        // 尺寸变了：之前的结论全部作废
        if (_cropFrameW != frame.Width || _cropFrameH != frame.Height)
        {
            _cropFrameW = frame.Width;
            _cropFrameH = frame.Height;
            _lastCrop = new LetterboxDetector.CropRect(0, 0, frame.Width, frame.Height);
            _candidateCrop = default;
            _candidateHits = 0;
            _cropLocked = false;
            _framesSinceLock = 0;
        }

        // 已锁定：多数帧直接复用，偶尔复核
        if (_cropLocked)
        {
            _framesSinceLock++;
            if (_framesSinceLock < RecheckInterval) return _lastCrop;

            _framesSinceLock = 0;
            var check = LetterboxDetector.DetectNv12(frame.Buffer, frame.Width, frame.Height);
            if (check == _lastCrop) return _lastCrop;

            // 与锁定值不同：不立刻改，重新进入学习流程
            _cropLocked = false;
            _candidateCrop = check;
            _candidateHits = 1;
            return _lastCrop;
        }

        // 学习中：每帧检测，连续一致才锁定
        var detected = LetterboxDetector.DetectNv12(frame.Buffer, frame.Width, frame.Height);
        if (_candidateHits > 0 && detected == _candidateCrop)
        {
            _candidateHits++;
        }
        else
        {
            _candidateCrop = detected;
            _candidateHits = 1;
        }

        // 即使还没稳定也先用当前检测值，保证首帧就能出画面
        _lastCrop = detected;

        if (_candidateHits >= StableHits)
        {
            _cropLocked = true;
            _framesSinceLock = 0;
            Log.Debug($"[render] 黑边检测已锁定: {detected.Width}x{detected.Height} " +
                      $"(offset {detected.X},{detected.Y}, 帧 {frame.Width}x{frame.Height})");
        }

        return _lastCrop;
    }

    private void EnsureBitmap(int width, int height)
    {
        if (_bitmap is not null && _width == width && _height == height) return;
        _width = width;
        _height = height;
        _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        BitmapChanged?.Invoke(_bitmap);
    }

    /// <summary>当前位图尺寸（= 裁剪并旋转后的显示尺寸）。</summary>
    public int DisplayWidth => _width;
    public int DisplayHeight => _height;

    /// <summary>
    /// NV12 → BGRA（先按 crop 取出内容区，再按 rot 旋转）。
    /// NV12 布局：先 Y 平面 w*h 字节，再 UV 交错平面（每 2×2 像素共用一对 UV）。
    /// 色彩按 BT.601 有限范围（视频默认），整数运算省掉浮点开销。
    /// </summary>
    private byte[] Nv12ToBgra(FfmpegDecoder.DecodedFrame frame,
        LetterboxDetector.CropRect crop, int rot, int outW, int outH)
    {
        int w = frame.Width, h = frame.Height;
        var src = frame.Buffer;
        int ySize = w * h;

        int need = outW * outH * 4;
        if (_scratch is null || _scratch.Length < need) _scratch = new byte[need];
        var dst = _scratch;
        Array.Clear(dst, 0, need);

        int cropW = crop.Width, cropH = crop.Height;

        for (int cy = 0; cy < cropH; cy++)
        {
            int y = crop.Y + cy;
            if (y < 0 || y >= h) continue;
            int rowY = y * w;
            int rowUv = ySize + (y >> 1) * w;

            for (int cx = 0; cx < cropW; cx++)
            {
                int x = crop.X + cx;
                if (x < 0 || x >= w) continue;

                int yIndex = rowY + x;
                if (yIndex >= src.Length) continue;

                int Y = src[yIndex];
                int uvIndex = rowUv + (x & ~1);
                int U = 0, V = 0;
                if (uvIndex + 1 < src.Length)
                {
                    U = src[uvIndex] - 128;
                    V = src[uvIndex + 1] - 128;
                }

                int c = Y - 16;
                int r = (298 * c + 409 * V + 128) >> 8;
                int g = (298 * c - 100 * U - 208 * V + 128) >> 8;
                int b = (298 * c + 516 * U + 128) >> 8;

                // 在「裁剪后」的坐标系里旋转
                Map(rot, cx, cy, cropW, cropH, out int dx, out int dy);
                int o = (dy * outW + dx) * 4;
                if (o < 0 || o + 3 >= dst.Length) continue;

                dst[o] = Clamp(b);
                dst[o + 1] = Clamp(g);
                dst[o + 2] = Clamp(r);
                dst[o + 3] = 255;
            }
        }
        return dst;
    }

    /// <summary>
    /// YUV420P → BGRA（三平面：Y 全尺寸，U/V 各四分之一尺寸）。
    ///
    /// 这是 h264 解码器的**原生输出格式**，用它可以让 ffmpeg 完全不做像素
    /// 格式转换 —— 也就不需要 swscale 和 scale 滤镜，frozen 体积能做到 2.5 MB
    /// （相比带 swscale 的完整构建 111 MB）。
    ///
    /// 平面布局（width=w, height=h）：
    ///   Y: [0, w*h)
    ///   U: [w*h, w*h + w*h/4)
    ///   V: [w*h + w*h/4, w*h + w*h/2)
    /// 每个 U/V 样本覆盖 2×2 个像素。
    /// </summary>
    private byte[] Yuv420pToBgra(FfmpegDecoder.DecodedFrame frame,
        LetterboxDetector.CropRect crop, int rot, int outW, int outH)
    {
        int w = frame.Width, h = frame.Height;
        var src = frame.Buffer;
        int ySize = w * h;
        int uvW = (w + 1) / 2;
        int uvH = (h + 1) / 2;
        int uOffset = ySize;
        int vOffset = ySize + uvW * uvH;

        int need = outW * outH * 4;
        if (_scratch is null || _scratch.Length < need) _scratch = new byte[need];
        var dst = _scratch;
        Array.Clear(dst, 0, need);

        int cropW = crop.Width, cropH = crop.Height;

        for (int cy = 0; cy < cropH; cy++)
        {
            int y = crop.Y + cy;
            if (y < 0 || y >= h) continue;

            int rowY = y * w;
            // 色度平面按 2×2 采样：同一个 rowUv 供两行像素复用
            int rowUv = (y >> 1) * uvW;

            for (int cx = 0; cx < cropW; cx++)
            {
                int x = crop.X + cx;
                if (x < 0 || x >= w) continue;

                int yIndex = rowY + x;
                if (yIndex >= src.Length) continue;

                int Y = src[yIndex];

                int uvIndex = rowUv + (x >> 1);
                int U = 0, V = 0;
                if (uvIndex < src.Length)
                {
                    U = src[uOffset + uvIndex] - 128;
                    V = src[vOffset + uvIndex] - 128;
                }

                int c = Y - 16;
                int r = (298 * c + 409 * V + 128) >> 8;
                int g = (298 * c - 100 * U - 208 * V + 128) >> 8;
                int b = (298 * c + 516 * U + 128) >> 8;

                // 在「裁剪后」的坐标系里旋转
                Map(rot, cx, cy, cropW, cropH, out int dx, out int dy);
                int o = (dy * outW + dx) * 4;
                if (o < 0 || o + 3 >= dst.Length) continue;

                dst[o] = Clamp(b);
                dst[o + 1] = Clamp(g);
                dst[o + 2] = Clamp(r);
                dst[o + 3] = 255;
            }
        }
        return dst;
    }

    /// <summary>BGRA 帧旋转（ffmpeg 已完成 YUV→RGB）。</summary>
    private byte[] RotateBgra(FfmpegDecoder.DecodedFrame frame, int rot, int outW, int outH)
    {
        var src = frame.Buffer;
        int w = frame.Width, h = frame.Height;

        int need = outW * outH * 4;
        if (_scratch is null || _scratch.Length < need) _scratch = new byte[need];
        var dst = _scratch;

        if (rot == 0)
        {
            // 逐行拷贝（源行宽可能被 stride 对齐过）
            for (int y = 0; y < h; y++)
            {
                int si = y * frame.Stride;
                int di = y * w * 4;
                if (si + w * 4 > src.Length) break;
                Buffer.BlockCopy(src, si, dst, di, w * 4);
            }
            return dst;
        }

        for (int y = 0; y < h; y++)
        {
            int rowStart = y * frame.Stride;
            for (int x = 0; x < w; x++)
            {
                int si = rowStart + x * 4;
                if (si + 3 >= src.Length) continue;

                Map(rot, x, y, w, h, out int dx, out int dy);
                int di = (dy * outW + dx) * 4;
                if (di < 0 || di + 3 >= dst.Length) continue;

                dst[di] = src[si];
                dst[di + 1] = src[si + 1];
                dst[di + 2] = src[si + 2];
                dst[di + 3] = src[si + 3];
            }
        }
        return dst;
    }

    /// <summary>源坐标 → 转正后坐标。</summary>
    private static void Map(int rot, int x, int y, int w, int h, out int dx, out int dy)
    {
        switch (rot)
        {
            case 90: dx = h - 1 - y; dy = x; break;            // 顺时针 90°
            case 180: dx = w - 1 - x; dy = h - 1 - y; break;
            case 270: dx = y; dy = w - 1 - x; break;           // 顺时针 270° = 逆时针 90°
            default: dx = x; dy = y; break;
        }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

    public void Dispose()
    {
        _bitmap = null;
        _scratch = null;
        BitmapChanged = null;
    }
}
