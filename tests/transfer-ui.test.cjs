const assert = require('node:assert/strict');
const { webcrypto } = require('node:crypto');
const fs = require('node:fs');
const { test } = require('node:test');
const vm = require('node:vm');

const source = fs.readFileSync(require.resolve('../static/js/app.js'), 'utf8');

function between(start, end) {
  const from = source.indexOf(start);
  const to = source.indexOf(end, from);
  assert.ok(from >= 0 && to > from);
  return source.slice(from, to);
}

test('original and compressed links keep legal URL characters in the filename', () => {
  const context = vm.createContext({
    window: { location: { origin: 'http://fixture.local' } },
    authToken: 'fixture',
  });
  vm.runInContext(between('  function protectedAttachmentUrl(', '  let ws = null;'), context);
  const path = '2026-12/record/原稿 #1+50%&.png';
  for (const [makeUrl, directory] of [['protectedFileUrl', 'files'], ['protectedThumbUrl', 'thumbs']]) {
    const raw = context[makeUrl](path, true);
    const url = new URL(raw);
    assert.equal(decodeURIComponent(url.pathname), '/' + directory + '/' + path);
    assert.equal(url.hash, '');
    assert.equal(url.searchParams.get('token'), 'fixture');
  }
});

function textFixture() {
  const sent = [];
  const notices = [];
  const events = {};
  const timers = new Set();
  const input = {
    value: 'draft',
    style: {},
    scrollHeight: 44,
    addEventListener: (name, handler) => { events[name] = handler; },
    dispatchEvent: event => events[event.type](event),
  };
  const context = vm.createContext({
    crypto: webcrypto, Event, input, messageInput: input, INPUT_BASE_H: 44,
    sendBtn: { addEventListener() {}, setAttribute() {}, removeAttribute() {} },
    chatInputBox: null, isMobile: false,
    window: {}, WebSocket: { OPEN: 1 },
    ws: { readyState: 1, send: text => sent.push(JSON.parse(text)) },
    currentDevice: () => 'pc', getDeviceName: () => 'Fixture', deviceKind: () => 'desktop',
    draftRevision: 0, pendingText: null, textReceipts: true,
    liveSyncRunning: true, deferredLiveEvents: [],
    showToast: (...args) => notices.push(args),
    setTimeout: callback => { timers.add(callback); return callback; },
    clearTimeout: callback => timers.delete(callback),
  });
  vm.runInContext(between('  function finishTextSend(', '  async function uploadFiles(')
    + between('  function handleIncomingWS(', '  // 4. REST API'), context);
  return { context, sent, input, events, notices, timers };
}

test('composition candidates and Shift+Enter stay in the input', () => {
  const { events, sent, input } = textFixture();
  for (const composing of [{ isComposing: true }, { keyCode: 229 }, { shiftKey: true }]) {
    events.keydown({ key: 'Enter', ...composing, preventDefault: () => assert.fail('should pass this key through') });
  }
  assert.equal(sent.length, 0);
  assert.equal(input.value, 'draft');
});

test('a missing receipt preserves the draft and a retry uses the original request ID', () => {
  const { context, sent, input, events, notices, timers } = textFixture();
  events.keydown({ key: 'Enter', preventDefault() {} });
  assert.equal(input.value, 'draft');
  const id = sent[0].request_id;
  context.handleIncomingWS({ type: 'text_receipt', request_id: 'another-request', saved: true });
  for (const run of timers) run();
  assert.equal(input.value, 'draft');
  assert.equal(notices.at(-1)[1], true);

  context.sendTextMessage();
  assert.equal(sent[1].request_id, id);
  context.handleIncomingWS({ type: 'text_receipt', request_id: id, saved: true });
  assert.equal(input.value, '');
});

test('a late receipt leaves changes made to the draft after sending', () => {
  const { context, sent, input } = textFixture();
  context.sendTextMessage();
  input.value = 'new draft';
  input.dispatchEvent(new Event('input'));
  context.handleIncomingWS({ type: 'text_receipt', request_id: sent[0].request_id, saved: true });
  assert.equal(input.value, 'new draft');
});

test('attachment copy uses the scoped link and reports an unavailable sharing endpoint', async () => {
  const copied = [];
  const notices = [];
  let response = { ok: true, json: async () => ({ status: 'ok', share_path: '/share/fixture-ticket' }) };
  const context = vm.createContext({
    URL, window: { location: { origin: 'http://fixture.local' } },
    apiFetch: async (uri, options) => {
      assert.equal(uri, '/api/attachment-share');
      assert.equal(JSON.parse(options.body).id, 'record-id');
      return response;
    },
    copyToClipboard: async url => { copied.push(url); return true; },
    showToast: (...args) => notices.push(args),
  });
  vm.runInContext(between('  async function copyAttachmentLink(', '  async function copyMessage('), context);
  await context.copyAttachmentLink('record-id');
  assert.deepEqual(copied, ['http://fixture.local/share/fixture-ticket']);
  response = { ok: false, json: async () => null };
  await context.copyAttachmentLink('record-id');
  assert.equal(copied.length, 1);
  assert.equal(notices.at(-1)[1], true);
});
