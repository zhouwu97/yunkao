import base64
from io import BytesIO
from urllib.parse import quote
from zipfile import ZipFile

from lxml import etree
from PIL import Image
import pytest

from modules import word_math
from modules.exporter import export_to_docx


SVG = (
    '<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20">'
    '<!--MathML: <math xmlns="http://www.w3.org/1998/Math/MathML">'
    '<mfrac><mn>1</mn><mi>x</mi></mfrac></math>-->'
    '<text x="1" y="15" font-size="16">1/x</text></svg>'
)


def marker(svg, encoded=False):
    url = ("base64," + base64.b64encode(svg.encode()).decode() if encoded
           else "charset=utf8," + quote(svg))
    return f"![img]<data:image/svg+xml;{url}|align:-4px|w:40px|h:20px>"


@pytest.mark.parametrize("practice", [False, True])
def test_word_native_equations_in_stem_options_answer_and_analysis(tmp_path, practice):
    if word_math._office_transform() is None:
        pytest.skip("此机无 Office 转换表，另测 PNG 回退")
    formula = marker(SVG)
    qs = [dict(title=f"设{formula}，求值。", options=[f"A. {formula}"],
               answer=marker(SVG, True), analysis=formula)]
    path = tmp_path / "math.docx"
    export_to_docx(qs, path, include_answers=not practice)
    with ZipFile(path) as archive:
        xml = etree.fromstring(archive.read("word/document.xml"))
        assert len(xml.findall(".//{*}oMath")) == 4
        assert len(xml.findall(".//{*}f")) == 4
        assert "无法显示" not in "".join(xml.itertext())
        assert not xml.findall(".//{*}drawing")


@pytest.mark.parametrize("analysis", ["\xa0", "略", "解析：（略）。"])
def test_word_omits_placeholder_analysis_in_saved_questions(tmp_path, analysis):
    path = tmp_path / "judgment.docx"
    export_to_docx([dict(title="偶函数的和仍是偶函数", options=[], answer="对", analysis=analysis)], path)
    with ZipFile(path) as archive:
        xml = archive.read("word/document.xml").decode()
        assert "[解析]" not in xml
        assert "[答案]" in xml


def test_word_renders_opaque_png_and_flags_empty_svg_without_office(tmp_path, monkeypatch):
    monkeypatch.setattr(word_math, "_office_transform", lambda: None)
    empty = '<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20"/>'
    qs = [dict(title=f"设{marker(SVG)}，求值。", options=[], answer=marker(empty))]
    path = tmp_path / "fallback.docx"
    export_to_docx(qs, path, watermark=False)
    with ZipFile(path) as archive:
        images = [file for file in archive.namelist() if file.startswith("word/media/")]
        assert len(images) == 1
        image = Image.open(BytesIO(archive.read(images[0])))
        assert image.mode == "RGB"
        assert image.convert("L").getextrema() == (0, 255)
        assert "公式或图片无法显示" in archive.read("word/document.xml").decode()
