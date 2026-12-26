#!/usr/bin/env python3
"""Generate numbered callout screenshots for docs/screen-design/images/.

Reads coordinate definitions from annotations.json and raw screenshots from
images/raw/ (or relative paths), rendering crisp 2x-supersampled callout boxes,
leader lines, and numbered circular badges into docs/screen-design/images/.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

BASE_DIR = Path(__file__).resolve().parent
ANNOTATIONS_PATH = BASE_DIR / "annotations.json"
IMAGES_DIR = BASE_DIR / "images"

BADGE_BG = (239, 68, 68, 255)      # #EF4444
BADGE_RING = (255, 255, 255, 255)
BOX_OUTLINE = (248, 113, 113, 240) # #F87171
BOX_FILL = (239, 68, 68, 22)
LINE_COLOR = (248, 113, 113, 240)
SHADOW_COLOR = (0, 0, 0, 120)
CANVAS_BG = (17, 20, 26, 255)

FONT_CANDIDATES = [
    "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
    "/Library/Fonts/Arial Bold.ttf",
    "/System/Library/Fonts/HelveticaNeue.ttc",
    "/usr/share/fonts/truetype/liberation2/LiberationSans-Bold.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
]


def resolve_font_path() -> str:
    for path in FONT_CANDIDATES:
        if os.path.exists(path):
            return path
    raise FileNotFoundError(
        "No bold sans-serif font found. Checked: " + ", ".join(FONT_CANDIDATES)
    )


FONT_PATH = resolve_font_path()


def draw_badge(
    draw: ImageDraw.ImageDraw,
    cx: float,
    cy: float,
    num_str: str,
    radius: float = 16,
    scale: int = 2,
) -> None:
    r = radius * scale
    cx_s, cy_s = int(cx * scale), int(cy * scale)
    # Subtle drop shadow
    draw.ellipse(
        (cx_s - r + 2 * scale, cy_s - r + 2 * scale, cx_s + r + 2 * scale, cy_s + r + 2 * scale),
        fill=SHADOW_COLOR,
    )
    # White outer ring
    ring_w = int(2.5 * scale)
    draw.ellipse(
        (cx_s - r - ring_w, cy_s - r - ring_w, cx_s + r + ring_w, cy_s + r + ring_w),
        fill=BADGE_RING,
    )
    # Coral-red badge fill
    draw.ellipse((cx_s - r, cy_s - r, cx_s + r, cy_s + r), fill=BADGE_BG)
    # Centered bold number
    base_size = radius * (1.08 if len(num_str) == 1 else 0.90)
    font = ImageFont.truetype(FONT_PATH, int(base_size * scale))
    bbox = draw.textbbox((0, 0), num_str, font=font)
    tw, th = bbox[2] - bbox[0], bbox[3] - bbox[1]
    tx = cx_s - tw / 2 - bbox[0]
    ty = cy_s - th / 2 - bbox[1]
    draw.text((tx, ty), num_str, font=font, fill=(255, 255, 255, 255))


def draw_rounded_box(
    draw: ImageDraw.ImageDraw,
    box: list[float] | tuple[float, float, float, float],
    radius: float = 6,
    width: float = 2.5,
    fill: tuple[int, int, int, int] = BOX_FILL,
    outline: tuple[int, int, int, int] = BOX_OUTLINE,
    scale: int = 2,
) -> None:
    x0, y0, x1, y1 = [int(v * scale) for v in box]
    draw.rounded_rectangle(
        (x0, y0, x1, y1),
        radius=int(radius * scale),
        fill=fill,
        outline=outline,
        width=int(width * scale),
    )


def draw_leader_and_badge(
    draw: ImageDraw.ImageDraw,
    box: list[float],
    badge: list[float],
    num: str,
    radius: float = 16,
    leader: str | None = None,
    scale: int = 2,
) -> None:
    x0, y0, x1, y1 = box
    bx, by = badge
    if leader:
        if leader == "bottom":
            start = ((x0 + x1) / 2, y1)
        elif leader == "top":
            start = ((x0 + x1) / 2, y0)
        elif leader == "left":
            start = (x0, (y0 + y1) / 2)
        elif leader == "right":
            start = (x1, (y0 + y1) / 2)
        else:
            start = ((x0 + x1) / 2, (y0 + y1) / 2)
        draw.line(
            [(start[0] * scale, start[1] * scale), (bx * scale, by * scale)],
            fill=LINE_COLOR,
            width=int(2.2 * scale),
        )
    draw_badge(draw, bx, by, num, radius=radius, scale=scale)


def render_full(spec: dict, scale: int = 2) -> Image.Image:
    src_path = (BASE_DIR / spec["source"]).resolve()
    img = Image.open(src_path).convert("RGBA")
    w, h = img.size
    base = img.resize((w * scale, h * scale), Image.Resampling.LANCZOS)
    overlay = Image.new("RGBA", base.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(overlay, "RGBA")

    default_radius = spec.get("badge_radius", 16)
    default_box_width = spec.get("box_width", 2.5)

    for item in spec["items"]:
        box = item["box"]
        draw_rounded_box(
            draw,
            box,
            radius=item.get("box_radius", 6),
            width=item.get("box_width", default_box_width),
            fill=BOX_FILL,
            outline=BOX_OUTLINE,
            scale=scale,
        )
    # Draw leaders and badges in second pass so badges always sit on top of borders
    for item in spec["items"]:
        draw_leader_and_badge(
            draw,
            item["box"],
            item["badge"],
            str(item["num"]),
            radius=item.get("badge_radius", default_radius),
            leader=item.get("leader"),
            scale=scale,
        )

    composited = Image.alpha_composite(base, overlay)
    return composited.resize((w, h), Image.Resampling.LANCZOS).convert("RGB")


def render_strips(spec: dict, scale: int = 2) -> Image.Image:
    src_path = (BASE_DIR / spec["source"]).resolve()
    img = Image.open(src_path).convert("RGBA")
    w, _ = img.size
    pad_x = spec.get("pad_x", 32)
    canvas_w = w + pad_x * 2
    canvas_h = spec["canvas_height"]

    base = Image.new("RGBA", (canvas_w * scale, canvas_h * scale), CANVAS_BG)
    overlay = Image.new("RGBA", base.size, (0, 0, 0, 0))
    draw = ImageDraw.Draw(overlay, "RGBA")
    lbl_font = ImageFont.truetype(FONT_PATH, 16 * scale)

    for strip in spec["strips"]:
        sy0, sy1 = strip["crop_y"]
        sh = sy1 - sy0
        paste_y = strip["paste_y"]
        label_y = strip["label_y"]

        draw.text(
            (pad_x * scale, label_y * scale),
            strip["label"],
            font=lbl_font,
            fill=(203, 213, 225, 255),
        )
        cropped = img.crop((0, sy0, w, sy1)).resize((w * scale, sh * scale), Image.Resampling.LANCZOS)
        base.paste(cropped, (pad_x * scale, paste_y * scale))
        draw.rectangle(
            (pad_x * scale, paste_y * scale, (pad_x + w) * scale, (paste_y + sh) * scale),
            outline=(71, 85, 105, 180),
            width=scale,
        )

        for item in strip["items"]:
            x0, y0, x1, y1 = item["box"]
            abs_box = [pad_x + x0, paste_y + y0, pad_x + x1, paste_y + y1]
            draw_rounded_box(draw, abs_box, radius=5, width=2, fill=(239, 68, 68, 28), scale=scale)
            bx, by = item["badge"]
            draw_leader_and_badge(
                draw,
                abs_box,
                [pad_x + bx, paste_y + by],
                str(item["num"]),
                radius=item.get("badge_radius", 14),
                leader=item.get("leader", "bottom"),
                scale=scale,
            )

    composited = Image.alpha_composite(base, overlay)
    return composited.resize((canvas_w, canvas_h), Image.Resampling.LANCZOS).convert("RGB")


def main() -> None:
    config = json.loads(ANNOTATIONS_PATH.read_text(encoding="utf-8"))
    IMAGES_DIR.mkdir(parents=True, exist_ok=True)
    for spec in config["images"]:
        mode = spec.get("mode", "full")
        out_img = render_strips(spec) if mode == "strips" else render_full(spec)
        out_path = IMAGES_DIR / spec["output"]
        out_img.save(out_path, optimize=True)
        print(f"Generated {out_path.name} ({out_img.size[0]}x{out_img.size[1]})")


if __name__ == "__main__":
    main()
