'use strict';

const get = (id) => document.getElementById(id);
const home = get('home');
const dialog = get('import-dialog');
const link = get('subscription-url');
const save = get('save-import');
const settingsDialog = get('settings-dialog');
const modeNames = { all: 'Все приложения через VPN', only: 'Только выбранные через VPN', exclude: 'Все, кроме выбранных' };
const siteModeNames = { all: 'Все сайты через VPN', only: 'Только выбранные через VPN', exclude: 'Все, кроме выбранных' };
const themeNames = { rapier: 'Rapier', dark: 'Тёмная', light: 'Светлая', auto:'Как в системе' };
const panelNames = { routing: 'Маршрутизация приложений', sites: 'Маршрутизация сайтов', theme: 'Оформление', subscription: 'Подписка', diagnostics: 'Диагностика', about: 'О программе' };
const serversDialog = get('servers-dialog');
panelNames.startup = 'Автозапуск';
panelNames.network = 'Режим и проверка серверов';
const palettes = { default:'По теме', coral:'Коралл', amber:'Янтарь', ice:'Голубой', lime:'Лайм', aqua:'Бирюза', lilac:'Сирень', pink:'Розовый' };
let profileSignature = '';
let autoChecked = false;
let installedApps = [];
let showingInstalled = false;
let routingSignature = '';
let siteSignature = '';
const stateLabels = {
  disconnected: 'Отключено',
  connecting: 'Подключаем…',
  connected: 'Подключено',
  disconnecting: 'Отключаем…',
  error: 'Не удалось подключить',
};
const themes = Object.keys(themeNames);
let state = { phase: 'disconnected', servers: [], selected: -1 };

const desktop = globalThis.__TAURI__?.core;
function dispatch(action, values = {}) {
  const message = { action, ...values };
  if (desktop) {
    desktop.invoke('handle', {message}).then(receive).catch(reason => {
      receive({error: typeof reason === 'string' ? reason : 'Не удалось выполнить действие.'});
    });
  } else if (globalThis.RapierAndroid) {
    globalThis.RapierAndroid.postMessage(JSON.stringify(message));
  } else if (globalThis.chrome?.webview) {
    globalThis.chrome.webview.postMessage(message);
  } else if (action === 'theme') {
    localStorage.setItem('rapier-theme', values.value);
  } else if (action === 'animations') {
    localStorage.setItem('rapier-animations', String(values.value));
  } else if (action !== 'status') {
    receive({ error: 'Для подключения и импорта открой приложение RapierProxy.' });
  }
}

function selectPage(page) {
  document.body.dataset.page = page;
  window.scrollTo(0, 0);
  for (const button of document.querySelectorAll('nav [data-page]')) {
    const active = button.dataset.page === page;
    get(button.dataset.page).hidden = !active;
    if (active) button.setAttribute('aria-current', 'page');
    else button.removeAttribute('aria-current');
  }
}

function setTheme(theme) {
  const value = themes.includes(theme) ? theme : 'rapier';
  document.documentElement.dataset.theme = value === 'auto'
    ? (state.theme === 'auto' && state.resolvedTheme || (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light')) : value;
  document.querySelector('input[name="theme"][value="' + value + '"]').checked = true;
  get('settings-theme-value').textContent = themeNames[value];
}

function setAnimations(enabled) {
  get('animations').checked = enabled;
  document.documentElement.dataset.motion = enabled ? 'on' : 'off';
}

function normalizeSite(value) {
  const input = value.trim().replace(/^\*\./, '');
  if (!input || input.startsWith('/') || /\s/.test(input)) return '';
  try {
    const url = new URL(input.includes('://') ? input : 'https://' + input);
    if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password) return '';
    const domain = url.hostname.toLowerCase().replace(/\.$/, '');
    return domain.length <= 253 && /^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(domain) ? domain : '';
  } catch {
    return '';
  }
}

function routingHint(busy, fallback) {
  const timing = state.checking ? 'Дождись завершения проверки серверов.'
    : state.importing ? 'Идёт обновление подписки.'
    : busy ? 'Отключи VPN, чтобы изменить правила.' : fallback;
  if (state.routingMode !== 'only' || state.siteMode !== 'only') return timing;
  const scope = desktop || state.platform === 'windows'
    ? 'Весь трафик выбранных приложений и выбранные сайты с поддоменами в любых программах идут через VPN. Остальное идёт напрямую.'
    : 'Через VPN идут только выбранные сайты внутри выбранных приложений. Остальное идёт напрямую.';
  return scope + ' ' + timing;
}

function renderSites() {
  const mode = Object.prototype.hasOwnProperty.call(siteModeNames, state.siteMode) ? state.siteMode : 'all';
  const sites = state.routingSites || [];
  const busy = Boolean(state.checking || state.importing || !['disconnected', 'error'].includes(state.phase));
  get('settings-sites-value').textContent = siteModeNames[mode];
  get('site-modes').disabled = busy;
  get('site-add').disabled = busy;
  get('site-input').disabled = busy;
  get('sites-hint').textContent = routingHint(busy, 'Правила действуют для домена и его поддоменов при следующем подключении VPN.');
  get('site-list-area').hidden = mode === 'all';
  get('site-empty').hidden = Boolean(sites.length);
  document.querySelector('input[name="site-mode"][value="' + mode + '"]').checked = true;
  const signature = JSON.stringify([sites, busy]);
  if (signature === siteSignature) return;
  siteSignature = signature;
  const list = get('site-list');
  list.replaceChildren();
  for (const domain of sites) {
    const row = document.createElement('div');
    row.className = 'app-row';
    const label = document.createElement('span');
    label.textContent = domain;
    const remove = document.createElement('button');
    remove.type = 'button';
    remove.className = 'icon-action';
    remove.textContent = '×';
    remove.setAttribute('aria-label', 'Убрать ' + domain);
    remove.disabled = busy;
    remove.addEventListener('click', () => dispatch('site-remove', { value: domain }));
    row.append(label, remove);
    list.append(row);
  }
}

function showPanel(panel) {
  get('quick-menu').open = false;
  get('settings-feedback').hidden = true;
  get('panel-title').textContent = panelNames[panel];
  for (const section of settingsDialog.querySelectorAll('[data-panel]')) section.hidden = section.dataset.panel !== panel;
  if (!settingsDialog.open) settingsDialog.showModal();
}

function renderRouting() {
  const mode = Object.prototype.hasOwnProperty.call(modeNames, state.routingMode) ? state.routingMode : 'all';
  const selected = state.routingApps || [];
  const busy = Boolean(state.checking || state.importing || !['disconnected', 'error'].includes(state.phase));
  get('settings-routing-value').textContent = state.tun === false ? 'Локальный прокси · выбор в приложениях' : modeNames[mode];
  get('routing-modes').disabled = busy;
  get('routing-pick').disabled = busy;
  get('routing-hint').textContent = routingHint(busy, 'Правила применяются при следующем подключении VPN.');
  get('routing-apps-area').hidden = mode === 'all';
  get('routing-empty').hidden = Boolean(selected.length);
  get('installed-apps-area').hidden = !showingInstalled;
  document.querySelector('input[name="routing-mode"][value="' + mode + '"]').checked = true;
  const query = get('installed-search').value.trim().toLocaleLowerCase('ru');
  const signature = JSON.stringify([selected, busy, showingInstalled, query, installedApps]);
  if (signature === routingSignature) return;
  routingSignature = signature;
  const selectedList = get('routing-selected');
  selectedList.replaceChildren();
  for (const app of selected) {
    const row = document.createElement('div');
    row.className = 'app-row';
    const info = applicationInfo(app);
    const remove = document.createElement('button');
    remove.type = 'button';
    remove.className = 'icon-action';
    remove.textContent = '×';
    remove.setAttribute('aria-label', 'Убрать ' + app.name);
    remove.disabled = busy;
    remove.addEventListener('click', () => dispatch('routing-toggle', { value: app.id }));
    row.append(info, remove);
    selectedList.append(row);
  }
  const list = get('installed-apps');
  list.replaceChildren();
  if (!showingInstalled) return;
  const ids = new Set(selected.map((row) => row.id));
  for (const app of installedApps) {
    if (!(app.name + ' ' + app.id).toLocaleLowerCase('ru').includes(query)) continue;
    const label = document.createElement('label');
    label.className = 'app-row';
    const box = document.createElement('input');
    box.type = 'checkbox';
    box.checked = ids.has(app.id);
    box.disabled = busy;
    box.addEventListener('change', () => dispatch('routing-toggle', { value: app.id }));
    label.append(box, applicationInfo(app));
    list.append(label);
  }
  if (!list.children.length) {
    const empty = document.createElement('p');
    empty.className = 'muted';
    empty.textContent = 'Приложения не найдены.';
    list.append(empty);
  }
}

function applicationInfo(app) {
  const info = document.createElement('span');
  const name = document.createElement('strong');
  const detail = document.createElement('small');
  name.textContent = app.name;
  detail.textContent = app.id;
  info.append(name, detail);
  return info;
}

function bytes(value) {
  if (!value) return '0 Б';
  const index = Math.min(3, Math.floor(Math.log(value) / Math.log(1024)));
  const scaled = value / (1024 ** index);
  const number = new Intl.NumberFormat('ru', { maximumFractionDigits: index === 0 ? 0 : 1 });
  return number.format(scaled) + ' ' + ['Б', 'КБ', 'МБ', 'ГБ'][index];
}

function renderTimer() {
  const seconds = state.startedAt ? Math.max(0, Math.floor((Date.now() - state.startedAt) / 1000)) : 0;
  get('timer').textContent = [Math.floor(seconds / 3600), Math.floor(seconds / 60) % 60, seconds % 60]
    .map((unit) => String(unit).padStart(2, '0')).join(':');
}

function renderServerList() {
  const list = get('server-list');
  const busy = Boolean(state.checking || state.importing || !['disconnected', 'error'].includes(state.phase));
  const signature = JSON.stringify([state.servers, state.selected, busy, state.delays, state.checking]);
  if (list.dataset.signature === signature) return;
  list.dataset.signature = signature;
  list.replaceChildren();
  if (!state.servers.length) {
    get('no-results').hidden = true;
    return;
  }
  ['Автовыбор', ...state.servers].forEach((name, index) => {
    const label = document.createElement('label');
    const radio = document.createElement('input');
    const text = document.createElement('span');
    radio.type = 'radio';
    radio.name = 'server';
    radio.checked = state.selected === index - 1;
    radio.disabled = busy;
    radio.addEventListener('change', () => { serversDialog.close(); dispatch('select', { value: index - 1 }); });
    text.textContent = name;
    label.dataset.name = name.toLocaleLowerCase('ru');
    const icon = get('server-icon').content.firstElementChild.cloneNode(true);
    if (index === 0) icon.querySelector('use').setAttribute('href', '#i-auto');
    label.append(icon, text);
    if (index) {
      const latency = document.createElement('small');
      const ms = state.delays?.[index - 1];
      latency.className = 'latency';
      latency.textContent = ms == null ? state.checking ? 'Замер…' : '—' : ms < 0 ? 'Нет ответа' : ms + ' мс';
      latency.dataset.result = ms == null ? '' : ms < 0 ? 'fail' : 'ok';
      latency.title = 'Задержка HTTPS через сервер';
      label.append(latency);
    }
    label.append(radio);
    list.append(label);
  });
  filterServers();
}

function filterServers() {
  const query = get('server-search').value.trim().toLocaleLowerCase('ru');
  const rows = [...get('server-list').children];
  for (const row of rows) row.hidden = !row.dataset.name.includes(query);
  get('no-results').hidden = !rows.length || rows.some((row) => !row.hidden);
}

function daysLabel(days) {
  const unit = { one: 'день', few: 'дня', many: 'дней' }[new Intl.PluralRules('ru').select(days)] || 'дня';
  return 'Осталось ' + days + ' ' + unit;
}

function render() {
  const phase = state.phase;
  const connected = phase === 'connected';
  const busy = phase === 'connecting' || phase === 'disconnecting';
  const configured = state.servers.length > 0;
  const locked = Boolean(state.checking || state.importing || connected || busy);
  const tun = state.tun !== false;
  for (const id of ['tun','tun-setting']) { get(id).checked = tun; get(id).disabled = locked; }
  get('proxy-endpoint').hidden = tun;
  get('ping').hidden = !configured;
  get('ping').disabled = locked;
  get('ping').textContent = state.checking ? 'Проверяем…' : 'Проверить';
  get('ping-hint').hidden = !configured || !(connected || busy || state.checking);
  get('ping-hint').textContent = state.checking ? 'Измеряем задержку HTTPS через серверы…' : 'Для новой проверки отключи соединение.';
  renderOptions();
  renderProfiles(configured, locked);
  if (configured && state.autoPing && !state.suppressAutoPing && !locked && !autoChecked && !state.delays?.length) {
    autoChecked = true;
    queueMicrotask(() => dispatch('ping'));
  }
  const expired = state.expiry > 0 && state.expiry * 1000 <= Date.now();
  const exhausted = state.limit > 0 && state.used >= state.limit;
  const available = configured && !expired && !exhausted;
  home.querySelector('.connection').dataset.state = phase;
  get('status').textContent = !tun && connected ? 'Прокси подключён' : stateLabels[phase] || stateLabels.disconnected;
  const connect = get('connect');
  get('connect-label').textContent = state.alwaysOn ? 'Настройки VPN' : connected ? 'Отключить'
    : phase === 'connecting' ? 'Отменить' : configured ? 'Подключить' : 'Добавить подписку';
  get('timer').hidden = !connected;
  connect.disabled = Boolean(state.checking || state.importing) || phase === 'disconnecting' || ((expired || exhausted) && !connected && !busy);
  get('subscription-state').textContent = expired ? 'Истекла' : exhausted ? 'Лимит исчерпан' : configured ? (state.expiry > 0 ? 'Активна' : 'Добавлена') : 'Не добавлена';
  get('subscription-state').dataset.active = available;
  get('subscription-details').hidden = !available || !state.expiry;
  get('subscription-details').textContent = available && state.expiry > 0
    ? daysLabel(Math.ceil((state.expiry * 1000 - Date.now()) / 86_400_000)) : '';
  if (configured && !state.updated && !state.support && !state.website) {
    get('subscription-details').hidden = false;
    get('subscription-details').textContent += (get('subscription-details').textContent ? ' · ' : '') + 'Обнови подписку в «Профилях», чтобы получить ссылки.';
  }
  get('current-server').textContent = state.activeServer || state.servers[state.selected] || 'Автовыбор';
  const name = get('current-server').textContent;
  get('current-server').title = name;
  get('location').dataset.flag = /🇸🇪|швеци|стокгольм|sweden|stockholm|\bSE\b/i.test(name) ? 'se'
    : /🇳🇱|нидерланд|амстердам|netherlands|amsterdam|\bNL\b/i.test(name) ? 'nl' : '';
  const index = state.activeServer ? state.servers.indexOf(state.activeServer) : state.selected;
  const delay = state.delays?.[index];
  get('current-delay').hidden = delay == null;
  get('current-delay').textContent = delay == null ? '' : delay < 0 ? 'Нет ответа' : delay + ' мс';
  get('received').textContent = bytes(state.received);
  get('sent').textContent = bytes(state.sent);
  get('diagnostic-status').textContent = stateLabels[phase] || stateLabels.disconnected;
  get('diagnostic-server').textContent = get('current-server').textContent;
  get('diagnostic-servers').textContent = state.servers.length;
  get('diagnostic-error').textContent = state.error || '';
  get('diagnostic-error').hidden = !state.error;
  get('about-version').textContent = state.version || '0.7.1';
  get('about-engine').textContent = desktop ? 'Mihomo · ' + state.platform : state.platform === 'windows' ? 'Mihomo, Wintun, Xray' : 'Android VpnService, Xray';
  get('empty-servers').hidden = configured;
  get('server-search-field').hidden = !configured;
  get('open-import').hidden = configured;
  get('replace').textContent = 'Добавить подписку';
  get('refresh').hidden = !configured;
  get('remove').hidden = !configured;
  for (const id of ['replace', 'refresh', 'remove']) get(id).disabled = locked;
  renderServerList();
  renderTimer();
  renderRouting();
  renderSites();
}

function renderOptions() {
  const root = document.documentElement;
  const custom = /^#[0-9a-f]{6}$/i.test(state.palette || '');
  const palette = custom ? 'custom' : Object.prototype.hasOwnProperty.call(palettes, state.palette) ? state.palette : 'default';
  if (custom) {
    root.style.setProperty('--sample', state.palette);
    get('custom-color').value = state.palette;
  } else root.style.removeProperty('--sample');
  root.dataset.palette = palette;
  root.dataset.black = String(Boolean(state.black));
  root.dataset.scale = String(state.scale || 100);
  for (const input of document.querySelectorAll('[data-option]')) {
    if (input.type === 'checkbox') input.checked = Boolean(state[input.dataset.option]);
    else input.value = String(state[input.dataset.option] || 100);
  }
  get('windows-launch').hidden = !desktop && state.platform !== 'windows';
  get('android-launch').hidden = state.platform !== 'android';
  get('login-start').checked = Boolean(state.loginStart);
  document.querySelector('[data-option="startHidden"]').disabled = !state.loginStart;
  if (!get('dim').matches(':active')) setDim(state.dim ?? 15);
  get('tray-option').hidden = !desktop && state.platform !== 'windows';
  for (const button of get('palettes').children)
    button.setAttribute('aria-pressed', String(button.dataset.swatch === palette));
}

function renderProfiles(configured, locked) {
  get('profiles-empty').hidden = configured;
  get('active-profile').hidden = !configured;
  get('profile-name').textContent = state.profileName || 'Подписка Rapier';
  get('profile-expiry').textContent = state.expiry ? new Date(state.expiry * 1000).toLocaleDateString('ru') : 'Без даты окончания';
  get('profile-usage').textContent = bytes(state.used) + ' / ' + (state.limit ? bytes(state.limit) : 'Без лимита');
  get('profile-updated').textContent = state.updated ? new Date(state.updated).toLocaleString('ru') : 'Обнови профиль для получения сведений';
  for (const id of ['add-profile','profile-refresh','profile-remove']) get(id).disabled = locked;
  for (const group of document.querySelectorAll('.provider-links')) {
    group.hidden = !configured || !(state.support || state.website);
    for (const btn of group.children) {
      const uri = state[btn.dataset.link];
      btn.hidden = !uri;
      btn.title = uri || '';
      if (btn.dataset.link === 'support') btn.textContent = /^https:\/\/(t\.me|telegram\.me)\//i.test(uri || '') ? 'Telegram ↗' : 'Поддержка ↗';
    }
  }
  const signature = JSON.stringify([state.otherProfiles, locked]);
  if (profileSignature === signature) return;
  profileSignature = signature;
  const list = get('other-profiles');
  list.replaceChildren();
  (state.otherProfiles || []).forEach((profile, index) => {
    const row = document.createElement('section');
    row.className = 'settings-group section-head';
    const title = document.createElement('strong');
    title.textContent = profile.name;
    const choose = document.createElement('button');
    choose.className = 'secondary';
    choose.textContent = 'Выбрать';
    choose.disabled = locked;
    choose.onclick = () => { autoChecked = false; dispatch('profile-use', {value:index}); };
    row.append(title, choose);
    list.append(row);
  });
}

function receive(message) {
  if (typeof message === 'string') message = JSON.parse(message);
  if (typeof message.background === 'string') {
    get('settings-feedback').hidden = true;
    const image = message.background ? 'data:image/jpeg;base64,' + message.background : 'fjord.webp';
    get('wallpaper').src = get('background-preview').src = image;
    get('reset-background').disabled = !message.background;
  }
  if (message.state) {
    state = message.state;
    if (state.theme) setTheme(state.theme);
    if (typeof state.animations === 'boolean') setAnimations(state.animations);
    render();
  }
  if (Array.isArray(message.installedApps)) {
    installedApps = message.installedApps;
    showingInstalled = true;
    renderRouting();
  }
  if (message.imported) {
    autoChecked = false;
    link.value = '';
    dialog.close();
  }
  const notice = get('notice');
  if (message.error && dialog.open) {
    get('import-error').textContent = message.error;
    get('import-error').hidden = false;
  } else if (message.error && settingsDialog.open) {
    get('settings-feedback').textContent = message.error;
    get('settings-feedback').hidden = false;
  } else if (message.error && !get('profiles').hidden) {
    get('profile-feedback').textContent = message.error;
    get('profile-feedback').hidden = false;
  } else if (message.error || message.state?.error !== undefined) {
    notice.textContent = message.error || message.state?.error || '';
    notice.hidden = !notice.textContent;
  }
  save.disabled = Boolean(state.importing);
  save.textContent = state.importing ? 'Проверяем…' : 'Добавить';
  get('cancel-import').disabled = Boolean(state.importing);
}

function setDim(value) {
  get('dim').value = value;
  get('dim-value').textContent = value + '%';
  document.documentElement.style.setProperty('--dim', value / 100);
}
get('dim').oninput = e => setDim(Number(e.target.value));
get('dim').onchange = e => dispatch('appearance', { key: 'dim', value: Number(e.target.value) });
get('login-start').onchange = e => dispatch('startup', {value:e.target.checked});
get('vpn-settings').onclick = () => dispatch('vpn-settings');
get('pick-background').onclick = () => dispatch('background-pick');
get('reset-background').onclick = () => dispatch('background-reset');
get('choose-server').onclick = () => {
  get('server-search').value = '';
  filterServers();
  serversDialog.showModal();
};
get('close-servers').onclick = () => serversDialog.close();
for (const sheet of [serversDialog, settingsDialog]) {
  sheet.onclick = e => {
    if (e.target !== sheet) return;
    const b = sheet.getBoundingClientRect();
    if (e.clientX < b.left || e.clientX > b.right || e.clientY < b.top || e.clientY > b.bottom) sheet.close();
  };
}

function openImport() {
  serversDialog.close();
  if (settingsDialog.open) settingsDialog.close();
  get('import-error').hidden = true;
  if (!dialog.open) dialog.showModal();
  link.focus();
}

for (const button of document.querySelectorAll('[data-settings]')) {
  button.addEventListener('click', () => showPanel(button.dataset.settings));
}
get('close-settings').addEventListener('click', () => settingsDialog.close());
get('ping').onclick = () => { autoChecked = true; dispatch('ping'); };
get('custom-color').onchange = e => dispatch('appearance', {key:'palette',value:e.target.value});
for (const id of ['tun','tun-setting']) get(id).onchange = event => dispatch('tun', {value:event.target.checked});
for (const [id, name] of Object.entries(palettes)) {
  const button = document.createElement('button');
  button.type = 'button';
  button.dataset.swatch = id;
  button.textContent = name;
  button.onclick = () => dispatch('appearance', {key:'palette',value:id});
  get('palettes').append(button);
}
for (const input of document.querySelectorAll('[data-option]')) {
  input.onchange = () => {
    if (input.dataset.option === 'autoPing') autoChecked = false;
    dispatch('appearance',{key:input.dataset.option,value:input.type === 'checkbox' ? input.checked : Number(input.value)});
  };
}
for (const btn of document.querySelectorAll('[data-link]'))
  btn.onclick = () => dispatch('profile-link', {value:btn.dataset.link});
get('add-profile').onclick = openImport;
get('profile-refresh').onclick = () => { get('profile-feedback').hidden = true; dispatch('refresh'); };
get('profile-remove').onclick = () => get('remove').click();
settingsDialog.addEventListener('close', () => {
  showingInstalled = false;
  installedApps = [];
  get('installed-search').value = '';
  renderRouting();
});
document.addEventListener('click', (event) => {
  if (!get('quick-menu').contains(event.target)) get('quick-menu').open = false;
});
document.addEventListener('keydown', (event) => {
  if (event.key === 'Escape' && get('quick-menu').open) {
    get('quick-menu').open = false;
    get('quick-menu').querySelector('summary').focus();
  }
});
for (const option of document.querySelectorAll('input[name="routing-mode"]')) {
  option.addEventListener('change', () => dispatch('routing-mode', { value: option.value }));
}
get('routing-pick').addEventListener('click', () => dispatch('routing-pick'));
get('installed-search').addEventListener('input', renderRouting);
for (const option of document.querySelectorAll('input[name="site-mode"]')) {
  option.addEventListener('change', () => dispatch('site-mode', { value: option.value }));
}
get('site-form').addEventListener('submit', (event) => {
  event.preventDefault();
  const domain = normalizeSite(get('site-input').value);
  get('site-error').hidden = Boolean(domain);
  if (!domain) {
    get('site-error').textContent = 'Введи домен или ссылку, например example.com.';
    return;
  }
  dispatch('site-add', { value: domain });
  get('site-input').value = '';
});
get('animations').addEventListener('change', (event) => {
  setAnimations(event.target.checked);
  dispatch('animations', { value: event.target.checked });
});

for (const button of document.querySelectorAll('nav [data-page]')) {
  button.addEventListener('click', () => selectPage(button.dataset.page));
}
for (const selector of document.querySelectorAll('input[name="theme"]')) {
  selector.addEventListener('change', () => {
    setTheme(selector.value);
    dispatch('theme', { value: selector.value });
  });
}
for (const id of ['open-import', 'replace']) {
  get(id).addEventListener('click', openImport);
}
get('server-search').addEventListener('input', filterServers);
get('refresh').addEventListener('click', () => dispatch('refresh'));
get('remove').addEventListener('click', async () => {
  if (await window.confirm('Удалить выбранную подписку с этого устройства?')) { autoChecked = false; dispatch('remove'); }
});
get('connect').addEventListener('click', () => {
  if (state.alwaysOn) return dispatch('vpn-settings');
  if (state.phase === 'connected' || state.phase === 'connecting') dispatch('disconnect');
  else if (state.servers.length) dispatch('connect');
  else openImport();
});
get('cancel-import').addEventListener('click', () => dialog.close());
dialog.addEventListener('cancel', (event) => {
  if (state.importing) event.preventDefault();
});
get('import-form').addEventListener('submit', (event) => {
  event.preventDefault();
  if (state.importing) return;
  get('import-error').hidden = true;
  dispatch('import', { value: link.value.trim() });
});

globalThis.rapierReceive = receive;
if (!desktop) globalThis.chrome?.webview?.addEventListener('message', (event) => receive(event.data));
setTheme(desktop || globalThis.RapierAndroid || globalThis.chrome?.webview ? 'rapier' : localStorage.getItem('rapier-theme'));
setAnimations(Boolean(desktop || globalThis.RapierAndroid || globalThis.chrome?.webview) || localStorage.getItem('rapier-animations') !== 'false');
selectPage('home');
render();
dispatch(desktop ? 'init' : 'status');
if (desktop || globalThis.RapierAndroid || globalThis.chrome?.webview) dispatch('background-load');
setInterval(renderTimer, 1000);
setInterval(() => dispatch('status'), 2000);
