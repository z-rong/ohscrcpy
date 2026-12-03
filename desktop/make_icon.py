"""生成 ohscrcpy Desktop 的应用图标：黑色背景 + 两台交错叠放的电脑显示器。

设计要点
--------
· 两台显示器**尺寸完全相同**，蓝的在右上（后层）、白的在左下（前层）。
· 屏幕、支架、底座全部完整绘制，**所有交叉处都不省略** —— 线条直接穿过
  另一台，形成草图那样完整的交叉网格。
· 图形整体缩放内缩，四周留出均匀空白。小尺寸另有更大的缩放比例：
  缩太多会让线间距不足 1 像素，两台电脑糊成一团。

几何来源
--------
坐标按手绘草图量取后归一化到 0~1，再经 _fit() 缩放。反推验证（app-256.png）：
    蓝 bbox 归一化 (0.285, 0.172) - (0.824, 0.730)
    白 bbox 归一化 (0.172, 0.285) - (0.727, 0.844)
与下面的常量 + CONTENT_SCALE 完全吻合。

输出
----
    Assets/app.ico        多尺寸 ico（16/24/32/48/64/128/256），用于 exe 图标
    Assets/app-title.png  22px 特制版，标题栏按实际显示尺寸绘制，避免二次缩放
    Assets/app-24/32/64/256.png   窗口 Icon 与文档配图

用法
----
    python make_icon.py
"""

from PIL import Image, ImageDraw
import os

OUT_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "Assets")
os.makedirs(OUT_DIR, exist_ok=True)

SS = 4                      # 超采样倍数
BASE = 256                  # 母版尺寸
S = BASE * SS

# ── 配色 ────────────────────────────────────────────────────────────────────
WHITE = (255, 255, 255, 255)
BLUE = (74, 158, 255, 255)
BG_TOP = (22, 22, 22)       # 黑底（大尺寸用上下渐变，保留一点层次）
BG_BOTTOM = (8, 8, 8)
BG_SOLID = (12, 12, 12)     # 小尺寸纯黑，像素更干净

# ── 几何（原始归一化坐标，尚未内缩）──────────────────────────────────────────
# 后层：蓝（右上）
B_X0, B_Y0 = 0.2065, 0.0500
B_X1, B_Y1 = 0.9500, 0.4610
B_STAND_X = 0.5860
B_BASE_Y = 0.7934
B_BASE_X0, B_BASE_X1 = 0.3435, 0.8130

# 前层：白（左下）
W_X0, W_Y0 = 0.0500, 0.2065
W_X1, W_Y1 = 0.8130, 0.6175
W_STAND_X = 0.4410
W_BASE_Y = 0.9500
W_BASE_X0, W_BASE_X1 = 0.1870, 0.6566

CORNER_RATIO = 0.10         # 屏幕四角圆角半径（相对屏高）

# 整体缩放：0.73 → 四周留白约 17%
# 小尺寸不能跟着缩，否则线间距不足，两台电脑会糊在一起
CONTENT_SCALE = 0.73
CONTENT_SCALE_SMALL = 0.88


def _fit(v, small=False):
    """把原始归一化坐标以中心 0.5 为基准缩放，返回内缩后的坐标。"""
    scale = CONTENT_SCALE_SMALL if small else CONTENT_SCALE
    return 0.5 + (v - 0.5) * scale


def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))


def rounded_gradient(size, radius, top_color, bottom_color):
    """圆角矩形 + 垂直渐变（大图标底）。"""
    grad = Image.new("RGB", (1, size), top_color)
    px = grad.load()
    for y in range(size):
        px[0, y] = lerp(top_color, bottom_color, y / max(1, size - 1))
    grad = grad.resize((size, size), Image.BILINEAR)

    mask = Image.new("L", (size, size), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        [0, 0, size - 1, size - 1], radius=radius, fill=255)

    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)
    return out


def draw_display(d, n, geom, color, stroke, small=False):
    """画一台显示器：屏幕圆角框 + 支架竖杆 + 底座横杆。

    全部只描边、内部透明，线条画满不挖空 —— 两台叠放时交叉处自然形成网格。
    """
    x0, y0, x1, y1, stand_x, base_y, bx0, bx1 = geom
    x0, y0 = _fit(x0, small), _fit(y0, small)
    x1, y1 = _fit(x1, small), _fit(y1, small)
    stand_x, base_y = _fit(stand_x, small), _fit(base_y, small)
    bx0, bx1 = _fit(bx0, small), _fit(bx1, small)

    radius = (y1 - y0) * n * CORNER_RATIO
    d.rounded_rectangle([(x0 * n, y0 * n), (x1 * n, y1 * n)],
                        radius=radius, outline=color, width=stroke)

    # 支架：从屏幕下边中点到 base_y
    d.line([(stand_x * n, y1 * n), (stand_x * n, base_y * n)],
           fill=color, width=stroke)

    # 底座横杆
    d.line([(bx0 * n, base_y * n), (bx1 * n, base_y * n)],
           fill=color, width=stroke)


def draw_glyph(img, n, small):
    """先画蓝（后层），再画白（前层）直接覆盖 —— 交叉处不做任何断开。"""
    stroke = max(2, int(round((0.086 if small else 0.040) * n)))
    d = ImageDraw.Draw(img)

    draw_display(d, n,
                 (B_X0, B_Y0, B_X1, B_Y1, B_STAND_X, B_BASE_Y, B_BASE_X0, B_BASE_X1),
                 BLUE, stroke, small)
    draw_display(d, n,
                 (W_X0, W_Y0, W_X1, W_Y1, W_STAND_X, W_BASE_Y, W_BASE_X0, W_BASE_X1),
                 WHITE, stroke, small)
    return img


def make_icon(size):
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    canvas.alpha_composite(rounded_gradient(size, int(size * 0.22), BG_TOP, BG_BOTTOM))
    draw_glyph(canvas, size, small=False)
    return canvas


def make_icon_small(size):
    """小尺寸：不圆角、纯黑底，像素更干净。"""
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    canvas.alpha_composite(Image.new("RGBA", (size, size), BG_SOLID + (255,)))
    draw_glyph(canvas, size, small=True)
    return canvas


def main():
    master = make_icon(S).resize((BASE, BASE), Image.LANCZOS)
    master.save(os.path.join(OUT_DIR, "app.ico"), format="ICO",
                sizes=[(16, 16), (24, 24), (32, 32), (48, 48),
                       (64, 64), (128, 128), (256, 256)])
    print("wrote app.ico")

    # 小尺寸各自独立绘制，不靠缩小母版
    small_24 = make_icon_small(24 * SS).resize((24, 24), Image.LANCZOS)
    small_32 = make_icon_small(32 * SS).resize((32, 32), Image.LANCZOS)
    title_22 = make_icon_small(22 * SS).resize((22, 22), Image.LANCZOS)

    title_22.save(os.path.join(OUT_DIR, "app-title.png"), format="PNG")
    small_24.save(os.path.join(OUT_DIR, "app-24.png"), format="PNG")
    small_32.save(os.path.join(OUT_DIR, "app-32.png"), format="PNG")
    master.resize((64, 64), Image.LANCZOS).save(
        os.path.join(OUT_DIR, "app-64.png"), format="PNG")
    master.save(os.path.join(OUT_DIR, "app-256.png"), format="PNG")
    print("wrote app-title.png / app-24/32/64/256.png")


if __name__ == "__main__":
    main()
