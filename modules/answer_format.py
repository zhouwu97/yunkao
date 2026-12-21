"""把 AI 补全的答案整理成与平台原始答案相同的格式。

平台原始格式（question_parser 抓取后）：
- 单选/多选：只有选项字母，如 "B"、"ABD"
- 判断：对 / 错
- 填空：各空用中文分号连接，如 "0.5；0.25"
- 其他题型：答案正文
"""
import re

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
    if "判断" in question_type:
        return "judge"
    if "填空" in question_type:
        return "fill"
    if "选" in question_type or (question.get("options") and not any(k in question_type for k in LONG_TYPE_KEYWORDS)):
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

    def labelled():
        return [m.upper() for m in re.findall(r'(?:^|[\s;；,，、])([A-Ha-h])\s*[.．、:：)）]', text)]

    def leading():
        lead = re.match(r'^(?:选|选择)?\s*([A-H])(?![A-Za-z])', text)
        return [lead.group(1)] if lead else []

    def exact_body():
        return [letter for letter, body in bodies if body and body == compact]

    def contained_body():
        hits = [(letter, body) for letter, body in bodies if len(body) >= 2 and body in compact]
        # 一个选项文字包含另一个（had lived ⊃ lived）时只保留较长的
        return [letter for letter, body in hits if not any(body != other and body in other for _, other in hits)]

    # 依次尝试；某一步得到的字母不在选项范围内（如选项正文就是 "g"）就继续下一步
    for stage in (letter_list, labelled, leading, exact_body, contained_body):
        letters = stage()
        if letters and all(letter in allowed for letter in letters):
            return "".join(sorted(set(letters)))
    return text


def _normalize_judge(text, options):
    compact = re.sub(r'[\s。．.!！]', '', text).upper()
    label = re.fullmatch(r'\s*([A-Ha-h])\s*(?:[.．、:：)）].*)?', text.strip(), re.S)
    if label:
        for letter, body in _option_bodies(options):
            if letter == label.group(1):
                compact = re.sub(r'\s+', '', body).upper()
                break
        else:
            return text
    match = _JUDGE.match(compact)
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
    return any(token in (name or "") for token in ("单选", "多选", "选择", "不定项"))


def missing_choice_options(question):
    return is_choice_type(question.get("question_type")) and len(question.get("options") or []) < 2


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
    return aligned
