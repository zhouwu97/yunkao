import os
import re
from urllib.parse import urljoin

from bs4 import BeautifulSoup

from modules.answer_format import answer_kind, normalize_answer, is_choice_type, is_placeholder_answer, split_merged_last_option

DEBUG = False  # 设为 True 开启判断题诊断日志


def _debug_enabled():
    return DEBUG


def _debug_file_path(filename):
    """统一将解析诊断文件写入用户本地调试目录。"""
    local_root = os.environ.get("LOCALAPPDATA") or os.path.join(
        os.path.expanduser("~"), "AppData", "Local"
    )
    debug_dir = os.path.join(local_root, "YunKao", "debug")
    os.makedirs(debug_dir, exist_ok=True)
    return os.path.join(debug_dir, filename)


SKIPPED_TAGS = {"style", "script", "xml", "object", "meta", "link", "template", "noscript"}


def extract_rich_text(element):
    if not element:
        return ""

    text = ""
    block_tags = {"p", "div", "li", "h1", "h2", "h3", "h4", "h5", "h6"}

    for child in element.contents:
        if isinstance(child, str):
            # 注释、CDATA、声明等（如 Word 粘贴带来的 <!--[if gte mso 9]>）不是题目文字
            if type(child).__name__ not in ("NavigableString", "str"):
                continue
            text += child
        elif child.name in SKIPPED_TAGS:
            continue
        elif child.name == "br":
            text += "\n"
        elif child.name == "img":
            src = child.get("src", "")
            if not src:
                continue

            style = child.get("style", "")
            v_align_match = re.search(r"vertical-align:\s*([-0-9.]+)(px|ex|em|pt)", style)
            w_match = re.search(r"width:\s*([-0-9.]+)(px|ex|em|pt|%)", style)
            h_match = re.search(r"height:\s*([-0-9.]+)(px|ex|em|pt|%)", style)

            w_val, w_unit, h_val, h_unit = None, None, None, None
            if w_match:
                w_val, w_unit = w_match.groups()
            else:
                w_attr = child.get("width")
                if w_attr and re.match(r"^[-0-9.]+$", str(w_attr)):
                    w_val, w_unit = w_attr, "px"
                elif w_attr:
                    match = re.match(r"^([-0-9.]+)(px|ex|em|pt|%)$", str(w_attr))
                    if match:
                        w_val, w_unit = match.groups()

            if h_match:
                h_val, h_unit = h_match.groups()
            else:
                h_attr = child.get("height")
                if h_attr and re.match(r"^[-0-9.]+$", str(h_attr)):
                    h_val, h_unit = h_attr, "px"
                elif h_attr:
                    match = re.match(r"^([-0-9.]+)(px|ex|em|pt|%)$", str(h_attr))
                    if match:
                        h_val, h_unit = match.groups()

            align_str = f"|align:{v_align_match.group(1)}{v_align_match.group(2)}" if v_align_match else ""
            w_str = f"|w:{w_val}{w_unit}" if w_val else ""
            h_str = f"|h:{h_val}{h_unit}" if h_val else ""
            text += f"![img]<{src}{align_str}{w_str}{h_str}>"
        elif child.name == "table":
            if text and not text.endswith("\n"):
                text += "\n"
            for row in child.find_all("tr"):
                row_data = []
                for cell in row.find_all(["td", "th"]):
                    cell_text = extract_rich_text(cell).strip().replace("\n", " ")
                    row_data.append(cell_text)
                if row_data:
                    text += " \t".join(row_data) + "\n"
            text += "\n"
        elif hasattr(child, "contents"):
            if child.name in block_tags and text and not text.endswith("\n"):
                text += "\n"
            text += extract_rich_text(child)
            if child.name in block_tags and not text.endswith("\n"):
                text += "\n"

    return text


def _cleanup_target_math(target, soup):
    for preview in target.select(".MathJax_Preview"):
        preview.decompose()

    for mjx in target.select(".MathJax, mjx-container, .katex"):
        tex_script = mjx.find_previous_sibling("script", type=lambda t: t and t.startswith("math/tex"))
        if not tex_script and mjx.parent:
            tex_script = mjx.parent.select_one('script[type^="math/tex"]')
        if tex_script:
            tex_text = tex_script.get_text()
            mjx.insert_before(soup.new_string(f" {tex_text} "))
            tex_script.decompose()
        mjx.decompose()


def _extract_page_info(soup):
    current_node = soup.select_one(".swiper-pagination-current")
    total_node = soup.select_one("#swiper-total")
    if current_node and total_node:
        return f"{current_node.get_text(strip=True)}/{total_node.get_text(strip=True)}"

    matches = re.findall(r"(\d+)\s*/\s*(\d+)", soup.get_text())
    if matches:
        best_match = max(matches, key=lambda item: int(item[1]))
        return f"{best_match[0]}/{best_match[1]}"

    pagination = soup.select_one(".swiper-pagination-fraction, .swiper-pagination, .page_num")
    if pagination:
        return pagination.get_text(strip=True)
    return ""


def _build_option_records(target):
    option_records = []
    for index, li in enumerate(target.select(".option_content > li, .options > li")):
        auto_label = chr(65 + index)
        label_node = li.select_one(".letterArr, .option-letter, .letter")
        label = auto_label
        if label_node:
            extracted = re.sub(r"[^A-Z]", "", label_node.get_text().upper())
            if extracted:
                label = extracted

        text_node = li.select_one(".txt, .option-text, .text")
        option_text = extract_rich_text(text_node or li).strip()
        if text_node is None and label_node and option_text.startswith(label):
            option_text = option_text[len(label):].lstrip(".．、 ")
        option_records.append(
            {
                "label": label,
                "text": option_text,
                "is_correct": bool(
                    li.get("data-isright") == "1"
                    or li.select_one('input[data-isright="1"]')
                    or "is-right" in li.get("class", [])
                    or "correct" in li.get("class", [])
                ),
            }
        )
    return option_records


def _is_judgment_type(question_type):
    return answer_kind({"question_type": question_type}) == "judge"


def _is_fill_type(question_type):
    return "填空" in (question_type or "")


def _is_subjective_type(question_type):
    q_type = question_type or ""
    return any(token in q_type for token in ("简答", "计算", "名词解释", "论述", "综合", "改错", "纠错", "辨析"))


def _extract_raw_answer(target, content_div):
    answer_text = ""

    # 0. 优先取 data-answer（前端直接注入的正确答案，最可靠）
    if content_div is not None and content_div.has_attr("data-answer"):
        data_answer = str(content_div["data-answer"]).strip()
        if not is_placeholder_answer(data_answer):
            return data_answer

    # 1. .answer-text
    answer_node = target.select_one(".answer-text")
    if answer_node is not None:
        answer_text = extract_rich_text(answer_node).strip("\r\n")

    # 2. .practice_analysis .answer
    if is_placeholder_answer(answer_text):
        answer_container = target.select_one(".practice_analysis .answer, .answer")
        if answer_container is not None:
            answer_text = extract_rich_text(answer_container)
            answer_text = re.sub(r"^正确答案[：:]?\s*", "", answer_text).strip("\r\n")

    return "" if is_placeholder_answer(answer_text) else answer_text


def _normalize_judgment_answer(answer_text, option_records):
    """判断题答案标准化。输入可能是 A/B/对/错/True/False 等，统一返回 对/错。"""
    options = [f"{item['label']}. {item['text']}" for item in option_records]
    return normalize_answer({"question_type": "判断题", "options": options}, answer_text)


def _normalize_choice_answer(answer_text):
    compact = re.sub(r"[\s,，、;；]+", "", answer_text or "").upper()
    if not re.fullmatch(r"[A-H]+", compact):
        return answer_text.strip()
    return "".join(dict.fromkeys(compact))


def _looks_like_choice_letter(answer_text):
    normalized = re.sub(r"\s+", "", answer_text or "").upper()
    return bool(re.fullmatch(r"[A-F]+", normalized))


def _extract_fill_answer(target, raw_answer):
    answers = []

    for elem in target.select(".fill_option li .txt, .answer-input-result"):
        text = extract_rich_text(elem).strip("\r\n")
        clean_text = re.sub(r"^空\d+[：:]\s*", "", text).strip()
        if clean_text and not is_placeholder_answer(clean_text):
            answers.append(clean_text)

    if answers:
        return "；".join(answers)

    if raw_answer and not is_placeholder_answer(raw_answer) and not _looks_like_choice_letter(raw_answer):
        return raw_answer.strip()

    subjective_node = target.select_one(".subjective-answer, .answer-content, .answer-detail")
    if subjective_node is not None:
        text = extract_rich_text(subjective_node).strip("\r\n")
        if text and not is_placeholder_answer(text) and not _looks_like_choice_letter(text):
            return text

    return ""


def _extract_subjective_answer(target, raw_answer):
    if raw_answer and not is_placeholder_answer(raw_answer) and not _looks_like_choice_letter(raw_answer):
        return raw_answer.strip()

    subjective_node = target.select_one(".subjective-answer, .answer-content, .answer-detail")
    if subjective_node is not None:
        return extract_rich_text(subjective_node).strip("\r\n")
    return ""


def _resolve_question_images(question, base_url):
    """把题目中的相对图片地址统一转成绝对地址，交给导出器或视觉模型使用。"""
    if not base_url:
        return question

    pattern = re.compile(r"!\[img\]<([^>|]+)([^>]*)>")

    def replace(match):
        source = match.group(1).strip()
        if source.startswith(("http://", "https://", "data:")):
            absolute = source
        else:
            absolute = urljoin(base_url, source)
        return f"![img]<{absolute}{match.group(2)}>"

    for field in ("title", "answer", "analysis"):
        if question.get(field):
            question[field] = pattern.sub(replace, question[field])
    question["options"] = [pattern.sub(replace, option) for option in question.get("options", [])]
    return question


def parse_active_question(html_content, base_url=None):
    soup = BeautifulSoup(html_content, "html.parser")

    target = soup.select_one(".swiper-slide-active")
    if not target:
        target = soup.select_one(".practice_slide_content, .question-content, .exam-item, .exam_question, .subject_item")
    if not target:
        return None

    _cleanup_target_math(target, soup)
    page_info = _extract_page_info(soup)

    content_div = target
    if "practice_slide_content" not in target.get("class", []):
        content_div = target.select_one(".practice_slide_content") or target

    type_tag = target.select_one(".practice_slide_title .type")
    question_type = type_tag.get_text(strip=True) if type_tag else ""

    title_tag = (
        target.select_one(".practice_slide_title .title")
        or target.select_one(".practice_slide_title .txt")
        or target.select_one(".practice_slide_title")
    )
    title_text = extract_rich_text(title_tag).strip("\r\n") if title_tag else "未知题目"

    question_id = ""
    for node in (content_div, target):
        if not node:
            continue
        question_id = (
            node.get("data-questionid")
            or node.get("data-id")
            or node.get("data-question-id")
            or ""
        )
        if question_id:
            break

    option_records = []
    if is_choice_type(question_type) or _is_judgment_type(question_type) or re.search("改错|纠错|辨析", question_type):
        option_records = _build_option_records(target)

    raw_answer = _extract_raw_answer(target, content_div)
    correct_labels = [record["label"] for record in option_records if record["is_correct"]]
    answer_text = ""

    if is_choice_type(question_type):
        answer_text = "".join(correct_labels) if correct_labels else _normalize_choice_answer(raw_answer)
    elif _is_judgment_type(question_type):
        seed_answer = "".join(correct_labels) if correct_labels else raw_answer
        answer_text = _normalize_judgment_answer(seed_answer, option_records)
        if _debug_enabled():
            try:
                with open(_debug_file_path("debug_judgment.html"), "w", encoding="utf-8") as f:
                    f.write(str(target))
                print(f"[判断题] title={title_text[:40]}")
                print(f"  option_records={[(r['label'], r['text'][:30], r['is_correct']) for r in option_records]}")
                print(f"  raw_answer='{raw_answer}' final='{answer_text}'")
            except Exception:
                pass
    elif _is_fill_type(question_type):
        answer_text = _extract_fill_answer(target, raw_answer)
    elif re.search("改错|纠错|辨析", question_type):
        # 有的页面 data-answer 只有“错”，具体改法在主观题答案节点中。
        detail = _extract_subjective_answer(target, "")
        answer_text = raw_answer.strip()
        if not is_placeholder_answer(detail) and (
                not answer_text or re.fullmatch(r"错误?|不对|不正确|×|[AB]", answer_text)):
            answer_text = detail
    elif _is_subjective_type(question_type):
        answer_text = _extract_subjective_answer(target, raw_answer)
    else:
        answer_text = raw_answer.strip()

    analysis_text = ""
    analysis_node = target.select_one(".practice_analysis .analysis-content .desc")
    if not analysis_node:
        analysis_node = target.select_one(".analysis-content .desc")
    if analysis_node is not None:
        analysis_text = extract_rich_text(analysis_node).strip("\r\n")

    options = [f"{record['label']}. {record['text']}" for record in option_records if record["text"]]
    if is_choice_type(question_type):
        options = split_merged_last_option(options)
    marker = question_id or f"{question_type}|{title_text}|{'|'.join(options[:2])}"

    question = {
        "title": title_text,
        "options": options,
        "question_type": question_type,
        "question_id": question_id,
        "page_info": page_info,
        "marker": marker,
    }
    course = soup.select_one("#coursename")
    if course:
        question["course"] = course.get_text(strip=True)
    chapter_id = content_div.get("data-chapterid") or content_div.get("data-chapter-id")
    if chapter_id:
        chapter = soup.find("select", id="chapter")
        option = chapter.find("option", value=chapter_id) if chapter else None
        if option:
            question["chapter"] = option.get_text(strip=True)
    if not is_placeholder_answer(answer_text):
        question["answer"] = answer_text
        question["answer_source"] = "dom"
    if analysis_text.strip():
        question["analysis"] = analysis_text

    return _resolve_question_images(question, base_url)
