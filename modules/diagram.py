"""Static diagrams adapted from Guga SafeSvgDocument (SYLUlive, MIT).
See src/YunKao.App/Assets/Guga-LICENSE.txt. Never execute model markup.
"""
import base64
import math
import re
import xml.etree.ElementTree as ET
from functools import lru_cache
from pathlib import Path

_NS = "{http://www.w3.org/2000/svg}"
_SHAPES = {"rect", "circle", "ellipse", "line", "polyline", "polygon", "path"}
_TAGS = _SHAPES | {"g", "text", "tspan", "title", "desc"}
_ATTRS = set("""
    x y x1 x2 y1 y2 cx cy r rx ry width height viewBox points d transform
    fill fill-rule fill-opacity stroke stroke-width stroke-linecap stroke-linejoin
    stroke-dasharray stroke-opacity opacity font-size font-family font-weight
    font-style text-anchor dominant-baseline dx dy
""".split())
_IRON = re.compile(r"(?:请)?(?:试)?(?:画出|绘制|绘出|画|作出|作)(?:简化的?)?(?:铁碳合金|铁碳|铁渗碳体|FeFe3C|FeC)(?:的)?相图(?:示意图)?[。.!！]?", re.I)

_IRON_ANSWER = (
    "以碳的质量分数为横坐标（0～6.69%）、温度为纵坐标，画出 Fe–Fe₃C 相图：\n"
    "（1）标出 A（0，1538℃）、N（0，1394℃）、G（0，912℃）。\n"
    "（2）包晶线 HJB，1495℃：H 0.09%、J 0.17%、B 0.53%，L＋δ→γ。\n"
    "（3）共晶线 ECF，1148℃：E 2.11%、C 4.30%、F 6.69%，L→γ＋Fe₃C。\n"
    "（4）共析线 PSK，727℃：P 0.0218%、S 0.77%、K 6.69%，γ→α＋Fe₃C。\n"
    "（5）连接液相线 ABC 和 CD、固相线 AHJE、GS 线、ES 线和 GP、PQ 线，并标注各相区。"
)


def safe_svg(raw):
    """Accept a bounded static subset, then serialize a new SVG without external resources."""
    if not isinstance(raw, str) or len(raw) > 65536 or len(raw.encode("utf-8", "replace")) > 65536:
        return None
    if "<!" in raw or "<?" in raw:
        return None
    try:
        root = ET.fromstring(raw)
        if root.tag not in ("svg", _NS + "svg"):
            return None
        pending = [(root, 0)]
        count = shapes = 0
        while pending:
            el, depth = pending.pop()
            count += 1
            el.tag = el.tag.removeprefix(_NS)
            if depth > 16 or count > 260 or (depth and el.tag not in _TAGS):
                return None
            shapes += el.tag in _SHAPES
            for key, val in el.attrib.items():
                if key not in _ATTRS or re.search(r"url\s*\(|[\\:;{}<>]|/\*", val, re.I):
                    return None
                if key == "font-size" and not re.fullmatch(r"\d{1,3}(?:\.\d+)?(?:px|pt)?", val):
                    return None
            pending.extend((child, depth + 1) for child in el)
        if not shapes:
            return None
        box = root.get("viewBox") or f"0 0 {root.get('width')} {root.get('height')}"
        x, y, w, h = map(float, box.replace(",", " ").split())
        if not all(math.isfinite(v) and abs(v) <= 100000 for v in (x, y, w, h)):
            return None
        if min(w, h) < 1 or not 0.2 <= w / h <= 8:
            return None
        root.set("xmlns", _NS[1:-1])
        root.set("viewBox", f"{x:g} {y:g} {w:g} {h:g}")
        root.set("width", str(round(min(1600, 2000*w/h))))
        root.set("height", str(round(min(2000, 1600*h/w))))
        root.set("font-family", "Microsoft YaHei, Segoe UI, sans-serif")
        return ET.tostring(root, encoding="unicode")
    except (ET.ParseError, ValueError, UnicodeError):
        return None


@lru_cache(maxsize=1)
def _iron_diagram():
    return safe_svg(Path(__file__).with_name("fe-carbon.svg").read_text(encoding="utf-8"))


def prepare_diagram(question):
    """Return an export-only copy. Preserve original history and platform answers."""
    if question.get("answer_source") != "ai" or not question.get("answer"):
        return dict(question, diagram_svg=None) if question.get("diagram_svg") else question
    title = re.sub(r"[\s—–－-]", "", question.get("title", "")).replace("₃", "3")
    if _IRON.fullmatch(title):
        svg = _iron_diagram()
        if svg:
            # 图是固定的，文字也用同一套数值，避免 AI 文字和图中数据不一致。
            # 模型引用的资料对应它自己的答案，不能挂到内置答案上。数据有差异时仍要提醒。
            note = {"conflict": "图中采用通用数据（包晶 1495℃、共晶 1148℃、共析 727℃）。教材给出不同数值时以教材为准。"}
            return dict(question, answer=_IRON_ANSWER, analysis="", answer_confidence=None, diagram_svg=svg,
                        evidence=note if (question.get("evidence") or {}).get("conflict") else None)
    if question.get("diagram_svg"):
        return dict(question, diagram_svg=safe_svg(question["diagram_svg"]))
    return question


def image_html(svg):
    encoded = base64.b64encode(svg.encode()).decode("ascii")
    return f'<img class="answer-diagram" alt="作图题示意图" src="data:image/svg+xml;base64,{encoded}">'


def word_image(svg):
    import resvg_py
    from io import BytesIO
    from PIL import Image

    png = resvg_py.svg_to_bytes(svg_string=svg, background="white")
    with Image.open(BytesIO(png)) as image:
        width, height = image.size
    return BytesIO(png), min(420, 510 * width / height)
