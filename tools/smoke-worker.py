"""Smoke-test a packaged Worker from an unrelated directory, without repo imports."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import queue
import subprocess
import sys
import tempfile
import threading
from urllib.parse import quote
import zipfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
from worker.protocol import read_message, write_message  # noqa: E402


def smoke(worker: Path) -> dict:
    worker = worker.resolve(strict=True)
    responses = queue.Queue()
    with tempfile.TemporaryDirectory(prefix="yunkao packaged smoke ") as directory:
        root = Path(directory)
        with (root / "stderr.log").open("wb") as errors:
            process = subprocess.Popen(
                [str(worker)], cwd=root, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                stderr=errors, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                env={key: value for key, value in os.environ.items()
                     if key not in {"PYTHONPATH", "PYTHONHOME"}},
            )

            def read_responses():
                try:
                    while (message := read_message(process.stdout)) is not None:
                        responses.put(message)
                except Exception as error:
                    responses.put(error)
                finally:
                    responses.put(EOFError("Worker closed stdout"))

            reader = threading.Thread(target=read_responses, daemon=True)
            reader.start()
            counter = 0

            def call(method, params=None):
                nonlocal counter
                counter += 1
                request_id = str(counter)
                write_message({"protocol": 1, "id": request_id, "method": method,
                               "params": params or {}}, process.stdin)
                while True:
                    message = responses.get(timeout=30)
                    if isinstance(message, Exception):
                        raise message
                    if message.get("type") == "event":
                        continue
                    if message.get("id") != request_id or not message.get("ok"):
                        raise AssertionError(f"Unexpected Worker response: {message}")
                    return message["result"]

            try:
                health = call("health")
                assert health["status"] == "ready"
                expected = (ROOT / "VERSION").read_text(encoding="utf-8-sig").strip()
                assert health["version"] == f"{expected}-worker", "Worker 与发布版本不一致"
                questions = []
                for fixture in ("single", "multiple", "judgment", "image", "mathjax", "long"):
                    question = call("parseQuestion", {
                        "html": (ROOT / "tests" / "fixtures" / f"{fixture}.html").read_text(encoding="utf-8"),
                        "baseUrl": "https://www.cctrcloud.net/practice/",
                    })
                    assert question["question_id"] == f"{fixture}-001"
                    questions.append(question)

                # Use text-only content to avoid network/Office dependencies.
                question = questions[0]
                question["answer"] = "ANSWER_SENTINEL_20261115"
                question["analysis"] = "ANALYSIS_SENTINEL_20261115"
                exports = 0
                for format_name in ("md", "txt", "docx"):
                    for include_answers in (True, False):
                        path = root / f"中文 题库 {format_name} {include_answers}.{format_name}"
                        result = call("export", {"format": format_name, "filePath": str(path),
                                      "questions": [question], "includeAnswers": include_answers})
                        assert result["count"] == 1 and path.stat().st_size > 0
                        if format_name == "docx":
                            with zipfile.ZipFile(path) as archive:
                                content = archive.read("word/document.xml").decode("utf-8")
                        else:
                            content = path.read_text(encoding="utf-8")
                        assert "Content-Length" in content
                        # 练习版 Word 末尾附「参考答案与解析」，正文里不能出现答案
                        body, _, key = content.partition("参考答案与解析")
                        for sentinel in (question["answer"], question["analysis"]):
                            assert (sentinel in body) == include_answers
                            if format_name == "docx" and not include_answers:
                                assert sentinel in key
                        exports += 1

                # HTML 与浏览器路线 PDF（需要本机 Edge/Chrome；找不到时 Worker 会退回 Office）
                for include_answers in (True, False):
                    path = root / f"中文 题库 html {include_answers}.html"
                    call("export", {"format": "html", "filePath": str(path),
                                    "questions": [question], "includeAnswers": include_answers})
                    page = path.read_text(encoding="utf-8")
                    assert "mode-answer" in page if include_answers else "mode-practice" in page
                    exports += 1
                pdf_path = root / "中文 题库.pdf"
                call("export", {"format": "pdf", "filePath": str(pdf_path), "questions": [question],
                                "includeAnswers": True})
                assert pdf_path.read_bytes()[:5] == b"%PDF-" and pdf_path.stat().st_size > 10_000
                # Chromium 打印的 PDF 由 Skia 生成；Office 退回路线没有这个标记。元数据已加密，需解密后读取
                import fitz
                with fitz.open(pdf_path) as pdf:
                    assert pdf.metadata.get("encryption"), "PDF 未加密"
                    pdf_engine = "browser" if "Skia" in (pdf.metadata.get("producer") or "") else "office"
                exports += 1

                # 覆盖发布包中解析“略”、加载 MathML 转换表及 SVG 渲染依赖的路径。
                svg = ('<svg xmlns="http://www.w3.org/2000/svg" width="32" height="20">'
                       '<!--MathML: <math xmlns="http://www.w3.org/1998/Math/MathML">'
                       '<mfrac><mn>1</mn><mi>x</mi></mfrac></math>-->'
                       '<text x="1" y="15" font-size="16">1/x</text></svg>')
                formula = 'data:image/svg+xml;charset=utf8,' + quote(svg)
                parsed = call("parseQuestion", {"html": f'''
                    <div class="practice_slide_content" data-answer="（略）">
                      <div class="practice_slide_title"><span class="type">证明题</span>
                      <span class="title">已知<img src="{formula}">，求解。</span></div>
                    </div>'''})
                assert not parsed.get("answer") and "![img]" in parsed["title"]
                path = root / "formula.docx"
                call("export", {"format": "docx", "filePath": str(path), "questions": [parsed]})
                with zipfile.ZipFile(path) as archive:
                    xml = archive.read("word/document.xml").decode()
                    if "<m:oMath>" in xml or "<m:oMath " in xml:
                        assert "<m:f>" in xml
                        formula_engine = "OMML"
                    else:
                        from PIL import Image
                        with archive.open("word/media/image1.png") as stream:
                            assert Image.open(stream).convert("L").getextrema() == (0, 255)
                        formula_engine = "PNG"

                # An image failure must stay on stderr and leave framing usable.
                broken = dict(question, title="图片容错 ![img]<data:image/png;base64,invalid>")
                call("export", {"format": "docx", "filePath": str(root / "broken.docx"),
                                "questions": [broken]})
                assert call("health")["status"] == "ready"
                call("shutdown")
                process.wait(timeout=5)
                assert process.returncode == 0
                return {"worker": str(worker), "version": health["version"], "parsedFixtures": len(questions),
                        "answerAndPracticeExports": exports, "pdfEngine": pdf_engine,
                        "wordFormula": formula_engine,
                        "imageFailureRecovery": "passed",
                        "shutdown": "passed"}
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait(timeout=5)
                reader.join(timeout=2)
                process.stdin.close()
                process.stdout.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("worker", type=Path)
    args = parser.parse_args()
    print(json.dumps(smoke(args.worker), ensure_ascii=False, indent=2))
