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

function qrDialogFixture() {
  const makeClassList = () => {
    const names = new Set();
    return {
      add: name => names.add(name),
      remove: name => names.delete(name),
      contains: name => names.has(name),
    };
  };
  const makeControl = (id, parentSelector) => ({
    id,
    isConnected: true,
    tabIndex: 0,
    focused: 0,
    attrs: {},
    setAttribute(name, value) { this.attrs[name] = value; },
    focus() { this.focused++; doc.activeElement = this; },
    closest(selector) {
      if (selector === '[inert]') return this.layer?.inert ? this.layer : null;
      return selector === parentSelector ? this : null;
    },
  });
  const settingsModal = { id: 'settings-modal', classList: makeClassList(), inert: false };
  const qrModal = { id: 'qr-modal', classList: makeClassList(), inert: false };
  const appContainer = { inert: false };
  const openSettingsBtn = makeControl('open-settings-btn', null);
  const closeSettingsModal = makeControl('close-settings-modal', '#settings-modal');
  closeSettingsModal.layer = settingsModal;
  const menuSwitch = makeControl('menu-switch', '#settings-modal');
  menuSwitch.layer = settingsModal;
  const closeQrModal = makeControl('close-qr-modal', '#qr-modal');
  closeQrModal.layer = qrModal;
  const doc = {
    activeElement: { id: 'body', closest: () => null },
    addEventListener() {},
  };
  let renderedIp = null;
  let infoResolver = null;
  const context = vm.createContext({
    AbortSignal,
    console,
    document: doc,
    window: {},
    isHost: true,
    lanIp: '192.168.1.10',
    pairingToken: '',
    wifiName: '',
    onlineDevices: 0,
    textReceipts: true,
    pendingText: null,
    liveSyncRunning: false,
    deferredLiveEvents: [],
    qrOpenedFromSettings: false,
    qrModal,
    closeQrModal,
    settingsModal,
    openSettingsBtn,
    closeSettingsModal,
    settingsBody: { scrollTop: 0 },
    appContainer,
    ipSelect: { value: '192.168.1.10' },
    readTimelineJson: () => new Promise(resolve => {
      infoResolver = resolve;
    }),
    updatePairingAddress() {},
    updateStatusText() {},
    renderQrCode: ip => { renderedIp = ip; },
    showToast() {},
  });
  vm.runInContext(
    'const dialogs = [];\n'
    + between('  function showDialog(', '  document.addEventListener(\'keydown\', event => {')
    + between('  let settingsScrollTop = 0;', '  const settingDarkTheme =')
    + between('  function handleIncomingWS(', '  // 4. REST API')
    + between('  async function showQrModal(', '  document.getElementById(\'close-connection-modal\')'),
    context,
  );
  return {
    context, doc, settingsModal, qrModal, appContainer,
    openSettingsBtn, menuSwitch,
    resolveInfo: (token = 'pair-token') => infoResolver({ status: 'ok', pairing_token: token, wifi_name: 'Office' }),
    getRenderedIp: () => renderedIp,
  };
}

test('pairing success closes both QR and settings dialogs even without button focus', async () => {
  const { context, doc, settingsModal, qrModal, appContainer, openSettingsBtn, menuSwitch, resolveInfo, getRenderedIp } = qrDialogFixture();
  context.showSettings();
  assert.equal(settingsModal.classList.contains('open'), true);
  assert.equal(appContainer.inert, true);

  // Simulate browsers where clicking a button does not move document.activeElement.
  doc.activeElement = { id: 'body', closest: () => null };
  const opening = context.showQrModal({ currentTarget: menuSwitch });
  resolveInfo();
  await opening;

  assert.equal(qrModal.classList.contains('open'), true);
  assert.equal(settingsModal.inert, true);
  assert.equal(getRenderedIp(), '192.168.1.10');

  context.handleIncomingWS({ type: 'peer_connected', online_devices: 1 });
  assert.equal(qrModal.classList.contains('open'), false);
  assert.equal(settingsModal.classList.contains('open'), false);
  assert.equal(appContainer.inert, false);
  assert.equal(openSettingsBtn.attrs['aria-expanded'], 'false');
});

test('closing QR manually keeps settings open and ignores later peer_connected', async () => {
  const { context, settingsModal, qrModal, appContainer, menuSwitch, resolveInfo } = qrDialogFixture();
  context.showSettings();
  const opening = context.showQrModal({ currentTarget: menuSwitch });
  resolveInfo();
  await opening;

  context.closeQrCode();
  assert.equal(qrModal.classList.contains('open'), false);
  assert.equal(settingsModal.classList.contains('open'), true);
  assert.equal(settingsModal.inert, false);
  assert.equal(appContainer.inert, true);

  context.handleIncomingWS({ type: 'peer_connected', online_devices: 1 });
  assert.equal(settingsModal.classList.contains('open'), true);
});

test('closing settings while QR info is loading cancels opening the QR dialog', async () => {
  const { context, settingsModal, qrModal, appContainer, menuSwitch, resolveInfo } = qrDialogFixture();
  context.showSettings();
  const opening = context.showQrModal({ currentTarget: menuSwitch });
  context.hideSettings();
  resolveInfo();
  await opening;

  assert.equal(settingsModal.classList.contains('open'), false);
  assert.equal(qrModal.classList.contains('open'), false);
  assert.equal(appContainer.inert, false);
});
