import { renderReport, renderSample, clearPlayback } from './results.js';

export const byId = id => document.getElementById(id);
export const number = n => Number.isFinite(n) ? n.toLocaleString('zh-CN') : '—';
export const percent = n => Number.isFinite(n) ? `${(100 * n).toFixed(1)}%` : '—';

export function make(tag, className, ...children) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  node.append(...children.filter(x => x !== null && x !== undefined));
  return node;
}

export function button(label, style, action) {
  const node = make('button', style, label);
  node.type = 'button';
  node.addEventListener('click', action);
  return node;
}

export function link(label, href, style = 'button subtle') {
  const node = make('a', style, label);
  node.href = href;
  return node;
}

export function empty(title, note, action = null) {
  return make('div', 'panel empty-state', make('div', '', make('h2', '', title), make('p', '', note), action));
}

const labels = { setup: '实验台', runs: '运行记录', results: '结果分析', replay: '对局回放', train: '训练监控' };
const statusText = {
  running: '运行中', cancelling: '正在停止', completed: '已完成', incomplete: '复验未通过',
  failed: '失败', cancelled: '已停止', interrupted: '已中断',
};
const phases = { preparing: '准备卡池', training: '策略训练', policyValidation: '策略复验', search: '构筑搜索', final: '最终复验' };
const defaults = {
  workers: 4, generations: 3, populationPerAi: 8, survivorsPerAi: 3, opponentsPerAi: 2,
  screeningPairs: 2, finalPairs: 8, simulationBudget: 8, policyTrainingRounds: 0, policyTrainingPairs: 8, seed: 51413, maxDecisions: 1200,
};
const sv2SevenClans = ['精灵', '皇家护卫', '巫师', '龙族', '梦魇', '主教', '超越者'];
const initialProfiles = () => sv2SevenClans.map(c => ({ id: c, leaderClan: c, includeNeutral: true, pilot: 'tactical' }));
const defaultDraft = () => ({ preset: 'legends-rise', settings: { ...defaults, enabledPacks: ['sv2-basic', 'sv2-01'], ais: initialProfiles() } });
const queryStorage = key => { try { return localStorage.getItem(key); } catch { return null; } };
function store(key, value) { try { localStorage.setItem(key, value); } catch { /* 浏览器可禁用存储。 */ } }
function readDraft() {
  try {
    const old = JSON.parse(queryStorage('reshadow.lab.draft'));
    if (old?.settings?.ais?.length) {
      if (old.preset === 'sv1' && old.settings.enabledPacks?.some(p => String(p).startsWith('sv2-'))) {
        old.settings.enabledPacks = null;
      } else if (old.preset === 'standard' && Array.isArray(old.settings.enabledPacks)
        && old.settings.enabledPacks.length === 2
        && old.settings.enabledPacks.includes('sv2-basic')
        && old.settings.enabledPacks.includes('sv2-01')) {
        old.settings.enabledPacks = null;
      }
      return old;
    }
  }
  catch { /* 损坏草稿可回到初始配置。 */ }
  return defaultDraft();
}

let draft = readDraft();
let presets = [];
let history = [];
let active = null;
let selected = null;
let selectedId = queryStorage('reshadow.lab.run');
let view = 'setup';
let submitting = false;
let polling = false;
let toastTimer;
let resultKey;
let replayKey;
let catalog = null;
let picker = null;
const form = byId('search-form');

async function api(path, options) {
  const response = await fetch(`/api/${path}`, options);
  if (response.ok) return response.json();
  const error = await response.json().catch(() => null);
  throw new Error(error?.message ?? `请求失败（${response.status}）`);
}

function toast(message) {
  const target = byId('toast');
  clearTimeout(toastTimer);
  target.hidden = false;
  target.textContent = message;
  toastTimer = setTimeout(() => { target.hidden = true; }, 6000);
}

function save() { store('reshadow.lab.draft', JSON.stringify(draft)); }
function getPreset(id) { return presets.find(p => p.id === id); }
function poolName(id) { return getPreset(id)?.name ?? (id === 'legends-rise' ? '二代第一弹 · 传说揭幕 (Omega)' : id === 'standard' ? '二代官方全卡池' : '一代卡池'); }
function connected(isOnline) {
  byId('connection-dot').className = isOnline ? 'online' : 'offline';
  byId('connection-state').textContent = isOnline ? '内核已连接' : '连接中断，正在重试';
}

function label(text, field) { return make('label', '', text, field); }
function options(field, values, current) {
  field.replaceChildren(...values.map(([key, name]) => new Option(name, key)));
  field.value = current;
}
function field(type, value, change, attrs = {}) {
  const node = document.createElement(type === 'select' || type === 'textarea' ? type : 'input');
  if (node.tagName === 'INPUT') node.type = type;
  Object.assign(node, attrs);
  node.value = value ?? '';
  node.addEventListener('input', () => change(node.value));
  return node;
}

async function ensureCatalog(preset) {
  if (catalog?.preset === preset) return catalog;
  const loaded = { preset, ...(await api(`catalog/${preset}`)) };
  catalog = loaded;
  return loaded;
}

function renderPackSelector() {
  const bar = byId('pack-selector');
  if (!bar) return;
  const preset = draft.preset;
  if (catalog?.preset !== preset) {
    bar.replaceChildren(make('small', 'muted', '正在读取可用卡包…'));
    ensureCatalog(preset).then(() => { if (draft.preset === preset) renderPackSelector(); }).catch(() => { bar.replaceChildren(); });
    return;
  }
  const allPacks = catalog.packs ?? [];
  if (allPacks.length <= 1) { bar.replaceChildren(); return; }
  const activeSet = new Set(draft.settings.enabledPacks?.length ? draft.settings.enabledPacks : allPacks);
  const toggles = allPacks.map(pack => {
    const cb = make('input');
    cb.type = 'checkbox';
    cb.checked = activeSet.has(pack);
    cb.addEventListener('change', () => {
      const next = allPacks.filter(p => p === pack ? cb.checked : activeSet.has(p));
      if (!next.length) { cb.checked = true; toast('至少需要保留一个启用卡包。'); return; }
      draft.settings.enabledPacks = next.length === allPacks.length && preset !== 'legends-rise' ? null : next;
      save();
      renderPackSelector();
    });
    return make('label', 'checkbox', cb, pack);
  });
  bar.replaceChildren(make('small', 'muted', '启用卡包：'), ...toggles);
}

function synchronize() {
  byId('preset').value = draft.preset;
  for (const [key, initial] of Object.entries(defaults)) form.elements.namedItem(key).value = draft.settings[key] ?? initial;
  renderPackSelector();
  renderProfiles();
  updateMetrics();
}

function renderProfiles() {
  const clans = getPreset(draft.preset)?.clans ?? ['精灵', '皇家护卫', '巫师', '龙族', '梦魇', '主教', '超越者'];
  const previews = draft.settings.ais.map((a, i) => {
    const available = [...new Set([...clans, a.leaderClan])];
    const name = field('text', a.id, value => { a.id = value; save(); }, { required: true, maxLength: 60 });
    const clan = field('select', a.leaderClan, value => { a.leaderClan = value; save(); });
    options(clan, available.map(c => [c, c]), a.leaderClan);
    const remove = button('移除', 'text-button danger', () => { draft.settings.ais.splice(i, 1); save(); renderProfiles(); updateMetrics(); });
    remove.disabled = draft.settings.ais.length < 2;
    remove.setAttribute('aria-label', `移除第 ${i + 1} 个分组`);
    const neutral = make('input');
    neutral.type = 'checkbox';
    neutral.checked = a.includeNeutral ?? true;
    neutral.addEventListener('change', () => { a.includeNeutral = neutral.checked; save(); });
    const core = Object.keys(a.requiredCopies ?? {}).length;
    const filters = [a.allowedCardIds?.length ? `白名单 ${a.allowedCardIds.length}` : '按职业选卡',
      a.excludedCardIds?.length ? `排除 ${a.excludedCardIds.length}` : null, core ? `核心 ${core}` : null].filter(Boolean);
    const pilot = field('select', a.pilot, value => { a.pilot = value; save(); updateMetrics(); });
    options(pilot, [['tactical', '战术'], ['random', '随机'], ['firstLegal', '首个合法动作']], a.pilot ?? 'tactical');
    const editList = (key, type, initial) => {
      const element = field(type, a._raw?.[key] ?? initial, value => {
        a._raw = { ...a._raw, [key]: value };
        save();
      });
      return element;
    };
    const advanced = make('details', 'advanced', make('summary', '', '选卡与策略细节'), make('div', 'form-grid',
      label('对弈策略', pilot),
      label('打脸倾向', field('number', a.faceBias ?? 1, value => { a.faceBias = value === '' ? 1 : Number(value); save(); }, { min: 0, step: .1 })),
      label('指定牌组张数', field('number', a.deckSize, value => { a.deckSize = value === '' ? null : Number(value); save(); }, { min: 1, placeholder: '按赛制' })),
      label('卡包（逗号分隔）', editList('allowedPacks', 'text', a.allowedPacks?.join(', '))),
      label('纳入副职业（逗号分隔）', editList('additionalClans', 'text', a.additionalClans?.join(', '))),
      label('构筑卡所选副职业（逗号分隔）', editList('chosenExtraClans', 'text', a.chosenExtraClans?.join(', '))),
      label('卡号白名单（逗号分隔）', editList('allowedCardIds', 'text', a.allowedCardIds?.join(', '))),
      label('排除卡号（逗号分隔）', editList('excludedCardIds', 'text', a.excludedCardIds?.join(', '))),
      label('核心最低投入（如 101111010×2）', editList('requiredCopies', 'text', formatCore(a.requiredCopies))),
      label('种子构筑（JSON 数组）', editList('seedDecks', 'textarea', a.seedDecks?.length ? JSON.stringify(a.seedDecks) : ''))));
    advanced.open = Boolean(a._details);
    advanced.addEventListener('toggle', () => { a._details = advanced.open; });
    return make('article', 'profile', make('div', 'form-grid profile-grid', label('组名', name), label('主职业', clan), remove),
      make('div', 'profile-line', make('label', 'checkbox', neutral, '允许中立'),
        button('从卡池选牌', 'button subtle', () => openPicker(a)), make('small', '', filters.join(' · '))), advanced);
  });
  byId('profiles').replaceChildren(...previews);
  byId('add-profile').disabled = previews.length >= 16;
}

const split = value => value.trim().split(/[\s,，、]+/u).filter(Boolean);
function asIds(value) {
  const ids = split(value).map(Number);
  if (ids.some(id => !Number.isInteger(id) || id <= 0 || id > 2147483647)) throw new Error('卡号应为正整数。');
  return [...new Set(ids)];
}
const formatCore = core => Object.entries(core ?? {}).map(([id, count]) => `${id}×${count}`).join(', ');
function resolveProfile(profile) {
  const { _raw: raw = {}, _details, ...value } = profile;
  value.id = value.id.trim();
  for (const key of ['allowedPacks', 'additionalClans', 'chosenExtraClans']) if (key in raw) value[key] = split(raw[key]);
  for (const key of ['allowedCardIds', 'excludedCardIds']) if (key in raw) value[key] = asIds(raw[key]);
  if ('requiredCopies' in raw) value.requiredCopies = Object.fromEntries(split(raw.requiredCopies).map(part => {
    const match = part.match(/^(\d+)[×x:=](\d+)$/u);
    if (!match || +match[1] < 1 || +match[1] > 2147483647 || +match[2] < 1 || +match[2] > 2147483647)
      throw new Error('核心投入请使用「卡号×数量」，多张用逗号分开。');
    return [match[1], +match[2]];
  }));
  if ('seedDecks' in raw) {
    try {
      const decks = raw.seedDecks.trim() ? JSON.parse(raw.seedDecks) : [];
      if (!Array.isArray(decks) || decks.some(d => !d || typeof d !== 'object' || Array.isArray(d)
        || Object.entries(d).some(([id, copies]) => !/^\d+$/.test(id) || !Number.isInteger(copies) || copies < 1))) throw Error();
      value.seedDecks = decks;
    } catch { throw new Error('种子构筑请使用卡号到张数的 JSON 数组，例如 [{"101111010":3}]。'); }
  }
  for (const key of ['allowedPacks', 'allowedCardIds']) if (value[key]?.length === 0) value[key] = null;
  return value;
}

function readSettings() {
  const settings = { ...draft.settings };
  for (const key of Object.keys(defaults)) settings[key] = Number(form.elements.namedItem(key).value);
  settings.ais = settings.ais.map(a => {
    try { return resolveProfile(a); }
    catch (error) { throw new Error(`${a.id || '未命名分组'} · ${error.message}`); }
  });
  return settings;
}

function updateMetrics() {
  const s = draft.settings;
  const groups = s.ais.length;
  const isOmega = (draft.preset === 'legends-rise' || draft.preset === 'standard')
    && s.useOmega !== false
    && s.ais.every(a => (a.pilot ?? 'tactical') === 'tactical');
  let budget;
  if (isOmega) {
    const slots = groups * 4;
    const panel = Math.min(slots, Math.max(4, (s.opponentsPerAi ?? 2) * 3));
    const screenP = Math.max(1, s.screeningPairs ?? 2);
    const finalP = Math.max(1, s.finalPairs ?? 8);
    const matPairs = Math.max(screenP + 1, Math.min(32, Math.max(4, finalP)));
    const holdPairs = Math.max(4, Math.min(24, Math.floor(finalP / 2)));
    const ablationPairs = Math.max(12, holdPairs * 2);
    const chalPerGroup = Math.min(12, Math.max(4, s.survivorsPerAi ?? 4));
    const phase2P = Math.max(screenP + 1, Math.min(Math.max(screenP + 1, finalP), screenP * 2));
    const pairTotal = Math.round(slots * (slots - 1) / 2 * matPairs
      + s.generations * groups * (chalPerGroup * panel * screenP + Math.max(2, Math.ceil(chalPerGroup / 2)) * panel * (phase2P - screenP))
      + slots * panel * holdPairs + 5 * Math.min(4, Math.max(1, slots - 1)) * ablationPairs);
    budget = 2 * pairTotal;
  } else {
    const pool = groups * s.opponentsPerAi;
    budget = 2 * (s.generations * groups * s.populationPerAi * pool * s.screeningPairs
      + groups * Math.min(s.survivorsPerAi * 2, s.survivorsPerAi + s.generations - 1) * pool * s.finalPairs
      + (s.policyTrainingRounds ? groups * s.policyTrainingPairs * (s.policyTrainingRounds * 4 + 2) : 0));
  }
  const tiles = [
    ['◈', number(budget), isOmega ? '预计真实引擎局数' : '计划对局上限'],
    ['↻', number(s.generations), isOmega ? '双层共演化轮次' : '搜索轮次'],
    ['▥', number(isOmega ? groups * 4 : groups), isOmega ? `生态位流派 (${groups}×4)` : '独立 AI 分组'],
  ];
  byId('overview').replaceChildren(...tiles.map(([icon, value, name]) => make('div', 'metric',
    make('span', 'metric-icon', icon), make('div', '', make('strong', '', value), make('small', '', name)))));
  byId('hero-pool').textContent = poolName(draft.preset);
}

async function openPicker(profile) {
  try { Object.assign(profile, resolveProfile(profile)); delete profile._raw; }
  catch (error) { toast(error.message); return; }
  const preset = draft.preset;
  const dialog = byId('catalog');
  picker = profile;
  byId('catalog-profile').textContent = `${profile.id} · ${profile.leaderClan}`;
  byId('card-query').value = '';
  byId('card-mode').value = 'allow';
  options(byId('card-pack'), [['', '全部']], '');
  byId('card-list').replaceChildren(make('p', 'empty-inline', '正在读取卡池…'));
  byId('card-selected').replaceChildren();
  byId('catalog-note').textContent = '';
  dialog.showModal();
  try {
    await ensureCatalog(preset);
    if (!dialog.open || picker !== profile) return;
    const activePacks = draft.settings.enabledPacks?.length
      ? catalog.packs.filter(p => draft.settings.enabledPacks.includes(p))
      : catalog.packs;
    options(byId('card-pack'), [['', '全部'], ...activePacks.map(pack => [pack, pack])], '');
    renderPicker();
    byId('card-query').focus();
  } catch (error) { if (dialog.open) byId('card-list').replaceChildren(make('p', 'empty-inline', error.message)); }
}

function renderPicker() {
  if (!picker || catalog?.preset !== draft.preset) return;
  const query = byId('card-query').value.trim().toLowerCase();
  const mode = byId('card-mode').value;
  const pack = byId('card-pack').value;
  const key = mode === 'allow' ? 'allowedCardIds' : 'excludedCardIds';
  const core = picker.requiredCopies ??= {};
  const list = picker[key] ?? [];
  const selectedIds = mode === 'require' ? Object.keys(core).map(Number) : list;
  const selectedNow = new Set(selectedIds);
  const clans = new Set([picker.leaderClan, ...(picker.additionalClans ?? []), ...(picker.chosenExtraClans ?? [])]);
  if (picker.includeNeutral) clans.add('中立');
  const poolEnabledSet = draft.settings.enabledPacks?.length ? new Set(draft.settings.enabledPacks) : null;
  const matches = catalog.cards.filter(c => clans.has(c.clan) && (!pack || c.pack === pack)
    && (!poolEnabledSet || poolEnabledSet.has(c.pack))
    && (!picker.allowedPacks?.length || picker.allowedPacks.includes(c.pack))
    && (!query || `${c.name} ${c.id}`.toLowerCase().includes(query)));
  const catalogNames = new Map(catalog.cards.map(c => [c.id, c.name]));
  function toggle(id, remove = false) {
    if (mode === 'require') {
      if (remove) delete core[id];
      else core[id] = (core[id] ?? 0) + 1;
    } else picker[key] = selectedNow.has(id) || remove ? list.filter(card => card !== id) : [...list, id];
    save();
    renderPicker();
  }
  byId('card-selected').replaceChildren(...selectedIds.map(id => button(
    `${catalogNames.get(id) ?? id}${mode === 'require' ? ` ×${core[id]}` : ''} ×`, 'button subtle', () => toggle(id, true))));
  byId('card-list').replaceChildren(...(matches.length ? matches.slice(0, 100).map(card => {
    const node = button('', `catalog-item${selectedNow.has(card.id) ? ' selected' : ''}`, () => toggle(card.id));
    node.setAttribute('aria-label', `${card.name}，${mode === 'require' ? '增加核心最低投入' : selectedNow.has(card.id) ? '取消选择' : '选择'}`);
    node.append(make('span', 'cost', String(card.cost)), make('span', '', card.name || String(card.id),
      make('small', '', `${card.clan} · ${card.pack} · ${card.id}`)),
    make('span', 'pick', mode === 'require' && core[card.id] ? `×${core[card.id]} +` : selectedNow.has(card.id) ? '✓' : '＋'));
    return node;
  }) : [make('p', 'empty-inline', '当前范围内没有匹配的牌。')]));
  byId('catalog-note').textContent = `${number(matches.length)} 张匹配${matches.length > 100 ? '，显示前 100 张' : ''}`;
}

const isActive = r => r?.status === 'running' || r?.status === 'cancelling';
function badge(status) {
  const color = status === 'completed' ? 'good' : status === 'running' || status === 'cancelling' ? 'live'
    : ['failed', 'incomplete', 'interrupted'].includes(status) ? 'bad' : '';
  return make('span', `status ${color}`, make('i'), statusText[status] ?? '未启动');
}
const formattedTime = iso => new Intl.DateTimeFormat('zh-CN', { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' }).format(new Date(iso));
const runTitle = r => `${poolName(r.preset)} · ${r.settings?.ais?.map(a => a.id).join('、') ?? r.groups.join('、')}`;

function runPanel(target, run, full) {
  const p = run?.progress;
  const detail = p && isActive(run) ? `${phases[p.phase]}${p.round ? ` · 第 ${p.round} 轮` : ''}` : null;
  const header = make('div', 'panel-head compact', make('div', '', make('h2', '', full ? '任务详情' : '搜索进度'),
    full && run ? make('p', '', runTitle(run)) : null), badge(run?.status));
  const sequence = ['preparing', 'training', 'policyValidation', 'search', 'final'];
  const stages = make('ol', 'phase-list', ...sequence.map((key, i) => {
    const match = sequence.indexOf(p?.phase);
    const disabled = ['training', 'policyValidation'].includes(key) && !(run?.settings ?? draft.settings).policyTrainingRounds
      || i < match && run?.visitedPhases && !run.visitedPhases.includes(key);
    const done = run?.hasReport || i < match;
    return make('li', disabled ? 'skipped' : done ? 'passed' : i === match ? 'current' : '',
      phases[key] + (disabled ? '（跳过）' : key === p?.phase && p.round ? ` · ${p.round}/${key === 'training' ? run.settings.policyTrainingRounds : run.settings.generations}` : ''));
  }));
  const bar = make('progress');
  bar.max = p?.stageTotal || 1;
  if (p?.stageTotal || !isActive(run)) bar.value = p?.stageGames ?? 0;
  bar.setAttribute('aria-label', '当前阶段完成局数');
  const actions = make('div', 'run-actions');
  if (isActive(run)) {
    const stop = button(run.status === 'cancelling' ? '正在停止…' : '停止搜索', 'button subtle', () => cancelRun(run.id));
    stop.disabled = run.status === 'cancelling';
    actions.append(stop);
  }
  if (run?.hasReport) actions.append(navRun('查看结果 ↗', run, 'results'));
  if (run?.hasSample) actions.append(navRun('观看样本 ▷', run, 'replay'));
  if (run && full) actions.append(button('载入配置', 'button subtle', () => loadSettings(run)));
  target.replaceChildren(header, make('div', 'run-body',
    make('div', 'progress-line', make('strong', '', detail ?? (run ? '阶段进度' : '等待启动搜索')),
      make('span', 'num', p?.stageTotal ? `${number(p.stageGames)} / ${number(p.stageTotal)} 局` : '—')),
    bar, stages, make('div', 'run-stats', make('span', 'muted', '已完成 ', make('strong', 'num', number(p?.games ?? 0)), ' 局'),
      make('span', 'muted', '无效对数 ', make('strong', 'num', number(p?.invalidPairs ?? 0)))),
    run?.error ? make('p', 'run-error', run.error) : null, actions.childElementCount ? actions : null));
}

function navRun(text, run, destination) {
  return button(text, 'button subtle', () => selectRun(run.id, destination));
}
function listRuns(target, list) {
  target.replaceChildren(...(list.length ? list.map(run => {
    const row = button('', `history-item${run.id === selectedId ? ' selected' : ''}`, () => selectRun(run.id, 'runs'));
    row.append(make('span', '', make('strong', '', poolName(run.preset)),
      make('small', '', `${formattedTime(run.started)} · ${run.groups.join('、')}`)), badge(run.status));
    return row;
  }) : [make('p', 'empty-inline', '暂无运行记录。')]));
}

function renderRuns() {
  byId('start').disabled = submitting || Boolean(active);
  byId('start').lastChild.textContent = active ? ' 搜索运行中' : ' 启动搜索';
  const paint = (id, data, render) => {
    const node = byId(id);
    const key = JSON.stringify(data);
    if (node.dataset.state === key) return;
    node.dataset.state = key;
    render(node);
  };
  paint('setup-progress', [active ?? selected, draft.settings.policyTrainingRounds], node => runPanel(node, active ?? selected, false));
  paint('run-progress', [selected, draft.settings.policyTrainingRounds], node => runPanel(node, selected, true));
  paint('recent', [history.slice(0, 3), selectedId], node => listRuns(node, history.slice(0, 3)));
  paint('history', [history, selectedId], node => listRuns(node, history));
  byId('history-count').textContent = history.length ? number(history.length) : '';
  const lines = selected?.log?.length ? selected.log : ['任务启动后，阶段信息将显示在这里。'];
  const log = byId('run-log');
  if (log.dataset.lines !== JSON.stringify(lines)) {
    log.dataset.lines = JSON.stringify(lines);
    log.replaceChildren(...lines.map(line => make('li', '', line)));
    log.scrollTop = log.scrollHeight;
  }
  if (view === 'results' || view === 'replay') showMedia();
}

async function refresh() {
  if (polling) return;
  polling = true;
  try {
    history = await api('runs');
    const current = history.find(isActive);
    if (!history.some(run => run.id === selectedId)) selectedId = current?.id ?? history[0]?.id ?? null;
    const requested = selectedId;
    const selection = requested ? await api(`runs/${requested}`) : null;
    if (requested === selectedId) selected = selection;
    active = current && (current.id === selection?.id ? isActive(selection) && selection : await api(`runs/${current.id}`));
    if (!isActive(active)) active = null;
    connected(true);
    renderRuns();
  } catch { connected(false); }
  finally { polling = false; }
}

async function selectRun(id, destination) {
  selectedId = id;
  store('reshadow.lab.run', id);
  try {
    const run = await api(`runs/${id}`);
    if (selectedId !== id) return;
    selected = run;
    location.hash = destination;
    renderRuns();
  } catch (error) { toast(error.message); }
}

function loadSettings(run) {
  draft = { preset: run.preset, settings: { ...defaults, ...structuredClone(run.settings) } };
  synchronize();
  save();
  location.hash = 'setup';
  toast('已载入历史配置。');
}

async function cancelRun(id) {
  try {
    const stopping = await api(`runs/${id}/cancel`, { method: 'POST' });
    if (selectedId === id) selected = stopping;
    if (active?.id === id) active = stopping;
    renderRuns();
  } catch (error) { toast(error.message); }
}

async function showMedia() {
  const run = selected;
  const reportView = view === 'results';
  const container = byId(reportView ? 'results-content' : 'replay-content');
  const key = `${run?.id}/${reportView ? run?.hasReport : run?.hasSample}`;
  if (reportView ? resultKey === key : replayKey === key) return;
  if (reportView) resultKey = key;
  else { replayKey = key; clearPlayback(); }
  const available = reportView ? run?.hasReport : run?.hasSample;
  const download = byId('download');
  if (reportView) {
    download.hidden = !available;
    if (available) download.href = `/api/runs/${run.id}/report?download=true`;
  }
  if (!available) {
    container.replaceChildren(empty(reportView ? '暂无复验结果' : '暂无观战样本',
      isActive(run) ? '当前实验仍在运行。' : '选择有复验记录的实验或启动一次搜索。',
      link('查看运行记录', '#runs')));
    return;
  }
  container.replaceChildren(empty('正在读取', reportView ? '载入构筑与对阵报告。' : '载入对局快照。'));
  try {
    const data = await api(`runs/${run.id}/${reportView ? 'report' : 'sample'}`);
    if (selected?.id !== run.id) return;
    if (reportView) renderReport(container, data, poolName(run.preset));
    else renderSample(container, data);
  } catch (error) {
    if (selected?.id === run.id) container.replaceChildren(empty('读取失败', error.message));
  }
}

// ── 训练监控 ─────────────────────────────────────────────────────────
// --train-omega 不写入 .decksearch-runs，因此不在「运行记录」里。
// 这里直接展示它的日志解析结果：只读观测，不控制训练。
let trainTimer;

async function refreshTrain() {
  const summary = byId('train-summary');
  const body = byId('train-body');
  const logBox = byId('train-log');
  try {
    const st = await api('train/status');
    if (!st.logExists) {
      summary.replaceChildren();
      body.replaceChildren(empty('未找到训练日志',
        '请先运行 --train-omega，或用 DECKSEARCH_TRAIN_LOG 指向日志文件。当前查找路径：' + st.logPath));
      logBox.textContent = '';
      return;
    }

    const updated = st.logUpdated ? new Date(st.logUpdated) : null;
    summary.replaceChildren(...[
      metric('状态', st.running ? '训练中' : '未在写入', st.running ? 'ok' : 'idle'),
      metric('当前阶段', st.phase || '—', st.phaseDetail || ''),
      st.stageProgress
        ? metric('阶段进度', `${st.stageProgress.done} / ${st.stageProgress.total}`,
            `${st.progressPercent ?? 0}%（${st.stageProgress.steps} 步）`)
        : null,
      updated ? metric('日志更新', updated.toLocaleTimeString('zh-CN'), '') : null,
    ].filter(Boolean));

    const parts = [];
    if (st.latestMetrics && st.latestMetrics.length) {
      parts.push(make('div', 'panel-head', make('div', '', make('h2', '', '最近一次训练指标'))));
      parts.push(make('div', 'metrics', ...st.latestMetrics.map(m => metric(m.name, m.text, ''))));
    }
    if (st.gates && st.gates.length) {
      parts.push(make('div', 'panel-head', make('div', '', make('h2', '', '门禁结果'))));
      parts.push(make('ul', 'gate-list', ...st.gates.map(g => {
        const style = g.startsWith('PASS') ? 'pass' : g.startsWith('FAIL') ? 'fail' : 'pending';
        return make('li', 'gate ' + style, g.replace(/^INCONCLUSIVE/, '精度不足'));
      })));
    }
    if (st.artifacts && st.artifacts.length) {
      parts.push(make('div', 'panel-head', make('div', '', make('h2', '', '产物（按时间倒序）'))));
      parts.push(make('ul', 'artifact-list', ...st.artifacts.map(a => make('li', '', a))));
    }
    body.replaceChildren(...(parts.length ? parts : [empty('暂无结构化信息', '日志尚未出现可解析的阶段行。')]));

    const lg = await api('train/log?tail=200');
    logBox.textContent = (lg.lines || []).join('\n');

    clearTimeout(trainTimer);
    if (view === 'train' && st.running) trainTimer = setTimeout(refreshTrain, 5000);
  } catch (error) {
    summary.replaceChildren();
    body.replaceChildren(empty('读取失败', error.message));
  }
}

function metric(name, value, note) {
  return make('div', 'metric', make('span', 'metric-name', name), make('strong', '', value),
    note ? make('span', 'metric-note', note) : null);
}

function route() {
  const destination = location.hash.slice(1);
  view = Object.hasOwn(labels, destination) ? destination : 'setup';
  for (const page of Object.keys(labels)) {
    byId(`view-${page}`).hidden = page !== view;
    const nav = document.querySelector(`[data-view="${page}"]`);
    if (page === view) nav.setAttribute('aria-current', 'page');
    else nav.removeAttribute('aria-current');
  }
  if (view !== 'replay') clearPlayback();
  byId('breadcrumb').textContent = labels[view];
  if (view === 'results' || view === 'replay') showMedia();
  if (view === 'train') refreshTrain();
  window.scrollTo(0, 0);
}

form.addEventListener('input', event => {
  const name = event.target.name;
  if (!Object.hasOwn(defaults, name)) return;
  draft.settings[name] = Number(event.target.value);
  save();
  updateMetrics();
});
byId('preset').addEventListener('change', event => {
  draft.preset = event.target.value;
  draft.settings.enabledPacks = draft.preset === 'legends-rise' ? ['sv2-basic', 'sv2-01'] : null;
  const clans = getPreset(draft.preset)?.clans;
  for (const a of draft.settings.ais) if (clans && !clans.includes(a.leaderClan)) a.leaderClan = clans[0];
  renderPackSelector();
  updateMetrics();
  renderProfiles();
  save();
});
byId('add-profile').addEventListener('click', () => {
  const names = new Set(draft.settings.ais.map(a => a.id));
  let index = draft.settings.ais.length + 1;
  while (names.has(`分组 ${index}`)) index++;
  draft.settings.ais.push({ id: `分组 ${index}`, leaderClan: getPreset(draft.preset)?.clans[0] ?? '精灵', includeNeutral: true });
  save(); renderProfiles(); updateMetrics();
});
byId('quick').addEventListener('click', () => {
  Object.assign(draft.settings, { workers: 4, generations: 2, populationPerAi: 6, survivorsPerAi: 2,
    opponentsPerAi: 2, screeningPairs: 2, finalPairs: 4, simulationBudget: 4, policyTrainingRounds: 0 });
  save(); synchronize(); toast('已应用快速验证参数。');
});
byId('preset-7clans')?.addEventListener('click', () => {
  draft.preset = 'legends-rise';
  Object.assign(draft.settings, {
    enabledPacks: ['sv2-basic', 'sv2-01'],
    workers: 8, generations: 6, populationPerAi: 18, survivorsPerAi: 4,
    opponentsPerAi: 2, screeningPairs: 2, finalPairs: 8, simulationBudget: 8, policyTrainingRounds: 0,
    ais: sv2SevenClans.map(c => ({ id: c, leaderClan: c, includeNeutral: true, pilot: 'tactical' })),
  });
  save(); synchronize(); toast('已设为《传说揭幕》(sv2-basic + sv2-01) 7 职业 100% 零先验配置。');
});
byId('top-start').addEventListener('click', () => {
  location.hash = 'setup';
  byId('preset').focus();
});
byId('train-refresh').addEventListener('click', () => { clearTimeout(trainTimer); refreshTrain(); });
byId('train-sync').addEventListener('click', async () => {
  const btn = byId('train-sync');
  btn.disabled = true;
  const label = btn.textContent;
  btn.textContent = '同步中…';
  try {
    const res = await api('train/sync', { method: 'POST' });
    toast(res.ok ? `云端日志已同步：${res.message}` : `同步失败：${res.message}`);
    if (res.ok) { clearTimeout(trainTimer); await refreshTrain(); }
  } catch (error) {
    toast(`同步失败：${error.message}`);
  } finally {
    btn.disabled = false;
    btn.textContent = label;
  }
});
for (const id of ['close-catalog', 'done-catalog']) byId(id).addEventListener('click', () => byId('catalog').close());
for (const id of ['card-query', 'card-pack', 'card-mode']) byId(id).addEventListener('input', renderPicker);
byId('catalog').addEventListener('close', () => { picker = null; renderProfiles(); save(); });

form.addEventListener('submit', async event => {
  event.preventDefault();
  if (submitting || active) return;
  submitting = true;
  byId('start').disabled = true;
  try {
    const settings = readSettings();
    const run = await api('runs', { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ preset: draft.preset, settings }) });
    active = selected = run;
    selectedId = run.id;
    store('reshadow.lab.run', run.id);
    location.hash = 'runs';
    renderRuns();
    refresh();
  } catch (error) { toast(error.message); }
  finally { submitting = false; byId('start').disabled = Boolean(active); }
});

window.addEventListener('hashchange', route);
synchronize();
route();
refresh();
api('presets').then(values => { presets = values; synchronize(); }).catch(() => {});
setInterval(refresh, 1250);
