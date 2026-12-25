from zipfile import ZipFile

import pytest

from modules.diagram import prepare_diagram, safe_svg
from modules.exporter import build_export_html, export_to_docx


SVG = "<svg viewBox='0 0 100 80'><path d='M10 10 L10 70 L90 70 Z' fill='none' stroke='black'/></svg>"
QUESTION = dict(title="画出直角三角形", question_type="作图题", answer_source="ai",
                answer="两条直角边相互垂直。", diagram_svg=SVG, options=[])


@pytest.mark.parametrize("extra", [
    "<script/>", "<image href='https://example.com'/>", "<rect onclick='alert(1)'/>",
    "<foreignObject/>", "<path fill='url(#link)'/>", "<g>" * 17 + "</g>" * 17,
    "<circle/>" * 260, "<text>" + "图" * 22000 + "</text>",
], ids=["script", "image", "event", "foreign", "url", "depth", "count", "bytes"])
def test_unsafe_diagrams_preserve_text(extra):
    q = dict(QUESTION, diagram_svg=SVG.replace("</svg>", extra + "</svg>"))
    assert prepare_diagram(q)["diagram_svg"] is None
    html = build_export_html([q])
    assert q["answer"] in html
    assert '<img class="answer-diagram"' not in html


def test_historical_iron_diagram_is_export_only():
    q = dict(QUESTION, title="画出铁碳合金相图", answer="相图如下。\n1600 ┤ L\n1495 H──J──B", diagram_svg=None)
    result = prepare_diagram(q)
    for value in ("1538", "1495", "1394", "1148", "912", "727", "0.0218", "0.17", "0.77", "2.11", "4.30", "6.69"):
        assert value in result["diagram_svg"] and value in result["answer"]
    assert "┤" in q["answer"]
    assert not prepare_diagram(dict(q, answer_source="dom"))["diagram_svg"]
    assert not prepare_diagram(dict(q, title="画出铁碳合金相图的局部放大图"))["diagram_svg"]


@pytest.mark.parametrize("answers", [True, False])
def test_diagram_in_solution_and_word(tmp_path, answers):
    assert safe_svg(SVG)
    html = build_export_html([QUESTION], include_answers=answers)
    assert '<img class="answer-diagram"' in html.split('<div class="sol">')[1]
    assert "data:image/svg+xml;base64," in html
    path = tmp_path / "test.docx"
    export_to_docx([QUESTION], str(path), watermark=False, include_answers=answers)
    with ZipFile(path) as doc:
        assert doc.read("word/media/image1.png").startswith(b"\x89PNG")
        xml = doc.read("word/document.xml").decode()
        assert xml.index(QUESTION["answer"]) < xml.index("<w:drawing>")
