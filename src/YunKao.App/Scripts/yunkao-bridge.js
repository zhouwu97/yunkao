// 融智云考页面桥接器：只由白名单 host 的 C# WebViewService 注入。
(function () {
  "use strict";

  if (window.__yunkaoBridgeInstalled) return;
  window.__yunkaoBridgeInstalled = true;

  const post = (message) => chrome.webview.postMessage(JSON.stringify(message));
  let readyTimer = null;
  let lastMarker = "";

  const QUESTION_ROOT_SELECTOR =
    ".practice_slide_content, .question-content, .exam-item, .exam_question, .subject_item";

  function findActiveQuestionRoot() {
    const practice = document.querySelector("#student_practice_swiper");
    // 虚拟列表重绘时，不能把前一张缓存的题当成当前题。
    if (practice) return practice.querySelector(".swiper-slide-active");
    return document.querySelector(".swiper-slide-active") || document.querySelector(QUESTION_ROOT_SELECTOR);
  }

  function getPageState() {
    const isLogin = !!document.querySelector("input[type='password'], input[name='password'], #password");
    const active = findActiveQuestionRoot();
    return {
      isLogin: isLogin,
      isPractice: !!active,
      url: window.location.href,
      title: document.title
    };
  }

  function readMarker() {
    const current = document.querySelector(".swiper-pagination-current");
    const total = document.querySelector("#swiper-total");
    const active = findActiveQuestionRoot();
    if (!active) return null;

    const content = active.querySelector(".practice_slide_content[data-questionid], .practice_slide_content[data-question-id], .practice_slide_content[data-id]");
    const questionId = active.dataset.questionid || active.dataset.questionId || active.dataset.id
      || content?.dataset?.questionid || content?.dataset?.questionId || content?.dataset?.id || "";
    const currentText = current ? current.textContent.trim() : "";
    const totalText = total ? total.textContent.trim() : "";
    const title = active.querySelector(".practice_slide_title, .title, .txt");
    const titleText = title ? title.textContent.replace(/\s+/g, " ").trim() : "";
    const index = active.dataset.swiperSlideIndex;
    if (index != null && Number(currentText) > 0 && Number(index) + 1 !== Number(currentText)) return null;
    if (!questionId && !titleText && !active.querySelector("img, svg, math")) return null;
    const marker = questionId || `${currentText}/${totalText}|${titleText}`;
    return { marker, questionId, current: currentText, total: totalText };
  }

  function checkPracticeState() {
    const state = getPageState();
    post({ type: "pageState", ...state });
    return state;
  }

  function emitReady() {
    checkPracticeState();
    const state = readMarker();
    if (!state || !state.marker || state.marker === lastMarker) return;
    lastMarker = state.marker;
    post({ type: "questionReady", marker: state.marker, questionId: state.questionId, current: state.current, total: state.total });
  }

  function scheduleReady() {
    if (readyTimer) clearTimeout(readyTimer);
    readyTimer = setTimeout(emitReady, 100);
  }

  function visible(element) {
    if (!element || element.hidden) return false;
    const style = typeof window.getComputedStyle === "function"
      ? window.getComputedStyle(element)
      : element.style;
    if (style && (style.display === "none" || style.visibility === "hidden" || style.opacity === "0")) return false;
    return !element.getClientRects || element.getClientRects().length > 0;
  }

  function isLoadingVisible() {
    const selector = ".loading, .el-loading-mask, .ant-spin-spinning, .swiperDisabled";
    return document.querySelectorAll
      ? Array.from(document.querySelectorAll(selector)).some(visible)
      : visible(document.querySelector(selector));
  }

  function availableButton(selector) {
    const buttons = document.querySelectorAll ? document.querySelectorAll(selector) : [document.querySelector(selector)];
    return Array.from(buttons).find(button => visible(button) && !button.disabled
      && !button.classList?.contains("swiper-button-disabled")
      && button.getAttribute?.("aria-disabled") !== "true");
  }

  function slider() {
    return findActiveQuestionRoot()?.closest?.(".swiper-container, .swiper")?.swiper;
  }

  function nextButton() {
    return availableButton(document.querySelector("#student_practice_swiper")
      ? ".swiper-button-next" : ".swiper-button-next, .next-question, [data-action='next'], button[aria-label*='下一']");
  }

  function next() {
    if (isLoadingVisible() || slider()?.animating) return false;
    const button = nextButton();
    if (!button) return false;
    button.click();
    return true;
  }

  function readChapter(active) {
    const content = active.querySelector("[data-chapterid], [data-chapter-id]") || active;
    const id = (content.dataset?.chapterid || content.dataset?.chapterId
      || active.dataset.chapterid || active.dataset.chapterId || "").trim();
    if (!id || id === "0") return "";
    const options = document.querySelector("#chapter")?.options || [];
    const option = Array.from(options).find(item => item.value === id);
    return option?.textContent.trim() || `章节编号 ${id}`;
  }

  function readQuestion() {
    if (slider()?.animating) return null;
    const state = readMarker();
    const active = state && findActiveQuestionRoot();
    return active ? { ...state, html: active.outerHTML, chapter: readChapter(active),
      course: document.querySelector("#coursename")?.textContent?.trim() || "" } : null;
  }

  // 每轮只操作同一道题。由宿主轮询，暂停或停止后没有遗留定时器继续点击。
  let turn = null;
  const useButtons = new WeakSet();
  function advance(request) {
    const now = Date.now();
    if (turn?.id !== request.id) {
      turn = { id: request.id, started: now, backAt: null, clicks: 0, retryAt: 0 };
    }
    const state = readMarker();
    const swiper = slider();
    if (!state || swiper?.animating) return "waiting";
    const current = Number(state.current);
    const total = Number(state.total);
    const loaded = swiper?.virtual?.slides?.length
      || Number(document.querySelector(".swiper-pagination-total")?.textContent);
    const returning = turn.backAt !== null && current === request.current - 1;
    if (!returning && (state.marker !== request.marker ||
        (request.current > 0 && current > 0 && current !== request.current))) return "moved";
    if (total > 0 && current >= total) return "end";
    if (isLoadingVisible() || now < turn.retryAt) return "waiting";

    // 练习页在倒数第二题的动画结束后追加下一批。总题数和已加载数是两套计数。
    const batch = document.querySelector("#student_practice_swiper") && loaded > 1 && loaded < total;
    if (batch && current === loaded - 1 && now - (turn.backAt ?? turn.started) < 4500)
      return "preloading";
    if (batch && current === loaded) {
      // 到达已加载末题仍未追加时，只回退一次以重新触发页面自身的预加载。
      if (turn.backAt === null && current === request.current && now - turn.started >= 5000) {
        const previous = availableButton(".swiper-button-prev");
        if (previous) {
          turn.backAt = now;
          turn.retryAt = now + 500;
          turn.clicks = 0;
          previous.click();
          return "recovering";
        }
      }
      return "preloading";
    }
    if (turn.clicks >= 3) return "waiting";
    const button = nextButton();
    if (!button) return "waiting";
    // 已渲染的虚拟列表按索引前进一题。保留 transitionEnd，使网页照常追加下一批。
    // 只在首次尝试使用；未切换时由原按钮重试，同一轮绝不同时滑动和点击。
    const canSlide = turn.clicks === 0 && !returning && current > 0 &&
      document.querySelector("#student_practice_swiper") && swiper?.activeIndex === current - 1 &&
      swiper.virtual?.slides?.length > current && swiper.allowSlideNext !== false &&
      !swiper.destroyed && swiper.enabled !== false && !swiper.params?.loop && !useButtons.has(swiper) &&
      typeof swiper.slideTo === "function";
    turn.clicks++;
    turn.retryAt = now + 1500;
    if (canSlide) {
      turn.swiper = swiper;
      try {
        swiper.slideTo(current, 0, true);
        // 零时长切换通常同步完成。题号、活动页和内容都已更新时，不再等宿主轮询。
        if (!swiper.animating && swiper.activeIndex === current) {
          const updated = readMarker();
          if (updated && Number(updated.current) === current + 1 && updated.marker !== state.marker)
            return "moved";
        }
      } catch {
        // 组件可能在回调中重绘，等下一轮先核对题号再决定是否重试。
      }
    } else {
      if (turn.swiper) useButtons.add(turn.swiper);
      button.click();
    }
    return "clicked";
  }

  function setValue(selector, value) {
    const element = document.querySelector(selector);
    if (!element || value === undefined || value === null) return false;
    element.value = value;
    element.dispatchEvent(new Event("input", { bubbles: true }));
    element.dispatchEvent(new Event("change", { bubbles: true }));
    // The current admin login page populates hidden school and encrypted
    // password fields from its blur handlers before submitting the form.
    element.dispatchEvent(new Event("blur", { bubbles: true }));
    return true;
  }

  function fillCredentials(data) {
    if (!data || typeof data !== "object" || !getPageState().isLogin) return;
    if (data.schoolCode) setValue("input[name='user_school'], input[name='schoolinput'], input[name='school'], input[name='schoolCode'], input[name='schoolcode'], #user_school, #schoolinput, #schoolCode, #schoolcode, #school_code, input[placeholder*='学校']", data.schoolCode);
    if (data.user) setValue("input[name='user_name'], input[name='accountnum'], input[name='username'], input[name='user'], input[name='account'], #user_name, #accountnum, #username, input[placeholder*='账号']", data.user);
    if (data.password) setValue("input[name='pwdnum'], input[type='password'], input[name='password'], #pwdnum, #password_hide, #password", data.password);
    post({ type: "credentialsFilled" });
  }

  function isPracticeReady() {
    const state = getPageState();
    return state.isPractice && !state.isLogin;
  }

  function getActiveQuestionHtml() {
    const active = findActiveQuestionRoot();
    return active ? active.outerHTML : "";
  }

  function readMarkerValue() {
    const state = readMarker();
    return state ? state.marker : "";
  }

  window.YunKaoBridge = {
    next,
    readQuestion,
    advance,
    emitReady,
    getPageState,
    checkPracticeState,
    isPracticeReady,
    getActiveQuestionHtml,
    readMarker,
    readMarkerValue
  };
  if (window.chrome?.webview) {
    window.chrome.webview.addEventListener("message", (event) => {
      if (!event.data) return;
      if (event.data.type === "fillCredentials") fillCredentials(event.data);
    });
  }

  const observer = new MutationObserver(scheduleReady);
  const start = () => {
    if (!document.body) return;
    observer.observe(document.body, { childList: true, subtree: true, characterData: true, attributes: true });
    post({ type: "bridgeReady" });
    scheduleReady();
  };
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start, { once: true });
  else start();
})();
