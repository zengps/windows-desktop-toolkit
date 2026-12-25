# 生成校园网重连的图标：深蓝底 + 白色 WiFi 三段弧 + 环形重连箭头。
#
# 每个尺寸单独按比例绘制而不是从大图缩放：16px 下缩放出来的细弧会糊成一团。
#
# 用法：python make_icon.py    产物 campus-net.ico

import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "campus-net.ico")
SIZES = [16, 24, 32, 48, 64, 128, 256]

BG = (30, 64, 124, 255)       # 深蓝，与桥接的青、监工的橙棕蓝紫都拉开
FG = (255, 255, 255, 255)


def draw_one(size):
    # 4 倍超采样再缩小，边缘才不会有锯齿
    s = size * 4
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    radius = int(s * 0.22)
    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=BG)

    # WiFi 三段弧，圆心在下方偏中
    cx, cy = s * 0.5, s * 0.72
    w = max(1, int(round(s * 0.055)))
    for r in (s * 0.34, s * 0.24, s * 0.14):
        d.arc([cx - r, cy - r, cx + r, cy + r], start=218, end=322, fill=FG, width=w)

    # 底部圆点，读作"连上了"
    dot = s * 0.045
    d.ellipse([cx - dot, cy - dot, cx + dot, cy + dot], fill=FG)

    # 环形重连箭头：右下角一段开口圆弧 + 三角箭头
    ar = s * 0.155
    ax, ay = s * 0.735, s * 0.265
    d.arc([ax - ar, ay - ar, ax + ar, ay + ar], start=95, end=345,
          fill=FG, width=max(1, int(round(s * 0.05))))
    tip = s * 0.062
    d.polygon(
        [(ax + ar * 0.05, ay - ar - tip * 0.55),
         (ax + ar * 0.05 + tip * 1.5, ay - ar + tip * 0.15),
         (ax + ar * 0.05, ay - ar + tip * 0.85)],
        fill=FG,
    )

    return img.resize((size, size), Image.LANCZOS)


def main():
    frames = [draw_one(n) for n in SIZES]
    # append_images 是必须的：只传 sizes= 的话 Pillow 会拿基准图自己缩放，
    # 上面按比例重画的那些帧一个也不会进文件。
    #
    # bitmap_format="bmp" 也是必须的：Pillow 默认把 64 以上的帧写成 PNG 压缩格式，
    # Explorer 读得了，但 .NET 的 System.Drawing.Icon 读不了，会抛
    # "Requested range extends past the end of the array"。
    frames[-1].save(
        OUT,
        format="ICO",
        sizes=[(n, n) for n in SIZES],
        bitmap_format="bmp",
        append_images=frames[:-1],
    )
    print("wrote", OUT, os.path.getsize(OUT), "bytes")


if __name__ == "__main__":
    main()
