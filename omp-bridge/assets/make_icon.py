# 生成 omp 桥接的图标：青底 + 白色桥（桥面 + 两个桥墩 + 悬索弧）。
#
# 每个尺寸单独按比例绘制而不是从大图缩放：16px 下缩放出来的细线会糊成一团。
#
# 用法：python make_icon.py    产物 omp-bridge.ico

import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "omp-bridge.ico")
SIZES = [16, 24, 32, 48, 64, 128, 256]

BG = (13, 148, 136, 255)      # 青色，与两个监工的橙棕、蓝紫都拉开
FG = (255, 255, 255, 255)


def draw_one(size):
    # 4 倍超采样再缩小，边缘才不会有锯齿
    s = size * 4
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    radius = int(s * 0.22)
    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=BG)

    deck_y = s * 0.60
    deck_h = max(1.0, s * 0.055)
    left = s * 0.14
    right = s * 0.86

    # 悬索：一条下垂的弧，用折线近似，线宽随尺寸走
    cable_w = max(1, int(round(s * 0.035)))
    top_y = s * 0.30
    sag = s * 0.16
    pts = []
    steps = 24
    for i in range(steps + 1):
        t = i / float(steps)
        x = left + (right - left) * t
        # 抛物线，两端高中间低
        y = top_y + sag * (1.0 - 4.0 * (t - 0.5) ** 2)
        pts.append((x, y))
    d.line(pts, fill=FG, width=cable_w, joint="curve")

    # 两根塔柱，从桥面拉到悬索两端
    tower_w = max(1.0, s * 0.05)
    for x in (left, right):
        d.rectangle([x - tower_w / 2, top_y, x + tower_w / 2, deck_y + deck_h], fill=FG)

    # 桥面
    d.rectangle([s * 0.08, deck_y, s * 0.92, deck_y + deck_h], fill=FG)

    # 两个桥墩
    pier_w = max(1.0, s * 0.06)
    for x in (s * 0.32, s * 0.68):
        d.rectangle([x - pier_w / 2, deck_y + deck_h, x + pier_w / 2, s * 0.84], fill=FG)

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
