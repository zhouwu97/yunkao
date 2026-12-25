import os
import re
from modules.answer_format import course_name, align_ai_answers, answer_kind, normalize_answer, unique_questions, valid_ai_answer
from modules.diagram import image_html, prepare_diagram, word_image
import sys


MAX_IMAGE_WIDTH_PT = 420.0
MAX_IMAGE_HEIGHT_PT = 620.0
ANTI_RESALE_TEXT = "本资料由云考助手免费生成，禁止倒卖。\n如果你是付费购买所得，请立即退款。\n官方免费获取：GitHub zhouwu97 / SYLUlive"
PDF_PROTECTION_MODE = "normal"  # normal / flatten
PDF_FLATTEN_DPI = 130

SCORE_MARKER_PATTERN = re.compile(r"[ \t\u00a0]{2,}([（(]?\d+\s*分[）)]?)")
LEGACY_AI_SUFFIX_PATTERN = re.compile(r"\s*[（(]AI\s*生成[）)]\s*$", re.IGNORECASE)
IMAGE_MARKER_PATTERN = re.compile(r'!\[[^\]]*\](?:<[^>]+>|\((?:[^)(]+|\([^)(]*\))*\))')
MAX_REMOTE_IMAGE_BYTES = 10 * 1024 * 1024



def normalize_export_text_run(text):
    """Normalize web layout whitespace before writing text into Word runs."""
    text = text.replace("\u00a0", " ")
    return SCORE_MARKER_PATTERN.sub(r" \1", text)


def should_add_space_before_inline_image(text):
    """Add a separator when text such as '0.5' is immediately followed by math."""
    text = text.replace("\u00a0", " ")
    if not text or text[-1].isspace():
        return False
    return bool(re.search(r"[A-Za-z0-9)\]）}<>≤≥=]$", text))


def calculate_contained_point_size(width_pt, height_pt):
    """Constrain an already point-sized object to the export page bounds."""
    if width_pt <= 0 or height_pt <= 0:
        return None, None
    scale = min(
        1.0,
        MAX_IMAGE_WIDTH_PT / width_pt,
        MAX_IMAGE_HEIGHT_PT / height_pt,
    )
    return width_pt * scale, height_pt * scale


def calculate_contained_image_size(width_px, height_px, requested_width_pt=None,
                                   requested_height_pt=None):
    """Returns a page-safe image size while preserving the source aspect ratio."""
    if width_px <= 0 or height_px <= 0:
        return None, None

    source_width_pt = width_px * 0.75
    source_height_pt = height_px * 0.75
    width_pt = requested_width_pt or source_width_pt
    height_pt = requested_height_pt or source_height_pt

    if requested_width_pt is not None and requested_height_pt is None:
        height_pt = requested_width_pt * height_px / width_px
    elif requested_height_pt is not None and requested_width_pt is None:
        width_pt = requested_height_pt * width_px / height_px
    elif requested_width_pt is not None and requested_height_pt is not None:
        source_ratio = width_px / height_px
        requested_ratio = requested_width_pt / requested_height_pt
        if requested_ratio > source_ratio * 1.35 or source_ratio > requested_ratio * 1.35:
            fit_scale = min(
                requested_width_pt / source_width_pt,
                requested_height_pt / source_height_pt,
            )
            width_pt = source_width_pt * fit_scale
            height_pt = source_height_pt * fit_scale

    scale = min(
        1.0,
        MAX_IMAGE_WIDTH_PT / width_pt,
        MAX_IMAGE_HEIGHT_PT / height_pt,
    )
    return width_pt * scale, height_pt * scale


def get_export_label(question, content_type):
    """根据内容来源生成统一标签，确保各导出格式能识别 AI 内容。"""
    if content_type == "answer":
        label = "答案"
        source = question.get("answer_source")
    else:
        label = "解析"
        source = question.get("analysis_source")

    if source != "ai":
        return f"[{label}]"

    confidence = question.get("answer_confidence") if content_type == "answer" else None
    cited = " | 有资料引用" if content_type == "answer" and has_sources(question) else ""
    if isinstance(confidence, (int, float)):
        return f"[{label} · AI生成 | 置信度 {confidence:.2f}{cited}]"
    return f"[{label} · AI生成{cited}]"


def has_sources(question):
    return question.get("answer_source") == "ai" and bool((question.get("evidence") or {}).get("sources"))


def evidence_lines(question):
    """AI 答案的出处和数据差异。只说明引用了什么资料，不表示答案已经过人工核对。"""
    evidence = question.get("evidence")
    if question.get("answer_source") != "ai" or not question.get("answer") or not evidence:
        return []
    lines = [f"依据：{source.get('title')}，{source.get('location')}：“{source.get('quote')}”"
             for source in evidence.get("sources") or []]
    if evidence.get("sources") == []:
        lines.append("已查资料，未找到可引用的依据，请核对答案。")
    if evidence.get("conflict"):
        lines.append(f"数据差异：{evidence['conflict']}")
    return [re.sub(r"\s+", " ", line) for line in lines]


def normalize_ai_content(text, source):
    """移除旧数据中的尾注，避免与结构化 AI 标签重复。"""
    if source == "ai":
        return LEGACY_AI_SUFFIX_PATTERN.sub("", text)
    return text


def strip_image_markers(text):
    """统一清理内部 ![img]<...> 和普通 Markdown 图片标记。"""
    return IMAGE_MARKER_PATTERN.sub("[图片]", text or "")


def normalize_markdown_images(text):
    """把内部图片标记转换为标准 Markdown，避免导出内部协议。"""
    return re.sub(r'!\[img\]<([^>|]+)[^>]*>', r'![img](\1)', text or '')


def get_practice_line_count(question):
    """按题型返回紧凑作答行数，避免练习版出现过多空白。"""
    question_type = str(question.get("question_type", "") or "")
    compact_keywords = ("选择", "判断", "填空")
    if any(keyword in question_type for keyword in compact_keywords):
        return 1
    if question.get("options"):
        return 1
    return 3


def _write_markdown_practice_area(file_handle, question):
    file_handle.write("\n**作答区**\n")
    for _ in range(get_practice_line_count(question)):
        file_handle.write("> ________________________________________________\n")


def _write_txt_practice_area(file_handle, question):
    file_handle.write("\n  [作答区]\n")
    for _ in range(get_practice_line_count(question)):
        file_handle.write("  ________________________________________________\n")


def export_to_markdown(questions, file_path, include_answers=True):
    questions = align_ai_answers(questions)
    with open(file_path, 'w', encoding='utf-8') as f:
        title = "题库导出" if include_answers else "题库练习版"
        f.write(f"# {title}\n\n")
        for i, q in enumerate(questions, 1):
            f.write(f"### {i}. {normalize_markdown_images(q['title'])}\n\n")
            for opt in q['options']:
                f.write(f"- {normalize_markdown_images(opt)}\n")
            
            if not include_answers:
                _write_markdown_practice_area(f, q)
            elif q.get('answer'):
                answer_title = get_export_label(q, "answer")
                f.write(f"\n**{answer_title}**\n{normalize_markdown_images(q['answer'])}\n")
            if include_answers and (q.get('analysis') or '').strip():
                analysis_title = get_export_label(q, "analysis")
                analysis = normalize_ai_content(q['analysis'], q.get("analysis_source"))
                f.write(f"\n**{analysis_title}**\n{normalize_markdown_images(analysis)}\n")
            if include_answers:
                for line in evidence_lines(q):
                    f.write(f"\n> {line}\n")
                
            # 练习版依靠作答线和自然留白分隔题目，避免打印出突兀的黑色横线。
            f.write("\n---\n\n" if include_answers else "\n\n")

def export_to_txt(questions, file_path, include_answers=True):
    questions = align_ai_answers(questions)
    with open(file_path, 'w', encoding='utf-8') as f:
        f.write("题库导出\n" if include_answers else "题库练习版\n")
        f.write("="*30 + "\n\n")
        for i, q in enumerate(questions, 1):
            # TXT 不暴露内部图片协议标记。
            title = strip_image_markers(q['title'])
            f.write(f"{i}. {title}\n")
            for opt in q['options']:
                opt_txt = strip_image_markers(opt)
                f.write(f"  {opt_txt}\n")
                
            if not include_answers:
                _write_txt_practice_area(f, q)
            elif q.get('answer'):
                ans_txt = strip_image_markers(q['answer'])
                answer_title = get_export_label(q, "answer")
                f.write(f"\n  {answer_title}: {ans_txt}\n")
            if include_answers and (q.get('analysis') or '').strip():
                analysis = normalize_ai_content(q['analysis'], q.get("analysis_source"))
                ana_txt = strip_image_markers(analysis)
                f.write(f"  {get_export_label(q, 'analysis')}: {ana_txt}\n")
            if include_answers:
                for line in evidence_lines(q):
                    f.write(f"  {line}\n")
                
            if include_answers:
                f.write("\n" + "-"*30 + "\n\n")
            else:
                f.write("\n\n")

def _plain_option_text(opt):
    return IMAGE_MARKER_PATTERN.sub("", re.sub(r'!\[[^\]]*\]<[^>]+>', "", opt or "")).strip()


def choose_option_layout(options):
    """短选项排成一行或 2x2；含图片或长选项逐行显示。返回 (列数, 每行选项数)。"""
    if not options or any('![' in (o or '') for o in options):
        return 1
    longest = max(len(_plain_option_text(o)) for o in options)
    if len(options) <= 4 and longest <= 10:
        return len(options)
    if len(options) <= 4 and longest <= 22:
        return 2
    return 1


def group_questions_by_type(questions):
    """按题型首次出现顺序分组，返回 [(类型名, [(原序号, 题目)])]。"""
    groups, order = {}, []
    for q in questions:
        t = str(q.get("question_type", "") or "").strip() or "题目"
        if t not in groups:
            groups[t] = []
            order.append(t)
        groups[t].append(q)
    return [(t, groups[t]) for t in order]


_CN_DIGITS = "零一二三四五六七八九"
_ORDINAL = r"(\d+(?:\.\d+)*|[零一二三四五六七八九十]+)"
# 只认明确的序号：“第三章”“3.1 扩散”“三、扩散”“综合测试三”。“二元合金相图”开头的“二”不是序号。
_CHAPTER_ORDINALS = (
    re.compile(rf"^(第)\s*{_ORDINAL}\s*(?:章|节|单元|部分|讲|篇|课|套|组|次)"),
    re.compile(rf"^(){_ORDINAL}\s*[、.．](?!\d)"),
    re.compile(r"^()(\d+(?:\.\d+)+|\d+(?=\s))"),
    re.compile(rf"^(.*[^\d.零一二三四五六七八九十]){_ORDINAL}$"),
)


def cn_number(number):
    """1～99 的中文数字，用于标题编号。"""
    if not 0 < number < 100:
        return str(number)
    tens, ones = divmod(number, 10)
    return ((_CN_DIGITS[tens] if tens > 1 else "") + "十" if tens else "") + (_CN_DIGITS[ones] if ones else "")


def _chapter_ordinal(name):
    """返回 (序号前的文字, 序号)。没有序号时返回 None。"""
    for pattern in _CHAPTER_ORDINALS:
        match = pattern.match(name)
        if match:
            text = match.group(2)
            if text[0].isdigit():
                return match.group(1).strip(), tuple(int(part) for part in text.split("."))
            tens, ten, ones = text.rpartition("十")
            if len(tens) > 1 or len(ones) > 1:
                continue
            value = (_CN_DIGITS.index(tens) if tens else 1) * 10 if ten else 0
            return match.group(1).strip(), (value + (_CN_DIGITS.index(ones) if ones else 0),)
    return None


def _chapter_key(question):
    return course_name(question.get("course")), re.sub(r"\s+", " ", str(question.get("chapter") or "")).strip()


def plan_chapters(questions):
    """排好整份题库的章节次序，返回 {章节键: (次序, 显示名称)}。只有一个章节时返回空，不分二级标题。

    带序号的同类章节按序号排，整组放在第一次出现的位置；其余按出现顺序；没有章节的题放在最后。
    """
    keys = list(dict.fromkeys(_chapter_key(q) for q in questions))
    if len(keys) < 2:
        return {}
    first, ranks = {}, {}
    for index, (course, name) in enumerate(keys):
        ordinal = _chapter_ordinal(name)
        group = (course, ordinal[0] if ordinal else None, None if ordinal else name)
        ranks[course, name] = (not name, first.setdefault(group, index), ordinal[1] if ordinal else ())
    several = len({course for course, name in keys if name}) > 1
    plan = {}
    for order, key in enumerate(sorted(keys, key=ranks.get)):
        course, name = key
        plan[key] = (order, (f"{course} {name}" if several and course else name) if name else "未标注章节")
    return plan


def split_chapters(questions, plan):
    """把一个题型内的题按章节分组，返回 [(章节名称, 题目)]。plan 为空时整组返回，名称为 None。"""
    if not plan:
        return [(None, questions)]
    groups = {}
    for q in questions:
        groups.setdefault(_chapter_key(q), []).append(q)
    return [(plan[key][1], groups[key]) for key in sorted(groups, key=lambda key: plan[key][0])]


def outline_sections(sections, questions):
    """排版和目录共用的结构：[(题型, 题目, [(章节名称, 题目)])]，题目已按章节排好。"""
    plan = plan_chapters(questions)
    outline = []
    for name, items in sections:
        chapters = split_chapters(items, plan)
        outline.append((name, [q for _, group in chapters for q in group], chapters))
    return outline


def export_to_docx(questions, file_path, progress_callback=None, watermark=True,
                   include_answers=True, layout="standard", pdf_index=False):
    questions = [prepare_diagram(q) for q in align_ai_answers(questions)]
    try:
        from docx import Document
        from docx.shared import Pt, RGBColor, Inches
    except ImportError:
        raise ImportError("未安装 python-docx 库，无法导出 Word 文档。请运行 pip install python-docx")

    import re
    import requests
    from io import BytesIO
    from docx.text.paragraph import Paragraph
    from docx.oxml import OxmlElement

    def insert_paragraph_after(paragraph):
        new_element = OxmlElement("w:p")
        paragraph._p.addnext(new_element)
        return Paragraph(new_element, paragraph._parent)

    def add_rich_text_to_paragraph(p, text):
        """将包含 ![img](url) 的富文本添加到段落中，自动下载并嵌入图片"""
        current_p = p
        last_end = 0
        for match in re.finditer(r'!\[[^\]]*\]<([^>]+)>', text):
            # 添加图片前面的文本
            text_before = text[last_end:match.start()]
            if text_before:
                normalized_before = normalize_export_text_run(text_before)
                current_p.add_run(normalized_before)
                if should_add_space_before_inline_image(normalized_before):
                    current_p.add_run(" ")
            
            # 尝试下载并嵌入图片
            raw_url = match.group(1)
            align_val, align_unit = None, None
            explicit_w_val, explicit_w_unit = None, None
            explicit_h_val, explicit_h_unit = None, None
            
            url = raw_url.split('|align:')[0].split('|w:')[0].split('|h:')[0]
            
            a_match = re.search(r'\|align:([-0-9.]+)(px|ex|em|pt)', raw_url)
            if a_match: align_val, align_unit = float(a_match.group(1)), a_match.group(2)
                
            w_match = re.search(r'\|w:([-0-9.]+)(px|ex|em|pt|%)', raw_url)
            if w_match: explicit_w_val, explicit_w_unit = float(w_match.group(1)), w_match.group(2)

            h_match = re.search(r'\|h:([-0-9.]+)(px|ex|em|pt|%)', raw_url)
            if h_match: explicit_h_val, explicit_h_unit = float(h_match.group(1)), h_match.group(2)

            def to_points(value, unit, maximum):
                if value is None:
                    return None
                if unit == 'px':
                    return value * 0.75
                if unit == 'pt':
                    return value
                if unit == 'ex':
                    return value * 8.0
                if unit == 'em':
                    return value * 16.0
                if unit == '%':
                    # 网页里常见 width="100%" 仅作容器上限，不能把小公式图拉成整页宽。
                    return None
                return None

            explicit_width_pt = to_points(
                explicit_w_val, explicit_w_unit, MAX_IMAGE_WIDTH_PT
            )
            explicit_height_pt = to_points(
                explicit_h_val, explicit_h_unit, MAX_IMAGE_HEIGHT_PT
            )
                    
            def apply_w_position(run_obj, a_val, a_unit):
                if a_val is None: return
                offset_half_pt = 0
                if a_unit == 'px': offset_half_pt = a_val * 1.5
                elif a_unit == 'pt': offset_half_pt = a_val * 2
                elif a_unit == 'ex': offset_half_pt = a_val * 12
                elif a_unit == 'em': offset_half_pt = a_val * 24
                
                if offset_half_pt != 0:
                    from docx.oxml import OxmlElement
                    from docx.oxml.ns import qn
                    rPr = run_obj._element.get_or_add_rPr()
                    pos = OxmlElement('w:position')
                    pos.set(qn('w:val'), str(int(offset_half_pt)))
                    rPr.append(pos)
            try:
                # 补全相对路径和协议头
                if url.startswith("//"):
                    url = "https:" + url
                elif url.startswith("/"):
                    url = "https://www.cctrcloud.net" + url
                elif not url.startswith("http") and not url.startswith("data:"):
                    # 可能是未知格式，暂时忽略
                    pass
                
                if url.lower().startswith("data:image/svg+xml"):
                    from modules.word_math import decode_svg, rasterize_svg, word_equation

                    try:
                        svg = decode_svg(url)
                        equation = word_equation(svg)
                        if equation is not None:
                            current_p._p.append(equation)
                        else:
                            png, width, height = rasterize_svg(svg, explicit_width_pt, explicit_height_pt)
                            width, height = calculate_contained_point_size(width, height)
                            run = current_p.add_run()
                            run.add_picture(BytesIO(png), width=Pt(width), height=Pt(height))
                            if align_val is not None:
                                apply_w_position(run, align_val, align_unit)
                            else:
                                offset = re.search(rb"vertical-align:\s*([-0-9.]+)ex", svg)
                                if offset:
                                    apply_w_position(run, float(offset[1]) * 8, "pt")
                    except Exception as error:
                        print(f"SVG render failed: {type(error).__name__}", file=sys.stderr)
                        current_p.add_run("[公式或图片无法显示]")
                    last_end = match.end()
                    continue

                # 处理普通的 base64 图片
                elif url.startswith("data:image"):
                    import base64
                    header, data = url.split(',', 1)
                    data += '=' * (-len(data) % 4)  # 修复 Incorrect padding
                    image_data = base64.b64decode(data)
                    image_stream = BytesIO(image_data)
                    from PIL import Image
                    img = Image.open(BytesIO(image_data))
                    width, height = img.size
                    block_image = align_val is None and (width > 150 or height > 100)
                    if block_image:
                        current_p = insert_paragraph_after(current_p)
                    run = current_p.add_run()
                    image_width, image_height = calculate_contained_image_size(
                        width, height, explicit_width_pt, explicit_height_pt
                    )
                    run.add_picture(
                        image_stream,
                        width=Pt(image_width),
                        height=Pt(image_height),
                    )
                    if align_val is not None: apply_w_position(run, align_val, align_unit)
                    if block_image:
                        current_p = insert_paragraph_after(current_p)
                    last_end = match.end()
                    continue

                headers = {
                    "User-Agent": os.environ.get("YUNKAO_IMAGE_USER_AGENT", "YunKaoDesktop/2.0"),
                }
                cookie = os.environ.get("YUNKAO_IMAGE_COOKIE", "")
                referer = os.environ.get("YUNKAO_IMAGE_REFERER", "")
                if cookie:
                    headers["Cookie"] = cookie
                if referer:
                    headers["Referer"] = referer
                response = requests.get(url, headers=headers, timeout=5)
                if response.status_code == 200 and len(response.content) <= MAX_REMOTE_IMAGE_BYTES:
                    from PIL import Image
                    image_data = response.content
                    image_stream = BytesIO(image_data)
                    
                    try:
                        img = Image.open(BytesIO(image_data))
                        width, height = img.size
                        
                        is_large = width > 150 or height > 100
                        if is_large and align_val is None:
                            current_p = insert_paragraph_after(current_p)
                                
                        run = current_p.add_run()
                        
                        image_width, image_height = calculate_contained_image_size(
                            width, height, explicit_width_pt, explicit_height_pt
                        )
                        run.add_picture(
                            image_stream,
                            width=Pt(image_width),
                            height=Pt(image_height),
                        )
                            
                        if align_val is not None: apply_w_position(run, align_val, align_unit)
                        if is_large and align_val is None:
                            current_p = insert_paragraph_after(current_p)
                    except Exception:
                        run = current_p.add_run()
                        run.add_picture(image_stream)
                        if align_val is not None: apply_w_position(run, align_val, align_unit)
                else:
                    current_p.add_run("[图片加载失败]")
            except Exception as e:
                print(f"Failed to load image: {url}, Error: {e}", file=sys.stderr)
                current_p.add_run("[图片加载失败]")
                
            last_end = match.end()
            
        # 添加最后剩余的文本
        text_after = text[last_end:]
        if text_after:
            current_p.add_run(normalize_export_text_run(text_after))

    def add_evidence(question):
        for line in evidence_lines(question):
            run = doc.add_paragraph().add_run(line)
            run.font.size = Pt(9)
            run.font.color.rgb = RGBColor(96, 96, 96)

    def add_diagram(paragraph, question):
        if not question.get("diagram_svg"):
            return
        try:
            image, width = word_image(question["diagram_svg"])
            paragraph.add_run().add_break()
            paragraph.add_run().add_picture(image, width=Pt(width))
        except Exception:
            paragraph.add_run("（示意图未能渲染，请核对文字答案）")

    def add_practice_area(question):
        """使用浅色书写线生成克制的练习作答区。"""
        from docx.enum.text import WD_LINE_SPACING

        label = doc.add_paragraph()
        label.paragraph_format.space_before = Pt(3)
        label.paragraph_format.space_after = Pt(1)
        label_run = label.add_run("作答区")
        label_run.bold = True
        label_run.font.size = Pt(9)
        label_run.font.color.rgb = RGBColor(80, 96, 112)

        line_count = get_practice_line_count(question)
        for line_index in range(line_count):
            line = doc.add_paragraph()
            line.paragraph_format.space_before = Pt(0)
            line.paragraph_format.space_after = Pt(
                8 if line_index == line_count - 1 else 2
            )
            line.paragraph_format.line_spacing_rule = WD_LINE_SPACING.EXACTLY
            line.paragraph_format.line_spacing = Pt(17)

            paragraph_properties = line._p.get_or_add_pPr()
            borders = OxmlElement("w:pBdr")
            bottom = OxmlElement("w:bottom")
            bottom.set(qn("w:val"), "single")
            bottom.set(qn("w:sz"), "4")
            bottom.set(qn("w:space"), "1")
            bottom.set(qn("w:color"), "C8D2DE")
            borders.append(bottom)
            paragraph_properties.append(borders)

    doc = Document()
    standard = layout != "original"

    # 强制全局使用宋体，避免 WPS 在包含图片的段落中因为渲染路径不同导致字体发粗（假黑体）的 Bug
    from docx.oxml.ns import qn
    from docx.oxml import parse_xml
    from docx.oxml.ns import nsdecls
    # 用打印布局打开，避免沿用草稿视图。python-docx 模板默认使用 Word 2010 兼容模式。
    settings = doc.settings.element
    view = OxmlElement("w:view")
    view.set(qn("w:val"), "print")
    settings.insert(0, view)
    zoom = settings.find(qn("w:zoom"))
    if zoom is not None:
        zoom.set(qn("w:percent"), "100")
    for entry in settings.iter(qn("w:compatSetting")):
        if entry.get(qn("w:name")) == "compatibilityMode":
            entry.set(qn("w:val"), "15")
    style = doc.styles['Normal']
    style.font.name = '宋体'
    style._element.rPr.rFonts.set(qn('w:eastAsia'), '宋体')

    def add_page_number_footer():
        for section in doc.sections:
            fp = section.footer.paragraphs[0]
            fp.alignment = 1
            for kind, text in (("begin", None), (None, "PAGE"), ("end", None)):
                r = fp.add_run()
                r.font.size = Pt(9)
                r.font.color.rgb = RGBColor(130, 130, 130)
                if kind:
                    el = OxmlElement("w:fldChar")
                    el.set(qn("w:fldCharType"), kind)
                else:
                    el = OxmlElement("w:instrText")
                    el.set(qn("xml:space"), "preserve")
                    el.text = text
                r._r.append(el)

    def add_options(options):
        cols = choose_option_layout(options) if standard else 1
        if not standard:
            for opt in options:
                add_rich_text_to_paragraph(doc.add_paragraph(style='List Bullet'), opt)
            return
        if cols == 1:
            for opt in options:
                p_opt = doc.add_paragraph()
                p_opt.paragraph_format.left_indent = Pt(18)
                p_opt.paragraph_format.space_after = Pt(1)
                add_rich_text_to_paragraph(p_opt, opt)
            return
        usable_pt = 480.0
        col_w = usable_pt / cols
        for start in range(0, len(options), cols):
            p_row = doc.add_paragraph()
            pf = p_row.paragraph_format
            pf.left_indent = Pt(18)
            pf.space_after = Pt(1)
            for c in range(cols):
                pf.tab_stops.add_tab_stop(Pt(18 + col_w * c))
            for c, opt in enumerate(options[start:start + cols]):
                if c:
                    p_row.add_run("\t")
                add_rich_text_to_paragraph(p_row, opt)

    if standard:
        sec = doc.sections[0]
        from docx.shared import Cm
        sec.left_margin = sec.right_margin = Cm(2.0)
        sec.top_margin = sec.bottom_margin = Cm(2.0)
        style.font.size = Pt(10.5)
        style.paragraph_format.space_after = Pt(2)
        style.paragraph_format.space_before = Pt(0)
        add_page_number_footer()

    # 设置标题
    document_title = "融智云考题库导出" if include_answers else "融智云考题库练习版"
    heading = doc.add_heading(document_title, 0)
    heading.alignment = 1 # 居中

    # 开头添加防诈骗提示
    anti_scam_text = ANTI_RESALE_TEXT
    p_scam_start = doc.add_paragraph()
    p_scam_start.alignment = 1
    run_scam_start = p_scam_start.add_run(anti_scam_text)
    run_scam_start.font.color.rgb = RGBColor(255, 0, 0)
    if standard:
        run_scam_start.font.size = Pt(9)

    total = len(questions)
    done = 0
    if standard:
        sections = outline_sections(group_questions_by_type(questions), questions)
    else:
        sections = [(None, questions, [(None, questions)])]

    indexed_types = set()
    for sec_index, (type_name, section_questions, chapters) in enumerate(sections):
        if type_name:
            h = doc.add_paragraph()
            h.paragraph_format.space_before = Pt(10)
            h.paragraph_format.space_after = Pt(4)
            h.paragraph_format.keep_with_next = True
            hr = h.add_run(f"{cn_number(sec_index + 1)}、{type_name}（共 {len(section_questions)} 题）")
            hr.bold = True
            hr.font.size = Pt(12)
        chapter_heads, start = {}, 1
        for index, (chapter, group) in enumerate(chapters, 1):
            if chapter:
                chapter_heads[start] = f"（{cn_number(index)}）{chapter}（共 {len(group)} 题）"
            start += len(group)
        for i, q in enumerate(section_questions, 1):
            if i in chapter_heads:
                ch = doc.add_paragraph()
                ch.paragraph_format.space_before = Pt(7)
                ch.paragraph_format.space_after = Pt(2)
                ch.paragraph_format.keep_with_next = True
                ch_run = ch.add_run(chapter_heads[i])
                ch_run.bold = True
                ch_run.font.size = Pt(11)
            done += 1
            if progress_callback:
                progress_callback(done, total, f"正在处理第 {done}/{total} 题，渲染图片公式中...")
            # 题目
            p = doc.add_paragraph()
            if standard:
                p.paragraph_format.keep_with_next = bool(q['options'])
                p.paragraph_format.space_before = Pt(3)
            if pdf_index and not standard:
                name = str(q.get("question_type") or "").strip() or "题目"
                if name not in indexed_types:
                    p.add_run(f"【{name}】").bold = True
                    indexed_types.add(name)
            p.add_run(f"{i}. ")
            add_rich_text_to_paragraph(p, q['title'])
            # 选项
            add_options(q['options'])

            # 答案
            if not include_answers:
                add_practice_area(q)
            elif q.get('answer'):
                p_ans = doc.add_paragraph()
                run = p_ans.add_run(f"{get_export_label(q, 'answer')}: ")
                run.font.color.rgb = RGBColor(0, 112, 192) # 蓝色
                add_rich_text_to_paragraph(p_ans, q['answer'])
                add_diagram(p_ans, q)

            # 解析
            if include_answers and (q.get('analysis') or '').strip():
                p_ana = doc.add_paragraph()
                run = p_ana.add_run(f"{get_export_label(q, 'analysis')}: ")
                run.font.color.rgb = RGBColor(237, 125, 49) # 橙色
                analysis = normalize_ai_content(q['analysis'], q.get("analysis_source"))
                add_rich_text_to_paragraph(p_ana, analysis)
            if include_answers:
                add_evidence(q)

            if include_answers and not standard:
                doc.add_paragraph("-" * 40)

    # 标准版式：练习版末尾附「参考答案与解析」页
    if standard and not include_answers:
        doc.add_page_break()
        ah = doc.add_paragraph()
        ahr = ah.add_run("参考答案与解析")
        ahr.bold = True
        ahr.font.size = Pt(14)
        ah.alignment = 1
        for sec_index, (type_name, section_questions, chapters) in enumerate(sections):
            th = doc.add_paragraph()
            th.paragraph_format.space_before = Pt(6)
            th.add_run(f"{type_name}").bold = True
            for i, q in enumerate(section_questions, 1):
                if not (q.get('answer') or (q.get('analysis') or '').strip()):
                    continue
                pa = doc.add_paragraph()
                pa.add_run(f"{i}. ")
                if q.get('answer'):
                    add_rich_text_to_paragraph(pa, q['answer'])
                    add_diagram(pa, q)
                if (q.get('analysis') or '').strip():
                    pa.add_run("　")
                    add_rich_text_to_paragraph(
                        pa, normalize_ai_content(q['analysis'], q.get("analysis_source")))
                add_evidence(q)

    # 正文提示仅在文档开头出现一次；页内保护交给低透明度斜向水印，
    # 避免重复提示挤占题目和手写作答空间。
        
    # 添加全页水印
    if watermark:
        for section in doc.sections:
            header = section.header
            p_watermark = header.paragraphs[0] if header.paragraphs else header.add_paragraph()
            run_watermark = p_watermark.add_run()
            xml = f'''<w:pict xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" xmlns:v="urn:schemas-microsoft-com:vml" xmlns:o="urn:schemas-microsoft-com:office:office">
                <v:shapetype id="_x0000_t136" coordsize="21600,21600" o:spt="136" adj="10800" path="m@7,l@8,m@5,21600l@6,21600e">
                    <v:path textpathok="t"/>
                    <v:textpath on="t" fitshape="t"/>
                </v:shapetype>
                <v:shape id="WordWaterMark1" type="#_x0000_t136" style="position:absolute;left:0;margin-left:0;margin-top:-100pt;width:600pt;height:150pt;rotation:315;z-index:-251658240;mso-position-horizontal:center;mso-position-horizontal-relative:margin;mso-position-vertical:center;mso-position-vertical-relative:margin" fillcolor="#E0E0E0" stroked="f">
                    <v:textpath on="t" style="font-family:'SimHei';font-size:50pt" string="免费题库，请勿购买"/>
                </v:shape>
                <v:shape id="WordWaterMark2" type="#_x0000_t136" style="position:absolute;left:0;margin-left:0;margin-top:100pt;width:600pt;height:100pt;rotation:315;z-index:-251658240;mso-position-horizontal:center;mso-position-horizontal-relative:margin;mso-position-vertical:center;mso-position-vertical-relative:margin" fillcolor="#E0E0E0" stroked="f">
                    <v:textpath on="t" style="font-family:'Arial';font-size:40pt" string="GitHub zhouwu97 / SYLUlive"/>
                </v:shape>
            </w:pict>'''
            run_watermark._element.append(parse_xml(xml))
        
    doc.save(file_path)

PDF_BROWSER_ENV = "YUNKAO_PDF_BROWSER"
PDF_BROWSER_TIMEOUT = 180


def find_pdf_browser():
    """返回第一个可用于无头打印的 Edge/Chrome 路径；可用 YUNKAO_PDF_BROWSER 覆盖。"""
    browsers = find_pdf_browsers()
    return browsers[0] if browsers else None


def find_pdf_browsers():
    """按 Edge → Chrome 的顺序返回本机所有可用于无头打印的浏览器。

    Edge 后台下好更新、等待重启替换时（目录里有 new_msedge.exe），msedge.exe 会直接退出而不打印，
    所以要能依次换下一个浏览器。设置 YUNKAO_PDF_BROWSER 时只用它。
    """
    import shutil

    override = os.environ.get(PDF_BROWSER_ENV, "").strip().strip('"')
    if override:
        return [override] if os.path.isfile(override) else []

    candidates = []
    for base in (
        os.environ.get("ProgramFiles(x86)"),
        os.environ.get("ProgramFiles"),
        os.environ.get("LOCALAPPDATA"),
    ):
        if not base:
            continue
        candidates += [
            os.path.join(base, "Microsoft", "Edge", "Application", "msedge.exe"),
            os.path.join(base, "Google", "Chrome", "Application", "chrome.exe"),
        ]
    found = []
    for path in candidates:
        if os.path.isfile(path) and path not in found:
            found.append(path)
    for name in ("msedge", "chrome", "google-chrome", "chromium", "chromium-browser"):
        path = shutil.which(name)
        if path and os.path.normcase(path) not in {os.path.normcase(f) for f in found}:
            found.append(path)
    # Edge 优先，其次 Chrome，同类按上面的目录顺序
    return sorted(found, key=lambda path: 0 if "edge" in path.lower() else 1)


def _browser_print_to_pdf(browser, html_path, pdf_path, work_dir, timeout=PDF_BROWSER_TIMEOUT):
    """用无头浏览器把本地 HTML 打印为 PDF。独立用户目录，避免挂到用户正在用的浏览器进程上。"""
    import pathlib
    import subprocess

    # 每个浏览器用自己的临时配置目录：Edge 失败后留下的目录会让 Chrome 也打印失败
    name = os.path.splitext(os.path.basename(browser))[0].lower() or "browser"
    profile_dir = os.path.join(work_dir, f"browser-profile-{name}")
    os.makedirs(profile_dir, exist_ok=True)
    command = [
        browser,
        "--headless=new",
        "--disable-gpu",
        "--no-first-run",
        "--no-default-browser-check",
        "--disable-extensions",
        "--disable-sync",
        "--no-pdf-header-footer",
        "--run-all-compositor-stages-before-draw",
        "--virtual-time-budget=20000",
        f"--user-data-dir={profile_dir}",
        f"--print-to-pdf={pdf_path}",
        pathlib.Path(html_path).resolve().as_uri(),
    ]
    creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    try:
        completed = subprocess.run(
            command,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            timeout=timeout,
            creationflags=creationflags,
        )
    except subprocess.TimeoutExpired:
        raise RuntimeError(f"浏览器生成 PDF 超时（{timeout} 秒）")
    if not os.path.isfile(pdf_path) or os.path.getsize(pdf_path) == 0:
        detail = completed.stderr.decode("utf-8", "ignore").strip()[-300:]
        raise RuntimeError(f"浏览器未生成 PDF（退出码 {completed.returncode}）{detail}")


def _convert_docx_with_office(temp_docx, temp_pdf, progress_callback, total):
    """旧路线：调用 WPS / Word COM 把 DOCX 转成 PDF。"""
    if progress_callback:
        progress_callback(total, total, "正在启动 Office 引擎生成 PDF (兼容 WPS)...")

    import pythoncom
    import win32com.client

    pythoncom.CoInitialize()
    try:
        # 优先尝试 WPS，防止用户电脑上有过期/损坏的微软 Office 导致命令拒绝
        word = None
        for app_name in ["KWPS.Application", "WPS.Application", "Word.Application"]:
            try:
                word = win32com.client.DispatchEx(app_name)
                break
            except Exception:
                continue
        if not word:
            raise Exception("未找到可用的 Word 或 WPS 组件")

        word.Visible = False
        word.DisplayAlerts = 0
        try:
            word.ScreenUpdating = False
        except Exception:
            pass
        try:
            doc = word.Documents.Open(os.path.abspath(temp_docx), False, True, False)
        except Exception:
            doc = word.Documents.Open(os.path.abspath(temp_docx))
        try:
            doc.Windows(1).Visible = False
        except Exception:
            pass
        try:
            if os.path.exists(temp_pdf):
                os.remove(temp_pdf)
            try:
                doc.SaveAs(os.path.abspath(temp_pdf), 17)  # 17 = wdFormatPDF
            except Exception as save_err:
                try:
                    # 兼容部分极其特殊的 WPS 版本
                    doc.ExportAsFixedFormat(os.path.abspath(temp_pdf), 17)
                except Exception:
                    raise save_err
        finally:
            try:
                doc.Close(0)
            finally:
                word.Quit()
    except Exception as e_com:
        raise RuntimeError(
            f"调用 Office 组件失败，请确保没有打开同名 PDF 文件，且 WPS 处于正常状态: {str(e_com)}"
        )
    finally:
        pythoncom.CoUninitialize()


def _build_pdf_watermark_png():
    """Office 路线用的斜向水印图（HTML 路线由 CSS 打印水印负责）。"""
    import io

    from PIL import Image, ImageDraw, ImageFont

    img = Image.new("RGBA", (800, 800), (255, 255, 255, 0))
    draw = ImageDraw.Draw(img)
    try:
        font = ImageFont.truetype("C:\\Windows\\Fonts\\msyh.ttc", 50)
        font_small = ImageFont.truetype("C:\\Windows\\Fonts\\msyh.ttc", 30)
    except Exception:
        font = ImageFont.load_default()
        font_small = ImageFont.load_default()

    def draw_centered_text(txt, y_offset, fnt):
        try:
            bbox = draw.textbbox((0, 0), txt, font=fnt)
            w, h = bbox[2] - bbox[0], bbox[3] - bbox[1]
        except AttributeError:
            w, h = draw.textsize(txt, font=fnt)
        draw.text(((800 - w) / 2, (800 - h) / 2 + y_offset), txt, fill=(200, 200, 200, 80), font=fnt)

    draw_centered_text("免费题库，请勿购买", -40, font)
    draw_centered_text("官方免费获取：GitHub zhouwu97 / SYLUlive", 40, font_small)
    img = img.rotate(45, resample=Image.BICUBIC)
    buffer = io.BytesIO()
    img.save(buffer, format="PNG")
    return buffer.getvalue()


def _ensure_target_writable(target_pdf):
    """目标 PDF 已存在时先试着以追加方式打开，被其他软件占用就立刻报错。"""
    target_pdf = os.path.abspath(target_pdf)
    if not os.path.exists(target_pdf):
        return
    try:
        with open(target_pdf, "ab"):
            pass
    except OSError as err:
        raise RuntimeError(f"PDF 转换失败: 无法覆盖已存在的文件，请先在其他软件中关闭该 PDF！({err})")


def _heading_key(text):
    return re.sub(r"\s+", "", text)


def _section_locations(doc, outline, original):
    """从实际排版后的标题定位，避免按每页题数估算。

    返回 [(级别, 标题, 书签名, 题数, 页, 纵坐标)]。不同题型下的章节可能同名，只在所属题型内查找。
    """
    sections = []
    for index, (name, items, chapters) in enumerate(outline, 1):
        label = f"{cn_number(index)}、{name}"
        heading = f"【{name}】" if original else f"{label}（共{len(items)}题）"
        children = [] if original else [
            [_heading_key(f"（{cn_number(n)}）{chapter}（共{len(group)}题）"), 2, f"（{cn_number(n)}）{chapter}", chapter, len(group), None]
            for n, (chapter, group) in enumerate(chapters, 1) if chapter]
        sections.append(([_heading_key(heading), 1, label, name, len(items), None], children))
    current = []
    for page in doc:
        if all(entry[-1] for section, children in sections for entry in (section, *children)):
            break
        for block in page.get_text("blocks", sort=True):
            text = _heading_key(block[4])
            place = page.number, max(0, block[1] - 12)
            for section, children in sections:
                if section[-1] is None and section[0] in text:
                    section[-1], current = place, children
            for entry in current:
                if entry[-1] is None and entry[0] in text:
                    entry[-1] = place
    return [(level, label, name, count, *place) for section, children in sections if section[-1]
            for _, level, label, name, count, place in (section, *children) if place]


def _add_pdf_directory(doc, locations):
    """在正文前插入论文样式的两级目录：点线引到右对齐的页码。整行可点击，并生成书签。"""
    import fitz

    if not locations:
        return
    width, height = doc[0].rect.width, doc[0].rect.height
    left, right, bottom, pitch, size = 80, width - 80, height - 80, 20, 12

    # 先分页。题型标题不单独留在页底。
    rows, number, y = [], 0, 145
    for index, entry in enumerate(locations):
        followed = entry[0] == 1 and index + 1 < len(locations) and locations[index + 1][0] == 2
        if y + (pitch if followed else 0) > bottom:
            number, y = number + 1, 85
        rows.append((number, y))
        y += pitch
    pages = number + 1

    def load(filename, fallback):
        path = os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts", filename)
        try:
            return fitz.Font(fontfile=path)
        except Exception:
            return fitz.Font(fallback)

    hei, song, times = load("simhei.ttf", "china-s"), load("simsun.ttc", "china-ss"), load("times.ttf", "tiro")
    # 单独排好目录再插到正文前面，只对这几页的字体取子集，不改动正文里已有的字体。
    front = fitz.open()
    try:
        for number in range(pages):
            page = front.new_page(width=width, height=height)
            text = fitz.TextWriter(page.rect)
            if number == 0:
                title = "目　录"
                text.append(((width - hei.text_length(title, 16)) / 2, 100), title, font=hei, fontsize=16)
            for (level, heading, _, count, target, _), (at, y) in zip(locations, rows):
                if at != number:
                    continue
                font, start = (hei, left) if level == 1 else (song, left + 2 * size)
                label, folio = f"{heading}（共 {count} 题）", str(target + 1)
                fitted = min(size, size * (right - start - 70) / font.text_length(label, size))
                text.append((start, y), label, font=font, fontsize=fitted)
                folio_x = right - times.text_length(folio, size)
                text.append((folio_x, y), folio, font=times, fontsize=size)
                # 圆点都落在从右边界算起的同一组位置上，上下各行才能对齐。
                step = 4.5
                begin = right - step * int((right - start - font.text_length(label, fitted) - 5) / step)
                end = right - step * (int((right - folio_x + 4) / step) + 1)
                if end > begin:
                    page.draw_line((begin, y - 1), (end + .01, y - 1), width=1, dashes=f"[0 {step}] 0", lineCap=1)
            folio = _roman(number + 1)
            text.append(((width - times.text_length(folio, 10.5)) / 2, height - 42), folio, font=times, fontsize=10.5)
            text.write_text(page)
        front.subset_fonts()
        doc.insert_pdf(front, start_at=0)
    finally:
        front.close()

    toc = []
    for (level, _, name, _, target, top), (number, y) in zip(locations, rows):
        doc[number].insert_link({"kind": fitz.LINK_GOTO, "from": fitz.Rect(left, y - 14, right, y + 5),
                                 "page": target + pages, "to": fitz.Point(0, top)})
        toc.append([level, name, target + pages + 1, top])
    doc.set_toc(toc)
    doc.set_page_labels([{"startpage": 0, "style": "R"}, {"startpage": pages, "style": "D"}])


def _roman(number):
    result = ""
    for value, digits in ((10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")):
        result += digits * (number // value)
        number %= value
    return result


def _protect_pdf(source_pdf, target_pdf, watermark_bytes=None, sections=(), original=False):
    """加水印（可选）、按 PDF_PROTECTION_MODE 处理，并用 AES-256 限制编辑权限后保存。"""
    import secrets

    import fitz

    target_pdf = os.path.abspath(target_pdf)
    if os.path.exists(target_pdf):
        try:
            os.remove(target_pdf)
        except Exception as rm_err:
            raise RuntimeError(f"无法覆盖已存在的文件，请确保该 PDF 未在其他软件中打开！({str(rm_err)})")

    owner_pw = secrets.token_hex(20)
    # 允许打印、复制、高质量打印和辅助功能。禁止：修改、批注、组装、表单填写
    permissions = int(
        fitz.PDF_PERM_PRINT | fitz.PDF_PERM_COPY | fitz.PDF_PERM_ACCESSIBILITY | fitz.PDF_PERM_PRINT_HQ
    )
    save_options = dict(
        encryption=fitz.PDF_ENCRYPT_AES_256,
        owner_pw=owner_pw,
        permissions=permissions,
        garbage=4,
        deflate=True,
        clean=True,
    )

    pdf_doc = fitz.open(source_pdf)
    try:
        if watermark_bytes:
            for page in pdf_doc:
                rect = page.rect
                watermark_rect = fitz.Rect(
                    (rect.width - 360) / 2,
                    (rect.height - 360) / 2 + 20,
                    (rect.width + 360) / 2,
                    (rect.height + 360) / 2 + 20,
                )
                page.insert_image(watermark_rect, stream=watermark_bytes, overlay=True)

        locations = _section_locations(pdf_doc, sections, original)
        if PDF_PROTECTION_MODE == "flatten":
            img_pdf = fitz.open()
            try:
                for page in pdf_doc:
                    pix = page.get_pixmap(dpi=PDF_FLATTEN_DPI, alpha=False)
                    new_page = img_pdf.new_page(width=page.rect.width, height=page.rect.height)
                    new_page.insert_image(new_page.rect, stream=pix.tobytes("png"))
                _add_pdf_directory(img_pdf, locations)
                img_pdf.save(target_pdf, **save_options)
            finally:
                img_pdf.close()
        else:
            _add_pdf_directory(pdf_doc, locations)
            pdf_doc.save(target_pdf, **save_options)
    finally:
        pdf_doc.close()


def export_to_pdf(questions, file_path, progress_callback=None, include_answers=True,
                  layout="standard", engine="auto"):
    """导出 PDF。

    engine:
      - "auto"（默认）：优先 HTML + Edge/Chrome 无头打印；找不到浏览器或打印失败时退回 Office。
      - "browser"：只用浏览器路线，失败直接报错。
      - "office"：旧路线，DOCX 经 WPS/Word 转换。
    layout="original" 时沿用 Office 旧版式。
    """
    import shutil
    import tempfile

    questions = unique_questions(questions)
    total = len(questions)
    _ensure_target_writable(file_path)
    temp_dir = tempfile.mkdtemp(prefix="yunkao_pdf_")
    if os.name == "nt":
        try:
            import ctypes
            ctypes.windll.kernel32.SetFileAttributesW(temp_dir, 0x02)
        except Exception:
            pass

    use_browser = engine in ("auto", "browser") and layout != "original"
    browsers = find_pdf_browsers() if use_browser else []
    if engine == "browser" and not browsers:
        shutil.rmtree(temp_dir, ignore_errors=True)
        raise RuntimeError("PDF 转换失败: 未找到 Microsoft Edge 或 Google Chrome")

    try:
        if browsers:
            temp_html = os.path.join(temp_dir, "source.html")
            temp_pdf = os.path.join(temp_dir, "browser.pdf")
            printed, last_error = False, None
            try:
                export_to_html(questions, temp_html, progress_callback, include_answers=include_answers)
                if progress_callback:
                    progress_callback(total, total, "正在排版并生成 PDF...")
            except Exception as html_err:
                last_error = html_err
            else:
                # 一个浏览器打不出来（例如 Edge 正等待更新重启）就换下一个
                for browser in browsers:
                    try:
                        _browser_print_to_pdf(browser, temp_html, temp_pdf, temp_dir)
                        printed = True
                        break
                    except Exception as browser_err:
                        last_error = browser_err
                        print(f"Browser PDF failed with {os.path.basename(browser)}: {browser_err}", file=sys.stderr)
            if not printed:
                if engine == "browser":
                    raise last_error
                print(f"Browser PDF failed, falling back to Office: {last_error}", file=sys.stderr)
                if progress_callback:
                    progress_callback(total, total, "浏览器生成失败，改用 Office 引擎...")
            else:
                # 只有浏览器本身失败才退回 Office；加密保存失败（如目标文件被占用）直接报错
                if progress_callback:
                    progress_callback(total, total, "正在加密保护 PDF...")
                _protect_pdf(temp_pdf, file_path, sections=outline_sections(order_sections(group_questions_by_type(questions)), questions))
                return

        temp_docx = os.path.join(temp_dir, "source.docx")
        temp_pdf = os.path.join(temp_dir, "converted.pdf")
        export_to_docx(
            questions,
            temp_docx,
            progress_callback,
            watermark=False,
            include_answers=include_answers,
            layout=layout,
            pdf_index=True,
        )
        _convert_docx_with_office(temp_docx, temp_pdf, progress_callback, total)
        # 用 PyMuPDF 加防盗版水印 (绕过 WPS 渲染 VML 崩溃的 BUG)
        if progress_callback:
            progress_callback(total, total, "正在添加防盗版水印...")
        _protect_pdf(temp_pdf, file_path, _build_pdf_watermark_png(),
                     outline_sections(group_questions_by_type(questions), questions), original=layout == "original")
    except Exception as e:
        raise RuntimeError(f"PDF 转换失败: {str(e)}")
    finally:
        shutil.rmtree(temp_dir, ignore_errors=True)


# ---------------------------------------------------------------------------
# HTML 导出：浏览器原生渲染 Wiris/MathJax SVG（含内嵌字体），远程图片并发下载并内联，
# 单文件即可阅读、切换答案/练习模式，并可直接打印为 A4 PDF。
# ---------------------------------------------------------------------------

HTML_IMAGE_MARKER = re.compile(r'!\[[^\]]*\]<([^>]+)>')
HTML_SPACE_RUN = re.compile(r'[ \t\u00a0\u3000]{2,}')
HTML_SCORE = re.compile(r'[（(]\s*(\d+(?:\.\d+)?)\s*分\s*[）)]')
HTML_ANSWER_PREFIX = re.compile(r'^\s*(?:参考)?答案\s*[:：]\s*')
LONG_ANSWER_KEYWORDS = ("计算", "综合", "分析", "简答", "论述", "证明", "设计", "应用", "编程", "写作", "作文", "翻译", "材料", "合成", "案例")
BASE_FONT_PX = 16.0  # Wiris 公式按 16px 字号排版，转换为 em 后随正文缩放


def _remote_image_url(url):
    if url.startswith("//"):
        return "https:" + url
    if url.startswith("/"):
        return "https://www.cctrcloud.net" + url
    return url


def fetch_remote_images(urls, max_workers=8, timeout=10, retries=1):
    """并发下载远程图片并去重，返回 {url: data_uri 或 None}。"""
    import base64
    from concurrent.futures import ThreadPoolExecutor

    import requests

    headers = {"User-Agent": os.environ.get("YUNKAO_IMAGE_USER_AGENT", "YunKaoDesktop/2.0")}
    if os.environ.get("YUNKAO_IMAGE_COOKIE"):
        headers["Cookie"] = os.environ["YUNKAO_IMAGE_COOKIE"]
    if os.environ.get("YUNKAO_IMAGE_REFERER"):
        headers["Referer"] = os.environ["YUNKAO_IMAGE_REFERER"]
    session = requests.Session()

    def fetch(url):
        for _ in range(retries + 1):
            try:
                response = session.get(url, headers=headers, timeout=timeout)
                if response.status_code == 200 and len(response.content) <= MAX_REMOTE_IMAGE_BYTES:
                    mime = response.headers.get("Content-Type", "image/png").split(";")[0]
                    if not mime.startswith("image/"):
                        mime = "image/png"
                    return url, f"data:{mime};base64,{base64.b64encode(response.content).decode()}"
            except Exception:
                continue
        print(f"Failed to load image: {url}", file=sys.stderr)
        return url, None

    unique = list(dict.fromkeys(urls))
    if not unique:
        return {}
    with ThreadPoolExecutor(max_workers=max_workers) as pool:
        return dict(pool.map(fetch, unique))


def _collect_remote_urls(questions):
    urls = []
    for q in questions:
        fields = [q.get("title"), q.get("answer"), q.get("analysis")] + list(q.get("options") or [])
        for field in fields:
            for raw in HTML_IMAGE_MARKER.findall(field or ""):
                url = raw.split("|", 1)[0]
                if not url.startswith("data:"):
                    urls.append(_remote_image_url(url))
    return urls


def _parse_image_marker(raw):
    url, _, rest = raw.partition("|")
    attrs = dict(re.findall(r'(\w+):([-0-9.]+(?:px|pt|em|ex|%)?)', rest))
    return url, attrs


def _px(value):
    m = re.fullmatch(r'(-?[0-9.]+)px', value or "")
    return float(m.group(1)) if m else None


def _render_image_html(raw, image_cache):
    import html as html_lib

    url, attrs = _parse_image_marker(raw)
    if not url.startswith("data:"):
        remote = _remote_image_url(url)
        if remote in image_cache and not image_cache[remote]:
            return '<span class="img-missing">图片加载失败</span>'
        url = image_cache.get(remote) or remote
    src = html_lib.escape(url, quote=True)
    width, height, align = _px(attrs.get("w")), _px(attrs.get("h")), _px(attrs.get("align"))

    # 带 align 的是行内公式：换算成 em，跟随正文字号缩放并保持基线。
    if align is not None or url.startswith("data:image/svg"):
        style = []
        if width:
            style.append(f"width:{width / BASE_FONT_PX:.3f}em")
        if height:
            style.append(f"height:{height / BASE_FONT_PX:.3f}em")
        if align is not None:
            style.append(f"vertical-align:{align / BASE_FONT_PX:.3f}em")
        cls = "math tall" if (height or 0) > 120 else "math"
        return f'<img class="{cls}" src="{src}" alt="" style="{";".join(style)}">'

    is_block = (width or 0) > 150 or (height or 0) > 100
    style = f"--w:{width:.0f}px" if width else ""
    cls = "fig" if is_block else "inline-img"
    img = f'<img class="{cls}" src="{src}" alt="图" style="{style}">'
    return f'<span class="fig-wrap">{img}</span>' if is_block else img


CODE_HINT = re.compile(
    r'[{};]\s*$|==|!=|\+\+|->|:=|^\s*(?:def|class|for|while|if|elif|else|return|print|import|from|int|void|'
    r'char|float|double|long|public|private|static|#include|using|try|except|switch|case|break|continue)\b'
)
CODE_NEWLINE = "\x01"


def _is_aligned_line(line):
    """缩进行，或有两处以上多空格对齐（如表格、矩阵）。"""
    return bool(re.match(r'^(?: {2,}|\t)\S', line)) or len(re.findall(r'\S {2,}(?=\S)', line)) >= 2


def _is_code_line(line):
    return bool(line.strip()) and (_is_aligned_line(line) or bool(CODE_HINT.search(line)))


def _ascii_ratio(lines):
    chars = [c for line in lines for c in line if not c.isspace()]
    return sum(ord(c) < 128 for c in chars) / len(chars) if chars else 0


def _split_code_blocks(text):
    """把连续的代码/对齐行识别成块：至少两行、含缩进或对齐行、以 ASCII 字符为主。"""
    lines = text.split("\n")
    pieces, i = [], 0
    while i < len(lines):
        if _is_code_line(lines[i]):
            j = i
            while j < len(lines) and (_is_code_line(lines[j]) or (
                    not lines[j].strip() and j + 1 < len(lines) and _is_code_line(lines[j + 1]))):
                j += 1
            block = lines[i:j]
            if len([b for b in block if b.strip()]) >= 2 and any(_is_aligned_line(b) for b in block) \
                    and _ascii_ratio(block) >= 0.6:
                pieces.append(("code", block))
                i = j
                continue
        pieces.append(("text", lines[i]))
        i += 1
    return pieces


def _clean_text_html(text):
    import html as html_lib

    text = (text or "").replace("\u00a0", " ")
    out = []
    for kind, value in _split_code_blocks(text):
        if kind == "code":
            body = CODE_NEWLINE.join(html_lib.escape(line.rstrip()).replace("\t", "    ") for line in value)
            out.append(("code", f'<span class="code">{body}</span>'))
        else:
            escaped = html_lib.escape(HTML_SPACE_RUN.sub(" ", value))
            out.append(("text", HTML_SCORE.sub(r'<span class="score">\1 分</span>', escaped)))
    # 代码块是块级元素，紧挨着的换行会多出空行，去掉
    result = ""
    for index, (kind, value) in enumerate(out):
        if index:
            prev_kind = out[index - 1][0]
            result += "" if "code" in (kind, prev_kind) else "\n"
        result += value
    return result


def rich_text_to_html(text, image_cache, strip_answer_prefix=False):
    text = text or ""
    if strip_answer_prefix:
        text = HTML_ANSWER_PREFIX.sub("", text, count=1)
    parts, last = [], 0
    for match in HTML_IMAGE_MARKER.finditer(text):
        parts.append(_clean_text_html(text[last:match.start()]))
        parts.append(_render_image_html(match.group(1), image_cache))
        last = match.end()
    parts.append(_clean_text_html(text[last:]))
    joined = "".join(parts).strip()
    # 合并多余空行，保留题目自带的分行
    joined = re.sub(r'(?:\s*\n\s*){2,}', "\n", joined)
    return joined.replace("\n", "<br>").replace(CODE_NEWLINE, "\n")


def get_practice_box_lines(question):
    question_type = str(question.get("question_type", "") or "")
    if any(k in question_type for k in LONG_ANSWER_KEYWORDS):
        return 8
    return get_practice_line_count(question)


def _source_badge(question, content_type):
    source = question.get("answer_source") if content_type == "answer" else question.get("analysis_source")
    if source != "ai":
        return ""
    confidence = question.get("answer_confidence") if content_type == "answer" else None
    cited = " · 有资料引用" if content_type == "answer" and has_sources(question) else ""
    if isinstance(confidence, (int, float)):
        return f'<span class="badge ai">AI 生成 · 置信度 {confidence:.0%}{cited}</span>'
    return f'<span class="badge ai">AI 生成{cited}</span>'


# ---- 题型感知：排序、作答括号/填空横线回填、正确选项标记 ----

TYPE_ORDER = ("单选", "多选", "不定项", "判断", "填空", "名词解释", "简答", "计算", "分析", "综合", "论述", "设计", "应用")
HTML_BLANK = re.compile(r'[_＿]{2,}[ \t]*(\d{1,2})[ \t]*[_＿]{2,}|[_＿]{3,}')
HTML_SLOT = re.compile(r'[（(][ \t\u00a0\u3000]*[）)]')
_TOKEN = "\x00{}\x00"


def question_kind(question):
    return answer_kind(question)


def order_sections(sections):
    """按常见试卷顺序排列题型；未知题型保持原相对顺序，排在已知题型之后。"""
    def rank(item):
        index, (type_name, _) = item
        for position, keyword in enumerate(TYPE_ORDER):
            if keyword in type_name:
                return (position, index)
        return (len(TYPE_ORDER), index)
    return [section for _, section in sorted(enumerate(sections), key=rank)]


def _plain_answer(text):
    return re.sub(r'\s+', ' ', strip_image_markers(text or "")).strip()


def _choice_letters(question):
    answer = _plain_answer(HTML_ANSWER_PREFIX.sub("", question.get("answer") or ""))
    if not answer:
        return []
    kind = question_kind(question)
    if kind == "judge":
        truth = normalize_answer(question, answer)
        if truth in ("对", "错"):
            return [letter for index, option in enumerate(question.get("options") or [])
                    if normalize_answer(question, letter := _option_letter(option, index)) == truth]
    if kind == "choice":
        letters = normalize_answer(question, answer)
        if valid_ai_answer(question, letters):
            return list(letters)
    return []


def _option_letter(option, index):
    match = re.match(r'\s*([A-Ha-h])[.．、]', strip_image_markers(option or ""))
    return match.group(1).upper() if match else chr(65 + index)


def _split_fill_answer(answer, blanks):
    answer = (answer or "").replace("\u00a0", " ").strip()
    parts = [p.strip() for p in re.split(r'[；;]|\s{2,}|\n', answer) if p.strip()]
    if blanks == 1:
        return [re.sub(r'\s+', ' ', answer)] if answer else []
    return parts if len(parts) == blanks else []


def render_stem(question, image_cache):
    """返回 (题干 HTML, 是否已在题干内回填答案)。

    选择/判断题：回填到最后一个空括号（没有括号则补一个）。
    填空题：横线数量与答案段数一致时逐个回填。练习版靠 CSS 隐藏回填内容，横线/括号保留。
    """
    import html as html_lib

    title = question.get("title") or ""
    kind = question_kind(question)
    answer = HTML_ANSWER_PREFIX.sub("", question.get("answer") or "")
    fills = {}

    if kind in ("choice", "judge"):
        letters = _choice_letters(question)
        shown = "".join(letters)
        if kind == "judge":
            plain = normalize_answer(question, answer)
            shown = "√" if plain == "对" else "×" if plain == "错" else ""
        slots = list(HTML_SLOT.finditer(title))
        token = _TOKEN.format("S0")
        if slots:
            last = slots[-1]
            title = title[:last.start()] + token + title[last.end():]
        else:
            title = title.rstrip() + token
        fills["S0"] = f'<span class="slot">（<span class="fill">{html_lib.escape(shown)}</span>）</span>'
        filled = bool(shown)
    elif kind == "fill":
        blanks = list(HTML_BLANK.finditer(title))
        parts = _split_fill_answer(strip_image_markers(answer).replace("[图片]", ""), len(blanks)) if blanks else []
        pieces, last = [], 0
        for index, match in enumerate(blanks):
            pieces.append(title[last:match.start()])
            key = f"B{index}"
            pieces.append(_TOKEN.format(key))
            width = max(3.0, len(match.group(0)) * 0.5)
            content = html_lib.escape(parts[index]) if parts else ""
            number = f'<sup class="bno">{match.group(1)}</sup>' if match.group(1) else ""
            fills[key] = f'{number}<span class="blank" style="min-width:{width:.1f}em"><span class="fill">{content}</span></span>'
            last = match.end()
        pieces.append(title[last:])
        title = "".join(pieces)
        filled = bool(parts)
    else:
        filled = False

    stem_html = rich_text_to_html(title, image_cache)
    for key, value in fills.items():
        stem_html = stem_html.replace(_TOKEN.format(key), value)
    return stem_html, filled


def option_columns(options):
    if not options or any('![' in (o or '') for o in options):
        return 1
    count = len(options)
    longest = max(len(_plain_option_text(o)) for o in options)
    if longest <= 8:
        return count if count <= 4 else (4 if count % 4 == 0 else 3)
    if longest <= 18:
        return 2
    return 1


def _is_short_answer(text):
    plain = _plain_answer(text)
    return bool(plain) and "![" not in (text or "") and "\n" not in (text or "").strip() and len(plain) <= 40


def build_export_html(questions, include_answers=True, image_cache=None, title=None):
    questions = [prepare_diagram(q) for q in align_ai_answers(questions)]
    import datetime
    import html as html_lib

    image_cache = image_cache or {}
    sections = outline_sections(order_sections(group_questions_by_type(questions)), questions)
    courses = {str(q.get("course") or "").strip() for q in questions} - {""}
    doc_title = title or (courses.pop() if len(courses) == 1 else "融智云考题库")
    answered = sum(1 for q in questions if (q.get("answer") or "").strip())

    def solution_blocks(q, compact_answer):
        blocks = []
        answer = q.get("answer") or ""
        badge = _source_badge(q, "answer")
        if answer.strip():
            short = _is_short_answer(HTML_ANSWER_PREFIX.sub("", answer))
            content = rich_text_to_html(answer, image_cache, True)
            cls = "ans short" if short else "ans"
            plain_answer = HTML_ANSWER_PREFIX.sub("", answer)
            if not short and "![img]" not in plain_answer and \
                    sum(1 + len(line) // 40 for line in plain_answer.strip().splitlines()) <= 4:
                cls += " compact"  # 只有几行：标签和内容整块换页，避免标签单独留在上一页
            if content.startswith('<img class="math tall"'):
                cls += " starts-tall"  # 整块公式图无法跨页拆分，标签随它走
            if compact_answer and short and badge:
                blocks.append(f'<div class="ai-note">答案{badge}</div>')
            elif not (compact_answer and short):
                blocks.append(
                    f'<div class="{cls}"><div class="tag">答案{badge}</div>'
                    f'<div class="ct">{content}</div></div>'
                )
        else:
            blocks.append('<div class="ans short none"><div class="tag">答案</div><div class="ct">暂无答案</div></div>')
        if q.get("diagram_svg"):
            blocks.append(image_html(q["diagram_svg"]))
        if (q.get("analysis") or "").strip():
            analysis = normalize_ai_content(q["analysis"], q.get("analysis_source"))
            blocks.append(
                f'<div class="ana"><div class="tag">解析{_source_badge(q, "analysis")}</div>'
                f'<div class="ct">{rich_text_to_html(analysis, image_cache)}</div></div>'
            )
        lines = evidence_lines(q)
        if lines:
            blocks.append('<div class="evidence">' + "<br>".join(html_lib.escape(line) for line in lines) + "</div>")
        return blocks

    toc, body, key = [], [], []
    for s_index, (type_name, items, chapters) in enumerate(sections):
        num = cn_number(s_index + 1)
        sid = f"s{s_index + 1}"
        type_html = html_lib.escape(type_name)
        # 题号在题型内连续。chapter_heads 记录每章第一题的题号。
        chapter_heads, chip_groups, start = {}, [], 1
        for c_index, (chapter, group) in enumerate(chapters, 1):
            chips = "".join(f'<a href="#{sid}-{i}">{i}</a>' for i in range(start, start + len(group)))
            if chapter:
                cid, chapter_html = f"{sid}-c{c_index}", html_lib.escape(chapter)
                chapter_heads[start] = (f'<h3 class="chapter" id="{cid}">（{cn_number(c_index)}）{chapter_html}'
                                        f'<small>（共 {len(group)} 题）</small></h3>')
                chip_groups.append(f'<a class="toc-chapter" href="#{cid}">{chapter_html}<i>{len(group)}</i></a>')
            chip_groups.append(f'<div class="chips">{chips}</div>')
            start += len(group)
        toc.append(
            f'<div class="toc-sec" data-sec="{sid}"><a class="toc-head" href="#{sid}">'
            f'<b>{num}</b>{type_html}<i>{len(items)}</i></a>{"".join(chip_groups)}</div>'
        )
        body.append(
            f'<section class="sec" id="{sid}"><h2><span class="sec-no">{num}</span>'
            f'<span class="sec-name">{type_html}</span><small>（共 {len(items)} 题）</small></h2>'
        )
        key_items = []
        for i, q in enumerate(items, 1):
            qid = f"{sid}-{i}"
            kind = question_kind(q)
            stem_html, filled = render_stem(q, image_cache)

            opts = q.get("options") or []
            opts_html = ""
            if opts:
                correct = set(_choice_letters(q))
                cols = option_columns(opts)
                lis = []
                for index, option in enumerate(opts):
                    is_correct = _option_letter(option, index) in correct
                    symbol = re.sub(r'^[A-Ha-h][.．、]\s*', "", _plain_answer(option)).strip() in ("√", "×", "✓", "✗")
                    cls = (' class="correct symbol"' if symbol else ' class="correct"') if is_correct else ""
                    lis.append(f"<li{cls}>{rich_text_to_html(option, image_cache)}</li>")
                opts_html = f'<ol class="opts cols-{cols}">' + "".join(lis) + "</ol>"

            sol = solution_blocks(q, compact_answer=filled)
            sol_html = f'<div class="sol">{"".join(sol)}</div>' if sol else ""
            # 题干和几行短答案整题换页，避免题干单独留在页底
            keep = " keep" if kind == "open" and ("ans compact" in sol_html or "ans short" in sol_html) and "<img" not in stem_html + sol_html \
                and len(_plain_answer(q.get("title") or "")) <= 160 else ""
            has_answer = bool((q.get("answer") or "").strip() or (q.get("analysis") or "").strip())
            reveal = '<button class="reveal" type="button">查看答案</button>' if has_answer else ""

            practice = ""
            if kind == "open" or (kind == "fill" and not HTML_BLANK.search(q.get("title") or "")):
                lines = get_practice_box_lines(q)
                practice = f'<div class="work" style="--lines:{lines}" aria-hidden="true"><span>作答区</span></div>'

            body.append(chapter_heads.get(i, ""))
            body.append(
                f'<article class="q kind-{kind}{keep}" id="{qid}"><div class="stem"><span class="qno">{i}</span>'
                f'<div class="stem-text">{stem_html}</div></div>'
                f"{opts_html}{practice}{reveal}{sol_html}</article>"
            )
            if has_answer:
                key_sol = solution_blocks(q, compact_answer=False)
                key_len = len(_plain_answer(HTML_ANSWER_PREFIX.sub("", q.get("answer") or "")))
                short = (len(key_sol) == 1 and "short" in key_sol[0][:30]
                         and key_len <= (20 if kind in ("choice", "judge", "fill") else 12))
                key_cls = (" short wide" if key_len > 10 else " short") if short else ""
                key_items.append(
                    f'<div class="key-item{key_cls}"><a class="key-no" href="#{qid}">{i}.</a>'
                    f'<div class="key-body">{"".join(key_sol)}</div></div>'
                )
        body.append("</section>")
        if key_items:
            key.append(f'<h3>{num}、{type_html}</h3><div class="key-list">' + "".join(key_items) + "</div>")

    mode = "mode-answer" if include_answers else "mode-practice"
    notice = html_lib.escape(ANTI_RESALE_TEXT.replace("\n", " "))
    generated = datetime.datetime.now().strftime("%Y-%m-%d %H:%M")
    return HTML_TEMPLATE.format(
        title=html_lib.escape(doc_title),
        mode=mode,
        total=len(questions),
        answered=answered,
        sections=len(sections),
        generated=generated,
        notice=notice,
        toc="".join(toc),
        body="".join(body),
        key="".join(key),
    )


def export_to_html(questions, file_path, progress_callback=None, include_answers=True, title=None):
    total = len(questions)
    remote = _collect_remote_urls(questions)
    if progress_callback:
        progress_callback(0, total, f"正在并发下载 {len(set(remote))} 张图片...")
    image_cache = fetch_remote_images(remote)
    if progress_callback:
        progress_callback(total, total, "正在生成 HTML...")
    content = build_export_html(questions, include_answers, image_cache, title)
    with open(file_path, "w", encoding="utf-8") as f:
        f.write(content)
    return {"images": len(image_cache), "failed": sum(1 for v in image_cache.values() if not v)}


HTML_TEMPLATE = """<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{title}</title>
<style>
:root {{
  --ink:#1b2130; --ink-2:#3a4254; --muted:#6b7385; --line:#e4e8ef; --paper:#fff; --bg:#eef1f5;
  --accent:#2f5bd3; --accent-soft:#e8eefc;
  --ans:#1f7a4d; --ans-bg:#f2f8f4; --ana:#b5561b; --ana-bg:#fdf6ef;
  --serif:"Times New Roman","SimSun","宋体","Songti SC","Noto Serif CJK SC",serif;
  --sans:"Microsoft YaHei UI","Microsoft YaHei","PingFang SC","Noto Sans CJK SC",system-ui,sans-serif;
  --fs:16px;
}}
* {{ box-sizing:border-box; }}
html {{ scroll-behavior:smooth; scroll-padding-top:76px; }}
body {{ margin:0; background:var(--bg); color:var(--ink); font:var(--fs)/1.9 var(--serif); -webkit-font-smoothing:antialiased; }}
button {{ font:inherit; color:inherit; }}

/* 顶栏 */
.bar {{ position:sticky; top:0; z-index:20; display:flex; align-items:center; gap:14px; padding:10px 24px;
  background:rgba(255,255,255,.9); backdrop-filter:saturate(1.4) blur(10px); border-bottom:1px solid var(--line);
  font:13px/1.4 var(--sans); }}
.bar .name {{ font-weight:600; font-size:14px; margin-right:auto; display:flex; align-items:center; gap:10px; }}
.bar .name em {{ font-style:normal; font-weight:400; color:var(--muted); }}
.seg {{ display:inline-flex; padding:3px; background:#f0f2f6; border-radius:9px; }}
.seg button {{ border:0; background:none; padding:5px 14px; border-radius:7px; color:var(--muted); cursor:pointer; }}
.seg button[aria-pressed=true] {{ background:#fff; color:var(--ink); font-weight:600; box-shadow:0 1px 2px rgba(20,30,60,.12); }}
.bar label {{ display:flex; align-items:center; gap:6px; color:var(--ink-2); cursor:pointer; user-select:none; }}
.fs {{ display:inline-flex; border:1px solid var(--line); border-radius:8px; overflow:hidden; }}
.fs button {{ border:0; background:#fff; padding:5px 10px; cursor:pointer; }}
.fs button + button {{ border-left:1px solid var(--line); }}
.btn {{ border:0; background:var(--ink); color:#fff; border-radius:8px; padding:7px 14px; cursor:pointer; font-weight:600; }}
.btn:hover {{ background:var(--accent); }}
.progress {{ position:absolute; left:0; bottom:-1px; height:2px; background:var(--accent); width:0; transition:width .1s; }}

/* 布局 */
.layout {{ display:grid; grid-template-columns:220px minmax(0,840px); gap:32px; justify-content:center; padding:28px 24px 96px; }}
nav.toc {{ position:sticky; top:84px; align-self:start; max-height:calc(100vh - 110px); overflow:auto; font:13px/1.4 var(--sans); padding-right:4px; }}
nav.toc > p {{ margin:0 0 10px 10px; color:var(--muted); font-size:12px; letter-spacing:.12em; }}
.toc-sec {{ margin-bottom:10px; }}
.toc-head {{ display:flex; gap:8px; align-items:baseline; padding:7px 10px; border-radius:7px; color:var(--ink); text-decoration:none; }}
.toc-head:hover {{ background:#e4e9f3; }}
.toc-sec.on .toc-head {{ background:var(--accent-soft); color:var(--accent); font-weight:600; }}
.toc-head b {{ color:var(--accent); }}
.toc-head i {{ margin-left:auto; font-style:normal; color:var(--muted); font-weight:400; }}
.chips {{ display:grid; grid-template-columns:repeat(6,1fr); gap:4px; padding:6px 10px 0; }}
.chips a {{ display:grid; place-items:center; height:24px; border-radius:5px; background:#fff; border:1px solid var(--line);
  color:var(--ink-2); text-decoration:none; font-size:12px; }}
.chips a:hover {{ border-color:var(--accent); color:var(--accent); }}
.chips a.seen {{ background:var(--ans-bg); border-color:#bfe0cc; color:var(--ans); }}
.paper {{ background:var(--paper); border-radius:12px; box-shadow:0 1px 2px rgba(20,30,60,.05),0 12px 40px rgba(20,30,60,.06); padding:52px 64px 64px; }}

/* 封面 */
header.cover {{ text-align:center; padding-bottom:12px; border-bottom:1px solid var(--line); }}
header.cover .kicker {{ font:600 12px var(--sans); letter-spacing:.3em; color:var(--accent); }}
header.cover h1 {{ margin:6px 0 0; font:700 30px/1.3 var(--sans); letter-spacing:.08em; }}
header.cover .meta {{ margin-top:12px; display:flex; justify-content:center; flex-wrap:wrap; gap:6px 20px; font:13px var(--sans); color:var(--muted); }}
header.cover .meta b {{ color:var(--ink); font-weight:600; }}
.student {{ display:none; justify-content:center; gap:28px; margin-top:16px; font:14px var(--sans); color:var(--ink-2); }}
.student span::after {{ content:""; display:inline-block; width:96px; border-bottom:1px solid var(--ink-2); margin-left:6px; transform:translateY(-3px); }}
.notice {{ margin:0; font:12px/1.6 var(--sans); color:#b42318; }}

/* 题型 */
.sec h2 {{ display:flex; align-items:center; gap:10px; margin:40px 0 4px; padding-bottom:8px; border-bottom:1px solid var(--line);
  font:600 18px/1.4 var(--sans); break-after:avoid; }}
.sec h2 .sec-no {{ display:inline-grid; place-items:center; width:30px; height:30px; border-radius:8px; background:var(--ink); color:#fff; font-size:15px; }}
.sec h2 small {{ font-size:13px; font-weight:400; color:var(--muted); }}

/* 题目 */
.q {{ position:relative; padding:22px 0 24px; border-bottom:1px dashed var(--line); }}
.q:last-child {{ border-bottom:0; }}
.stem {{ display:flex; gap:12px; }}
.qno {{ flex:none; width:28px; height:28px; margin-top:3px; display:inline-grid; place-items:center; border-radius:50%;
  background:var(--accent-soft); color:var(--accent); font:700 13px var(--sans); }}
.stem-text {{ flex:1; min-width:0; }}
img.math {{ display:inline-block; max-width:100%; }}
img.inline-img {{ vertical-align:middle; max-width:100%; }}
.fig-wrap {{ display:inline-block; margin:8px 12px 8px 0; vertical-align:top; }}
img.fig {{ display:block; width:var(--w,auto); max-width:100%; height:auto; mix-blend-mode:multiply; cursor:zoom-in; border-radius:2px; }}
.opts {{ list-style:none; margin:10px 0 0 40px; padding:0; display:grid; gap:6px 28px; }}
.opts.cols-2 {{ grid-template-columns:repeat(2,1fr); }} .opts.cols-3 {{ grid-template-columns:repeat(3,1fr); }} .opts.cols-4 {{ grid-template-columns:repeat(4,1fr); }}
.sol {{ margin:16px 0 0 40px; }}
.answer-diagram {{ display:block; width:100%; max-height:165mm; object-fit:contain; background:white;
  margin:8pt auto; break-inside:avoid; }}
.sol > div + div {{ margin-top:10px; }}
.ans,.ana {{ border-left:3px solid; border-radius:0 8px 8px 0; padding:10px 16px 12px; }}
.ans {{ border-color:var(--ans); background:var(--ans-bg); }} .ana {{ border-color:var(--ana); background:var(--ana-bg); }}
.tag {{ font:700 12px/1 var(--sans); letter-spacing:.14em; margin:2px 0 8px; display:flex; gap:8px; align-items:center; }}
.ans .tag {{ color:var(--ans); }} .ana .tag {{ color:var(--ana); }}
.badge {{ letter-spacing:0; font-weight:500; padding:2px 7px; border-radius:4px; }}
.badge.ai {{ background:#ede9fe; color:#5b3fc4; }}
.evidence {{ font-size:.85em; line-height:1.6; opacity:.8; padding:2px 0 0 19px; overflow-wrap:anywhere; }}
.score {{ display:inline-block; margin:0 6px; padding:0 7px; border-radius:10px; border:1px solid #d6dbe4; color:var(--muted);
  font:11.5px/1.7 var(--sans); vertical-align:2px; white-space:nowrap; }}
.work {{ --gap:32px; --head:28px; display:none; margin:14px 0 0 40px; height:calc(var(--lines) * var(--gap) + var(--head)); border:1px solid var(--line); border-radius:8px; position:relative; }}
.work span {{ position:absolute; top:6px; left:12px; font:12px var(--sans); color:var(--muted); }}
.reveal {{ display:none; margin:12px 0 0 40px; border:1px solid var(--line); background:#fff; border-radius:7px; padding:4px 12px;
  font:12.5px var(--sans); color:var(--ink-2); cursor:pointer; }}
.reveal:hover {{ border-color:var(--ans); color:var(--ans); }}

/* 题型细节 */
.slot {{ white-space:nowrap; }}
.slot .fill {{ display:inline-block; min-width:2.2em; text-align:center; font:700 .95em var(--sans); color:var(--ans); }}
.blank {{ display:inline-block; border-bottom:1px solid currentColor; text-align:center; line-height:1.3; padding:0 .3em; }}
.blank .fill {{ color:var(--ans); font-weight:600; }}
body.mode-practice .q:not(.open) .fill {{ visibility:hidden; }}
.opts li {{ position:relative; border-radius:6px; padding:0 6px; margin-left:-6px; }}
body.mode-answer .opts li.correct, body.mode-practice .q.open .opts li.correct {{ background:var(--ans-bg); color:var(--ans); font-weight:600; }}
body.mode-answer .opts li.correct::after, body.mode-practice .q.open .opts li.correct::after {{ content:" ✓"; font-family:var(--sans); }}
body.mode-answer .opts li.correct.symbol::after, body.mode-practice .q.open .opts li.correct.symbol::after {{ content:none; }}
.ans.short {{ display:flex; align-items:baseline; gap:12px; padding:6px 14px; }}
.ans.short .tag {{ margin:0; flex:none; white-space:nowrap; }}
.ans.none {{ border-color:#c5cad3; background:#f5f6f8; color:var(--muted); }}
.ans.none .tag {{ color:var(--muted); }}
.img-missing {{ display:inline-block; padding:2px 8px; margin:0 2px; border:1px dashed #c5cad3; border-radius:4px; font:12px var(--sans); color:var(--muted); }}

.code {{ display:block; white-space:pre-wrap; font:.9em/1.65 Consolas,"Courier New","SimSun",monospace; background:#f5f7fa;
  border:1px solid var(--line); border-radius:6px; padding:8px 12px; margin:6px 0; tab-size:4; overflow-wrap:anywhere; }}
.ai-note {{ margin:4px 0 0; font:600 11px var(--sans); color:var(--muted); }}
.ai-note .badge {{ margin-left:4px; }}
.bno {{ font:600 .7em var(--sans); color:var(--muted); margin-right:1px; }}

/* 参考答案附录 */
.sec h3.chapter {{ margin:26px 0 2px; font:600 15.5px/1.5 var(--sans); }}
.sec h3.chapter small {{ font-size:12.5px; font-weight:400; color:var(--muted); }}
.toc-chapter {{ display:flex; gap:8px; padding:5px 10px 3px; color:var(--ink); text-decoration:none; font-size:12.5px; }}
.toc-chapter i {{ margin-left:auto; font-style:normal; color:var(--muted); }}
.key {{ display:none; margin-top:48px; padding-top:24px; border-top:2px solid var(--ink); }}
.key h2 {{ font:700 22px var(--sans); text-align:center; letter-spacing:.08em; margin:0 0 6px; }}
.key h3 {{ font:600 15px var(--sans); margin:26px 0 6px; padding-bottom:6px; border-bottom:1px solid var(--line); }}
.key-item {{ position:relative; padding:12px 0 12px 38px; border-bottom:1px dashed var(--line); }}
.key-no {{ position:absolute; left:0; top:12px; width:28px; font:700 14px/1.9 var(--sans); color:var(--accent); text-decoration:none; }}
.key-body {{ min-width:0; }}
.key-body > div + div {{ margin-top:8px; }}

/* 模式 */
body.mode-practice .sol {{ display:none; }}
body.mode-practice .q.open .sol {{ display:block; }}
body.mode-practice .work, body.mode-practice .reveal, body.mode-practice .key {{ display:block; }}
body.mode-practice .student {{ display:flex; }}
body.hide-ana .ana {{ display:none; }}

/* 灯箱 */
.lightbox {{ position:fixed; inset:0; z-index:50; display:none; place-items:center; background:rgba(15,20,30,.72); cursor:zoom-out; padding:40px; }}
.lightbox.on {{ display:grid; }}
.lightbox img {{ max-width:min(92vw,1100px); max-height:88vh; width:auto; background:#fff; border-radius:8px; padding:16px; image-rendering:auto; }}
.top {{ position:fixed; right:24px; bottom:24px; z-index:10; width:40px; height:40px; border-radius:50%; border:1px solid var(--line); background:#fff;
  box-shadow:0 4px 14px rgba(20,30,60,.12); cursor:pointer; font:16px var(--sans); opacity:0; pointer-events:none; transition:opacity .2s; }}
.top.on {{ opacity:1; pointer-events:auto; }}
.wm {{ display:none; }}
@media (max-width:960px) {{ .layout {{ grid-template-columns:1fr; padding:16px 10px 80px; }} nav.toc {{ display:none; }} .paper {{ padding:28px 18px; }}
  .bar {{ flex-wrap:wrap; padding:8px 12px; }} .bar .name em, .fs {{ display:none; }} .sol,.work,.reveal,.opts {{ margin-left:0; }}
  .student {{ flex-wrap:wrap; gap:10px 18px; }} .student span::after {{ width:64px; }} }}

/* ===================== 打印 ===================== */
@page {{ size:A4; margin:18mm 16mm 16mm;
  @bottom-center {{ content:counter(page) " / " counter(pages); font:8.5pt "Microsoft YaHei"; color:#8a93a3; }} }}
@media print {{
  :root {{ --fs:10.5pt; }}
  html, body {{ background:none; }}
  body {{ line-height:1.75; color:#000; orphans:2; widows:2; }}
  .bar, nav.toc, .reveal, .top, .lightbox {{ display:none !important; }}
  .layout {{ display:block; padding:0; }}
  .paper {{ box-shadow:none; padding:0; border-radius:0; background:none; }}

  header.cover {{ padding-bottom:4pt; border-bottom:.5pt solid #999; }}
  header.cover .kicker {{ font-size:8pt; color:#555; }}
  header.cover h1 {{ font-size:19pt; margin-top:2pt; }}
  header.cover .meta {{ font-size:8.5pt; margin-top:6pt; color:#444; }}
  .student {{ font-size:10pt; margin-top:10pt; color:#000; }}
  .student span::after {{ border-color:#000; width:28mm; }}
  .notice {{ font-size:7.5pt; margin:0; color:#c00; }}

  .sec h2 {{ margin:16pt 0 2pt; padding:0 0 3pt; font-size:12pt; border-bottom:.75pt solid #000; }}
  .sec h2 {{ display:block; }}
  .sec h2 .sec-no {{ display:inline; width:auto; height:auto; background:none; color:#000; font-size:12pt; }}
  .sec h2 .sec-no::after {{ content:"、"; }}
  .sec h2 small {{ font-size:9.5pt; color:#000; }}
  .sec h3.chapter {{ margin:10pt 0 1pt; font-size:11pt; }}
  .sec h3.chapter small {{ font-size:9.5pt; color:#000; }}

  .q {{ padding:8pt 0 10pt; border-bottom:.5pt dashed #bbb; }}
  .qno {{ display:inline-block; width:auto; min-width:14pt; height:auto; margin:0; background:none; color:#000; font:700 10.5pt/1.75 var(--sans); border-radius:0; }}
  .qno::after {{ content:"."; }}
  .stem {{ gap:4pt; }}
  .opts, .sol, .work {{ margin-left:16pt; }}
  .opts {{ margin-top:3pt; gap:1pt 18pt; }}

  .fig-wrap {{ margin:4pt 8pt 4pt 0; }}
  img.fig {{ width:auto; max-width:min(var(--w,100%),100%); max-height:58mm; mix-blend-mode:normal; }}

  .sol {{ margin-top:6pt; }}
  .sol > div + div {{ margin-top:5pt; }}
  .ans, .ana {{ background:none; border-left-width:1.5pt; border-radius:0; padding:1pt 0 1pt 9pt; }}
  .tag {{ font-size:8.5pt; margin:2pt 0 3pt; }}
  .badge.ai {{ background:none; border:.5pt solid #5b3fc4; padding:0 4pt; font-size:7.5pt; }}
  .score {{ font-size:8pt; border-color:#999; color:#444; padding:0 4pt; }}
  .ans, .ana, .tag, .sec h2 {{ -webkit-print-color-adjust:exact; print-color-adjust:exact; }}

  .work {{ --gap:7.5mm; --head:5mm; height:calc(min(var(--lines), 5) * var(--gap) + var(--head)); margin-top:5pt; border:.5pt solid #999; border-radius:2pt;
    -webkit-print-color-adjust:exact; print-color-adjust:exact; }}
  .work span {{ top:1mm; left:2.5mm; font-size:7.5pt; color:#777; }}

  .stem, .fig-wrap, .opts, .work, .tag, .key-no {{ break-inside:avoid; }}
  .sec h2, .sec h3.chapter, .key h3, .starts-tall .tag {{ break-after:avoid; }}
  .ans.compact {{ break-inside:avoid; }}
  .q.keep {{ break-inside:avoid; }}
  body.mode-answer .q:has(.answer-diagram), .key-item:has(.answer-diagram) {{ break-inside:avoid; }}
  body.mode-practice .q {{ break-inside:avoid; }}
  /* 练习版打印：屏幕上点过“查看答案”也一律不印答案 */
  body.mode-practice .q.open .sol {{ display:none; }}
  body.mode-practice .q.open .fill {{ visibility:hidden; }}
  body.mode-practice .q.open .opts li.correct {{ background:none; color:inherit; font-weight:inherit; text-decoration:none; }}
  body.mode-practice .q.open .opts li.correct::after {{ content:none; }}

  .key {{ margin-top:0; padding-top:0; border-top:0; break-before:page; font-size:9.5pt; line-height:1.65; }}
  .key h2 {{ font-size:15pt; padding-bottom:6pt; border-bottom:1.5pt solid #000; }}
  .key h3 {{ font-size:11pt; margin:10pt 0 2pt; border-bottom:.75pt solid #000; }}
  .key-item {{ padding:4pt 0 5pt 18pt; border-bottom:.5pt dashed #ccc; }}
  .key-no {{ top:4pt; width:16pt; font-size:9.5pt; line-height:1.65; color:#000; }}
  .key .ans, .key .ana, .key .ans.short {{ border-left:0; padding:0; }}
  .key .tag {{ display:inline-flex; margin:0 4pt 0 0; font-size:8pt; }}
  .key .ct {{ display:inline; }}
  .key-item:not(.short) .ans:not(.short) .tag {{ display:flex; margin-bottom:1pt; }}
  .key-item:not(.short) .ans:not(.short) .ct {{ display:block; }}
  .key-list {{ display:block; }}
  .key-item.short {{ display:inline-block; width:24%; border-bottom:0; vertical-align:top; padding:2pt 0 2pt 18pt; }}
  .key-item.short.wide {{ width:49%; }}
  .key-item.short .ans {{ display:inline; }}
  .key-item.short .tag {{ display:none; }}
  .key-item.short .key-no {{ position:static; display:inline-block; width:auto; margin-right:4pt; }}
  .key-item.short {{ padding-left:0; }}
  .key-item.short .key-body, .key-item.short .ans, .key-item.short .ct {{ display:inline; padding:0; border:0; }}
  .kind-choice, .kind-judge, .kind-fill {{ break-inside:avoid; }}
  .ans.short {{ padding:0 0 0 9pt; gap:6pt; }}
  .slot .fill {{ color:#000; }}
  .blank .fill {{ color:#000; }}
  body.mode-answer .opts li.correct {{ background:none; color:#000; font-weight:700; text-decoration:underline; text-underline-offset:2pt; }}
  .opts li {{ margin-left:0; padding:0; }}
  .code {{ background:none; border:0; border-left:.75pt solid #999; border-radius:0; padding:1pt 0 1pt 8pt; margin:3pt 0; break-inside:avoid; }}
  .key img.fig {{ max-height:32mm; }}
  .key .fig-wrap {{ margin:2pt 6pt 2pt 0; }}

  /* 水印盖在内容上层（半透明），图片和公式的白底遮不住；fixed 元素在每一页都会重复打印 */
  .wm {{ display:block; position:fixed; inset:0; z-index:50; pointer-events:none; }}
  .wm div {{ position:absolute; top:50%; left:50%; transform:translate(-50%,-50%) rotate(-35deg); white-space:nowrap; text-align:center;
    font:700 34pt/1.5 var(--sans); color:rgba(120,128,145,.16); }}
  .wm small {{ display:block; font-size:15pt; font-weight:500; }}
}}
</style>
<style id="page-style"></style>
</head>
<body class="{mode}">
<div class="wm" aria-hidden="true"><div>免费题库，请勿购买<small>官方免费获取：GitHub zhouwu97 / SYLUlive</small></div></div>
<div class="bar">
  <span class="name">{title}<em>共 {total} 题</em></span>
  <div class="seg" role="group" aria-label="模式">
    <button data-mode="mode-answer">答案版</button><button data-mode="mode-practice">练习版</button>
  </div>
  <label><input type="checkbox" id="ana" checked> 解析</label>
  <div class="fs" aria-label="字号"><button data-fs="-1" title="缩小字号">A−</button><button data-fs="1" title="放大字号">A+</button></div>
  <button class="btn" onclick="window.print()">打印 / 存 PDF</button>
  <div class="progress"></div>
</div>
<div class="layout">
  <nav class="toc"><p>目录</p>{toc}</nav>
  <main class="paper">
    <header class="cover">
      <p class="notice">{notice}</p>
    </header>
    {body}
    <section class="key"><h2>参考答案与解析</h2>{key}</section>
  </main>
</div>
<div class="lightbox" id="lightbox"><img alt=""></div>
<button class="top" id="top" title="回到顶部">↑</button>
<script>
(() => {{
  const b = document.body, store = window.localStorage;
  const btns = document.querySelectorAll('.seg button');
  const title = document.title.replace(/"/g, '');
  const pageStyle = document.getElementById('page-style');
  function setMode(m) {{
    b.classList.remove('mode-answer', 'mode-practice'); b.classList.add(m);
    btns.forEach(x => x.setAttribute('aria-pressed', x.dataset.mode === m));
    const label = m === 'mode-practice' ? '练习版' : '答案版';
    pageStyle.textContent = '@page {{ @top-left {{ content:"' + title + '"; font:8.5pt "Microsoft YaHei"; color:#8a93a3; }}' +
      ' @top-right {{ content:"' + label + '"; font:8.5pt "Microsoft YaHei"; color:#8a93a3; }} }}' +
      '';
  }}
  btns.forEach(x => x.onclick = () => setMode(x.dataset.mode));
  setMode(b.classList.contains('mode-practice') ? 'mode-practice' : 'mode-answer');

  document.getElementById('ana').onchange = e => b.classList.toggle('hide-ana', !e.target.checked);

  let fs = 16;
  try {{ fs = Number(store.getItem('yk-fs')) || 16; }} catch (e) {{}}
  const applyFs = () => document.documentElement.style.setProperty('--fs', fs + 'px');
  applyFs();
  document.querySelectorAll('.fs button').forEach(x => x.onclick = () => {{
    fs = Math.min(22, Math.max(13, fs + Number(x.dataset.fs))); applyFs();
    try {{ store.setItem('yk-fs', fs); }} catch (e) {{}}
  }});

  document.querySelectorAll('.reveal').forEach(x => x.onclick = () => {{
    const q = x.closest('.q'), open = q.classList.toggle('open');
    x.textContent = open ? '收起答案' : '查看答案';
    const chip = document.querySelector('.chips a[href="#' + q.id + '"]');
    if (chip && open) chip.classList.add('seen');
  }});

  const lb = document.getElementById('lightbox');
  document.querySelectorAll('img.fig').forEach(img => img.onclick = () => {{ lb.firstElementChild.src = img.src; lb.classList.add('on'); }});
  lb.onclick = () => lb.classList.remove('on');
  document.addEventListener('keydown', e => {{ if (e.key === 'Escape') lb.classList.remove('on'); }});

  const top = document.getElementById('top'), bar = document.querySelector('.progress');
  top.onclick = () => scrollTo({{ top: 0 }});
  addEventListener('scroll', () => {{
    const h = document.documentElement.scrollHeight - innerHeight;
    bar.style.width = (h > 0 ? scrollY / h * 100 : 0) + '%';
    top.classList.toggle('on', scrollY > 600);
  }}, {{ passive: true }});

  const tocSecs = document.querySelectorAll('.toc-sec');
  const io = new IntersectionObserver(entries => entries.forEach(en => {{
    if (en.isIntersecting) tocSecs.forEach(t => t.classList.toggle('on', t.dataset.sec === en.target.id));
  }}), {{ rootMargin: '-80px 0px -70% 0px' }});
  document.querySelectorAll('.sec').forEach(s => io.observe(s));
}})();
</script>
</body>
</html>
"""
