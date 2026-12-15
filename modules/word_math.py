"""Word 公式导出。优先使用 WIRIS 附带的 MathML，普通 SVG 仍按图片嵌入。"""

import base64
from functools import lru_cache
import os
from pathlib import Path
import re
from urllib.parse import unquote_to_bytes

from lxml import etree


_MATHML = re.compile(rb"<!--\s*MathML:\s*(<math\b.*?</math>)\s*-->", re.S)
_OMML = "{http://schemas.openxmlformats.org/officeDocument/2006/math}"


def decode_svg(url):
    header, encoded = url.split(",", 1)
    data = unquote_to_bytes(encoded)
    if ";base64" in header.lower():
        data = base64.b64decode(data + b"=" * (-len(data) % 4))
    return data


@lru_cache(maxsize=1)
def _office_transform():
    """使用本机 Office 自带的转换表，无需启动 Word。未安装时继续使用图片路线。"""
    for variable in ("ProgramFiles", "ProgramFiles(x86)"):
        base = os.environ.get(variable)
        if not base:
            continue
        office = Path(base) / "Microsoft Office"
        for folder in ("root/Office16", "Office16", "Office15", "Office14"):
            path = office / folder / "MML2OMML.XSL"
            if path.is_file():
                try:
                    return etree.XSLT(etree.parse(str(path)), access_control=etree.XSLTAccessControl.DENY_ALL)
                except (OSError, etree.LxmlError):
                    continue
    return None


def word_equation(svg):
    match = _MATHML.search(svg)
    if not match:
        return None
    transform = _office_transform()
    if transform is None:
        return None
    try:
        parser = etree.XMLParser(resolve_entities=False, load_dtd=False, no_network=True)
        math = etree.fromstring(match[1], parser)
        equation = transform(math).getroot()
        if equation is not None and equation.tag == _OMML + "oMath" and any(
            (t.text or "").strip() for t in equation.iter(_OMML + "t")
        ):
            return equation
    except (ValueError, etree.LxmlError):
        pass
    return None


def rasterize_svg(svg, width_pt=None, height_pt=None):
    """按最终版面尺寸渲染白底 PNG，避免透明图在部分 Word 视图中变成空白。"""
    import fitz

    header = svg.partition(b">")[0].decode("utf-8", errors="ignore")

    def dimension(name, default):
        match = re.search(rf"""\b{name}=["']([\d.]+)(px|pt|ex|em)?["']""", header)
        if not match:
            return default
        return float(match[1]) * {"px": .75, "pt": 1, "ex": 8, "em": 16, None: .75}[match[2]]

    with fitz.open("svg", svg) as document:
        page = document[0]
        width = width_pt or dimension("width", page.rect.width)
        height = height_pt or dimension("height", page.rect.height)
        if min(width, height, page.rect.width, page.rect.height) <= 0:
            raise ValueError("无效公式尺寸")
        # MathJax 的 viewBox 可能远大于实际排版尺寸，限制像素预算。
        scale = min(300 / 72, 2400 / width, 3200 / height)
        matrix = fitz.Matrix(width * scale / page.rect.width, height * scale / page.rect.height)
        pix = page.get_pixmap(matrix=matrix, alpha=False)
        if pix.is_unicolor and pix.pixel(0, 0) == (255, 255, 255):
            raise ValueError("公式渲染结果为空")
        return pix.tobytes("png"), width, height
