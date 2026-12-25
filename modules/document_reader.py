"""读取用户导入的教材和课件，按页或小节返回文字，供本机检索和标注出处。"""

import re
import zipfile
from pathlib import Path
from xml.etree import ElementTree

MAX_FILE_BYTES = 300 * 1024 * 1024
MAX_TEXT_CHARS = 12_000_000
_A = "{http://schemas.openxmlformats.org/drawingml/2006/main}"
_R = "{http://schemas.openxmlformats.org/officeDocument/2006/relationships}"


def _pdf(path):
    import fitz

    with fitz.open(path) as doc:
        if doc.needs_pass:
            raise ValueError("PDF 已加密，请先解除密码")
        for page in doc:
            # 印刷页码和文件页码常不一致，出处写明是 PDF 的第几页，便于直接翻到。
            yield f"PDF 第 {page.number + 1} 页", page.get_text("text", sort=True)


def _docx(path):
    import docx
    from docx.table import Table

    heading, lines = "", []
    for block in docx.Document(path).iter_inner_content():
        if isinstance(block, Table):
            lines += ["　".join(dict.fromkeys(cell.text.strip() for cell in row.cells)) for row in block.rows]
            continue
        text = block.text.strip()
        if text and re.match(r"(?:Heading|标题|Title)", block.style.name or "", re.I):
            if lines:
                yield f"「{heading}」一节" if heading else "正文开头", "\n".join(lines)
            heading, lines = text[:60], [text]
        elif text:
            lines.append(text)
    if lines:
        yield f"「{heading}」一节" if heading else "正文", "\n".join(lines)


def _pptx(path):
    with zipfile.ZipFile(path) as archive:
        def xml(name):
            if archive.getinfo(name).file_size > 50 * 1024 * 1024:
                raise ValueError("课件内容过大，无法读取")
            return ElementTree.fromstring(archive.read(name))

        # 幻灯片文件名不代表放映顺序，按 presentation.xml 中的顺序编号。
        targets = {rel.get("Id"): rel.get("Target") for rel in xml("ppt/_rels/presentation.xml.rels")}
        slides = [node.get(_R + "id") for node in xml("ppt/presentation.xml").iter() if node.tag.endswith("}sldId")]
        for number, rel_id in enumerate(slides, 1):
            root = xml("ppt/" + targets[rel_id].removeprefix("/ppt/"))
            lines = ["".join(run.text or "" for run in paragraph.iter(_A + "t")) for paragraph in root.iter(_A + "p")]
            yield f"第 {number} 张幻灯片", "\n".join(line for line in lines if line.strip())


def _text(path):
    raw = Path(path).read_bytes()
    try:
        text = raw.decode("utf-8-sig")
    except UnicodeDecodeError:
        text = raw.decode("gb18030", "replace")
    lines = text.splitlines()
    for start in range(0, len(lines), 40):
        yield f"第 {start + 1} 行起", "\n".join(lines[start:start + 40])


_READERS = {".pdf": _pdf, ".docx": _docx, ".pptx": _pptx, ".txt": _text, ".md": _text}


def read_document(path, check_cancelled=lambda: None):
    reader = _READERS.get(Path(path).suffix.lower())
    if reader is None:
        raise ValueError("只支持 PDF、DOCX、PPTX、TXT 和 MD 文件")
    if Path(path).stat().st_size > MAX_FILE_BYTES:
        raise ValueError("文件超过 300 MB，请拆分后再导入")
    sections, total = [], 0
    for location, text in reader(path):
        check_cancelled()
        text = text.replace("\x00", "").strip()
        if not text:
            continue
        total += len(text)
        if total > MAX_TEXT_CHARS:
            raise ValueError("文件文字过多，请拆分后再导入")
        sections.append({"location": location, "text": text})
    if not sections:
        raise ValueError("没有可读取的文字，文件可能是扫描件，请先做文字识别")
    return sections
