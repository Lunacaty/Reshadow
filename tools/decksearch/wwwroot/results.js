import { make, button, link, empty, number, percent } from './lab.js';

const colors = ['#c19bfa', '#7edbb9', '#f3bd84', '#82c9fa', '#ee92bd', '#b7d681', '#f28b82'];
let playback = null;
export function clearPlayback() { if (playback) playback(); }

function tiles(data) {
  return make('div', 'metrics', ...data.map(([icon, value, caption]) => make('div', 'metric',
    make('span', 'metric-icon', icon), make('div', '', make('strong', '', value), make('small', '', caption)))));
}

function table(headers, rows) {
  return make('div', 'table-wrap', make('table', 'score-table', make('thead', '',
    make('tr', '', ...headers.map(name => make('th', '', name)))), make('tbody', '', ...rows)));
}

function renderOmegaEcologySection(omega) {
  if (!omega || !omega.primaryEquilibrium72_28) return null;
  const eq72 = omega.primaryEquilibrium72_28;
  const eq50 = omega.sensitivity50_50;
  const eq90 = omega.sensitivity90_10;
  const clans = Object.entries(eq72.clanShares || {}).sort((a, b) => b[1] - a[1]);

  const shareBars = make('div', 'omega-bars', ...clans.map(([clan, share], i) => {
    const loyalPart = Math.min(share, eq72.perClanFloor ?? 0.04);
    const adaptPart = Math.max(0, share - loyalPart);
    const bar = make('div', 'omega-bar-track',
      make('span', 'omega-bar-loyal', ''),
      make('span', 'omega-bar-adapt', ''));
    bar.children[0].style.width = (loyalPart * 100).toFixed(1) + '%';
    bar.children[1].style.width = (adaptPart * 100).toFixed(1) + '%';
    bar.children[1].style.background = colors[i % colors.length];
    return make('div', 'omega-bar-row',
      make('strong', 'omega-clan-name', clan),
      bar,
      make('span', 'num omega-share-val', percent(share)),
      make('small', 'muted', '死忠 ' + percent(loyalPart) + ' + 功利 ' + percent(adaptPart)));
  }));

  const sensRows = clans.map(([clan, s72]) => make('tr', '',
    make('td', '', make('strong', '', clan)),
    make('td', 'num', percent(eq50?.clanShares?.[clan])),
    make('td', 'table-good num', percent(s72)),
    make('td', 'num', percent(eq90?.clanShares?.[clan]))));

  const adaptPct = Math.round((eq72.adaptiveMass ?? 0.72) * 100);
  const loyalPct = Math.max(0, 100 - adaptPct);
  const floorPct = ((eq72.perClanFloor ?? 0.04) * 100).toFixed(1);
  const floorCompact = floorPct.replace(/\.0$/, '');
  const eq50Pct = Math.round((eq50?.adaptiveMass ?? 0.50) * 100);
  const eq90Pct = Math.round((eq90?.adaptiveMass ?? 0.93) * 100);

  const ecologyPanel = make('section', 'panel result-sub',
    make('div', 'panel-head compact', make('div', '',
      make('h2', '', adaptPct + '% 功利换职 + ' + loyalPct + '% (' + clans.length + '×' + floorCompact + '%) 死忠稳态天梯生态'),
      make('p', '', 'Optimistic-MWU 收敛误差 NashConv = ' + (eq72.epsilonFloorNashConv ?? 0).toExponential(2) + ' · Hodge 循环克制强度 = ' + percent(eq72.hodge?.cyclicRpsRatio) + '（传递强度占比 ' + percent(eq72.hodge?.transitiveEnergyRatio) + '）'))),
    make('div', 'section-pad omega-two-col',
      make('div', '', make('h3', 'detail-sub', '各职业稳态出场率分解（每职业保底 ' + floorPct + '%）'), shareBars),
      make('div', '', make('h3', 'detail-sub', '环境功利度敏感度扫描'),
        table(['职业', eq50Pct + '% 功利', adaptPct + '% 功利 (基准)', eq90Pct + '% 功利'], sensRows))));

  const ablateRows = (omega.championCardAblation || []).map(a => make('tr', '',
    make('td', '', a.cardName, make('small', 'card-id', ' #' + a.cardId + ' ×' + a.copiesInDeck)),
    make('td', 'num', percent(a.baselineWinRate)),
    make('td', 'num', percent(a.replacedWinRate)),
    make('td', a.marginalWinDelta >= 0 ? 'table-good num' : 'table-bad num',
      (a.marginalWinDelta >= 0 ? '+' : '') + (a.marginalWinDelta * 100).toFixed(1) + '%')));

  const surGen = omega.surrogateGenerations || [];
  const totalVirtual = surGen.reduce((acc, g) => acc + (g.virtualDecksEvaluated || 0), 0);
  const lastTau = surGen.length ? surGen[surGen.length - 1].kendallTau : null;

  const ablationPanel = make('section', 'panel result-sub',
    make('div', 'panel-head compact', make('div', '',
      make('h2', '', 'CMA-MAE 深度代理演化与冠军单卡反事实消融'),
      make('p', '', '5-集成反对称 Set-Transformer 累计虚拟预筛 ' + number(totalVirtual) + ' 套合法构筑' + (lastTau != null ? ' · 留出集排序相关 Kendall τ = ' + lastTau.toFixed(2) : '')))),
    make('div', 'section-pad', ablateRows.length
      ? table(['冠军构筑被替换核心卡', '原构筑胜率', '同种子替换后胜率', '单卡边际贡献 ΔW'], ablateRows)
      : make('p', 'chart-note', '暂无单卡消融数据。')));

  const allLabels = omega.matrixLabels || [];
  const topN = Math.min(8, allLabels.length);
  let heatmapPanel = null;
  if (topN >= 2 && omega.payoffMatrix) {
    // 动态按 72/28 稳态占比（次序按环境胜率）降序选取头部流派渲染热力矩阵，同时兼容历史与新版报告
    const rankedIndices = allLabels.map((lab, idx) => ({
      idx,
      lab,
      share: eq72.archetypeShares?.[lab] ?? 0,
      win: eq72.expectedMetaWinRates?.[lab] ?? 0,
    })).sort((a, b) => (b.share - a.share) || (b.win - a.win) || (a.idx - b.idx)).slice(0, topN);

    const shortName = s => s.replace('·协同组合技', '·组合').replace('·中速控制', '·中控').replace('·快攻节奏', '·快攻').replace('·快攻抢血', '·快攻').replace('·节奏铺场', '·节奏');
    const hRows = rankedIndices.map((rItem, rPos) => make('tr', '',
      make('td', '', make('strong', '', shortName(rItem.lab))),
      ...rankedIndices.map((cItem, cPos) => {
        const v = omega.payoffMatrix[rItem.idx][cItem.idx];
        const cell = make('td', 'num heat-cell', rPos === cPos ? '50%' : Math.round(v * 100) + '%');
        if (rPos !== cPos) {
          const alpha = Math.min(0.55, Math.abs(v - 0.5) * 1.4);
          cell.style.background = v >= 0.5
            ? 'rgba(126, 219, 185, ' + alpha.toFixed(2) + ')'
            : 'rgba(242, 139, 130, ' + alpha.toFixed(2) + ')';
        }
        return cell;
      })));
    heatmapPanel = make('section', 'panel result-sub',
      make('div', 'panel-head compact', make('div', '',
        make('h2', '', '主流生态位经验博弈克制热力矩阵 W'),
        make('p', '', '按天梯稳态占比选取前 ' + topN + ' 大主流流派，行对列的先后手对称胜率（严格满足 W_ij + W_ji = 100%）。'))),
      make('div', 'section-pad', table(['流派 \\ 对手', ...rankedIndices.map(x => shortName(x.lab))], hRows)));
  }

  return make('div', 'omega-stack', ...[ecologyPanel, heatmapPanel, ablationPanel].filter(Boolean));
}

function traceChart(rounds, groups) {
  const chart = make('canvas', 'chart');
  chart.width = 850;
  chart.height = 245;
  const ctx = chart.getContext('2d');
  const left = 55, right = 827, top = 20, bottom = 199;
  const x = i => rounds.length < 2 ? (left + right) / 2 : left + (right - left) * i / (rounds.length - 1);
  const y = score => bottom - (bottom - top) * score;
  ctx.font = '13px system-ui, sans-serif';
  ctx.lineWidth = 1;
  ctx.textAlign = 'right';
  for (const level of [0, .25, .5, .75, 1]) {
    ctx.strokeStyle = '#3b324a';
    ctx.beginPath(); ctx.moveTo(left, y(level)); ctx.lineTo(right, y(level)); ctx.stroke();
    ctx.fillStyle = '#b4a9c8'; ctx.fillText((level * 100) + '%', left - 8, y(level) + 4);
  }
  ctx.textAlign = 'center';
  rounds.forEach((round, i) => {
    if (i !== rounds.length - 1 && i % Math.ceil(rounds.length / 8) !== 0) return;
    ctx.fillStyle = '#b4a9c8'; ctx.fillText('第 ' + round.generation + ' 轮', x(i), bottom + 24);
  });
  groups.forEach((group, index) => {
    const points = rounds.map((round, i) => [x(i), round.leaders.find(lead => lead.ai === group)?.result?.score]);
    ctx.strokeStyle = ctx.fillStyle = colors[index % colors.length];
    ctx.lineWidth = 2.6;
    ctx.beginPath();
    let connected = false;
    for (const [px, score] of points) {
      if (!Number.isFinite(score)) { connected = false; continue; }
      if (connected) ctx.lineTo(px, y(score));
      else ctx.moveTo(px, y(score));
      connected = true;
    }
    ctx.stroke();
    for (const [px, score] of points) if (Number.isFinite(score)) {
      ctx.beginPath(); ctx.arc(px, y(score), 4, 0, Math.PI * 2); ctx.fill();
    }
  });
  return chart;
}

export function renderReport(container, report, poolName) {
  const candidates = report.finalists.map((deck, index) => ({ ...deck, index }));
  const ranks = new Map();
  for (const deck of candidates) {
    deck.rank = (ranks.get(deck.ai) ?? 0) + 1;
    ranks.set(deck.ai, deck.rank);
  }
  const profileIds = report.profiles.map(profile => profile.id);
  const groupFilter = make('select', '');
  groupFilter.setAttribute('aria-label', '按职业筛选');
  groupFilter.append(new Option('全部职业', ''), ...profileIds.map(id => new Option(id, id)));
  let selected = candidates[0];
  const list = make('div');
  const detail = make('div', 'panel');
  const hasOmega = Boolean(report.omegaMeta);

  const ranking = make('section', 'panel', make('div', 'panel-head compact', make('div', '',
    make('h2', '', hasOmega ? '全生态流派强度与天梯占比榜' : '复验排行榜'),
    make('p', '', poolName + ' · 卡包 ' + (report.enabledPacks || []).join(' + ') + ' · 种子 ' + report.seed)),
    make('div', 'result-tools', groupFilter)), list);

  groupFilter.addEventListener('change', () => {
    selected = candidates.find(d => !groupFilter.value || d.ai === groupFilter.value);
    refreshRanking();
  });

  function refreshRanking() {
    const decks = candidates.filter(d => !groupFilter.value || d.ai === groupFilter.value);
    const cols = hasOmega
      ? ['流派构筑', '环境均衡胜率', '72/28 占比', '独立留出复验 (95% 区间)']
      : ['分组构筑', '复验得分', '胜 / 平 / 负', '有效局数'];
    list.replaceChildren(decks.length ? table(cols, decks.map(deck => {
      const result = deck.result;
      const eqWin = deck.expectedMetaWinRate ?? result.score;
      const labelTitle = deck.niche ? (deck.ai + ' · ' + deck.niche) : (deck.ai + ' #' + deck.rank);
      const btn = button(labelTitle, 'text-button', () => { selected = deck; refreshRanking(); });
      btn.setAttribute('aria-pressed', String(deck === selected));
      return make('tr', deck === selected ? 'sel' : '',
        make('td', '', btn, result.invalidPairs ? make('small', 'table-bad', ' · ' + result.invalidPairs + ' 无效对') : null),
        make('td', result.invalidPairs ? 'table-bad num' : 'table-good num', percent(eqWin)),
        make('td', 'num', hasOmega ? percent(deck.metaShare) : (result.wins + ' / ' + result.draws + ' / ' + result.losses)),
        make('td', 'num', hasOmega
          ? (percent(result.score) + ' [' + percent(result.scoreLow95) + '–' + percent(result.scoreHigh95) + ']')
          : number(result.validPairs * 2)));
    })) : make('div', 'section-pad muted', '这个职业没有入围构筑。'));
    renderDeck(detail, selected, candidates, report.finalOpponents);
  }

  const omegaSection = renderOmegaEcologySection(report.omegaMeta);
  const lessons = make('section', 'panel result-sub', make('div', 'panel-head compact', make('div', '', make('h2', '', '演化轮次轨迹'),
    make('p', '', '各职业代表在演化迭代中的环境胜率走势。'))),
  make('div', 'section-pad', traceChart(report.rounds, profileIds), make('div', 'chart-legend',
    ...profileIds.map((id, index) => make('span', '', make('b', 'series-' + (index % colors.length), '◆'), id)))));

  const metricTiles = hasOmega
    ? [
        ['◈', number(report.gamesPlayed), '真实引擎对局数'],
        ['▥', number(candidates.length), 'MAP-Elites 多样性流派'],
        ['⚖', percent(report.omegaMeta.primaryEquilibrium72_28?.hodge?.cyclicRpsRatio), 'Hodge 循环克制指数'],
        ['✓', number(report.invalidPairs), '引擎结算异常对数'],
      ]
    : [
        ['◈', number(report.gamesPlayed), '实战局数'],
        ['▥', number(candidates.length), '入围构筑'],
        ['◇', number(report.invalidPairs), '无效对局对数'],
      ];

  container.replaceChildren(...[tiles(metricTiles), omegaSection,
    make('div', 'result-grid', make('div', 'left-stack', ranking, lessons), detail)].filter(Boolean));
  refreshRanking();
}

function renderDeck(detail, deck, candidates, opponents) {
  if (!deck) { detail.replaceChildren(make('div', 'panel-head compact', make('h2', '', '构筑详情')),
    make('p', 'section-pad', '选择一副入围构筑。')); return; }
  const { result } = deck;
  const wlText = result.wins + '胜' + (result.draws ? result.draws + '平' : '') + result.losses + '负';
  const interval = result.scoreLow95 == null ? '样本不足' : ('留出集 ' + wlText + ' (' + percent(result.score) + ' · 95% 区间 ' + percent(result.scoreLow95) + '–' + percent(result.scoreHigh95) + ')');
  const counts = make('ul', 'detail-list detail-scroll', ...deck.cards.map(c => make('li', '',
    make('span', '', c.name || ('卡号 ' + c.cardId), c.name ? make('small', 'card-id', ' ' + c.cardId) : null), make('strong', 'num', '×' + c.count))));
  const matches = deck.matchups.map((match, i) => [match, opponents[i]]);
  const compare = make('select');
  compare.setAttribute('aria-label', '选择用于卡位对照的构筑');
  compare.append(new Option('对照另一副构筑', ''), ...candidates.filter(d => d !== deck).map(d => new Option(d.niche ? (d.ai + '·' + d.niche) : (d.ai + ' #' + d.rank), d.index)));
  const differences = make('ul', 'detail-list detail-scroll card-differences');
  compare.addEventListener('change', () => {
    const other = compare.value === '' ? null : candidates[Number(compare.value)];
    if (!other) { differences.replaceChildren(); return; }
    const mine = new Map(deck.cards.map(c => [c.cardId, c]));
    const theirs = new Map(other.cards.map(c => [c.cardId, c]));
    const deltas = [...new Set([...mine.keys(), ...theirs.keys()])].map(id => {
      const a = mine.get(id), b = theirs.get(id);
      return [a?.name || b?.name || String(id), (a?.count ?? 0) - (b?.count ?? 0)];
    }).filter(([, diff]) => diff !== 0);
    differences.replaceChildren(...(deltas.length ? deltas.map(([name, diff]) => make('li', '', name,
      make('strong', diff > 0 ? 'table-good' : 'table-bad', diff > 0 ? ('+' + diff) : String(diff))))
      : [make('li', '', '两副构筑的卡表相同。')]));
  });

  const headName = deck.niche ? (deck.ai + ' · ' + deck.niche) : (deck.ai + ' #' + deck.rank);
  const subMeta = deck.metaShare != null
    ? (deck.leaderClan + ' · 天梯占比 ' + percent(deck.metaShare) + ' · 节奏 ' + (deck.paceIndex ?? '—') + ' / 爆发 ' + (deck.burstIndex ?? '—') + ' · ' + interval)
    : (deck.leaderClan + ' · ' + deck.cards.reduce((sum, c) => sum + c.count, 0) + ' 张 · ' + interval);

  detail.replaceChildren(make('div', 'panel-head', make('div', '', make('h2', '', headName), make('p', '', subMeta))),
    make('div', 'section-pad', counts, make('h3', 'detail-sub', '卡位对照'), compare, differences,
      make('h3', 'detail-sub', '逐流派胜率'), make('div', 'opponent-list detail-scroll', ...matches.map(([m, opponent], i) => {
        const score = m.result;
        const row = make('div', 'opponent', make('span', '', m.opponentAi || ('对照 ' + (i + 1))),
          make('strong', score.score >= 0.5 ? 'table-good num' : 'num', percent(score.score)));
        if (opponent?.cards?.length) row.title = opponent.cards.map(c => c.name + '×' + c.count).join('、');
        return row;
      }))));
}

const actions = {
  Opening: '完成换牌', Choice: '完成抉择', PlayCard: '打出', Attack: '攻击', Evolve: '进化', SuperEvolve: '超进化',
  EngageAmulet: '启动护符', FuseCards: '融合', UseExtraPp: '使用额外能量点', EndTurn: '结束回合',
};

function winProbSparkline(frames, currentStep, onJump) {
  if (!frames.some(f => Number.isFinite(f.activeWinProb))) return null;
  const canvas = make('canvas', 'winprob-chart');
  canvas.width = 860;
  canvas.height = 110;
  const ctx = canvas.getContext('2d');
  const padL = 44, padR = 16, padT = 12, padB = 20;
  const xOf = i => frames.length < 2 ? (padL + canvas.width - padR) / 2 : padL + (canvas.width - padL - padR) * i / (frames.length - 1);
  const yOf = p => canvas.height - padB - (canvas.height - padT - padB) * Math.max(0, Math.min(1, p));

  ctx.strokeStyle = '#3b324a';
  ctx.beginPath(); ctx.moveTo(padL, yOf(0.5)); ctx.lineTo(canvas.width - padR, yOf(0.5)); ctx.stroke();
  ctx.fillStyle = '#b4a9c8'; ctx.font = '11px system-ui, sans-serif';
  ctx.fillText('50%', 10, yOf(0.5) + 4);
  ctx.fillText('先手优', 6, padT + 8);

  ctx.strokeStyle = '#c19bfa';
  ctx.lineWidth = 2.2;
  ctx.beginPath();
  frames.forEach((f, i) => {
    const p0Win = f.player === 0 ? (f.activeWinProb ?? 0.5) : 1 - (f.activeWinProb ?? 0.5);
    if (i === 0) ctx.moveTo(xOf(i), yOf(p0Win));
    else ctx.lineTo(xOf(i), yOf(p0Win));
  });
  ctx.stroke();

  const cur = frames[currentStep];
  const curP0 = cur.player === 0 ? (cur.activeWinProb ?? 0.5) : 1 - (cur.activeWinProb ?? 0.5);
  ctx.fillStyle = '#7edbb9';
  ctx.beginPath(); ctx.arc(xOf(currentStep), yOf(curP0), 4.5, 0, Math.PI * 2); ctx.fill();

  canvas.addEventListener('click', ev => {
    const rect = canvas.getBoundingClientRect();
    const ratio = (ev.clientX - rect.left) / Math.max(1, rect.width);
    onJump(Math.round(ratio * (frames.length - 1)));
  });
  return canvas;
}

export function renderSample(container, sample) {
  clearPlayback();
  if (!sample.frames.length) { container.replaceChildren(empty('暂无可播放步骤', sample.error ?? '这局在开场时结束。')); return; }
  const names = sample.candidate === sample.opponent ? [sample.candidate + '（先手）', sample.opponent + '（后手）']
    : [sample.candidate, sample.opponent];
  const winner = sample.error ? ('异常 · ' + sample.error) : sample.winner === -2 ? '平局' : (names[sample.winner] + ' 获胜');
  const board = make('div', 'battle-area');
  const telemetryBox = make('div', 'section-pad omega-telemetry');
  const slider = make('input');
  Object.assign(slider, { type: 'range', min: 0, max: sample.frames.length - 1, value: 0 });
  slider.setAttribute('aria-label', '回放步骤');
  const counter = make('span', 'num');
  let step = 0;
  let timer = null;
  const previous = button('上一步', 'button subtle', () => draw(step - 1));
  const next = button('下一步', 'button subtle', () => draw(step + 1));
  const play = button('自动播放', 'button primary', () => {
    if (timer) { stop(); return; }
    if (step === sample.frames.length - 1) draw(0);
    timer = setInterval(() => draw(step + 1), 720);
    play.textContent = '暂停';
  });
  slider.addEventListener('input', () => { stop(); draw(Number(slider.value)); });
  function stop() { clearInterval(timer); timer = null; play.textContent = '自动播放'; }
  playback = stop;

  function draw(index) {
    step = Math.min(sample.frames.length - 1, Math.max(0, index));
    const frame = sample.frames[step];
    const description = [actions[frame.action] ?? frame.action, frame.source, frame.target ? ('→ ' + frame.target) : ''].filter(Boolean).join(' ');
    const side = (s, idx) => make('div', 'battle-side', make('div', 'battle-leader' + (frame.player === idx ? ' active' : ''),
      make('strong', '', names[idx]), make('strong', 'hp num', String(s.life)),
      make('small', '', s.pp + ' 能量 · ' + s.hand + ' 手牌 · ' + s.deck + ' 牌库')), make('div', 'battle-board',
      ...s.board.map(card => make('div', 'board-card', card.name ?? '卡牌',
        make('small', 'num', card.follower ? (card.attack + ' / ' + card.life) : '护符'))),
      !s.board.length ? make('p', 'empty-inline', '战场为空') : null));
    board.replaceChildren(side(frame.sides[1], 1), make('div', 'action-line',
      make('small', '', '第 ' + frame.turn + ' 回合 · ' + names[frame.player]), make('h3', '', description)), side(frame.sides[0], 0));

    const spark = winProbSparkline(sample.frames, step, targetStep => { stop(); draw(targetStep); });
    const beliefTags = (frame.opponentBeliefTopCards || []).map(t => make('span', 'belief-chip', t));
    const teleNodes = [
      spark ? make('div', '', make('small', 'muted', 'ReshadowNet 实时胜率评估（当前行动方预期胜率 ' + percent(frame.activeWinProb) + '）'), spark) : null,
      beliefTags.length ? make('div', 'belief-row', make('small', 'muted', 'OpponentBeliefNet 推断对手未知牌池高概率核心：'), ...beliefTags) : null
    ].filter(Boolean);
    telemetryBox.hidden = teleNodes.length === 0;
    telemetryBox.replaceChildren(...teleNodes);

    slider.value = step;
    counter.textContent = (step + 1) + ' / ' + sample.frames.length;
    previous.disabled = step === 0;
    next.disabled = step === sample.frames.length - 1;
    if (next.disabled) stop();
  }

  container.replaceChildren(make('section', 'panel', make('div', 'panel-head compact', make('div', '',
    make('h2', '', names[0] + ' 对 ' + names[1]), make('p', '', '先手 ' + names[0] + ' · 种子 ' + sample.seed + ' · ' + winner)),
  link('查看结果', '#results', 'text-link')), board, telemetryBox,
  make('div', 'replay-controls', previous, play, next, slider, counter)));
  draw(0);
}