"""真实活动题容器的解析回归用例。"""

from __future__ import annotations

from pathlib import Path
import unittest

from modules.question_parser import parse_active_question


FIXTURES = Path(__file__).with_name("fixtures")


class ParserFixtureTests(unittest.TestCase):
    def test_long_choice_names_use_current_options_and_right_flags(self):
        for kind in ("单项选择", "单项选择题", "多项选择", "不定项选择题", "选择题"):
            with self.subTest(kind=kind):
                html = f'''<div class="practice_slide_content" data-answer="B">
                  <div class="practice_slide_title"><span class="type">{kind}</span>
                  <span class="title">柯肯达尔效应</span></div>
                  <ul class="option_content"><li><span class="letterArr">A</span>甲</li>
                  <li><input checked><span class="txt">乙</span></li><li>丙</li>
                  <li><input data-isright="1"><span class="txt">扩散速度不同</span></li></ul></div>'''
                q = parse_active_question(html)
                self.assertEqual(q["options"], ["A. 甲", "B. 乙", "C. 丙", "D. 扩散速度不同"])
                self.assertEqual(q["answer"], "D")
                blank = html.replace(' data-answer="B"', '').replace(' data-isright="1"', '')
                self.assertFalse(parse_active_question(blank).get("answer"))

    def test_no_unverifiable_letter_in_old_export(self):
        from modules.exporter import build_export_html
        q = dict(title="旧题", question_type="单项选择", options=[], answer="B")
        html = build_export_html([q])
        self.assertIn("选项不完整，请重新提取", html)
        self.assertNotIn('class="fill">B', html)
        self.assertEqual(q["answer"], "B")

    def parse(self, name: str, base_url: str = "https://www.cctrcloud.net/practice/") -> dict:
        question = parse_active_question(
            (FIXTURES / name).read_text(encoding="utf-8"),
            base_url,
        )
        self.assertIsNotNone(question)
        return question

    def test_single_choice_fixture(self):
        question = self.parse("single.html")
        self.assertEqual(question["question_id"], "single-001")
        self.assertEqual(question["page_info"], "1/6")
        self.assertEqual(question["answer"], "A")
        self.assertEqual(question["options"], ["A. Content-Length", "B. 标准输出日志"])

    def test_multiple_choice_fixture(self):
        question = self.parse("multiple.html")
        self.assertEqual(question["question_type"], "多选题")
        self.assertEqual(question["answer"], "AB")

    def test_judgment_fixture(self):
        question = self.parse("judgment.html")
        self.assertEqual(question["question_type"], "判断题")
        self.assertEqual(question["answer"], "对")

    def test_judgment_respects_reversed_option_labels(self):
        # Use a dedicated reversed order to keep the expected answer unambiguous.
        html = '''<div class="swiper-slide-active"><div class="practice_slide_content" data-answer="A">
          <div class="practice_slide_title"><span class="type">判断题</span><span class="title">反向选项</span></div>
          <ul class="options"><li><span class="letter">A</span><span class="txt">错误</span></li>
          <li><span class="letter">B</span><span class="txt">正确</span></li></ul></div></div>'''
        self.assertEqual(parse_active_question(html)["answer"], "错")

    def test_bridge_question_roots_are_supported_by_the_parser(self):
        html = (FIXTURES / "single.html").read_text(encoding="utf-8")
        for selector in ("question-content", "exam-item", "exam_question", "subject_item"):
            with self.subTest(selector=selector):
                alternative = html.replace('class="swiper-slide-active"', f'class="{selector}"').replace('class="practice_slide_content"', 'class="content"')
                question = parse_active_question(alternative)
                self.assertIsNotNone(question)
                self.assertEqual(question["question_id"], "single-001")
                self.assertEqual(question["answer"], "A")

    def test_image_fixture_resolves_relative_urls(self):
        question = self.parse("image.html")
        self.assertIn("![img]<https://www.cctrcloud.net/assets/icon.png|w:48px|h:24px>", question["title"])
        self.assertEqual(question["options"][0], "A. ![img]<https://www.cctrcloud.net/practice/images/a.png>工作台")

    def test_mathjax_fixture_preserves_tex_source(self):
        question = self.parse("mathjax.html")
        self.assertIn("x^2 + y^2", question["title"])
        self.assertNotIn("渲染预览", question["title"])
        self.assertEqual(question["answer"], "x^2 + y^2")

    def test_long_subjective_fixture_keeps_full_content(self):
        question = self.parse("long.html")
        self.assertEqual(question["question_type"], "简答题")
        self.assertGreater(len(question["title"]), 90)
        self.assertIn("导出使用独立快照", question["answer"])
        self.assertIn("长题干不得被截断", question["analysis"])

    def test_placeholder_answers_only_match_whole_phrases(self):
        from modules.ai_answer import should_use_ai

        config = dict(ai_auto_fill_missing_answers=True, ai_api_key="test", ai_model="mock")
        for kind in ("单选题", "判断题", "证明题", "计算题", "简答题", "填空题"):
            for answer in ("略", "（ 略 ） 。", "正确答案：略", "答 案 略", "暂无答案", "待补充"):
                with self.subTest(kind=kind, answer=answer):
                    html = f'''<div class="practice_slide_content" data-answer="{answer}">
                    <div class="practice_slide_title"><span class="type">{kind}</span></div>
                    <span class="subjective-answer">{answer}</span></div>'''
                    q = parse_active_question(html)
                    self.assertFalse(q.get("answer"))
                    self.assertEqual(should_use_ai(q, config), kind != "单选题")
        for answer in ("市场策略", "忽略空气阻力", "x=2，过程略。", "0", "![img]<data:image/png;base64,AA==>"):
            content = '<img src="data:image/png;base64,AA==">' if answer.startswith("![img]") else answer
            html = f'''<div class="practice_slide_content" data-answer="略">
              <div class="practice_slide_title"><span class="type">简答题</span></div>
              <span class="answer-text">{content}</span></div>'''
            q = parse_active_question(html)
            self.assertEqual(q.get("answer"), answer)
            self.assertFalse(should_use_ai(q, config))


if __name__ == "__main__":
    unittest.main()
