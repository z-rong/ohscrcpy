using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OhScrcpyDesktop;

/// <summary>
/// 把解码出的原始帧转成 WPF 可渲染的位图。
/// 为保证流畅度，复用同一个 <see cref="WriteableBitmap"/>：尺寸不变时原地覆写像素，
/// 只在尺寸变化（首次出图、屏幕旋转）时重建。
///
/// 注意：这里只做「解码帧 → BGRA → 按 rotation 转正 → 写入整帧位图」，
/// **不做任何黑边检测或画面裁剪**。画面里的黑边也是设备画面的一部分，
/// 必须原样显示；是否裁切只能由设备端通过明确的元数据告知，不能靠扫像素猜。
/// </summary>
public sealed class FrameRenderer : IDisposable
{
    private WriteableBitmap? _bitmap;
    private int _width;
    private int _height;
    private byte[]? _scratch;

    public WriteableBitmap? Bitmap => _bitmap;

    /// <summary>位图对象重建时触发（UI 需重新绑定 Image.Source）。</summary>
    public event Action<WriteableBitmap>? BitmapChanged;

    /// <summary>
    /// 把一帧转正后写入位图。必须在 UI 线程调用。
    ///
    /// 处理顺序：
    ///   1) 按 <paramref name="rotationDegrees"/>（需要顺时针旋转的角度）把整帧转正；
    ///   2) 写入位图（旋转 90/270 时宽高互换）。
    /// 原帧的所有像素（含黑边）都保留。
    /// </summary>
    public void Render(FfmpegDecoder.DecodedFrame frame, int rotationDegrees)
    {
        if (frame.Width <= 0 || frame.Height <= 0) return;

        int rot = NormalizeRotation(rotationDegrees);
        bool swap = rot is 90 or 270;
        int displayW = swap ? frame.Height : frame.Width;
        int displayH = swap ? frame.Width : frame.Height;
        if (displayW <= 0 || displayH <= 0) return;

        EnsureBitmap(displayW, displayH);
        if (_bitmap is null) return;

        byte[] bgra = frame.Mode switch
        {
            DecodeMode.Yuv420p => Yuv420pToBgra(frame, rot, displayW, displayH),
            DecodeMode.Nv12 => Nv12ToBgra(frame, rot, displayW, displayH),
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

    private void EnsureBitmap(int width, int height)
    {
        if (_bitmap is not null && _width == width && _height == height) return;
        _width = width;
        _height = height;
        _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        BitmapChanged?.Invoke(_bitmap);
    }

    /// <summary>当前位图尺寸（= 整帧转正后的显示尺寸）。</summary>
    public int DisplayWidth => _width;
    public int DisplayHeight => _height;

    /// <summary>
    /// NV12 → BGRA（整帧，按 rot 旋转）。
    /// NV12 布局：先 Y 平面 w*h 字节，再 UV 交错平面（每 2×2 像素共用一对 UV）。
    /// 色彩按 BT.601 有限范围（视频默认），整数运算省掉浮点开销。
    /// </summary>
    private byte[] Nv12ToBgra(FfmpegDecoder.DecodedFrame frame,
        int rot, int outW, int outH)
    {
        int w = frame.Width, h = frame.Height;
        var src = frame.Buffer;
        int ySize = w * h;

        int need = outW * outH * 4;
        if (_scratch is null || _scratch.Length < need) _scratch = new byte[need];
        var dst = _scratch;
        Array.Clear(dst, 0, need);

        for (int y = 0; y < h; y++)
        {
            int rowY = y * w;
            int rowUv = ySize + (y >> 1) * w;

            for (int x = 0; x < w; x++)
            {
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

                Map(rot, x, y, w, h, out int dx, out int dy);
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
    /// YUV420P → BGRA（整帧，三平面：Y 全尺寸，U/V 各四分之一尺寸）。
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
        int rot, int outW, int outH)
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

        for (int y = 0; y < h; y++)
        {
            int rowY = y * w;
            // 色度平面按 2×2 采样：同一个 rowUv 供两行像素复用
            int rowUv = (y >> 1) * uvW;

            for (int x = 0; x < w; x++)
            {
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

                Map(rot, x, y, w, h, out int dx, out int dy);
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
