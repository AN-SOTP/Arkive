// Boss Attacks (Early Preview): a boss's attacks from the game's own data, drawn from above. Each attack is a chain of
// stages (one animation each); a stage moves on to another at a set time, sometimes to one of several on a condition
// the server decides (a hit landing, a new target, a dice roll). The page follows one path through the stages, which
// the user picks where it splits, and shows what happens when and where: hits with their areas, ground warnings,
// projectiles and their later hits, counter windows. Game units: 100 = 1 m; X is the boss's forward, Y its right.

const $ = (id) => document.getElementById(id);
const post = (message) => window.chrome?.webview?.postMessage(message);
const escapeHtml = (text) => String(text ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const metres = (units) => `${+(units / 100).toFixed(2)} m`;

const state = {
  bosses: [], boss: null, attacks: [], attack: null, choices: {}, path: [], items: [], total: 0,
  time: 0, playing: false, speed: 1, last: 0, selected: null, loading: false,
  view: { scale: 0.1, panX: 0, panY: 0, fitted: false },
};

const COLORS = { hit: '#e5484d', warn: '#f5a524', proj: '#4c9aff', other: '#8e8ef0', counter: '#30a46c', stagger: '#a77bf3', move: '#9aa1ab', summon: '#12a594' };

const CONDITIONS = {
  Next: 'next stage', ChangeTarget: 'when it picks a new target', SkillEffectHit: 'whether its hit lands', Probability: 'by chance',
  MultipleProbability: 'at random', CheckArea: 'whether players stand in an area', StatusEffect: 'whether a status is on',
  MultipleStatusEffect: 'by the statuses on', MultipleCheckMoreTarget: 'towards where most players are', MultipleAvoid: 'by how many dodged',
  Avoid: 'whether players dodged', CheckSpot: 'by where it stands', MultipleConfrontMiniGame: 'by the result of a mechanic',
  MultipleCheckArea: 'by where players stand',
};

// ---- Messages from Arkive ----

window.chrome?.webview?.addEventListener('message', (event) => {
  const message = event.data;
  switch (message.type) {
    case 'bosses':
      document.documentElement.dataset.theme = (message.theme ?? '').toLowerCase() === 'light' ? 'light' : 'dark';
      state.bosses = message.bosses ?? [];
      renderBosses();
      $('attackHeader').textContent = state.bosses.length ? `${state.bosses.length} bosses. Pick one to see its attacks.` : 'No bosses were found in the game data.';
      break;
    case 'attacks':
      if (state.boss?.actionFile !== message.actionFile) return;
      state.loading = false;
      state.attacks = message.attacks ?? [];
      renderAttacks();
      break;
    case 'status':
      $('attackHeader').textContent = message.text;
      break;
    case 'error':
      state.loading = false;
      $('attackHeader').textContent = message.message;
      break;
  }
});

// ---- Bosses and attacks ----

function renderBosses() {
  const query = $('bossSearch').value.trim().toLowerCase();
  const list = $('bossList');
  const shown = state.bosses.filter((boss) => !query || boss.name.toLowerCase().includes(query) || boss.actionFile.toLowerCase().includes(query));
  list.innerHTML = shown.map((boss) => `
    <div class="row${boss === state.boss ? ' selected' : ''}" data-file="${escapeHtml(boss.actionFile)}">
      <div>${escapeHtml(boss.name)}${boss.grade >= 10 ? ' <span class="muted">· raid</span>' : ''}</div>
      <div class="sub">${escapeHtml(boss.actionFile)} · ${escapeHtml(boss.model.split('.').pop())}</div>
    </div>`).join('') || '<div class="row muted">No boss matches.</div>';
}

$('bossSearch').addEventListener('input', renderBosses);
$('bossList').addEventListener('click', (event) => {
  const row = event.target.closest('.row[data-file]');
  if (!row) return;
  const boss = state.bosses.find((item) => item.actionFile === row.dataset.file);
  if (!boss || boss === state.boss) return;
  state.boss = boss;
  state.attacks = [];
  state.loading = true;
  selectAttack(null);
  renderBosses();
  $('attackList').innerHTML = '';
  $('attackSearch').hidden = true;
  $('attackHeader').textContent = `Reading ${boss.name}'s attacks…`;
  post({ type: 'attacks', actionFile: boss.actionFile });
});

function renderAttacks() {
  const query = $('attackSearch').value.trim().toLowerCase();
  const shown = state.attacks.filter((attack) => !query || attack.title.toLowerCase().includes(query) || attack.name.toLowerCase().includes(query) ||
    String(attack.id).includes(query));
  $('attackSearch').hidden = state.attacks.length === 0;
  $('attackHeader').textContent = state.attacks.length
    ? `${state.attacks.length} attacks of ${state.boss.name}. Names are the developers' own, put into English word by word.`
    : `${state.boss?.name ?? 'This boss'} has no attacks in its action file.`;
  $('attackList').innerHTML = shown.map((attack) => `
    <div class="row${attack === state.attack ? ' selected' : ''}" data-id="${attack.id}">
      <span class="count">${attack.hitCount} hit${attack.hitCount === 1 ? '' : 's'}</span>
      <div>${escapeHtml(attack.title)}</div>
      <div class="sub">${escapeHtml(attack.name)} · ${attack.id}</div>
    </div>`).join('');
}

$('attackSearch').addEventListener('input', renderAttacks);
$('attackList').addEventListener('click', (event) => {
  const row = event.target.closest('.row[data-id]');
  if (!row) return;
  selectAttack(state.attacks.find((attack) => attack.id === Number(row.dataset.id)) ?? null);
  renderAttacks();
});

function selectAttack(attack) {
  state.attack = attack;
  state.choices = {};
  state.time = 0;
  state.selected = null;
  state.view.fitted = false;
  setPlaying(false);
  $('attackTitle').innerHTML = attack ? escapeHtml(attack.title) : 'Boss Attacks <span class="badge">Early Preview</span>';
  $('attackName').textContent = attack ? `${attack.name} · skill ${attack.id} · ${attack.stages.length} stage${attack.stages.length === 1 ? '' : 's'}` : '';
  $('empty').hidden = !!attack;
  for (const id of ['playButton', 'show3dButton', 'timeSlider']) $(id).disabled = !attack;
  rebuild();
}

// ---- The path through the stages ----

// Stages often share an animation, so a stage is named by its number and its animation.
function stageLabel(index) {
  const stage = state.attack?.stages[index];
  return `stage ${index + 1}${stage?.anim ? ` · ${stage.anim}` : ''}`;
}

function exitOf(stage) {
  return stage.events.filter((event) => event.kind === 'move').sort((a, b) => a.start - b.start)[0] ?? null;
}

// Follows the stages from the first, taking the chosen target wherever a stage can move to several.
function buildPath(attack) {
  const path = [];
  const visits = {};
  let index = 0;
  let time = 0;
  while (attack && index != null && index < attack.stages.length && path.length < 80) {
    // A stage the path has already played starts a loop (a boss repeating a swing towards the most players): the
    // path stops there and says so.
    if (visits[index]) {
      path.at(-1).repeats = index;
      break;
    }
    visits[index] = 1;
    const stage = attack.stages[index];
    const exit = exitOf(stage);
    const end = exit ? Math.min(exit.start, stage.duration || exit.start) : stage.duration;
    const step = { position: path.length, stage, start: time, end: time + Math.max(end, 0.01), exit, next: null };
    path.push(step);
    time = step.end;
    if (!exit || !(exit.stages?.length)) break;
    const pick = Math.min(state.choices[step.position] ?? 0, exit.stages.length - 1);
    step.next = exit.stages[pick];
    index = step.next;
  }
  return path;
}

function rebuild() {
  state.path = state.attack ? buildPath(state.attack) : [];
  state.items = collect(state.path);
  state.total = Math.max(0.5, ...state.items.map((item) => item.time + (item.duration ?? 0)), state.path.at(-1)?.end ?? 0);
  state.time = Math.min(state.time, state.total);
  $('timeSlider').max = state.total.toFixed(2);
  if (!state.view.fitted) fitView();
  renderPaths();
  renderEvents();
  draw();
}

function renderPaths() {
  const box = $('paths');
  if (!state.attack) {
    box.innerHTML = '';
    return;
  }
  const parts = [];
  for (const step of state.path) {
    const anim = step.stage.anim ?? step.stage.name;
    parts.push(`<span title="Stage ${step.stage.index + 1}: ${escapeHtml(step.stage.name)}">${escapeHtml(anim)}</span>`);
    const exit = step.exit;
    if (!exit) continue;
    if ((exit.stages?.length ?? 0) > 1) {
      const options = exit.stages.map((target, index) => {
        const stage = state.attack.stages[target];
        const chance = exit.chances?.[index] != null ? ` (${exit.chances[index]}%)` : '';
        return `<option value="${index}"${index === (state.choices[step.position] ?? 0) ? ' selected' : ''}>${escapeHtml(stageLabel(target))}${chance}</option>`;
      }).join('');
      parts.push(`<span title="The server decides ${escapeHtml(CONDITIONS[exit.condition] ?? exit.condition)}">→ splits ${escapeHtml(CONDITIONS[exit.condition] ?? exit.condition)}:</span>` +
        `<select data-position="${step.position}">${options}</select>`);
    } else if (!(exit.stages?.length)) {
      parts.push(`<span title="${escapeHtml(exit.condition)}">→ moves on ${escapeHtml(CONDITIONS[exit.condition] ?? exit.condition)}, to a stage Arkive can't read yet</span>`);
    } else {
      parts.push('→');
    }
    if (step.repeats != null) parts.push(`<span class="muted">${escapeHtml(stageLabel(step.repeats))} again, repeating from there</span>`);
  }
  box.innerHTML = `<span>Path:</span> ${parts.join(' ')}`;
}

$('paths').addEventListener('change', (event) => {
  const select = event.target.closest('select[data-position]');
  if (!select) return;
  const position = Number(select.dataset.position);
  state.choices[position] = Number(select.value);
  // Later choices belonged to the old path.
  for (const key of Object.keys(state.choices)) if (Number(key) > position) delete state.choices[key];
  state.view.fitted = false;
  rebuild();
});

// ---- What happens, where ----

// A frame is where something stands: x forward and y right of the boss, facing `angle` degrees clockwise from its front.
const BOSS = { x: 0, y: 0, angle: 0 };

function place(frame, area) {
  const radians = frame.angle * Math.PI / 180;
  const cos = Math.cos(radians);
  const sin = Math.sin(radians);
  return {
    x: frame.x + area.offsetX * cos - area.offsetY * sin,
    y: frame.y + area.offsetX * sin + area.offsetY * cos,
    angle: frame.angle + area.offsetAngle,
  };
}

function collect(path) {
  const items = [];
  for (const step of path) {
    for (const event of step.stage.events) {
      if (event.start > step.end - step.start + 1e-4) continue;
      const time = step.start + event.start;
      const base = { time, step, event };
      switch (event.kind) {
        case 'hit':
        case 'effect':
          if (event.kind === 'effect' && event.hit.area.shape === 'none') {
            items.push({ ...base, kind: 'other', what: `Effect (type ${event.hit.key})`, frame: BOSS });
            break;
          }
          items.push({ ...base, kind: event.kind === 'hit' ? 'hit' : 'other', hit: event.hit, frame: place(BOSS, event.hit.area),
            what: event.kind === 'hit' ? 'Hit' : `Other effect (type ${event.hit.key})` });
          break;
        case 'warning':
          items.push({ ...base, kind: 'warn', duration: event.duration, hit: event.hit, frame: place(BOSS, event.hit.area), what: 'Ground warning' });
          break;
        case 'projectile': {
          const spawn = place(BOSS, event.hit.area);
          const projectile = event.projectile;
          const kind = projectile?.kind ?? 'Projectile';
          const lasts = Math.max(0.5, ...(projectile?.hits ?? []).map((hit) => hit.delay + 0.3));
          items.push({ ...base, kind: 'proj', frame: spawn, duration: lasts, projectile,
            what: kind === 'Missile' ? 'Missile launched' : kind === 'FixArea' ? 'Projectile placed' : `Projectile (${kind})` });
          for (const hit of projectile?.hits ?? []) {
            if (hit.hit.area.shape === 'none' && hit.hit.kind !== 'damage') continue;
            // A missile hits wherever its flight takes it, which Arkive does not read yet: its hits are listed, not drawn.
            items.push({ time: time + hit.delay, step, event, kind: hit.hit.kind === 'damage' ? 'hit' : 'other', hit: hit.hit,
              frame: place(spawn, hit.hit.area), parent: projectile, approximate: projectile.delayed, inFlight: kind === 'Missile',
              what: hit.hit.kind === 'damage' ? 'Projectile hit' : `Projectile effect (type ${hit.hit.key})` });
          }
          break;
        }
        case 'summon':
          items.push({ ...base, kind: 'summon', frame: place(BOSS, event.hit.area), what: `Summons NPC ${event.hit.reference}` });
          break;
        case 'counter':
          items.push({ ...base, kind: 'counter', duration: Math.max(event.duration, 0.05), what: 'Counter window' });
          break;
        case 'stagger':
          items.push({ ...base, kind: 'stagger', duration: Math.max(event.duration, 0.05), what: 'Stagger check' });
          break;
        case 'move':
          if (event === step.exit && (event.stages?.length ?? 0) > 1)
            items.push({ ...base, kind: 'move', what: `Splits ${CONDITIONS[event.condition] ?? event.condition}` });
          break;
      }
    }
  }
  return items.sort((a, b) => a.time - b.time);
}

function direction(angle) {
  const a = ((angle % 360) + 540) % 360 - 180;
  if (Math.abs(a) < 1) return 'ahead';
  if (Math.abs(Math.abs(a) - 180) < 1) return 'behind';
  if (Math.abs(a - 90) < 1) return 'right';
  if (Math.abs(a + 90) < 1) return 'left';
  return `${Math.abs(Math.round(a))}° ${a > 0 ? 'right' : 'left'}`;
}

function describeShape(area) {
  const hole = area.inner > 0 ? `, hole ${metres(area.inner)}` : '';
  switch (area.shape) {
    case 'circle': return `${area.inner > 0 ? 'ring' : 'circle'} ${metres(area.range)}${hole}`;
    case 'fan': return `fan ${metres(area.range)}, ${+area.angle.toFixed(1)}°${hole}`;
    case 'rectangle': return `rectangle ${metres(area.range)} × ${metres(area.angle)}`;
    default: return '';
  }
}

function describePlace(item) {
  if (!item.frame) return '';
  if (item.inFlight) return `where the missile meets someone, flying ${direction(item.frame.angle)} from ${metres(Math.hypot(item.frame.x, item.frame.y))} ${direction(Math.atan2(item.frame.y, item.frame.x) * 180 / Math.PI)}`;
  let { x, y } = item.frame;
  // A rectangle runs forward from where it is placed: its middle says better where it lands.
  if (item.hit?.area.shape === 'rectangle') {
    const radians = item.frame.angle * Math.PI / 180;
    x += Math.cos(radians) * item.hit.area.range / 2;
    y += Math.sin(radians) * item.hit.area.range / 2;
  }
  const distance = Math.hypot(x, y);
  const at = distance < 5 ? 'at the boss' : `${metres(distance)} ${direction(Math.atan2(y, x) * 180 / Math.PI)}`;
  const area = item.hit?.area;
  const facing = area && area.shape !== 'circle' && area.shape !== 'none' && Math.abs(((item.frame.angle % 360) + 360) % 360) > 0.5
    ? `, pointing ${direction(item.frame.angle)}` : '';
  const target = area && area.origin !== 0 ? ' · placed on a target (shown around the boss)' : '';
  return at + facing + target;
}

function details(item) {
  const parts = [];
  if (item.hit) {
    const shape = describeShape(item.hit.area);
    if (shape) parts.push(shape);
    if (item.hit.kind === 'damage' && item.hit.power) parts.push(`power ${item.hit.power.toLocaleString('en')}`);
    parts.push(`row ${item.hit.id}`);
  }
  if (item.duration && item.kind !== 'proj') parts.push(`${item.duration.toFixed(2)} s`);
  if (item.event?.decal) parts.push(`${{ Circle: 'circle', FanShape: 'fan', Ractangle: 'rectangle', Ractangle2: 'rectangle', Arrow: 'arrow' }[item.event.decal] ?? item.event.decal} decal`);
  if (item.projectile) parts.push(`${item.projectile.hits.length} hit${item.projectile.hits.length === 1 ? '' : 's'}, file ${item.projectile.id}`);
  if (item.approximate) parts.push('delay read from the projectile file, may be off');
  if (item.kind === 'move') {
    const exit = item.event;
    parts.push(exit.stages.map((target, index) => `${stageLabel(target)}${exit.chances?.[index] != null ? ` ${exit.chances[index]}%` : ''}`).join(' or '));
  }
  return parts.join(' · ');
}

function renderEvents() {
  const body = $('events').tBodies[0];
  body.innerHTML = state.items.map((item, index) => `
    <tr data-index="${index}">
      <td>${item.time.toFixed(2)} s</td>
      <td><span class="kind" style="background:${COLORS[item.kind]}"></span>${escapeHtml(item.what)}</td>
      <td>${escapeHtml(describePlace(item))}</td>
      <td class="muted">${escapeHtml(details(item))}</td>
    </tr>`).join('') || `<tr><td colspan="4" class="muted">${state.attack ? 'Nothing happens on this path that Arkive can read.' : ''}</td></tr>`;
  markEvents();
}

function markEvents() {
  for (const row of $('events').tBodies[0].rows) {
    const item = state.items[Number(row.dataset.index)];
    if (!item) continue;
    row.classList.toggle('selected', item === state.selected);
    row.classList.toggle('past', item.time + (item.duration ?? 0) < state.time - 0.6);
  }
}

$('events').addEventListener('click', (event) => {
  const row = event.target.closest('tr[data-index]');
  if (!row) return;
  select(state.items[Number(row.dataset.index)]);
});

function select(item) {
  state.selected = item ?? null;
  if (item) {
    state.time = item.time;
    setPlaying(false);
  }
  markEvents();
  draw();
}

// ---- Playing ----

function setPlaying(playing) {
  state.playing = playing && !!state.attack;
  $('playButton').textContent = state.playing ? 'Pause' : 'Play';
  if (state.playing) {
    if (state.time >= state.total - 0.01) state.time = 0;
    state.last = performance.now();
    requestAnimationFrame(tick);
  }
}

function tick(now) {
  if (!state.playing) return;
  state.time += (now - state.last) / 1000 * state.speed;
  state.last = now;
  if (state.time > state.total + 0.5) state.time = 0;
  markEvents();
  draw();
  requestAnimationFrame(tick);
}

$('playButton').addEventListener('click', () => setPlaying(!state.playing));
$('speedSelect').addEventListener('change', (event) => { state.speed = Number(event.target.value); });
$('timeSlider').addEventListener('input', (event) => { state.time = Number(event.target.value); setPlaying(false); markEvents(); draw(); });
for (const id of ['allCheck', 'warnCheck']) $(id).addEventListener('change', draw);
$('otherCheck').addEventListener('change', () => { fitView(); draw(); });
document.addEventListener('keydown', (event) => {
  if (event.code === 'Space' && event.target.tagName !== 'INPUT' && event.target.tagName !== 'SELECT' && state.attack) {
    event.preventDefault();
    setPlaying(!state.playing);
  }
});
$('show3dButton').addEventListener('click', () => {
  if (!state.attack || !state.boss) return;
  post({ type: 'show3d', actionFile: state.boss.actionFile, model: state.boss.model, skill: state.attack.id,
    stages: state.path.map((step) => step.stage.index) });
});

// ---- The map ----

const map = $('map');
const mapContext = map.getContext('2d');

function fitView() {
  let extent = 1000;
  for (const item of state.items) {
    // Other effects (server checks, often 30 m wide) are hidden unless asked for, so they do not set the zoom.
    if (!item.frame || item.inFlight || (item.kind === 'other' && !$('otherCheck').checked) || item.kind === 'summon') continue;
    const reach = Math.hypot(item.frame.x, item.frame.y) + (item.hit?.area.shape === 'rectangle'
      ? Math.hypot(item.hit.area.range, item.hit.area.angle / 2) : item.hit?.area.range ?? 0);
    extent = Math.max(extent, Math.min(reach, 6000));
  }
  const width = map.clientWidth || 600;
  const height = map.clientHeight || 400;
  state.view.scale = Math.min(width, height) / 2 / (extent * 1.1);
  state.view.panX = 0;
  state.view.panY = 0;
  state.view.fitted = !!state.attack;
}

function toScreen(x, y) {
  const { scale, panX, panY } = state.view;
  return [map.clientWidth / 2 + panX + y * scale, map.clientHeight / 2 + panY - x * scale];
}

// Traces an area's outline in screen space, placed at `frame`.
function trace(context, area, frame) {
  const steps = 48;
  const points = (radius, from, to) => {
    const list = [];
    for (let i = 0; i <= steps; i++) {
      const angle = (from + (to - from) * i / steps) * Math.PI / 180;
      list.push(toScreen(frame.x + radius * Math.cos(angle), frame.y + radius * Math.sin(angle)));
    }
    return list;
  };
  context.beginPath();
  if (area.shape === 'circle' || (area.shape === 'fan' && area.angle >= 359.5)) {
    const [cx, cy] = toScreen(frame.x, frame.y);
    context.arc(cx, cy, area.range * state.view.scale, 0, Math.PI * 2);
    if (area.inner > 0) {
      context.moveTo(cx + area.inner * state.view.scale, cy);
      context.arc(cx, cy, area.inner * state.view.scale, 0, Math.PI * 2, true);
    }
  } else if (area.shape === 'fan') {
    const from = frame.angle - area.angle / 2;
    const to = frame.angle + area.angle / 2;
    const outer = points(area.range, from, to);
    const inner = area.inner > 0 ? points(area.inner, to, from) : [toScreen(frame.x, frame.y)];
    [...outer, ...inner].forEach(([x, y], index) => (index ? context.lineTo(x, y) : context.moveTo(x, y)));
    context.closePath();
  } else if (area.shape === 'rectangle') {
    // From its place forward along its direction for its length, its width centred across.
    const radians = frame.angle * Math.PI / 180;
    const forward = [Math.cos(radians), Math.sin(radians)];
    const right = [-Math.sin(radians), Math.cos(radians)];
    const half = area.angle / 2;
    const corners = [[0, -half], [area.range, -half], [area.range, half], [0, half]].map(([along, across]) =>
      toScreen(frame.x + forward[0] * along + right[0] * across, frame.y + forward[1] * along + right[1] * across));
    corners.forEach(([x, y], index) => (index ? context.lineTo(x, y) : context.moveTo(x, y)));
    context.closePath();
  }
}

function rgba(hex, alpha) {
  const value = parseInt(hex.slice(1), 16);
  return `rgba(${value >> 16 & 255}, ${value >> 8 & 255}, ${value & 255}, ${alpha})`;
}

function ramp(fraction) {
  const a = [245, 190, 40];
  const b = [200, 30, 60];
  return `#${a.map((value, index) => Math.round(value + (b[index] - value) * fraction).toString(16).padStart(2, '0')).join('')}`;
}

function drawArea(context, item, color, fill, line, dashed) {
  if (!item.hit || item.hit.area.shape === 'none' || item.inFlight) return;
  trace(context, item.hit.area, item.frame);
  context.setLineDash(dashed ? [8, 6] : item.hit.area.origin !== 0 ? [2, 4] : []);
  if (fill > 0) {
    context.fillStyle = rgba(color, fill);
    context.fill('evenodd');
  }
  context.strokeStyle = rgba(color, line);
  context.lineWidth = item === state.selected ? 3 : 1.5;
  context.stroke();
  context.setLineDash([]);
}

function draw() {
  const ratio = window.devicePixelRatio || 1;
  const width = map.clientWidth;
  const height = map.clientHeight;
  if (map.width !== Math.round(width * ratio) || map.height !== Math.round(height * ratio)) {
    map.width = Math.round(width * ratio);
    map.height = Math.round(height * ratio);
  }
  const context = mapContext;
  context.setTransform(ratio, 0, 0, ratio, 0, 0);
  context.clearRect(0, 0, width, height);
  drawGrid(context, width, height);
  const time = state.time;
  const all = $('allCheck').checked;
  const warnings = $('warnCheck').checked;
  const others = $('otherCheck').checked;
  for (const item of state.items) {
    const selected = item === state.selected;
    if (item.kind === 'warn' && warnings) {
      const showing = time >= item.time && time <= item.time + item.duration;
      if (all || showing || selected) drawArea(context, item, COLORS.warn, showing ? 0.12 : 0.04, showing ? 0.95 : 0.4, true);
    } else if (item.kind === 'hit' || (item.kind === 'other' && others)) {
      const color = item.kind === 'other' ? COLORS.other : all ? ramp(state.total > 0 ? item.time / state.total : 0) : COLORS.hit;
      const age = time - item.time;
      if (all) drawArea(context, item, color, 0.16, 0.8, false);
      else if (age >= -0.02 && age <= 0.6) drawArea(context, item, color, 0.45 * (1 - age / 0.6) + 0.1, 1, false);
      else if (age < 0 && age > -1) drawArea(context, item, color, 0, 0.35 * (1 + age), false);
      else if (selected) drawArea(context, item, color, 0.1, 0.8, false);
    } else if (item.kind === 'proj') {
      const showing = time >= item.time && time <= item.time + item.duration;
      if (all || showing || selected) drawProjectile(context, item, showing || selected ? 1 : 0.5);
    } else if (item.kind === 'summon' && (all || Math.abs(time - item.time) < 0.8 || selected)) {
      const [x, y] = toScreen(item.frame.x, item.frame.y);
      context.fillStyle = COLORS.summon;
      context.font = '12px Segoe UI';
      context.fillText('summon', x + 6, y - 6);
      context.beginPath();
      context.arc(x, y, 4, 0, Math.PI * 2);
      context.fill();
    }
  }
  drawBoss(context);
  $('timeSlider').value = Math.min(time, state.total).toFixed(2);
  $('timeText').textContent = `${time.toFixed(2)} s`;
  const counter = state.items.find((item) => item.kind === 'counter' && time >= item.time && time <= item.time + item.duration);
  const stagger = state.items.find((item) => item.kind === 'stagger' && time >= item.time && time <= item.time + item.duration);
  const step = state.path.find((item) => time >= item.start && time < item.end) ?? state.path.at(-1);
  $('mapNote').textContent = state.attack ? [
    step ? `${step.stage.anim ?? step.stage.name}` : '',
    counter ? 'COUNTER WINDOW' : '',
    stagger ? 'STAGGER CHECK' : '',
  ].filter(Boolean).join(' · ') : '';
  drawTimeline();
}

function drawGrid(context, width, height) {
  const styles = getComputedStyle(document.documentElement);
  const fine = styles.getPropertyValue('--grid');
  const strong = styles.getPropertyValue('--grid2');
  const muted = styles.getPropertyValue('--muted');
  const { scale } = state.view;
  const [cx, cy] = toScreen(0, 0);
  const step = scale * 100 >= 6 ? 100 : 500;
  const reach = Math.max(width, height) / scale;
  context.lineWidth = 1;
  for (let value = -Math.ceil(reach / step) * step; value <= reach; value += step) {
    context.strokeStyle = value % 500 === 0 ? strong : fine;
    const x = cx + value * scale;
    const y = cy - value * scale;
    context.beginPath();
    context.moveTo(x, 0); context.lineTo(x, height);
    context.moveTo(0, y); context.lineTo(width, y);
    context.stroke();
  }
  context.fillStyle = muted;
  context.font = '11px Segoe UI';
  for (let radius = 500; radius * scale < Math.max(width, height); radius += 500) {
    context.strokeStyle = strong;
    context.beginPath();
    context.arc(cx, cy, radius * scale, 0, Math.PI * 2);
    context.stroke();
    context.fillText(`${radius / 100} m`, cx + 4, cy - radius * scale - 3);
  }
}

function drawBoss(context) {
  const [x, y] = toScreen(0, 0);
  context.fillStyle = '#4c9aff';
  context.strokeStyle = '#ffffff';
  context.lineWidth = 1.5;
  context.beginPath();
  context.moveTo(x, y - 16);
  context.lineTo(x - 9, y + 8);
  context.lineTo(x, y + 3);
  context.lineTo(x + 9, y + 8);
  context.closePath();
  context.fill();
  context.stroke();
}

function drawProjectile(context, item, alpha) {
  const [x, y] = toScreen(item.frame.x, item.frame.y);
  context.fillStyle = rgba(COLORS.proj, alpha);
  context.strokeStyle = rgba(COLORS.proj, alpha);
  context.lineWidth = item === state.selected ? 3 : 2;
  context.beginPath();
  context.arc(x, y, 5, 0, Math.PI * 2);
  context.fill();
  // A missile flies off its way; how far is not read yet, so the arrow only shows where.
  const radians = item.frame.angle * Math.PI / 180;
  const length = item.projectile?.kind === 'Missile' ? 600 : 150;
  const [tx, ty] = toScreen(item.frame.x + Math.cos(radians) * length, item.frame.y + Math.sin(radians) * length);
  context.setLineDash(item.projectile?.kind === 'Missile' ? [6, 4] : []);
  context.beginPath();
  context.moveTo(x, y);
  context.lineTo(tx, ty);
  context.stroke();
  context.setLineDash([]);
}

let drag = null;
map.addEventListener('pointerdown', (event) => { drag = { x: event.clientX, y: event.clientY }; map.setPointerCapture(event.pointerId); });
map.addEventListener('pointermove', (event) => {
  if (!drag) return;
  state.view.panX += event.clientX - drag.x;
  state.view.panY += event.clientY - drag.y;
  drag = { x: event.clientX, y: event.clientY };
  draw();
});
map.addEventListener('pointerup', () => { drag = null; });
map.addEventListener('wheel', (event) => {
  event.preventDefault();
  const factor = Math.exp(-event.deltaY * 0.0015);
  const rect = map.getBoundingClientRect();
  const mx = event.clientX - rect.left - rect.width / 2 - state.view.panX;
  const my = event.clientY - rect.top - rect.height / 2 - state.view.panY;
  state.view.panX -= mx * (factor - 1);
  state.view.panY -= my * (factor - 1);
  state.view.scale *= factor;
  draw();
}, { passive: false });
map.addEventListener('dblclick', () => { fitView(); draw(); });

// ---- The timeline ----

const timeline = $('timeline');
const timelineContext = timeline.getContext('2d');
const LANES = { warn: 0, counter: 0, stagger: 0, hit: 1, other: 1, proj: 2, summon: 2, move: 2 };
const LEFT = 8;

function timeToX(time) {
  return LEFT + (timeline.clientWidth - LEFT * 2) * (state.total > 0 ? time / state.total : 0);
}

function drawTimeline() {
  const ratio = window.devicePixelRatio || 1;
  const width = timeline.clientWidth;
  const height = timeline.clientHeight;
  if (timeline.width !== Math.round(width * ratio) || timeline.height !== Math.round(height * ratio)) {
    timeline.width = Math.round(width * ratio);
    timeline.height = Math.round(height * ratio);
  }
  const context = timelineContext;
  const styles = getComputedStyle(document.documentElement);
  context.setTransform(ratio, 0, 0, ratio, 0, 0);
  context.clearRect(0, 0, width, height);
  if (!state.attack) return;
  const top = 18;
  const lane = (height - top - 14) / 3;
  state.path.forEach((step, index) => {
    const x0 = timeToX(step.start);
    const x1 = timeToX(step.end);
    context.fillStyle = index % 2 ? styles.getPropertyValue('--panel2') : styles.getPropertyValue('--bg');
    context.fillRect(x0, top, x1 - x0, height - top - 14);
    context.fillStyle = styles.getPropertyValue('--muted');
    context.font = '11px Segoe UI';
    context.save();
    context.beginPath();
    context.rect(x0, 0, x1 - x0, top);
    context.clip();
    context.fillText(step.stage.anim ?? step.stage.name, x0 + 3, 12);
    context.restore();
  });
  for (const item of state.items) {
    const y = top + LANES[item.kind] * lane + lane / 2;
    const x = timeToX(item.time);
    context.fillStyle = COLORS[item.kind];
    context.strokeStyle = COLORS[item.kind];
    if (item.duration && item.kind !== 'proj') {
      context.globalAlpha = 0.55;
      context.fillRect(x, y - lane / 3, Math.max(2, timeToX(item.time + item.duration) - x), lane / 1.5);
      context.globalAlpha = 1;
    } else if (item.kind === 'move') {
      context.beginPath();
      context.moveTo(x, y - 5); context.lineTo(x + 5, y); context.lineTo(x, y + 5); context.lineTo(x - 5, y);
      context.closePath();
      context.fill();
    } else {
      context.beginPath();
      context.arc(x, y, item === state.selected ? 5 : 3.5, 0, Math.PI * 2);
      context.fill();
    }
  }
  // Seconds along the bottom, and where the play head is.
  context.fillStyle = styles.getPropertyValue('--muted');
  context.font = '10px Segoe UI';
  const every = state.total > 12 ? 2 : state.total > 5 ? 1 : 0.5;
  for (let second = 0; second <= state.total; second += every) context.fillText(`${second}s`, timeToX(second) - 4, height - 2);
  const head = timeToX(state.time);
  context.strokeStyle = styles.getPropertyValue('--accent');
  context.lineWidth = 2;
  context.beginPath();
  context.moveTo(head, 0);
  context.lineTo(head, height - 12);
  context.stroke();
}

function itemAt(event) {
  const rect = timeline.getBoundingClientRect();
  const x = event.clientX - rect.left;
  const y = event.clientY - rect.top;
  const top = 18;
  const lane = (rect.height - top - 14) / 3;
  let best = null;
  let distance = 8;
  for (const item of state.items) {
    const ix = timeToX(item.time);
    const iy = top + LANES[item.kind] * lane + lane / 2;
    const inside = item.duration && item.kind !== 'proj' && x >= ix && x <= timeToX(item.time + item.duration) && Math.abs(y - iy) < lane / 2;
    const d = inside ? 0 : Math.hypot(x - ix, (y - iy) / 2);
    if (d < distance) {
      distance = d;
      best = item;
    }
  }
  return best;
}

timeline.addEventListener('click', (event) => {
  if (!state.attack) return;
  const item = itemAt(event);
  if (item) {
    select(item);
    return;
  }
  const rect = timeline.getBoundingClientRect();
  state.time = Math.max(0, Math.min(state.total, (event.clientX - rect.left - LEFT) / (rect.width - LEFT * 2) * state.total));
  setPlaying(false);
  markEvents();
  draw();
});

timeline.addEventListener('mousemove', (event) => {
  const tip = $('tip');
  const item = state.attack ? itemAt(event) : null;
  if (!item) {
    tip.hidden = true;
    return;
  }
  tip.hidden = false;
  tip.textContent = `${item.time.toFixed(2)} s · ${item.what}\n${describePlace(item)}${details(item) ? `\n${details(item)}` : ''}`;
  tip.style.left = `${Math.min(event.clientX + 12, window.innerWidth - 370)}px`;
  tip.style.top = `${event.clientY - 60}px`;
});
timeline.addEventListener('mouseleave', () => { $('tip').hidden = true; });

new ResizeObserver(() => draw()).observe($('stage'));
new ResizeObserver(() => drawTimeline()).observe(timeline);
draw();
post({ type: 'ready' });
