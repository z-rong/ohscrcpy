using System;

namespace OhScrcpyDesktop;

/// <summary>
/// 自动检测编码帧里的「真实内容区域」。
///
/// 为什么需要它：某些设备（实测 nantiandev1，MIPI 面板 Rotation=3）的编码帧是
/// 一块 1920x1200 的画布，但真实内容只占中间约 748x1198 的竖条，两侧是纯黑填充。
/// 直接整帧旋转会把黑边一起转过去，画面看起来「缩成一小块」。
///
/// 做法：扫描四条边，找出连续纯黑（亮度低于阈值）的宽度，据此裁出内容区。
/// 只处理「整行/整列都黑」的情形，避免误裁画面里本来就有的深色区域。
/// </summary>
internal static class LetterboxDetector
{
    /// <summary>判定为「黑边」的亮度阈值（0-255）。</summary>
    private const int BlackThreshold = 20;

    /// <summary>黑边最多占单边的比例；超过这个比例就认为检测不可信，放弃裁剪。</summary>
    private const double MaxBorderFraction = 0.45;

    public readonly record struct CropRect(int X, int Y, int Width, int Height)
    {
        public bool IsEmpty => Width <= 0 || Height <= 0;
        public bool IsFull(int frameW, int frameH) => X == 0 && Y == 0 && Width == frameW && Height == frameH;
    }

    /// <summary>
    /// 在 NV12 帧的 Y 平面上检测黑边，返回内容区。
    /// 检测失败或没有黑边时返回整帧。
    /// </summary>
    public static CropRect DetectNv12(byte[] buffer, int width, int height)
    {
        if (buffer is null || width <= 1 || height <= 1) return new CropRect(0, 0, width, height);
        if (buffer.Length < width * height) return new CropRect(0, 0, width, height);

        int maxBorderX = (int)(width * MaxBorderFraction);
        int maxBorderY = (int)(height * MaxBorderFraction);

        int left = 0;
        while (left < maxBorderX && IsColumnBlack(buffer, width, height, left)) left++;

        int right = width - 1;
        while (right > width - 1 - maxBorderX && IsColumnBlack(buffer, width, height, right)) right--;

        int top = 0;
        while (top < maxBorderY && IsRowBlack(buffer, width, height, top)) top++;

        int bottom = height - 1;
        while (bottom > height - 1 - maxBorderY && IsRowBlack(buffer, width, height, bottom)) bottom--;

        int w = right - left + 1;
        int hgt = bottom - top + 1;

        // 裁完太小说明检测不可靠（例如整屏黑），保守地返回整帧
        if (w < width / 4 || hgt < height / 4) return new CropRect(0, 0, width, height);

        return new CropRect(left, top, w, hgt);
    }

    /// <summary>该列是否整列都是黑的（允许少量噪点）。</summary>
    private static bool IsColumnBlack(byte[] y, int width, int height, int x)
    {
        int step = Math.Max(1, height / 64);   // 抽样，避免每帧扫全图
        int checkedCount = 0;
        for (int row = 0; row < height; row += step, checkedCount++)
        {
            if (y[row * width + x] > BlackThreshold) return false;
        }
        return checkedCount > 0;
    }

    /// <summary>该行是否整行都是黑的。</summary>
    private static bool IsRowBlack(byte[] y, int width, int height, int row)
    {
        int offset = row * width;
        int step = Math.Max(1, width / 64);
        int checkedCount = 0;
        for (int col = 0; col < width; col += step, checkedCount++)
        {
            if (y[offset + col] > BlackThreshold) return false;
        }
        return checkedCount > 0;
    }
}
