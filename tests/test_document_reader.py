"""教材读取和答案出处导出的回归测试。"""

import io
import tempfile
import unittest
import zipfile
from pathlib import Path

import docx
import fitz

from modules.diagram import prepare_diagram
from modules.document_reader import read_document
from modules.exporter import build_export_html, evidence_lines, export_to_docx, export_to_markdown, export_to_txt
from worker.worker_main import WorkerRuntime, _run_request


def question(**extra):
    return {"title": "回复", "options": [], "question_type": "名词解释", "answer": "低温加热时的变化", "analysis": "",
            "answer_source": "ai", "answer_confidence": 0.9, "course": "材科基", **extra}


SOURCE = {"kind": "material", "title": "材料科学基础", "location": "PDF 第 88 页", "quote": "点缺陷<b>和位错</b>变化"}


class DocumentReaderTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        self.root = Path(self.dir.name)

    def test_pdf_reports_page_numbers_and_rejects_scans(self):
        path = self.root / "a.pdf"
        with fitz.open() as doc:
            doc.new_page()
            doc.new_page().insert_text((72, 72), "共晶温度 1148", fontname="china-s")
            doc.save(path)
        self.assertEqual([(s["location"], s["text"].strip()) for s in read_document(path)], [("PDF 第 2 页", "共晶温度 1148")])
        with fitz.open() as doc:
            doc.new_page()
            doc.save(self.root / "scan.pdf")
        with self.assertRaisesRegex(ValueError, "扫描件"):
            read_document(self.root / "scan.pdf")

    def test_docx_uses_headings_and_keeps_tables(self):
        document = docx.Document()
        document.add_paragraph("前言")
        document.add_heading("回复与再结晶", 1)
        document.add_paragraph("回复是低温加热时的变化")
        table = document.add_table(1, 2)
        table.cell(0, 0).text, table.cell(0, 1).text = "共晶", "1148"
        document.save(self.root / "a.docx")
        sections = read_document(self.root / "a.docx")
        self.assertEqual([s["location"] for s in sections], ["正文开头", "「回复与再结晶」一节"])
        self.assertIn("共晶　1148", sections[1]["text"])

    def test_pptx_follows_presentation_order(self):
        rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
        slide = '<s xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><a:p><a:t>{}</a:t><a:t>续</a:t></a:p></s>'
        with zipfile.ZipFile(self.root / "a.pptx", "w") as z:
            z.writestr("ppt/presentation.xml", f'<p:x xmlns:p="p" xmlns:r="{rel}"><p:sldId r:id="b"/><p:sldId r:id="a"/></p:x>')
            z.writestr("ppt/_rels/presentation.xml.rels", '<R><r Id="a" Target="slides/slide1.xml"/><r Id="b" Target="slides/slide2.xml"/></R>')
            z.writestr("ppt/slides/slide1.xml", slide.format("后"))
            z.writestr("ppt/slides/slide2.xml", slide.format("先"))
        self.assertEqual(read_document(self.root / "a.pptx"),
                         [{"location": "第 1 张幻灯片", "text": "先续"}, {"location": "第 2 张幻灯片", "text": "后续"}])

    def test_gbk_text_and_worker_errors(self):
        (self.root / "a.txt").write_bytes("渗碳体".encode("gbk"))
        runtime, messages = WorkerRuntime(), []
        runtime.send = messages.append
        _run_request({"id": "1", "method": "readDocument", "params": {"filePath": str(self.root / "a.txt")}}, runtime)
        _run_request({"id": "2", "method": "readDocument", "params": {"filePath": str(self.root / "a.exe")}}, runtime)
        self.assertEqual(messages[0]["result"]["sections"], [{"location": "第 1 行起", "text": "渗碳体"}])
        self.assertIn("只支持", messages[1]["error"]["message"])


class EvidenceExportTests(unittest.TestCase):
    def test_every_format_keeps_sources_and_conflicts(self):
        q = question(evidence={"sources": [SOURCE], "conflict": "教材为 1147℃"})
        with tempfile.TemporaryDirectory() as folder:
            outputs = {}
            for name, export in (("md", export_to_markdown), ("txt", export_to_txt)):
                export([q], f"{folder}/a.{name}")
                outputs[name] = Path(f"{folder}/a.{name}").read_text(encoding="utf-8")
            for answers in (True, False):
                export_to_docx([q], f"{folder}/a.docx", include_answers=answers)
                outputs[f"docx{answers}"] = "\n".join(p.text for p in docx.Document(f"{folder}/a.docx").paragraphs)
        for name, text in outputs.items():
            with self.subTest(name):
                self.assertIn("PDF 第 88 页", text)
                self.assertIn("数据差异：教材为 1147℃", text)
        self.assertIn("有资料引用", outputs["md"])
        page = build_export_html([q])
        self.assertIn("点缺陷&lt;b&gt;", page)
        self.assertIn("有资料引用", page)

    def test_platform_and_unresearched_answers_claim_nothing(self):
        self.assertEqual(evidence_lines(question()), [])
        self.assertEqual(evidence_lines(question(answer_source="dom", evidence={"sources": [SOURCE]})), [])
        self.assertIn("未找到", evidence_lines(question(evidence={"sources": [], "conflict": ""}))[0])

    def test_builtin_iron_diagram_does_not_borrow_model_sources(self):
        q = question(title="画出铁碳合金相图", question_type="画图题")
        self.assertIsNone(prepare_diagram(dict(q, evidence={"sources": [SOURCE], "conflict": ""}))["evidence"])
        lines = evidence_lines(prepare_diagram(dict(q, evidence={"sources": [SOURCE], "conflict": "教材为 1147℃"})))
        self.assertEqual(len(lines), 1)
        self.assertIn("以教材为准", lines[0])


if __name__ == "__main__":
    unittest.main()
