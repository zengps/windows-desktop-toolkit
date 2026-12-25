# 生成升级中心的图标。
#
# 每个尺寸单独绘制而不是从大图缩放：16px 下缩放出来的箭头会糊成一团，
# 按比例重画才能保证任务栏和标题栏上仍然认得出。
#
# 用法：python make_icon.py    产物 upgrade-center.ico

import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "upgrade-center.ico")
SIZES = [16, 24, 32, 48, 64, 128, 256]

BG = (45, 108, 223, 255)      # 与界面主色 #2D6CDF 一致
FG = (255, 255, 255, 255)


def draw_one(size):
    # 4 倍超采样再缩小，边缘才不会有锯齿
    s = size * 4
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    radius = int(s * 0.22)
    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=BG)

    # 向上的箭头：三角头 + 竖杆
    cx = s / 2.0
    head_top = s * 0.22
    head_bottom = s * 0.48
    head_half = s * 0.20
    d.polygon(
        [(cx, head_top), (cx - head_half, head_bottom), (cx + head_half, head_bottom)],
        fill=FG,
    )

    shaft_half = s * 0.075
    d.rectangle([cx - shaft_half, head_bottom - s * 0.01, cx + shaft_half, s * 0.68], fill=FG)

    # 底部横杠，读作"装到位"
    bar_half = s * 0.22
    bar_top = s * 0.755
    bar_h = s * 0.075
    d.rounded_rectangle(
        [cx - bar_half, bar_top, cx + bar_half, bar_top + bar_h],
        radius=int(bar_h / 2),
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
