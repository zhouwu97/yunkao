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
  return { bridge: context.window.YunKaoBridge, messages, active, receive: context.chrome.webview.receive };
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
