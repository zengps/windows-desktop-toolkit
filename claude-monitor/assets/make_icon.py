# 生成 Claude 监工启动器的图标。
#
# 图形：橙褐圆角底（Claude 的色系）+ 白色望远镜轮廓，读作"盯着会话看"。
#
# 每个尺寸单独绘制而不是从大图缩放：16px 下缩放出来的细节会糊成一团，
# 按比例重画才能保证任务栏和标题栏上仍然认得出。
#
# 用法：python make_icon.py    产物 claude-monitor.ico

import os
from PIL import Image, ImageDraw

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "claude-monitor.ico")
SIZES = [16, 24, 32, 48, 64, 128, 256]

BG = (198, 93, 59, 255)       # Claude 的橙褐色
FG = (255, 255, 255, 255)
LENS = (198, 93, 59, 255)     # 镜筒内芯，与底色同色形成环形


def draw_one(size):
    # 4 倍超采样再缩小，边缘才不会有锯齿
    s = size * 4
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    radius = int(s * 0.22)
    d.rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=BG)

    # 双筒望远镜：两个竖向圆角筒身 + 中间的连接桥 + 两个前端镜圈。
    cy_top = s * 0.30
    cy_bottom = s * 0.72
    barrel_half_w = s * 0.135
    left_cx = s * 0.325
    right_cx = s * 0.675

    for cx in (left_cx, right_cx):
        d.rounded_rectangle(
            [cx - barrel_half_w, cy_top, cx + barrel_half_w, cy_bottom],
            radius=int(barrel_half_w * 0.85),
            fill=FG,
        )

    # 连接桥，让两个筒身读作一件东西而不是两根柱子
    bridge_h = s * 0.085
    bridge_cy = s * 0.44
    d.rectangle(
        [left_cx, bridge_cy - bridge_h / 2, right_cx, bridge_cy + bridge_h / 2],
        fill=FG,
    )

    # 前端镜圈：底色挖空成环，小尺寸下也能看出是镜头
    ring_r = barrel_half_w * 0.52
    ring_cy = s * 0.645
    for cx in (left_cx, right_cx):
        d.ellipse(
            [cx - ring_r, ring_cy - ring_r, cx + ring_r, ring_cy + ring_r],
            fill=LENS,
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
