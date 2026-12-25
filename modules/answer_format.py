"""把 AI 补全的答案整理成与平台原始答案相同的格式。

平台原始格式（question_parser 抓取后）：
- 单选/多选：只有选项字母，如 "B"、"ABD"
- 判断：对 / 错
- 填空：各空用中文分号连接，如 "0.5；0.25"
- 其他题型：答案正文
"""
import base64
import hashlib
import re
from urllib.parse import unquote

ANSWER_PREFIX = re.compile(r'^\s*(?:正确答案|参考答案|标准答案|答案|(?i:correct\s+answer|answer))\s*(?:应该?|是|为|is)?\s*[:：]?\s*')
IMAGE_MARKER = "![img]<"
_PLACEHOLDER = re.compile(
    r"(?:(?:正确|参考|标准)?答案|解答|答|解|解析|证明|过程)?[:：]?"
    r"(?:略|省略|略去|见解析|详见解析|暂无(?:答案)?|未知|未提供(?:答案)?|无(?:答案)?|待补充|未填写)"
)


def is_placeholder_answer(answer_text):
    """只匹配整条占位语，保留“策略”“忽略阻力”和附有实质答案的“过程略”说明。"""
    if IMAGE_MARKER in (answer_text or ""):
        return False
    text = re.sub(r"[\s\u200b\ufeff]", "", answer_text or "")
    text = re.sub(r"[()（）【】\[\]]", "", text).rstrip("。．.！!；;…")
    return not text or bool(_PLACEHOLDER.fullmatch(text))


LONG_TYPE_KEYWORDS = ("计算", "综合", "分析", "简答", "论述", "证明", "设计", "应用",
                      "编程", "写作", "作文", "翻译", "材料", "合成", "案例")

_JUDGE = re.compile(
    r'^(不正确|不对|错误|错|×|✗|✘|X|FALSE|F|否|NO|N|正确|对|√|✓|✔|TRUE|T|是|YES|Y)(?![A-Z])'
)
_JUDGE_FALSE = {"不正确", "不对", "错误", "错", "×", "✗", "✘", "X", "FALSE", "F", "否", "NO", "N"}
_INLINE_BLANK = re.compile(r'\s*(?:[（(]\s*\d{1,2}\s*[)）]|[①-⑳]|第?\s*\d{1,2}\s*空\s*[:：]?|空\s*\d{1,2}\s*[:：]?)\s*')
_OPTION_LABEL = re.compile(r'^\s*([A-Ha-h])\s*[.．、:：)）]\s*')
_BLANK_LABEL = re.compile(r'^\s*(?:第?\s*\d{1,2}\s*空|空\s*\d{1,2}|[（(]\s*\d{1,2}\s*[)）]|\d{1,2}\s*[.．、:：)）](?!\d)|[①-⑳])\s*[:：]?\s*')


def answer_kind(question):
    question_type = str(question.get("question_type", "") or "")
    if re.search("改错|纠错|辨析", question_type):
        return "correction"
    if "判断" in question_type:
        return "judge"
    if "填空" in question_type:
        return "fill"
    if is_choice_type(question_type) or "选" in question_type or (len(question.get("options") or []) >= 2 and not any(k in question_type for k in LONG_TYPE_KEYWORDS)):
        return "choice"
    return "open"


def _option_bodies(options):
    bodies = []
    for index, option in enumerate(options or []):
        text = str(option or "")
        match = _OPTION_LABEL.match(text)
        letter = match.group(1).upper() if match else chr(ord("A") + index)
        bodies.append((letter, text[match.end():].strip() if match else text.strip()))
    return bodies


def _normalize_choice(text, options):
    compact = re.sub(r'\s+', '', text.upper())
    allowed = {letter for letter, _ in _option_bodies(options)} or set("ABCDEFGH")
    bodies = [(letter, re.sub(r'\s+', '', body).upper()) for letter, body in _option_bodies(options)]

    def letter_list():
        if re.fullmatch(r'(?:选|选择)?[A-H]+[。.]?', compact) or \
                re.fullmatch(r'[A-H](?:[,，、;；/和与及][A-H])+', compact):
            return re.findall(r'[A-H]', compact)
        return []

    letters = letter_list()
    if letters and all(letter in allowed for letter in letters):
        return "".join(sorted(set(letters)))
    exact = [letter for letter, body in bodies if body == compact]
    if len(exact) == 1:
        return exact[0]
    selected = set()
    for part in re.split(r'[；;\n]', text):
        label = _OPTION_LABEL.match(part)
        if not label:
            selected.clear()
            break
        letter = label.group(1).upper()
        body = re.sub(r'\s+', '', part[label.end():]).upper()
        if letter not in allowed or (body and (letter, body) not in bodies):
            return text
        selected.add(letter)
    if selected:
        return "".join(sorted(selected))
    lead = re.match(r'^(?:选择?)?([A-H])[,，]\s*因为', text)
    return lead.group(1) if lead and lead.group(1) in allowed else text


def valid_ai_answer(question, answer):
    kind = answer_kind(question)
    if kind == "judge":
        return answer in ("对", "错")
    if kind == "correction":
        return not re.fullmatch(r'(?:错误?|不正确|不对|×|[A-H]|FALSE|否)[。.!！]?', answer, re.I)
    if kind == "choice":
        allowed = {letter for letter, _ in _option_bodies(question.get("options"))}
        return bool(answer) and set(answer) <= allowed and (
            len(answer) == 1 or not re.search("单选|单项选择", question.get("question_type") or ""))
    return True


def _normalize_judge(text, options):
    compact = re.sub(r'[\s。．.!！]', '', text).upper()
    label = re.fullmatch(r'\s*([A-Ha-h])\s*(?:[.．、:：)）].*)?', text.strip(), re.S)
    if label:
        for letter, body in _option_bodies(options):
            if letter == label.group(1).upper():
                compact = re.sub(r'\s+', '', body).upper()
                break
    match = _JUDGE.fullmatch(compact)
    if not match:
        return text
    return "错" if match.group(1) in _JUDGE_FALSE else "对"


def _normalize_fill(text):
    if re.search(r'[；;]', text):
        parts = re.split(r'\s*[；;]\s*', text)
    elif "\n" in text:
        parts = text.split("\n")
    elif re.search(r'\S {2,}\S', text):
        parts = re.split(r' {2,}', text)
    elif len(_INLINE_BLANK.findall(text)) >= 2 and _INLINE_BLANK.match(text):
        parts = _INLINE_BLANK.split(text)
    else:
        return _BLANK_LABEL.sub("", text, count=1).strip() if _BLANK_LABEL.match(text) else text
    parts = [_BLANK_LABEL.sub("", part, count=1).strip() for part in parts]
    parts = [part for part in parts if part]
    return "；".join(parts) if parts else text


def normalize_answer(question, answer):
    """按题型整理答案；无法识别时原样返回（只去掉“答案：”前缀）。"""
    text = str(answer or "").strip()
    if not text:
        return text
    text = ANSWER_PREFIX.sub("", text, count=1).strip()
    if IMAGE_MARKER in text:
        return text
    kind = answer_kind(question)
    options = question.get("options") or []
    if kind == "judge":
        return _normalize_judge(text, options)
    if kind == "choice":
        return _normalize_choice(text, options)
    if kind == "fill":
        return _normalize_fill(text)
    return text


_OFFICE_JUNK = re.compile(
    r'(?:<!--)?\[if [^\]]*\]>?.*?<!\[endif\](?:-->)?'   # Word 条件注释块
    r'|<!\[endif\](?:-->)?|\b(?:StartFragment|EndFragment)\b',
    re.S | re.I,
)


def clean_office_junk(text):
    """去掉从 Word 粘贴到平台时混进题目的条件注释、XML 和样式定义。"""
    if not text or ("[if " not in text and "Fragment" not in text and "endif" not in text):
        return text
    cleaned = _OFFICE_JUNK.sub("", text)
    return re.sub(r'^\s+', '', cleaned)


def is_choice_type(name):
    return not re.search("改错|纠错|辨析", name or "") and any(token in (name or "") for token in ("单选", "多选", "选择", "不定项"))


def split_merged_last_option(options):
    """有些四选一题把 D 写在 C 的第二行。只拆分明确的末项，保留普通换行。"""
    if len(options) != 3 or not all(isinstance(o, str) for o in options):
        return options
    matches = [_OPTION_LABEL.match(o) for o in options]
    if [m.group(1) if m else None for m in matches] != ["A", "B", "C"]:
        return options
    a, b, c = [o[m.end():].strip() for o, m in zip(options, matches)]
    lines = c.splitlines()
    if len(lines) != 2 or not lines[0].strip():
        return options
    head, tail = (line.strip() for line in lines)
    label = _OPTION_LABEL.match(tail)
    if label and label.group(1) == "D":
        body = tail[label.end():].strip()
    elif tail.startswith("D"):
        # 缺标点时仅接受四个等长的中文短语，避免拆开公式、代码等多行内容。
        body = tail[1:].strip()
        if not all(len(s) == len(a) and re.fullmatch(r"[\u4e00-\u9fff]{2,8}", s)
                   for s in (a, b, head, body)):
            return options
    else:
        return options
    return [*options[:2], f"C. {head}", f"D. {body}"] if body else options


def missing_choice_options(question):
    return is_choice_type(question.get("question_type")) and len(question.get("options") or []) < 2


def course_name(value):
    """平台把练习名当作课程名。去掉“_正考练习2”这类后缀，同一门课的不同练习才能互相比对。"""
    text = re.sub(r'\s+', '', value or "")
    return re.sub(r'[_\-—]+[^_\-—]*(?:练习|测试|测验|作业|试卷|模拟|自测|考试)[^_\-—]*$', '', text) or text


def _image_identity(match):
    """同一公式每次渲染的 SVG 不同，优先比较其中的 MathML。普通图片必须完全一致。"""
    source = match.group(1).split("|", 1)[0].strip()
    if source.startswith("data:image/svg+xml"):
        head, _, data = source.partition(",")
        try:
            data = base64.b64decode(data).decode("utf-8") if ";base64" in head else unquote(data)
        except ValueError:
            data = ""
        math = re.search(r'<!--\s*MathML:\s*(<math\b.*?</math>)\s*-->', data, re.S)
        if math:
            source = re.sub(r'\s+', ' ', math.group(1))
    return "[图" + hashlib.sha256(source.encode("utf-8")).hexdigest()[:16] + "]"


_WIDTH = {code: code - 0xFEE0 for code in range(0xFF01, 0xFF5F)}
_WIDTH.update(str.maketrans("。、—–－“”‘’", ".,---\"\"''"))
_WIDTH.update({ord("?"): ".", ord("？"): "."})


def _compare_text(value):
    """只忽略排版差异：图片编码、全半角、空白、破折号和句末标点。文字和数字必须相同。"""
    text = re.sub(r'!\[img\]<([^>]*)>', _image_identity, clean_office_junk(value or ""))
    text = re.sub(r'-+', '-', text.translate(_WIDTH))
    # 保留字母、数字之间的空格，避免把 “1 0” 和 “10” 当成一样。
    text = re.sub(r'(?<![A-Za-z0-9])\s+|\s+(?![A-Za-z0-9])', '', text)
    return re.sub(r'\s+', ' ', text).rstrip(".,;:?!")


def unique_questions(questions):
    """同一门课的同一题只保留一份，整题择优，避免选项重新排序后错用旧答案。

    平台对同一道客观题给出不同答案时全部保留，由用户核对。
    """
    def rank(q):
        has_answer = not is_placeholder_answer(q.get("answer"))
        analysis = q.get("analysis") or ""
        return (has_answer, q.get("answer_source") != "ai" if has_answer else False,
                not is_placeholder_answer(analysis), q.get("analysis_source") != "ai", len(analysis))

    def platform_choice(q, bodies):
        """客观题的平台答案，用选项内容表示。没有平台答案或属于主观题时返回 None。"""
        if (answer_kind(q) not in ("choice", "judge") or q.get("answer_source") == "ai"
                or is_placeholder_answer(q.get("answer"))):
            return None
        answer = normalize_answer(q, q["answer"])
        if bodies and re.fullmatch(r'[A-H]+', answer):
            return tuple(sorted(bodies.get(letter, letter) for letter in answer))
        return (_compare_text(answer),)

    groups = {}
    for i, q in enumerate(questions or []):
        title = _compare_text(q.get("title"))
        bodies = {letter: _compare_text(body)
                  for letter, body in _option_bodies(split_merged_last_option(q.get("options") or []))}
        options = tuple(bodies.items())
        wording = re.sub(r'\[图[0-9a-f]+\]', '', title + " " + " ".join(bodies.values()))
        if is_choice_type(q.get("question_type")) and not re.search(
                r'(?<![A-Za-z])[A-H](?![A-Za-z])|以上|上述|前两|下列各项', wording):
            options = tuple(sorted(bodies.values()))
        key = (course_name(q.get("course")), re.sub(r'\s+', '', q.get("question_type") or ""), title, options)
        if not title or title == "未知题目":
            key = i
        answer = platform_choice(q, bodies)
        kept = groups.setdefault(key, [])
        for entry in kept:
            if entry["answer"] is None or answer is None or entry["answer"] == answer:
                if rank(q) > rank(entry["question"]):
                    entry["question"] = q
                entry["answer"] = entry["answer"] or answer
                break
        else:
            kept.append({"index": i, "question": q, "answer": answer})
    entries = sorted((entry for kept in groups.values() for entry in kept), key=lambda entry: entry["index"])
    return [entry["question"] for entry in entries]


def align_ai_answers(questions):
    """导出前整理题目：清理 Office 粘贴残留；AI 补全的答案按原始格式整理，平台原始答案保持不动。"""
    aligned = []
    for question in questions or []:
        fields = {key: clean_office_junk(question.get(key)) for key in ("title", "answer", "analysis")
                  if isinstance(question.get(key), str)}
        if "analysis" in fields and is_placeholder_answer(fields["analysis"]):
            fields["analysis"] = ""
        options = question.get("options") or []
        cleaned_options = [clean_office_junk(o) if isinstance(o, str) else o for o in options]
        if is_choice_type(question.get("question_type")):
            cleaned_options = split_merged_last_option(cleaned_options)
        if any(fields[k] != question.get(k) for k in fields) or cleaned_options != options:
            question = dict(question, **fields, options=cleaned_options)
        if question.get("answer_source") == "ai" and question.get("answer"):
            normalized = normalize_answer(question, question.get("answer"))
            if normalized != question.get("answer"):
                question = dict(question, answer=normalized)
        if missing_choice_options(question):
            question = dict(question, title=(question.get("title") or "") + "【选项不完整，请重新提取】")
            if re.fullmatch(r"[A-Ha-h、,，;；\s]+", ANSWER_PREFIX.sub("", question.get("answer") or "")):
                question["answer"] = ""
                if question.get("analysis_source") == "ai":
                    question["analysis"] = ""
        aligned.append(question)
    return unique_questions(aligned)
