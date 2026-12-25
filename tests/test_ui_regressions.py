import json
import os
import tempfile
import unittest
from unittest.mock import Mock, call, patch

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
os.environ.setdefault("QT_OPENGL", "software")
os.environ.setdefault(
    "QTWEBENGINE_CHROMIUM_FLAGS",
    "--disable-gpu --disable-gpu-compositing --disable-logging",
)

from PySide6.QtCore import QEvent, QPoint, QPointF, QUrl, Qt
from PySide6.QtGui import QCloseEvent, QMouseEvent
from PySide6.QtWebEngineCore import QWebEnginePage
from PySide6.QtWebEngineWidgets import QWebEngineView
from PySide6.QtWidgets import QApplication, QLineEdit, QMainWindow

from config import settings as config_settings
from config.settings import HARDCODED_SCHOOL_CODE
from config.version import APP_RELEASE, APP_VERSION, APP_VERSION_TUPLE
from modules.ai_answer import infer_answer_with_ai
from modules.exporter import (
    export_to_docx,
    export_to_markdown,
    export_to_txt,
    get_practice_line_count,
)
from ui.main_window import YunKaoExtractorApp
from ui.settings_dialog import SettingsDialog, extract_model_ids
from ui.title_bar import TitleBar


class UiRegressionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.app = QApplication.instance() or QApplication([])

    def create_window(self, current_user="20260001"):
        load_patcher = patch.object(QWebEngineView, "load")
        load_patcher.start()
        self.addCleanup(load_patcher.stop)
        window = YunKaoExtractorApp(
            current_user=current_user,
            jwt_token="",
            user_data={"nickname": "测试用户"},
        )
        self.addCleanup(window.close)
        return window

    def test_config_migrates_legacy_user_to_shared_location(self):
        with tempfile.TemporaryDirectory() as temp_dir:
            legacy_file = os.path.join(temp_dir, "legacy-config.json")
            shared_file = os.path.join(temp_dir, "shared", "config.json")
            with open(legacy_file, "w", encoding="utf-8") as handle:
                json.dump(
                    {
                        "config_version": 1,
                        "yunkao_user": "",
                        "user": "20260009",
                        "ai_provider": "custom",
                    },
                    handle,
                )

            with (
                patch.object(config_settings, "CONFIG_FILE", shared_file),
                patch.object(
                    config_settings,
                    "LEGACY_CONFIG_FILES",
                    (legacy_file,),
                    create=True,
                ),
            ):
                migrated = config_settings.load_config()

            self.assertEqual(migrated["yunkao_user"], "20260009")
            self.assertTrue(os.path.exists(shared_file))

    def test_main_window_restores_overlay_and_webchannel(self):
        window = self.create_window()

        self.assertTrue(hasattr(window, "overlay"))
        self.assertTrue(hasattr(window, "channel"))
        self.assertTrue(hasattr(window, "bridge"))
        self.assertFalse(window.overlay.isHidden())
        self.assertFalse(window.overlay.btn_settings.isHidden())
        self.assertFalse(window.overlay.btn_export.isHidden())
        self.assertEqual(window.overlay.btn_toggle.objectName(), "btn_primary")
        self.assertEqual(window.overlay.btn_export.objectName(), "btn_export")
        self.assertIn(APP_RELEASE, window.windowTitle())
        self.assertIn(APP_RELEASE, window.overlay.lbl_title.text())

        window.extracted_questions.append({"title": "测试题"})
        window.refresh_export_button()
        self.assertTrue(window.overlay.btn_export.isEnabled())

        window._set_extraction_ui(True)
        self.assertFalse(window.overlay.btn_export.isEnabled())
        self.assertTrue(window.overlay.btn_toggle.property("extracting"))
        self.assertEqual(window.overlay.btn_toggle.text(), "停止提取")

    def test_main_window_uses_docked_shell_with_legacy_overlay_alias(self):
        window = self.create_window()

        self.assertIs(window.overlay, window.control_panel)
        self.assertTrue(hasattr(window, "title_bar"))
        self.assertTrue(hasattr(window, "navigation"))
        self.assertTrue(hasattr(window, "browser_shell"))
        self.assertIs(window.browser, window.browser_shell.browser)
        self.assertTrue(window.navigation.buttons["workspace"].isChecked())
        self.assertEqual(window.overlay.btn_back, window.browser_shell.btn_back)

    def test_browser_fit_scales_wide_page_to_the_available_viewport(self):
        window = self.create_window()

        with patch.object(window.browser, "setZoomFactor") as set_zoom:
            window._apply_browser_fit({"viewport": 1000, "content": 1250})

        set_zoom.assert_called_once_with(0.8)

    def test_title_bar_drag_is_manual_and_does_not_trigger_windows_snap(self):
        window = QMainWindow()
        window.setWindowFlags(Qt.FramelessWindowHint | Qt.Window)
        window.resize(640, 480)
        window.move(100, 100)
        title_bar = TitleBar(window)
        title_bar.show()
        self.addCleanup(window.close)

        native_handle = Mock()
        native_handle.startSystemMove.return_value = True
        press_event = QMouseEvent(
            QEvent.MouseButtonPress,
            QPointF(20, 20),
            QPointF(20, 20),
            QPointF(120, 120),
            Qt.LeftButton,
            Qt.LeftButton,
            Qt.NoModifier,
        )
        move_event = QMouseEvent(
            QEvent.MouseMove,
            QPointF(60, 45),
            QPointF(60, 45),
            QPointF(160, 125),
            Qt.NoButton,
            Qt.LeftButton,
            Qt.NoModifier,
        )

        with patch.object(window, "windowHandle", return_value=native_handle):
            title_bar.mousePressEvent(press_event)
            title_bar.mouseMoveEvent(move_event)

        native_handle.startSystemMove.assert_not_called()
        self.assertEqual(window.pos(), QPoint(140, 105))

    def test_control_panel_metrics_and_export_state_are_synchronized(self):
        window = self.create_window()
        panel = window.control_panel

        panel.set_progress_text("进度: 12 / 80 (已存 11 题)")
        panel.set_run_metrics(ai_pending=2, average=1.6)
        self.assertEqual(panel.lbl_current.text(), "12")
        self.assertEqual(panel.lbl_total.text(), "/ 80 题")
        self.assertEqual(panel.lbl_saved.text(), "11")
        self.assertEqual(panel.lbl_ai.text(), "2")
        self.assertEqual(panel.lbl_average.text(), "1.6s")
        self.assertEqual(panel.progress_bar.value(), 15)

        panel.refresh_export_state(False)
        self.assertFalse(panel.btn_export.isEnabled())
        self.assertFalse(panel.btn_export_pdf.isEnabled())
        panel.refresh_export_state(True)
        self.assertTrue(panel.btn_export.isEnabled())
        self.assertTrue(panel.btn_export_more.isEnabled())

    def test_export_shortcuts_forward_their_explicit_format(self):
        window = self.create_window()
        export = Mock()
        window.export_basic_questions = export

        window.control_panel.btn_export_pdf.click()
        window.control_panel.btn_export.click()
        window.control_panel.btn_export_more.click()

        self.assertEqual(
            export.call_args_list,
            [call("PDF"), call("DOCX"), call(None)],
        )

    def test_direct_pdf_export_locks_dialog_filter_and_extension(self):
        window = self.create_window()
        window.extracted_questions.append({"title": "测试题"})

        export_thread = Mock()
        progress_dialog = Mock()
        with tempfile.TemporaryDirectory() as temp_dir:
            window.config["default_export_dir"] = temp_dir
            with (
                patch(
                    "ui.main_window.QFileDialog.getSaveFileName",
                    return_value=(os.path.join(temp_dir, "题库"), "PDF 文件 (*.pdf)"),
                ) as get_save_file_name,
                patch("ui.main_window.QProgressDialog", return_value=progress_dialog),
                patch("ui.main_window.ExportThread", return_value=export_thread) as export_cls,
            ):
                window.export_basic_questions("PDF")

        self.assertEqual(
            get_save_file_name.call_args.args[3],
            "PDF 文件 (*.pdf)",
        )
        self.assertTrue(export_cls.call_args.args[1].endswith(".pdf"))
        self.assertEqual(export_cls.call_args.args[2], "PDF 文件 (*.pdf)")

    def test_external_browser_button_opens_current_url(self):
        window = self.create_window()
        with (
            patch.object(
                window.browser,
                "url",
                return_value=QUrl("https://www.cctrcloud.net/practice/login.html"),
            ),
            patch("ui.main_window.QDesktopServices.openUrl", return_value=True) as open_url,
        ):
            window.browser_shell.btn_external.click()

        open_url.assert_called_once_with(
            QUrl("https://www.cctrcloud.net/practice/login.html")
        )

    def test_clearing_questions_keeps_running_ai_worker_referenced_until_finished(self):
        window = self.create_window()
        worker = Mock()
        worker.isRunning.return_value = True
        key = (window.ai_session_id, 0)
        window.pending_ai_workers[key] = worker
        window._live_ai_workers[key] = worker
        window.extracted_questions.append({"title": "待补全题"})

        window.clear_extracted_questions()

        self.assertNotIn(key, window.pending_ai_workers)
        self.assertIn(key, window._live_ai_workers)
        window._cleanup_ai_fill_worker(key)
        self.assertNotIn(key, window._live_ai_workers)
        worker.deleteLater.assert_called_once_with()

    def test_close_event_requests_running_ai_workers_before_destroying_window(self):
        window = self.create_window()
        worker = Mock()
        worker.isRunning.return_value = True
        window._live_ai_workers[(window.ai_session_id, 0)] = worker

        event = QCloseEvent()
        with patch("ui.main_window.QTimer.singleShot") as schedule:
            window.closeEvent(event)

        self.assertFalse(event.isAccepted())
        worker.requestInterruption.assert_called_once_with()
        self.assertTrue(window._close_after_ai_workers)
        schedule.assert_called_once()

        worker.isRunning.return_value = False
        window._close_after_ai_workers = False
        window.close()

    def test_save_config_never_persists_ai_key(self):
        with tempfile.TemporaryDirectory() as temp_dir:
            config_file = os.path.join(temp_dir, "config.json")
            with patch.object(config_settings, "CONFIG_FILE", config_file):
                config_settings.save_config(
                    {"ai_api_key": "secret-key", "ai_key_saved": True, "value": 1}
                )
            with open(config_file, "r", encoding="utf-8") as handle:
                saved = json.load(handle)

        self.assertNotIn("ai_api_key", saved)
        self.assertTrue(saved["ai_key_saved"])

    def test_settings_open_does_not_fetch_models_without_explicit_click(self):
        config = {
            "default_export_dir": tempfile.gettempdir(),
            "default_filename_prefix": "题库",
            "yunkao_user": "",
            "ai_provider": "custom",
            "ai_base_url": "https://api.example.com/v1",
            "ai_model": "existing-model",
            "ai_api_key": "test-key",
        }
        with (
            patch("ui.settings_dialog.load_config", return_value=config),
            patch("ui.settings_dialog.keyring.get_password", return_value=None),
        ):
            dialog = SettingsDialog()
            self.addCleanup(dialog.close)
            with patch.object(dialog.network_manager, "get") as get_models:
                self.app.processEvents()
                self.assertFalse(get_models.called)

    def test_version_marker_is_semantic_and_visible_in_settings(self):
        self.assertRegex(APP_VERSION, r"^\d+\.\d+\.\d+$")
        self.assertEqual(len(APP_VERSION_TUPLE), 4)
        self.assertEqual(APP_VERSION_TUPLE[-1], 0)

        with (
            patch("ui.settings_dialog.load_config", return_value={}),
            patch("ui.settings_dialog.keyring.get_password", return_value=None),
        ):
            dialog = SettingsDialog()
            self.addCleanup(dialog.close)

        self.assertIn(APP_RELEASE, dialog.windowTitle())
        self.assertIn(APP_RELEASE, dialog.lbl_brand_subtitle.text())

    def test_overlay_expands_to_show_the_complete_action_row(self):
        window = self.create_window()
        overlay = window.overlay
        window.show()
        self.app.processEvents()
        overlay._refresh_expanded_size()
        self.app.processEvents()

        action_bottom = overlay.btn_export.mapTo(
            overlay,
            overlay.btn_export.rect().bottomRight(),
        ).y()
        self.assertGreaterEqual(
            overlay.height(),
            overlay.MIN_EXPANDED_HEIGHT,
        )
        self.assertLess(action_bottom, overlay.contentsRect().bottom())

        overlay.set_progress_text(
            "当前进度：正在处理包含图片选项和较长题目说明的练习内容"
        )
        overlay.set_mini_status(
            "题目内容正在准备，请稍候，完成后即可导出练习版文件"
        )
        self.app.processEvents()

        expanded_action_bottom = overlay.btn_export.mapTo(
            overlay,
            overlay.btn_export.rect().bottomRight(),
        ).y()
        self.assertLess(
            expanded_action_bottom,
            overlay.contentsRect().bottom(),
        )

    def test_settings_save_local_password_and_custom_api(self):
        with tempfile.TemporaryDirectory() as export_dir:
            config = {
                "default_export_dir": export_dir,
                "default_filename_prefix": "题库",
                "yunkao_user": "",
                "yunkao_remember_password": True,
                "ai_provider": "openai",
                "ai_base_url": "https://api.openai.com/v1",
                "ai_model": "gpt-4o-mini",
                "ai_api_key": "",
            }
            with (
                patch("ui.settings_dialog.load_config", return_value=config.copy()),
                patch("ui.settings_dialog.save_config") as save_config,
                patch("ui.settings_dialog.keyring.get_password", return_value=None),
                patch("ui.settings_dialog.keyring.set_password") as set_password,
            ):
                dialog = SettingsDialog()
                self.addCleanup(dialog.close)

                self.assertEqual(dialog.btn_toggle_yunkao_pwd.text(), "显示")
                dialog.btn_toggle_yunkao_pwd.setChecked(True)
                self.assertEqual(
                    dialog.txt_yunkao_pwd.echoMode(),
                    QLineEdit.Normal,
                )
                self.assertEqual(dialog.btn_toggle_yunkao_pwd.text(), "隐藏")
                dialog.txt_yunkao_user.setText("20260002")
                dialog.txt_yunkao_pwd.setText("local-secret")
                dialog.chk_remember_pwd.setChecked(True)
                dialog.txt_ai_url.setText("https://api.example.com/v1")
                dialog.txt_ai_model.setText("example-model")
                dialog.txt_ai_key.setText("example-key")
                dialog.save_settings()

            self.assertIn(
                call(
                    "YunKaoDesktop",
                    f"{HARDCODED_SCHOOL_CODE}_20260002",
                    "local-secret",
                ),
                set_password.call_args_list,
            )
            self.assertIn(
                call("YunKaoDesktop/AI", "openai", "example-key"),
                set_password.call_args_list,
            )
            saved = save_config.call_args.args[0]
            self.assertEqual(saved["yunkao_user"], "20260002")
            self.assertEqual(saved["ai_base_url"], "https://api.example.com/v1")
            self.assertEqual(saved["ai_model"], "example-model")
            self.assertNotIn("ai_api_key", saved)
            self.assertTrue(saved["ai_key_saved"])

    def test_custom_api_fetches_selectable_model_list(self):
        self.assertEqual(
            extract_model_ids({"data": [{"id": "model-a"}, {"id": "model-b"}]}),
            ["model-a", "model-b"],
        )
        self.assertEqual(
            extract_model_ids({"models": [{"name": "model-c"}, "model-d"]}),
            ["model-c", "model-d"],
        )

        with tempfile.TemporaryDirectory() as export_dir:
            config = {
                "default_export_dir": export_dir,
                "default_filename_prefix": "题库",
                "yunkao_user": "",
                "ai_provider": "custom",
                "ai_base_url": "https://api.example.com/v1/",
                "ai_model": "existing-model",
                "ai_api_key": "test-key",
            }
            with (
                patch("ui.settings_dialog.load_config", return_value=config),
                patch("ui.settings_dialog.keyring.get_password", return_value=None),
            ):
                dialog = SettingsDialog()
                self.addCleanup(dialog.close)

            self.assertEqual(dialog.btn_fetch_models.text(), "查询模型")
            self.assertIn("AI 生成内容可能不准确", dialog.lbl_ai_warning.text())
            reply = Mock()
            reply.finished = Mock()
            reply.finished.connect = Mock()
            with patch.object(dialog.network_manager, "get", return_value=reply) as get:
                dialog.fetch_models()

            request = get.call_args.args[0]
            self.assertEqual(
                request.url().toString(),
                "https://api.example.com/v1/models",
            )
            self.assertEqual(bytes(request.rawHeader("Authorization")), b"Bearer test-key")

            dialog._populate_models(["model-a", "model-b"])
            self.assertEqual(dialog.cmb_ai_model.count(), 2)
            self.assertEqual(dialog.cmb_ai_model.itemText(0), "model-a")

    def test_docx_marks_only_ai_generated_content(self):
        from docx import Document

        questions = [
            {
                "title": "普通题",
                "options": ["A. 正确"],
                "answer": "A",
                "answer_source": "dom",
                "analysis": "网页解析",
                "analysis_source": "dom",
            },
            {
                "title": "待补全题",
                "options": ["A. 正确", "B. 错误"],
                "answer": "B",
                "answer_source": "ai",
                "answer_confidence": 0.86,
                "analysis": "模型解析\n（AI生成）",
                "analysis_source": "ai",
            },
        ]

        with tempfile.TemporaryDirectory() as temp_dir:
            file_path = os.path.join(temp_dir, "ai-marker.docx")
            export_to_docx(questions, file_path)
            paragraphs = [paragraph.text for paragraph in Document(file_path).paragraphs]

        ordinary_answer = next(text for text in paragraphs if text.startswith("[答案]:"))
        ai_answer = next(text for text in paragraphs if text.startswith("[答案 · AI生成"))
        ai_analysis = next(text for text in paragraphs if text.startswith("[解析 · AI生成]"))
        self.assertNotIn("AI生成", ordinary_answer)
        self.assertIn("置信度 0.86", ai_answer)
        self.assertEqual(ai_analysis.count("AI生成"), 1)

    def test_html_export_renders_math_cleans_answer_and_supports_practice(self):
        from modules.exporter import build_export_html

        svg = "data:image/svg+xml;charset=utf8,%3Csvg%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%2F%3E"
        questions = [
            {
                "title": f"已知![img]<{svg}|align:-5px|w:32px|h:20px>，求解。",
                "question_type": "计算题",
                "options": [],
                "answer": "答案：(1)   结果为 2      (3分)",
                "answer_source": "ai",
                "answer_confidence": 0.9,
            },
            {
                "title": "下列正确的是<script>",
                "question_type": "单选题",
                "options": ["A. 甲", "B. 乙", "C. 丙", "D. 丁"],
                "answer": "A",
            },
        ]

        html_text = build_export_html(questions, include_answers=True)
        self.assertIn('class="math"', html_text)
        self.assertIn("width:2.000em", html_text)
        self.assertIn("vertical-align:-0.312em", html_text)
        self.assertNotIn("答案：(1)", html_text)
        self.assertIn('<span class="score">3 分</span>', html_text)
        self.assertIn("下列正确的是&lt;script&gt;", html_text)
        self.assertIn("opts cols-4", html_text)
        self.assertIn("AI 生成 · 置信度 90%", html_text)
        self.assertIn('<body class="mode-answer">', html_text)

        practice = build_export_html(questions, include_answers=False)
        self.assertIn('<body class="mode-practice">', practice)
        self.assertIn("--lines:8", practice)
        self.assertIn("参考答案与解析", practice)

    def test_html_export_handles_choice_judgment_fill_and_section_order(self):
        from modules.exporter import build_export_html

        questions = [
            {"title": "简述作用。", "question_type": "简答题", "options": [], "answer": "略"},
            {"title": "f0=______，B=______。", "question_type": "填空题", "options": [],
             "answer": "31.8MHz；318KHz"},
            {"title": "LC 回路谐振时呈纯阻性。", "question_type": "判断题",
             "options": ["A. 对", "B. 错"], "answer": "对"},
            {"title": "以下属于非线性电路功能的有（    ）。", "question_type": "多选题",
             "options": ["A. 调幅", "B. 检波", "C. 线性放大"], "answer": "AB"},
            {"title": "无答案题（  ）", "question_type": "单选题", "options": ["A. 甲", "B. 乙"], "answer": ""},
            {"title": "看图![img]<images/a.png>", "question_type": "单选题", "options": ["A. 1", "B. 2"], "answer": "A"},
        ]
        html_text = build_export_html(questions, image_cache={"images/a.png": None})
        order = [html_text.index(f'<span class="sec-name">{name}</span>') for name in ("单选题", "多选题", "判断题", "填空题", "简答题")]
        self.assertEqual(order, sorted(order))
        self.assertIn('<span class="fill">31.8MHz</span>', html_text)
        self.assertIn('<span class="fill">318KHz</span>', html_text)
        self.assertIn('（<span class="fill">AB</span>）', html_text)
        self.assertIn('（<span class="fill">√</span>）', html_text)
        self.assertEqual(html_text.count('<li class="correct">'), 4)
        self.assertIn("暂无答案", html_text)
        self.assertIn("图片加载失败", html_text)
        # 选择、判断、带横线的填空不出作答区，简答题才有
        self.assertEqual(html_text.count('class="work"'), 1)
        # 练习版打印时，屏幕上展开过的答案也必须隐藏
        print_css = html_text[html_text.index("@media print"):]
        self.assertIn("body.mode-practice .q.open .fill { visibility:hidden; }", print_css)
        self.assertIn("body.mode-practice .q.open .opts li.correct::after { content:none; }", print_css)

    def test_html_export_keeps_code_indent_numbered_blanks_and_labelled_answers(self):
        from modules.exporter import build_export_html

        questions = [
            {"title": "输出结果是（ ）。\ndef f(n):\n    if n <= 1:\n        return 1\n    return n * f(n - 1)",
             "question_type": "单选题", "options": ["A. 24", "B. 120"], "answer": "B"},
            {"title": "Learning is like ___1___ a house with a strong ___2___.", "question_type": "完形填空",
             "options": [], "answer": "building；foundation"},
            {"title": "加速度大小为（    ）。", "question_type": "单选题",
             "options": ["A. g sinθ", "B. g cosθ"], "answer": "A. g sinθ"},
            {"title": "极小值点 x = ____，拐点为 ____。", "question_type": "填空题", "options": [], "answer": "1  (0,0)"},
            {"title": "离散系统差分方程为2y(n)+y(n-1)=x(n)，求H(z)。", "question_type": "计算题", "options": [],
             "answer": "(1)    H(z) = 1/(2+z^-1)      (3分)"},
        ]
        html_text = build_export_html(questions)
        self.assertIn('<span class="code">def f(n):\n    if n &lt;= 1:\n        return 1', html_text)
        self.assertIn('<sup class="bno">1</sup>', html_text)
        self.assertIn('<span class="fill">foundation</span>', html_text)
        self.assertIn('（<span class="fill">A</span>）', html_text)
        self.assertIn('<li class="correct">A. g sinθ</li>', html_text)
        self.assertIn('<span class="fill">(0,0)</span>', html_text)
        # 普通文字里网页排版留下的长空格仍然压缩，不会被误判成代码
        self.assertIn("(1) H(z) = 1/(2+z^-1)", html_text)
        self.assertNotIn('class="cover"><div class="kicker"', html_text)

    def test_print_watermark_overlays_content_and_locked_target_fails_fast(self):
        import stat
        from modules import exporter

        html_text = exporter.build_export_html([{"title": "题", "question_type": "单选题", "options": [], "answer": "A"}])
        print_css = html_text[html_text.index("@media print"):]
        self.assertIn(".wm { display:block; position:fixed; inset:0; z-index:50;", print_css)

        with tempfile.TemporaryDirectory() as temp_dir:
            target = os.path.join(temp_dir, "locked.pdf")
            open(target, "wb").close()
            os.chmod(target, stat.S_IREAD)
            try:
                with patch.object(exporter, "export_to_html") as html_export, \
                        patch.object(exporter, "_convert_docx_with_office") as office:
                    with self.assertRaisesRegex(RuntimeError, "请先在其他软件中关闭"):
                        exporter.export_to_pdf([], target)
                html_export.assert_not_called()
                office.assert_not_called()
            finally:
                os.chmod(target, stat.S_IWRITE | stat.S_IREAD)

    def test_ai_answers_are_aligned_with_original_format_on_export(self):
        from modules.answer_format import normalize_answer
        from modules.exporter import build_export_html

        cases = [
            ({"question_type": "单选题", "options": ["A. g sinθ", "B. g cosθ"]}, "答案：A. g sinθ", "A"),
            ({"question_type": "多选题", "options": ["A. 甲", "B. 乙", "C. 丙", "D. 丁"]}, "A、C、D", "ACD"),
            ({"question_type": "判断题", "options": ["A. 对", "B. 错"]}, "错误", "错"),
            ({"question_type": "判断题", "options": ["A. 对", "B. 错"]}, "B", "错"),
            ({"question_type": "填空题", "options": []}, "0.5; 0.25", "0.5；0.25"),
            ({"question_type": "填空题", "options": []}, "(1) 消去 (2) 乙烯", "消去；乙烯"),
            ({"question_type": "计算题", "options": []}, "答案：f0=465kHz", "f0=465kHz"),
        ]
        for question, raw, expected in cases:
            self.assertEqual(normalize_answer(question, raw), expected, raw)

        questions = [
            {"title": "下列属于矢量的是（ ）", "question_type": "多选题", "options": ["A. 速度", "B. 功", "C. 动量"],
             "answer": "A. 速度；C. 动量", "answer_source": "ai", "answer_confidence": 0.74},
            {"title": "工作频率 ____，带宽 ____。", "question_type": "填空题", "options": [],
             "answer": "(1) 31.8MHz (2) 318KHz", "answer_source": "ai", "answer_confidence": 0.6},
            {"title": "苯分子键长相等。（ ）", "question_type": "判断题", "options": ["√", "×"], "answer": "√"},
            # 平台原始答案不改动
            {"title": "原题", "question_type": "单选题", "options": ["A. 甲", "B. 乙"], "answer": "答案：A. 甲"},
        ]
        html_text = build_export_html(questions)
        self.assertIn("（<span class=\"fill\">AC</span>）", html_text)
        self.assertIn('<span class="fill">31.8MHz</span>', html_text)
        self.assertIn('<span class="fill">318KHz</span>', html_text)
        self.assertEqual(html_text.count('class="ai-note"'), 2)
        self.assertIn('<li class="correct symbol">√</li>', html_text)
        self.assertEqual(questions[0]["answer"], "A. 速度；C. 动量")

    def test_word_paste_junk_is_dropped_by_parser_and_exporter(self):
        from bs4 import BeautifulSoup
        from modules.answer_format import align_ai_answers
        from modules.exporter import build_export_html
        from modules.question_parser import extract_rich_text

        html = ('<div><!--[if gte mso 9]><xml><o:TargetScreenSize>800x600</o:TargetScreenSize></xml><![endif]-->'
                '<style>table.MsoNormalTable{mso-style-name:普通表格;}</style><!--StartFragment-->'
                '(1)信息码为0100，求HDB3码。<br>(2)求信息码。<!--EndFragment--></div>')
        self.assertEqual(extract_rich_text(BeautifulSoup(html, "html.parser").div), "(1)信息码为0100，求HDB3码。\n(2)求信息码。")

        saved = {"title": "[if gte mso 9]><xml>\n <w:View>Normal</w:View>\n</xml><![endif][if gte mso 10]>\n<style>\n"
                          " table.MsoNormalTable{mso-style-name:普通表格;}\n</style>\n<![endif]StartFragment\n"
                          "(1)信息码为0100，求HDB3码。\nEndFragment",
                 "question_type": "计算题", "options": [], "answer": "0+1 000+1"}
        self.assertEqual(align_ai_answers([saved])[0]["title"].strip(), "(1)信息码为0100，求HDB3码。")
        html_text = build_export_html([saved])
        self.assertNotIn("mso", html_text.split("<main", 1)[-1])
        self.assertIn('class="q kind-open keep"', html_text)

    def test_pdf_browser_override_and_missing_browser(self):
        from modules import exporter

        with tempfile.TemporaryDirectory() as temp_dir:
            fake = os.path.join(temp_dir, "msedge.exe")
            open(fake, "wb").close()
            with patch.dict(os.environ, {"YUNKAO_PDF_BROWSER": fake}):
                self.assertEqual(exporter.find_pdf_browser(), fake)
            with patch.dict(os.environ, {"YUNKAO_PDF_BROWSER": os.path.join(temp_dir, "none.exe")}):
                self.assertIsNone(exporter.find_pdf_browser())
                with self.assertRaisesRegex(RuntimeError, "未找到 Microsoft Edge"):
                    exporter.export_to_pdf([], os.path.join(temp_dir, "x.pdf"), engine="browser")

    def test_pdf_auto_engine_falls_back_to_office_when_browser_fails(self):
        from modules import exporter

        questions = [{"title": "题目", "question_type": "计算题", "options": [], "answer": "1"}]
        with tempfile.TemporaryDirectory() as temp_dir, \
                patch.object(exporter, "find_pdf_browsers", return_value=["edge.exe", "chrome.exe"]), \
                patch.object(exporter, "_browser_print_to_pdf", side_effect=RuntimeError("boom")), \
                patch.object(exporter, "fetch_remote_images", return_value={}), \
                patch.object(exporter, "_convert_docx_with_office") as office, \
                patch.object(exporter, "_protect_pdf") as protect:
            exporter.export_to_pdf(questions, os.path.join(temp_dir, "out.pdf"))
        office.assert_called_once()
        protect.assert_called_once()
        self.assertIsNotNone(protect.call_args.args[2])  # Office 路线补 PyMuPDF 水印

    def test_pdf_tries_next_browser_when_edge_prints_nothing(self):
        from modules import exporter

        questions = [{"title": "题目", "question_type": "计算题", "options": [], "answer": "1"}]
        used = []

        def fake_print(browser, html_path, pdf_path, work_dir):
            used.append(browser)
            if browser == "edge.exe":
                raise RuntimeError("浏览器未生成 PDF（退出码 0）")  # Edge 等待更新重启时的表现
            open(pdf_path, "wb").write(b"%PDF-1.4")

        with tempfile.TemporaryDirectory() as temp_dir, \
                patch.object(exporter, "find_pdf_browsers", return_value=["edge.exe", "chrome.exe"]), \
                patch.object(exporter, "_browser_print_to_pdf", side_effect=fake_print), \
                patch.object(exporter, "fetch_remote_images", return_value={}), \
                patch.object(exporter, "_convert_docx_with_office") as office, \
                patch.object(exporter, "_protect_pdf") as protect:
            exporter.export_to_pdf(questions, os.path.join(temp_dir, "out.pdf"))
        self.assertEqual(used, ["edge.exe", "chrome.exe"])
        office.assert_not_called()
        protect.assert_called_once()

    def test_pdf_browser_engine_produces_protected_pdf(self):
        from modules import exporter

        if not exporter.find_pdf_browser():
            self.skipTest("未安装 Edge/Chrome")
        import fitz

        questions = [
            {"title": "求卷积", "question_type": "计算题", "options": [], "answer": "答案：结果 (3分)"},
            {"title": "下列正确的是", "question_type": "单选题", "options": ["A. 甲", "B. 乙"], "answer": "A"},
        ]
        with tempfile.TemporaryDirectory() as temp_dir:
            path = os.path.join(temp_dir, "out.pdf")
            exporter.export_to_pdf(questions, path, include_answers=False, engine="browser")
            doc = fitz.open(path)
            try:
                text = "".join(page.get_text() for page in doc)
                self.assertEqual([row[1] for row in doc.get_toc()], ["单选题", "计算题"])
                links = doc[0].get_links()
                self.assertEqual(len(links), 2)
                for link, (_, name, page) in zip(links, doc.get_toc()):
                    self.assertEqual(link["page"], page - 1)
                    self.assertIn(name, doc[page - 1].get_text())
                self.assertTrue(doc.needs_pass or doc.metadata.get("encryption"))
                self.assertFalse(doc.permissions & fitz.PDF_PERM_MODIFY)
                self.assertTrue(doc.permissions & fitz.PDF_PERM_PRINT)
            finally:
                doc.close()
        self.assertIn("求卷积", text)
        self.assertIn("参考答案与解析", text)

    def test_pdf_directory_follows_thesis_layout_and_stays_clickable(self):
        import fitz
        from modules.exporter import _add_pdf_directory

        names = [f"题型{i}" for i in range(40)] + ["名称特别长的题型" * 8]
        with fitz.open() as doc:
            for i in range(len(names) * 4):
                doc.new_page(width=595, height=842).insert_text((72, 72), f"body {i}")
            _add_pdf_directory(doc, [(1, f"{i + 1}、{name}", name, 5, i * 4, 60) for i, name in enumerate(names)])
            fronts = len(doc) - len(names) * 4
            self.assertEqual(fronts, 2)
            self.assertIn("目　录", doc[0].get_text())
            self.assertNotIn("目　录", doc[1].get_text())
            links = [link for page in doc.pages(0, fronts) for link in page.get_links()]
            self.assertEqual([link["page"] for link in links], [i * 4 + fronts for i in range(len(names))])
            self.assertEqual([row[1] for row in doc.get_toc()], names)
            # 页码右端对齐，长名称不会压到页码。
            words = [w for page in doc.pages(0, fronts) for w in page.get_text("words") if w[4].isdigit() and w[0] > 450]
            self.assertEqual([int(w[4]) for w in words], [i * 4 + 1 for i in range(len(names))])
            self.assertLess(max(w[2] for w in words) - min(w[2] for w in words), 0.5)
            self.assertIn(f"body {4 * 3}", doc[links[3]["page"]].get_text())
            self.assertEqual((doc[1].get_label(), doc[fronts].get_label()), ("II", "1"))

    def test_chapters_are_ordered_by_number_and_shared_by_every_question_type(self):
        from modules.exporter import cn_number, group_questions_by_type, outline_sections, plan_chapters

        def make(kind, chapter, title="", course="材科基A_正考练习1"):
            return {"title": title or f"{kind}{chapter}", "question_type": kind, "chapter": chapter, "course": course,
                    "options": [], "answer": "答"}

        def order(*chapters):
            return [name for _, name in sorted(plan_chapters([make("问答题", c) for c in chapters]).values())]

        self.assertEqual(order("综合测试十", "扩散", "综合测试三", "", "综合测试一", "综合测试十二"),
                         ["综合测试一", "综合测试三", "综合测试十", "综合测试十二", "扩散", "未标注章节"])
        self.assertEqual(order("第10章 相图", "第2章 缺陷", "第二十一章 高分子"), ["第2章 缺陷", "第10章 相图", "第二十一章 高分子"])
        self.assertEqual(order("3.10 甲", "3.2 乙"), ["3.2 乙", "3.10 甲"])
        # 这些开头不是序号，保持出现顺序。
        self.assertEqual(order("铁碳相图", "三元合金相图", "二元合金相图", "3D打印"), ["铁碳相图", "三元合金相图", "二元合金相图", "3D打印"])
        self.assertEqual(plan_chapters([make("问答题", "绪论"), make("计算题", "绪论")]), {})
        self.assertEqual([cn_number(n) for n in (1, 10, 11, 20, 35, 100)], ["一", "十", "十一", "二十", "三十五", "100"])

        questions = [make("名词解释", "扩散"), make("问答题", "测试二"), make("问答题", "扩散"), make("名词解释", "测试一")]
        outline = outline_sections(group_questions_by_type(questions), questions)
        self.assertEqual([[c for c, _ in chapters] for _, _, chapters in outline], [["扩散", "测试一"], ["扩散", "测试二"]])
        self.assertEqual(sum(len(items) for _, items, _ in outline), 4)

    def test_every_layout_shows_chapters_and_the_directory_jumps_to_them(self):
        from docx import Document
        import fitz
        from modules import exporter

        def make(kind, chapter, n):
            return {"title": f"{kind}{chapter}第{n}问", "question_type": kind, "chapter": chapter, "course": "课",
                    "options": [], "answer": "较长的答案" * 30, "analysis": ""}

        questions = [make(kind, chapter, n) for n in range(6) for kind in ("名词解释", "问答题") for chapter in ("扩散", "测试二", "测试一")]
        with tempfile.TemporaryDirectory() as temp_dir:
            path = os.path.join(temp_dir, "a.docx")
            exporter.export_to_docx(questions, path)
            lines = [p.text for p in Document(path).paragraphs]
            heads = [line for line in lines if line.startswith("（")]
            self.assertEqual(heads, ["（一）扩散（共 6 题）", "（二）测试一（共 6 题）", "（三）测试二（共 6 题）"] * 2)
            self.assertLess(lines.index("7. 名词解释测试一第0问"), lines.index("13. 名词解释测试二第0问"))
            if not exporter.find_pdf_browser():
                self.skipTest("未安装 Edge/Chrome")
            for answers in (True, False):
                pdf = os.path.join(temp_dir, f"{answers}.pdf")
                exporter.export_to_pdf(questions, pdf, include_answers=answers, engine="browser")
                with fitz.open(pdf) as doc:
                    toc = doc.get_toc()
                    self.assertEqual([row[:2] for row in toc], [[1, "名词解释"], [2, "扩散"], [2, "测试一"], [2, "测试二"],
                                                                [1, "问答题"], [2, "扩散"], [2, "测试一"], [2, "测试二"]])
                    kind = ""
                    for link, (level, name, page) in zip(doc[0].get_links(), toc, strict=True):
                        kind = name if level == 1 else kind
                        text = doc[page - 1].get_text()
                        self.assertEqual(link["page"], page - 1)
                        self.assertIn(name if level == 1 else f"{kind}{name}第0问", text)

    def test_practice_export_hides_answers_and_uses_compact_spacing(self):
        from docx import Document

        questions = [
            {
                "title": "下列说法正确的是？",
                "question_type": "单选题",
                "options": ["A. 甲", "B. 乙"],
                "answer": "A",
                "analysis": "因为甲正确。",
            },
            {
                "title": "请简述测试的作用。",
                "question_type": "简答题",
                "options": [],
                "answer": "验证软件质量。",
                "analysis": "围绕验证展开。",
            },
        ]

        self.assertEqual(get_practice_line_count(questions[0]), 1)
        self.assertEqual(get_practice_line_count(questions[1]), 3)

        with tempfile.TemporaryDirectory() as temp_dir:
            docx_path = os.path.join(temp_dir, "practice.docx")
            markdown_path = os.path.join(temp_dir, "practice.md")
            txt_path = os.path.join(temp_dir, "practice.txt")

            export_to_docx(questions, docx_path, include_answers=False)
            export_to_markdown(questions, markdown_path, include_answers=False)
            export_to_txt(questions, txt_path, include_answers=False)

            document = Document(docx_path)
            docx_paragraphs = [
                paragraph.text for paragraph in document.paragraphs
            ]
            docx_text = "\n".join(docx_paragraphs)
            with open(markdown_path, "r", encoding="utf-8") as handle:
                markdown_text = handle.read()
            with open(txt_path, "r", encoding="utf-8") as handle:
                txt_text = handle.read()

        # 标准版式的练习版 Word 在末尾附「参考答案与解析」，正文里仍不能出现答案
        docx_body, _, docx_key = docx_text.partition("参考答案与解析")
        self.assertIn("验证软件质量", docx_key)
        self.assertIn("因为甲正确", docx_key)

        for exported_text in (docx_body, markdown_text, txt_text):
            self.assertNotIn("因为甲正确", exported_text)
            self.assertNotIn("验证软件质量", exported_text)
            self.assertNotIn("围绕验证展开", exported_text)
            self.assertIn("作答区", exported_text)

        self.assertIn("题库练习版", markdown_text)
        self.assertIn("题库练习版", txt_text)
        self.assertEqual(markdown_text.count("> ___"), 4)
        self.assertEqual(txt_text.count("  ___"), 4)
        self.assertNotIn("-" * 40, docx_paragraphs)
        self.assertNotIn("\n---\n", markdown_text)
        self.assertNotIn("-" * 30, txt_text)

    def test_docx_anti_resale_notice_only_appears_once(self):
        from docx import Document

        questions = [
            {
                "title": f"测试题 {index}",
                "question_type": "单选题",
                "options": ["A. 正确", "B. 错误"],
                "answer": "A",
            }
            for index in range(12)
        ]

        with tempfile.TemporaryDirectory() as temp_dir:
            file_path = os.path.join(temp_dir, "notice-frequency.docx")
            export_to_docx(questions, file_path, watermark=False)
            document = Document(file_path)
            document_text = "\n".join(
                paragraph.text for paragraph in document.paragraphs
            )

        self.assertEqual(
            document_text.count("本资料由云考助手免费生成，禁止倒卖。"),
            1,
        )

    def test_practice_mode_toggle_updates_persisted_config(self):
        window = self.create_window()
        window.config["export_without_answers"] = False
        window.overlay.chk_practice_export.blockSignals(True)
        window.overlay.chk_practice_export.setChecked(False)
        window.overlay.chk_practice_export.blockSignals(False)

        with patch("ui.main_window.save_config") as save_config:
            window.overlay.chk_practice_export.setChecked(True)

        self.assertTrue(window.config["export_without_answers"])
        save_config.assert_called_once()
        self.assertIn("练习版", window.overlay.lbl_status_mini.text())

    def test_auto_fill_always_injects_school_and_user_without_password(self):
        window = self.create_window(current_user="20260003")
        scripts = []

        def capture_script(_page, script, *args):
            scripts.append(script)

        with (
            patch.object(
                QWebEngineView,
                "url",
                return_value=QUrl("https://www.cctrcloud.net/practice/login.html"),
            ),
            patch("ui.main_window.keyring.get_password", return_value=None),
            patch.object(QWebEnginePage, "runJavaScript", new=capture_script),
        ):
            window.trigger_auto_fill()

        self.assertEqual(len(scripts), 1)
        self.assertIn(HARDCODED_SCHOOL_CODE, scripts[0])
        self.assertIn("20260003", scripts[0])

    def test_auto_fill_with_empty_account_never_injects_local_user(self):
        window = self.create_window(current_user="")
        scripts = []

        def capture_script(_page, script, *args):
            scripts.append(script)

        with (
            patch.object(
                QWebEngineView,
                "url",
                return_value=QUrl("https://www.cctrcloud.net/practice/login.html"),
            ),
            patch("ui.main_window.keyring.get_password", return_value=None),
            patch.object(QWebEnginePage, "runJavaScript", new=capture_script),
        ):
            window.trigger_auto_fill()

        self.assertEqual(len(scripts), 1)
        self.assertIn(HARDCODED_SCHOOL_CODE, scripts[0])
        self.assertNotIn("local_user", scripts[0])

    def test_config_update_switches_active_student_number(self):
        window = self.create_window(current_user="old-user")
        with patch.object(window, "trigger_auto_fill") as trigger_auto_fill:
            window.update_config({"yunkao_user": "new-user"})

        self.assertEqual(window.current_user, "new-user")
        trigger_auto_fill.assert_called_once_with()

    def test_custom_api_configuration_drives_direct_request(self):
        response = Mock()
        response.raise_for_status.return_value = None
        response.json.return_value = {
            "choices": [
                {
                    "message": {
                        "content": '{"answer":"A","analysis":"解析","confidence":0.9}'
                    }
                }
            ],
            "usage": {"total_tokens": 12},
        }
        config = {
            "ai_provider": "custom",
            "ai_base_url": "https://api.example.com/v1",
            "ai_api_key": "test-key",
            "ai_model": "test-model",
            "ai_supports_images": False,
        }

        with patch("modules.ai_answer.requests.post", return_value=response) as post:
            result = infer_answer_with_ai(
                {"question_type": "单选题", "title": "测试", "options": ["A. 是", "B. 否"]},
                config,
            )

        request = post.call_args
        self.assertEqual(request.args[0], "https://api.example.com/v1/chat/completions")
        self.assertEqual(request.kwargs["headers"]["Authorization"], "Bearer test-key")
        self.assertEqual(request.kwargs["json"]["model"], "test-model")
        self.assertEqual(result["answer"], "A")

    def test_calculate_contained_image_size_preserves_aspect_ratio_when_distorted(self):
        from modules.exporter import calculate_contained_image_size

        w_pt, h_pt = calculate_contained_image_size(29, 18, 420.0, 15.0)
        self.assertAlmostEqual(h_pt, 15.0, places=2)
        self.assertAlmostEqual(w_pt / h_pt, 29 / 18, places=2)

    def test_docx_export_ignores_percentage_width_on_formula_png(self):
        import base64
        from io import BytesIO
        from PIL import Image
        from docx import Document
        from modules.exporter import export_to_docx

        buf = BytesIO()
        Image.new("RGB", (29, 18), color="white").save(buf, format="PNG")
        b64 = base64.b64encode(buf.getvalue()).decode("ascii")
        questions = [{
            "question_type": "计算题",
            "title": f"设基带信号 ![img]<data:image/png;base64,{b64}|w:100%|h:20px> 的频带限制在 10kHz",
            "options": [],
            "answer": f"![img]<data:image/png;base64,{b64}|w:100%|h:20px>",
            "analysis": "",
        }]
        with tempfile.TemporaryDirectory() as temp_dir:
            out_path = os.path.join(temp_dir, "formula.docx")
            export_to_docx(questions, out_path, include_answers=True, watermark=False)
            doc = Document(out_path)
            self.assertGreaterEqual(len(doc.inline_shapes), 2)
            for shape in doc.inline_shapes:
                ratio = shape.width / shape.height
                self.assertAlmostEqual(ratio, 29 / 18, delta=0.1)


if __name__ == "__main__":
    unittest.main()
