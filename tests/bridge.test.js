const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

function loadBridge(activeSelector, { inactiveFirst = false, loginFields = null, nextButton = null, loadingOverlay = null } = {}) {
  const messages = [];
  const active = {
    dataset: { questionid: 'q-42' },
    outerHTML: `<div class="${activeSelector.slice(1)}">题目</div>`,
    querySelector: () => ({ textContent: '题目' }),
  };
  const document = {
    readyState: 'complete',
    title: '练习',
    body: {},
    querySelector(selector) {
      if (selector.includes('.loading')) return loadingOverlay;
      if (selector.includes('.swiper-button-next')) return nextButton;
      if (loginFields) {
        if (selector.includes('password')) return loginFields.password;
        if (selector.includes('school')) return loginFields.school;
        if (selector.includes('username')) return loginFields.user;
        return null;
      }
      if (selector.includes('password')) return null;
      if (selector === '.swiper-pagination-current') return { textContent: '42' };
      if (selector === '#swiper-total') return { textContent: '100' };
      if (selector === '.swiper-slide-active') return inactiveFirst ? active : null;
      if (inactiveFirst && selector.includes(',')) return { dataset: { id: 'old' }, outerHTML: 'old question', querySelector: () => null };
      if (selector.includes(activeSelector)) return active;
      return null;
    },
  };
  const context = {
    window: {
      location: { href: 'https://www.cctrcloud.net/exam/1' },
      document,
    },
    document,
    chrome: {
      webview: {
        postMessage(message) {
          // WebViewService reads messages through TryGetWebMessageAsString.
          assert.equal(typeof message, 'string', 'WebView2 host must receive a string');
          messages.push(JSON.parse(message));
        },
        addEventListener(type, callback) { this.receive = callback; },
      },
    },
    MutationObserver: class { observe() {} },
    setTimeout(callback) { callback(); return 1; },
    clearTimeout() {},
    Event: class { constructor(type) { this.type = type; } },
  };
  context.window.chrome = context.chrome;
  vm.runInNewContext(
    fs.readFileSync(path.resolve(__dirname, '../src/YunKao.App/Scripts/yunkao-bridge.js'), 'utf8'),
    context);
  return { bridge: context.window.YunKaoBridge, messages, active, receive: context.chrome.webview.receive, context };
}

test('all question operations use the same active root for question-content pages', () => {
  const { bridge, messages, active } = loadBridge('.question-content');

  assert.equal(bridge.isPracticeReady(), true);
  assert.equal(bridge.getActiveQuestionHtml(), active.outerHTML);
  assert.equal(bridge.readMarkerValue(), 'q-42');
  assert.equal(messages.find(message => message.type === 'pageState').isPractice, true);
});

test('exam-item pages also produce the same ready and marker signals', () => {
  const { bridge } = loadBridge('.exam-item');

  assert.equal(bridge.isPracticeReady(), true);
  assert.equal(bridge.readMarkerValue(), 'q-42');
});

test('active swiper slide takes priority over an earlier inactive question', () => {
  const { bridge, active } = loadBridge('.practice_slide_content', { inactiveFirst: true });
  assert.equal(bridge.getActiveQuestionHtml(), active.outerHTML);
  assert.equal(bridge.readMarkerValue(), 'q-42');
});

test('chapter is resolved by active slide id, independent of the selected chapter', () => {
  const { bridge, active, context } = loadBridge('.practice_slide_content', { inactiveFirst: true });
  const query = context.document.querySelector;
  context.document.querySelector = selector => selector === '#coursename' ? { textContent: ' 计算机网络 ' } : selector === '#chapter' ? { options: [
    { value: '650347', textContent: '第1章 概述', selected: true },
    { value: '650348', textContent: ' 第2章物理层 ' },
  ] } : query(selector);
  const content = { dataset: { chapterid: '650348' } };
  active.querySelector = selector => selector.includes('chapter') ? content : null;
  assert.equal(bridge.readQuestion().course, '计算机网络');
  assert.equal(bridge.readQuestion().chapter, '第2章物理层');
  content.dataset.chapterid = '650349';
  assert.equal(bridge.readQuestion().chapter, '章节编号 650349');
  delete content.dataset.chapterid;
  assert.equal(bridge.readQuestion().chapter, '');
  active.dataset.chapterId = '650347';
  assert.equal(bridge.readQuestion().chapter, '第1章 概述');
});

test('school code is filled without clearing an account or password already typed', () => {
  const field = value => ({ value, dispatchEvent() {} });
  const loginFields = { school: field(''), user: field('typed-user'), password: field('typed-password') };
  const { receive, messages } = loadBridge('', { loginFields });
  receive({ data: { type: 'fillCredentials', schoolCode: 'u101441', user: '', password: '' } });
  assert.equal(loginFields.school.value, 'u101441');
  assert.equal(loginFields.user.value, 'typed-user');
  assert.equal(loginFields.password.value, 'typed-password');
  assert.equal(messages.at(-1).type, 'credentialsFilled');
});

test('credential messages cannot fill inputs on a practice page', () => {
  const { receive, messages } = loadBridge('.exam-item');
  receive({ data: { type: 'fillCredentials', schoolCode: 'u101441', user: 'user', password: 'password' } });
  assert.equal(messages.some(message => message.type === 'credentialsFilled'), false);
});

test('next() waits when loading overlay is visible and clicks once hidden', () => {
  let clicked = 0;
  const nextButton = { click() { clicked += 1; }, disabled: false, getAttribute: () => null };
  const loadingOverlay = { style: { display: 'block', visibility: 'visible', opacity: '1' } };
  const { bridge } = loadBridge('.practice_slide_content', { nextButton, loadingOverlay });

  assert.equal(bridge.next(), false);
  assert.equal(clicked, 0);

  loadingOverlay.style.display = 'none';
  assert.equal(bridge.next(), true);
  assert.equal(clicked, 1);
});

test('next() returns false when next button is disabled or aria-disabled', () => {
  let clicked = 0;
  const disabledButton = { click() { clicked += 1; }, disabled: true, getAttribute: () => null };
  const { bridge: bridge1 } = loadBridge('.practice_slide_content', { nextButton: disabledButton });
  assert.equal(bridge1.next(), false);

  const ariaDisabledButton = { click() { clicked += 1; }, disabled: false, getAttribute: (name) => (name === 'aria-disabled' ? 'true' : null) };
  const { bridge: bridge2 } = loadBridge('.practice_slide_content', { nextButton: ariaDisabledButton });
  assert.equal(bridge2.next(), false);
  assert.equal(clicked, 0);
});

function practicePage(current = 44, loaded = 45, total = 62) {
  const { bridge, active, context } = loadBridge('.practice_slide_content');
  const state = { current, loaded, total, now: 0, lockedUntil: 0, clicks: [], absent: false };
  context.Date = { now: () => state.now };
  const slider = { animating: false, virtual: { slides: { get length() { return state.loaded; } } } };
  active.closest = () => ({ swiper: slider });
  const wrapper = {
    querySelector() {
      if (state.absent) return null;
      active.dataset.questionid = 'q-' + state.current;
      active.dataset.swiperSlideIndex = String(state.current - 1);
      active.outerHTML = '<div>question ' + state.current + '</div>';
      return active;
    },
  };
  const button = direction => ({
    classList: { contains: () => direction === 1 && state.current === state.loaded },
    get style() { return { display: state.now < state.lockedUntil ? 'none' : 'block' }; },
    click() {
      state.clicks.push([state.current, direction]);
      state.lockedUntil = state.now + 1000;
      if (!state.ignored) state.current += direction;
    },
  });
  context.document.querySelector = selector => {
    if (selector === '#student_practice_swiper') return wrapper;
    if (selector === '.swiper-pagination-current') return { textContent: String(state.pagination ?? state.current) };
    if (selector === '#swiper-total') return { textContent: String(state.total) };
    if (selector === '.swiper-button-next') return button(1);
    if (selector === '.swiper-button-prev') return button(-1);
    return null;
  };
  const request = n => ({ id: 'turn-' + n, marker: 'q-' + n, current: n });
  return { bridge, state, slider, turn: n => bridge.advance(request(n)) };
}

test('waits on 44 for lazy loading, observes button cooldown and never skips 45 or 46', () => {
  const { bridge, state, slider, turn } = practicePage();
  assert.equal(turn(44), 'preloading');
  state.now = 2900;
  assert.equal(turn(44), 'preloading');
  state.loaded = 60;
  slider.animating = true;
  assert.equal(turn(44), 'waiting');
  assert.equal(bridge.readQuestion(), null);
  slider.animating = false;
  assert.equal(turn(44), 'clicked');
  assert.equal(turn(44), 'moved');
  assert.equal(turn(45), 'waiting');
  state.now += 1100;
  assert.equal(turn(45), 'clicked');
  assert.equal(turn(45), 'moved');
  assert.equal(bridge.readQuestion().marker, 'q-46');
  assert.deepEqual(state.clicks, [[44, 1], [45, 1]]);
});

test('already stuck at 45 recovers once through the preceding slide and waits for 46', () => {
  const { state, turn } = practicePage(45);
  assert.equal(turn(45), 'preloading');
  state.now = 5100;
  assert.equal(turn(45), 'recovering');
  state.now = 6300;
  assert.equal(turn(45), 'preloading');
  state.loaded = 60;
  assert.equal(turn(45), 'clicked');
  state.now += 1600;
  assert.equal(turn(45), 'clicked');
  assert.equal(turn(45), 'moved');
  assert.deepEqual(state.clicks, [[45, -1], [44, 1], [45, 1]]);
});

test('a permanently missing batch does not loop back or click a disabled button', () => {
  const { state, turn } = practicePage(45);
  for (state.now = 0; state.now < 30000; state.now += 200) turn(45);
  assert.deepEqual(state.clicks, [[45, -1], [44, 1]]);
  assert.equal(state.current, 45);
});

test('a completed final batch and transient virtual slide redraws never trigger extra clicks', () => {
  const { bridge, state, turn } = practicePage(45, 45, 45);
  state.absent = true;
  assert.equal(bridge.readQuestion(), null);
  state.absent = false;
  state.pagination = 44;
  assert.equal(bridge.readQuestion(), null);
  state.pagination = 45;
  assert.equal(turn(45), 'end');
  assert.deepEqual(state.clicks, []);
});

test('loaded slides advance one by one with callbacks and wait at batch boundaries', () => {
  const { bridge, state, slider, turn } = practicePage(1, 15, 147);
  const saved = [];
  let readyAt = 0;
  slider.activeIndex = 0;
  slider.slideTo = (index, speed, callbacks) => {
    assert.equal(index, state.current);
    assert.ok(index < state.loaded);
    assert.equal(speed, 0);
    assert.equal(callbacks, true);
    slider.activeIndex = index;
    state.current++;
    if (state.current === state.loaded - 1) readyAt = state.now + 300;
  };
  for (let n = 1; n <= state.total; n++) {
    saved.push(bridge.readQuestion().marker);
    if (n === state.total) {
      assert.equal(turn(n), 'end');
      break;
    }
    if (n === state.loaded - 1 && state.loaded < state.total) {
      assert.equal(turn(n), 'preloading');
      state.now = readyAt;
      state.loaded = Math.min(state.loaded + 15, state.total);
    }
    // 切换同步完成时，当前轮就能开始读下一题。
    assert.equal(turn(n), 'moved');
  }
  assert.deepEqual(saved, Array.from({ length: 147 }, (_, i) => 'q-' + (i + 1)));
  assert.deepEqual(state.clicks, []);
  assert.equal(state.now, 9 * 300, 'only new batches required waiting');
});

test('a slide that does not move falls back to the normal button without double advancing', () => {
  const { state, slider, turn } = practicePage(9, 15, 147);
  slider.activeIndex = 8;
  let attempts = 0;
  slider.slideTo = () => { attempts++; };
  assert.equal(turn(9), 'clicked');
  assert.equal(turn(9), 'waiting');
  assert.deepEqual(state.clicks, []);
  state.now = 1600;
  assert.equal(turn(9), 'clicked');
  assert.equal(turn(9), 'moved');
  slider.activeIndex = 9;
  state.now = 2800;
  assert.equal(turn(10), 'clicked');
  assert.equal(attempts, 1);
  assert.deepEqual(state.clicks, [[9, 1], [10, 1]]);
});

test('a delayed redraw, a hidden button or a transition prevents extra slide requests', () => {
  const { state, slider, turn } = practicePage(9, 15, 147);
  slider.activeIndex = 8;
  slider.slideTo = () => { throw Error('already transitioned'); };
  state.lockedUntil = 100;
  assert.equal(turn(9), 'waiting');
  state.now = 150;
  slider.animating = true;
  assert.equal(turn(9), 'waiting');
  slider.animating = false;
  assert.equal(turn(9), 'clicked');
  state.current++;
  state.pagination = 9;
  assert.equal(turn(9), 'waiting');
  state.pagination = 10;
  assert.equal(turn(9), 'moved');
  assert.deepEqual(state.clicks, []);
});

for (const interval of [50, 200]) {
  test(`continuous extraction at ${interval} ms crosses 15, 30, 45 and 60, including one ignored click`, () => {
    const { bridge, state, turn } = practicePage(1, 15, 62);
    const saved = [];
    for (let n = 1; n <= state.total; n++) {
      saved.push(bridge.readQuestion().marker);
      const start = state.now;
      let result;
      do {
        state.now += interval;
        if (n === state.loaded - 1 && state.now - start > 1800) state.loaded = Math.min(state.total, state.loaded + 15);
        state.ignored = n === 45 && !state.clicks.some(([at]) => at === 45);
        result = turn(n);
        assert.ok(state.now - start < 30000, 'timed out at ' + n);
      } while (!['moved', 'end'].includes(result));
      assert.equal(result, n === 62 ? 'end' : 'moved');
    }
    assert.deepEqual(saved, Array.from({ length: 62 }, (_, i) => 'q-' + (i + 1)));
    assert.equal(state.clicks.length, 62);
  });
}
