# 生成出口台面的图标：深青底 + 一进十出的分流图形。
#
# 语义对上这个程序做的事：左边一个入口，右边十条出口通道，其中一条高亮
# 表示"当前选中的那一条"。和同一批桌面程序的配色刻意拉开 ——
# 升级中心橙棕、校园网重连深蓝、桥接青，这里用深青绿。
#
# 每个尺寸单独按比例绘制而不是从大图缩放：16px 下缩放出来的细线会糊成一团。
#
# 用法：python make_icon.py    产物 exitboard.ico

import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "exitboard.ico")
SIZES = [16, 24, 32, 48, 64, 128, 256]

BG = (17, 74, 74, 255)        # 深青绿
FG = (255, 255, 255, 255)
HI = (122, 226, 190, 255)     # 高亮那一条出口


def draw_one(size):
    # 4 倍超采样再缩小，边缘才不会有锯齿
    s = size * 4
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=int(s * 0.22), fill=BG)

    # 入口：左侧竖直汇聚点
    ex, ey = s * 0.22, s * 0.5
    r = s * 0.062
    d.ellipse([ex - r, ey - r, ex + r, ey + r], fill=FG)

    # 出口：右侧五条横线（16px 下十条会糊成一片，取一半读作"多路"）
    lanes = 5
    line_w = max(1, int(round(s * 0.05)))
    x0, x1 = s * 0.40, s * 0.82
    top, bottom = s * 0.22, s * 0.78
    step = (bottom - top) / float(lanes - 1)
    highlight = 1                      # 第二条高亮，避免落在正中显得呆板
    for i in range(lanes):
        y = top + step * i
        color = HI if i == highlight else FG
        # 从入口斜拉到该通道起点，再水平出去：读作分流
        d.line([ex + r * 0.6, ey, x0, y], fill=color, width=max(1, line_w - 1))
        d.line([x0, y, x1, y], fill=color, width=line_w)
        # 通道末端的小方块，读作"落点"
        b = s * 0.030
        d.rectangle([x1 - b, y - b, x1 + b, y + b], fill=color)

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
