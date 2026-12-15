"""生成“蓝牙声桥”应用图标：圆角蓝底 + 白色手机与声波。

用法：
    python tools/make_icon.py
    python tools/make_icon.py --preview <目录>   # 另存每个尺寸的 PNG 供放大检查

输出：
    src/BTAudioBridge/Assets/app.ico  多尺寸图标（16/20/24/32/40/48/64/128/256），
                                      用于 exe 文件图标、窗口图标和托盘图标
    src/BTAudioBridge/Assets/app.png  256×256 PNG，供 README 引用

需要 Pillow（本机系统 Python 没有时，可用 DSH 自带的 Python 运行：
    C:\\Users\\<user>\\.dsh\\dsh-runtimes\\dsh-primary-runtime\\dependencies\\python\\python.exe
）。若没有 Pillow，脚本会给出明确提示，不静默生成残缺文件。

图形比例（256 坐标系）：
    圆角方块 inset 4%、圆角半径 26%；手机 86×160；声波三条弧线（±42°）以手机右侧
    为圆心向右扩散。所有尺寸都先按 8 倍超采样绘制再缩回；16/20/24 三档只画两条弧线
    并加粗描边，32px 起恢复三条，避免 1 像素级的细弧线在任务栏/资源管理器里碎成虚线。
"""
from __future__ import annotations

import argparse
import io
import math
import os
import struct
import sys

try:
    from PIL import Image, ImageChops, ImageDraw, ImageOps
except ImportError:  # pragma: no cover - only runs on machines without Pillow
    sys.stderr.write(
        "Pillow is required to generate the icon. Install it with:\n"
        "    python -m pip install Pillow\n"
        "or run this script with a Python that already has Pillow.\n"
    )
    raise SystemExit(1)

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_DIR = os.path.join(REPO_ROOT, "src", "BTAudioBridge", "Assets")
ICO_PATH = os.path.join(OUT_DIR, "app.ico")
PNG_PATH = os.path.join(OUT_DIR, "app.png")

# 品牌蓝：左上 → 右下（与 BTAudioSink 的圆角渐变同一套色值，产品族观感一致）
BLUE = ((86, 162, 255), (22, 62, 190))  # #56A2FF → #163EBE
WHITE = (255, 255, 255, 255)

# 圆角方块：inset 4%、圆角半径 26%
INSET_RATIO = 0.04
RADIUS_RATIO = 0.26

# 手机本体：在 256 坐标系里居左，右侧留给声波
PHONE_LEFT = 58.0
PHONE_TOP = 48.0
PHONE_WIDTH = 88.0
PHONE_HEIGHT = 160.0
PHONE_RADIUS = 22.0

# 手机上的听筒 / 底部横条（在白色手机上“镂空”，露出蓝底）
SPEAKER_RECT = (87.0, 62.0, 117.0, 70.0)   # x0, y0, x1, y1
SPEAKER_RADIUS = 4.0
HOME_RECT = (88.0, 186.0, 116.0, 194.0)
HOME_RADIUS = 4.0

# 声波：圆心在手机右缘中点附近，三条弧线向右扩散
WAVE_CENTER = (150.0, 128.0)
WAVE_RADII = (24.0, 45.0, 66.0)
WAVE_SWEEP_DEG = 42.0
WAVE_STROKE = 15.0  # 256 坐标系下的线宽

# 小尺寸（16/20/24/32）单独调声波：16~24px 只画两条弧线（三条弧线的间距不足 1 像素，
# 会糊成一团白斑），32px 起恢复三条；弧线位置略向外移、描边略加粗，缩到 1 像素级仍可辨。
SMALL_WAVES = {
    16: ((30.0, 58.0), 17.0),
    20: ((30.0, 56.0), 17.0),
    24: ((32.0, 60.0), 16.0),
    32: ((26.0, 47.0, 68.0), 16.0),
}

SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)

# 超采样倍率：小图也至少按 8 倍画，避免细线在缩放前就被栅格化锯齿
SUPERSAMPLE = 8


def _gradient(size: int, colors) -> Image.Image:
    """左上 → 右下对角渐变；水平与垂直两个线性渐变取均值，无旋转接缝。"""
    c1, c2 = colors
    vertical = Image.linear_gradient("L")               # 上黑下白
    horizontal = vertical.transpose(Image.ROTATE_90)    # 左黑右白
    ramp = ImageChops.add(horizontal, vertical, scale=2.0)
    ramp = ramp.resize((size, size), Image.BICUBIC)
    return ImageOps.colorize(ramp, c1, c2)


def _rounded_mask(size: int) -> Image.Image:
    mask = Image.new("L", (size, size), 0)
    inset = size * INSET_RATIO
    ImageDraw.Draw(mask).rounded_rectangle(
        [inset, inset, size - 1 - inset, size - 1 - inset],
        radius=size * RADIUS_RATIO,
        fill=255,
    )
    return mask


def _scaled(value: float, size: int) -> float:
    return value * size / 256.0


def _wave_points(size: int, radius: float) -> list[tuple[float, float]]:
    cx = _scaled(WAVE_CENTER[0], size)
    cy = _scaled(WAVE_CENTER[1], size)
    r = _scaled(radius, size)
    sweep = math.radians(WAVE_SWEEP_DEG)
    steps = 36
    return [
        (cx + r * math.cos(-sweep + 2.0 * sweep * i / steps), cy + r * math.sin(-sweep + 2.0 * sweep * i / steps))
        for i in range(steps + 1)
    ]


def _draw_layers(size: int, wave_radii, wave_stroke: float) -> Image.Image:
    """在 size×size 画布（通常已超采样）上绘制完整图标。"""
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))

    # 1. 圆角蓝底
    base = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    base.paste(_gradient(size, BLUE).convert("RGBA"), (0, 0), _rounded_mask(size))

    # 2. 白色手机：圆角矩形 + 镂空听筒/横条（镂空处露出蓝底）
    phone = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    phone_draw = ImageDraw.Draw(phone)
    phone_draw.rounded_rectangle(
        [
            _scaled(PHONE_LEFT, size),
            _scaled(PHONE_TOP, size),
            _scaled(PHONE_LEFT + PHONE_WIDTH, size),
            _scaled(PHONE_TOP + PHONE_HEIGHT, size),
        ],
        radius=_scaled(PHONE_RADIUS, size),
        fill=WHITE,
    )
    for rect, radius in ((SPEAKER_RECT, SPEAKER_RADIUS), (HOME_RECT, HOME_RADIUS)):
        phone_draw.rounded_rectangle(
            [_scaled(v, size) for v in rect],
            radius=_scaled(radius, size),
            fill=(0, 0, 0, 0),
        )

    # 3. 白色声波：三条向右的弧线，端点补圆点（PIL 的 line 没有圆头）
    waves = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    wave_draw = ImageDraw.Draw(waves)
    width = max(1, int(round(_scaled(wave_stroke, size))))
    r = width / 2.0
    for radius in wave_radii:
        points = _wave_points(size, radius)
        wave_draw.line(points, fill=WHITE, width=width, joint="curve")
        for point in (points[0], points[-1]):
            wave_draw.ellipse([point[0] - r, point[1] - r, point[0] + r, point[1] + r], fill=WHITE)

    # 4. 合成：蓝底 → 手机 → 声波；手机与声波的重叠区域由声波盖在白手机上（两者都是白色）
    canvas = Image.alpha_composite(canvas, base)
    canvas = Image.alpha_composite(canvas, phone)
    canvas = Image.alpha_composite(canvas, waves)
    return canvas


def draw_icon(size: int) -> Image.Image:
    """绘制指定尺寸的图标（先 8 倍超采样，再缩回目标尺寸）。"""
    wave_radii, wave_stroke = SMALL_WAVES.get(size, (WAVE_RADII, WAVE_STROKE))
    big = max(256, size * SUPERSAMPLE) if size >= 64 else size * SUPERSAMPLE
    layer = _draw_layers(big, wave_radii, wave_stroke)
    if big == size:
        return layer
    return layer.resize((size, size), Image.LANCZOS)


def build_ico(images, path: str) -> None:
    """手写 ICO 容器：每个尺寸存一份 PNG（Vista+ 原生支持），保留 alpha 通道。"""
    blobs = []
    for image in images:
        buffer = io.BytesIO()
        image.save(buffer, format="PNG")
        blobs.append(buffer.getvalue())

    count = len(images)
    header = struct.pack("<HHH", 0, 1, count)
    offset = 6 + 16 * count
    entries = b""
    for image, blob in zip(images, blobs):
        width = 0 if image.width >= 256 else image.width
        height = 0 if image.height >= 256 else image.height
        entries += struct.pack("<BBBBHHII", width, height, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)

    with open(path, "wb") as handle:
        handle.write(header + entries + b"".join(blobs))


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate the BTAudioBridge app icon.")
    parser.add_argument("--preview", metavar="DIR", help="also write each size as PNG into DIR for inspection")
    args = parser.parse_args()

    os.makedirs(OUT_DIR, exist_ok=True)
    images = [draw_icon(size) for size in SIZES]
    build_ico(images, ICO_PATH)
    images[-1].save(PNG_PATH)

    if args.preview:
        os.makedirs(args.preview, exist_ok=True)
        for size, image in zip(SIZES, images):
            image.save(os.path.join(args.preview, f"app-{size}.png"))

    print(f"wrote {ICO_PATH} ({len(images)} sizes: {', '.join(str(s) for s in SIZES)})")
    print(f"wrote {PNG_PATH} (256x256)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
