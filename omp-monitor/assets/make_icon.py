# 生成 omp 监工的图标。
#
# 蓝紫底 + 白色雷达波纹 + 中心圆点（读作「盯着会话」），与 claude-monitor 的
# 橙褐色图标明显区分：两个图标会并列在桌面上，颜色是唯一一眼能分开的信号。
#
# 每个尺寸单独绘制而不是从大图缩放：16px 下缩放出来的波纹会糊成一团，
# 按比例重画才能保证任务栏和标题栏上仍然认得出。
#
# 用法：python make_icon.py    产物 omp-monitor.ico

import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "omp-monitor.ico")
SIZES = [16, 24, 32, 48, 64, 128, 256]

BG = (91, 78, 214, 255)       # 蓝紫，#5B4ED6
FG = (255, 255, 255, 255)


def draw_one(size):
    # 4 倍超采样再缩小，边缘才不会有锯齿
    s = size * 4
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    radius = int(s * 0.22)
    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=BG)

    # 雷达源在偏左下，三道同心波纹向右上扩散
    ox = s * 0.30
    oy = s * 0.72

    # 中心圆点
    dot = s * 0.075
    d.ellipse([ox - dot, oy - dot, ox + dot, oy + dot], fill=FG)

    # 波纹：只画右上那一段圆弧（-80 度到 10 度），线宽随尺寸走
    width = max(1, int(round(s * 0.055)))
    for r in (s * 0.24, s * 0.40, s * 0.56):
        d.arc([ox - r, oy - r, ox + r, oy + r], start=-82, end=8, fill=FG, width=width)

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
