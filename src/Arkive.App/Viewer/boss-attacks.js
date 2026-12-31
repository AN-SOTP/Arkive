// Boss Attacks (Early Preview): a boss's attacks from the game's own data. Each attack is a chain of stages (one
// animation each); a stage moves on to another at a set time, sometimes to one of several on a condition the server
// decides (a hit landing, a new target, a dice roll), and sometimes it may stay and play out. The page follows one path
// through the stages, which the user picks where it splits, and shows what happens when and where: hits with their
// areas, ground warnings, projectiles and their later hits, counter windows. The same path, time and areas are shown
// from above (2D map) or on the boss's model playing the attack (3D view, the model viewer's page in a frame).
// Game units: 100 = 1 m; X is the boss's forward, Y its right; angles turn clockwise seen from above.

import { captureFrame } from './native-frame.js';
import { alignFixedWarnings, exampleTurn, projectileFrame, tracePath } from './boss-projectiles.js';
import { bossCueAt, bossCueRoutes, defaultBranch, stageLength, unlinkedStages, fusionOutcomes, difficultyMode, matchesDifficulty } from './boss-cues.js';
import { createNativePlayback } from './native-playback.js';
import { createAttackAudio } from './boss-audio.js';
import { attackDetails, copyDetails, frameDirection, stepTime, trackRaidCamera } from './playback-tools.js';

const $ = (id) => document.getElementById(id);
const post = (message) => window.chrome?.webview?.postMessage(message);
const audio = createAttackAudio($, post, time => {
  // Keep the notify's exact timestamp. The range control rounds to 10 ms.
  state.time = Math.min(state.total, Math.max(0, time));
  setPlaying(false);
  markEvents();
  draw();
}, () => setPlaying(false));
const escapeHtml = (text) => String(text ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const metres = (units) => `${+(units / 100).toFixed(2)} m`;

const state = {
  bosses: [], boss: null, attacks: [], projectiles: {}, attack: null, variant: 0, cue: null, choices: {}, path: [], items: [], total: 0,
  time: 0, playing: false, speed: 1, last: 0, tick: 0, selected: null,
  view: { scale: 0.1, panX: 0, panY: 0, fitted: false, extent: 1000, bounds: { minX: 0, maxX: 0, minY: 0, maxY: 0 } },
  mode: '2d', sample: 0, target: 0,
  // The game mode the warnings are shown for: null for every mode, a mode's number, or 'other' for a mode no
  // warning's list names.
  gameMode: null,
};

// The 3D view: the frame, the request it last made of Arkive and what Arkive has loaded into it.
const view3d = { frame: null, request: 0, wanted: '', ready: '', loading: false, framed: '', followed: { x: 0, z: 0 } };

// As in game: an ordinary warning is orange, one to Just Guard yellow, a counter window blue.
const COLORS = { hit: '#e5484d', warn: '#ff8f3d', guard: '#ffd60a', proj: '#4c9aff', other: '#8e8ef0', counter: '#3b9dff', stagger: '#a77bf3', move: '#9aa1ab', summon: '#12a594' };
// How long a hit's area stays drawn after it lands.
const FLASH = 0.6;

// What a move to another stage waits on, and how its two outcomes read (a single condition lists the stage for
// "yes" first).
const CONDITIONS = {
  Next: { text: 'next stage' },
  ChangeTarget: { text: 'on whether it finds a new target', yes: 'finds a new target', no: 'finds none' },
  SkillEffectHit: { text: 'on whether its hit lands', yes: 'its hit lands', no: 'its hit misses' },
  Probability: { text: 'by chance', yes: 'chance', no: 'otherwise' },
  CheckArea: { text: 'on whether players stand in an area', yes: 'players are in the area', no: 'nobody is in the area' },
  StatusEffect: { text: 'on whether a status is on', yes: 'the status is on', no: 'the status is off' },
  NpcStatus: { text: "on the boss's own state", yes: 'its state matches', no: 'its state differs' },
  Avoid: { text: 'on whether players dodged', yes: 'players dodged', no: 'nobody dodged' },
  CheckSpot: { text: 'on where it stands', yes: 'at the spot', no: 'not at the spot' },
  MultipleProbability: { text: 'at random' },
  MultipleStatusEffect: { text: 'by the statuses on' },
  MultipleCheckMoreTarget: { text: 'towards where most players are' },
  MultipleAvoid: { text: 'by how many dodged' },
  MultipleConfrontMiniGame: { text: 'by the result of a mechanic' },
  MultipleCheckArea: { text: 'by where players stand' },
  MultipleFaceAngle: { text: 'by which way it faces' },
};
const conditionText = (name) => CONDITIONS[name]?.text ?? name;

window.addEventListener('palettechange', draw);

// ---- Messages from Arkive ----

window.chrome?.webview?.addEventListener('message', (event) => {
  const message = event.data;
  switch (message.type) {
    case 'attackAudio':
      void audio.receive(message);
      break;
    case 'pauseAttack':
      setPlaying(false);
      break;
    case 'arena':
      showArena(message);
      break;
    case 'nativeResult':
      native.show(message);
      break;
    case 'nativeFrame':
      $('nativeVfx').disabled = false;
      if (message.request !== view3d.request) break;
      $('nativeStatus').textContent = message.text;
      if (message.png && !$('vfxPanel').hidden) {
        $('nativeImage').src = 'data:image/png;base64,' + message.png;
        $('nativeSummary').textContent = message.text;
        $('nativeDialog').showModal();
      }
      break;
    case 'bosses':
      state.bosses = message.bosses ?? [];
      state.actors = new Map(state.bosses.flatMap(boss => (boss.npcIds ?? []).map(id => [id, boss])));
      renderBosses();
      setStatus('');
      $('attackHeader').textContent = state.bosses.length ? `${state.bosses.length} bosses. Pick one to see its attacks.` : 'No bosses were found in the game data.';
      break;
    case 'attacks':
      if (state.boss?.actionFile !== message.actionFile) return;
      state.attacks = message.attacks ?? [];
      updateCueRoutes();
      state.projectiles = message.projectiles ?? {};
      setStatus('');
      if (state.opening) {
        const entry = state.opening;
        state.opening = null;
        const attack = state.attacks.find(a => a.id === entry.id && (!entry.match || a.name.includes(entry.match)));
        if (attack) {
          selectAttack(attack, entry.variant, entry.cue);
          if (entry.choices) {
            state.choices = entry.choices;
            state.overlay = entry.overlay;
            state.target = entry.target;
            state.sample = entry.sample;
            state.time = entry.time;
            rebuild();
          }
        }
      }
      renderAttacks();
      $('attackList').querySelector('.selected')?.scrollIntoView({ block: 'nearest' });
      break;
    case 'status':
      setStatus(message.text);
      break;
    case 'error':
      setStatus(message.message);
      break;
    case 'viewer':
      // Arkive's messages for the model viewer's page in the frame.
      for (const listener of viewerListeners) listener({ data: message.message });
      if (message.message.type === 'skill') {
        const count = Object.keys(message.message.substitutions ?? {}).length;
        $('vfxButton').textContent = count ? `Inspect VFX · ${count} approx.` : 'Inspect VFX';
        $('substitutionGroup').hidden = !count;
        $('substitutionSummary').textContent = count
          ? `${count} missing ${count === 1 ? 'system uses a similar effect' : 'systems use similar effects'} from this boss. Turn off to view only the original effects.` : '';
      }
      if (message.message.type === 'environments') view3d.hasLighting = message.message.environments.length > 0;
      break;
    case 'view3dStatus':
      // A bar of unknown length while Arkive gives no fraction; none once it has stopped (an error stays to be read).
      // Progress that arrives after the view is ready (the last step's report can trail it) is not shown.
      if (message.request === view3d.request && view3d.loading) {
        if (message.done) view3d.loading = false;
        showViewStatus(message.text, message.done ? null : message.progress ?? undefined);
      }
      break;
    case 'view3dReady':
      if (message.request !== view3d.request) return;
      audio.reset(message.request, message.sounds);
      view3d.ready = view3d.wanted;
      view3d.loading = false;
      $('arenaButton').disabled = false;
      $('fitAttack').disabled = false;
      native.start();
      showViewStatus('', null);
      frameCamera();
      sync3d(true);
      break;
  }
});

function setStatus(text) {
  $('status').textContent = text ?? '';
  $('status').hidden = !text;
}

// ---- Bosses and attacks ----

function renderBosses() {
  const query = $('bossSearch').value.trim().toLowerCase();
  const shown = state.bosses.filter((boss) => !query || boss.name.toLowerCase().includes(query) || boss.actionFile.toLowerCase().includes(query) ||
    boss.otherNames.some((name) => name.toLowerCase().includes(query)));
  $('bossList').innerHTML = shown.map((boss) => `
    <div class="row${boss === state.boss ? ' selected' : ''}" data-file="${escapeHtml(boss.actionFile)}">
      <div>${escapeHtml(boss.name)}${boss.grade >= 10 ? ' <span class="muted">· raid</span>' : ''}</div>
      <div class="sub">${escapeHtml(boss.actionFile)} · ${escapeHtml(boss.model.split('.').pop())}${boss.otherNames.length ? ` · also ${escapeHtml(boss.otherNames.join(', '))}` : ''}</div>
    </div>`).join('') || '<div class="row muted">No boss matches.</div>';
}

$('bossSearch').addEventListener('input', renderBosses);
$('bossList').addEventListener('click', (event) => {
  const row = event.target.closest('.row[data-file]');
  if (!row) return;
  const boss = state.bosses.find((item) => item.actionFile === row.dataset.file);
  if (!boss || boss === state.boss) return;
  state.back = null;
  openBoss(boss);
});

function openBoss(boss, entry) {
  state.opening = entry;
  resetArena();
  state.boss = boss;
  state.attacks = [];
  state.projectiles = {};
  selectAttack(null);
  for (const item of $('bossList').querySelectorAll('.row')) item.classList.toggle('selected', item.dataset.file === boss.actionFile);
  $('attackList').innerHTML = '';
  $('attackSearch').hidden = true;
  $('difficultyFilters').hidden = true;
  $('difficultyFilter').value = $('evidenceFilter').value = '';
  $('warningFilter').hidden = true;
  $('attackHeader').textContent = `${boss.name}`;
  setStatus(`Reading ${boss.name}'s attacks…`);
  post({ type: 'attacks', actionFile: boss.actionFile });
}

// The giant uses separate action files. Matching action names and effect families identify
// counterparts, not a spawn transform or a timestamp at which to overlay them.
const giantActions = new Map([
  [4273825, ['MN_KZZY_04', 4274401, '왼팔 내뻗기']],
  [4273826, ['MN_KZZY_04', 4274402, '양팔 조이기']],
  [4273883, ['MN_KZZY_04', 4274403, '왼팔 솟']],
  [4273850, ['MN_KZZY_05', 4276301, '양발 걷기']],
  [4273851, ['MN_KZZY_05', 4276302, '양발 긁기']],
  [4273884, ['MN_KZZY_05', 4276303, '양발 휘두르기']],
]);

function relatedActors() {
  const entries = new Map();
  for (const item of state.items) {
    if (item.kind !== 'summon') continue;
    const boss = state.actors?.get(item.hit.reference);
    if (boss && boss !== state.boss) entries.set(boss, { boss });
  }
  const giant = state.boss.actionFile === 'MN_KZAY_00' && giantActions.get(state.attack.id);
  if (giant) {
    const [file, id, match] = giant;
    const boss = state.bosses.find(b => b.actionFile === file);
    if (boss && state.attack.name.replaceAll('_', ' ').includes(match)) entries.set(boss, { boss, id, match });
  }
  return [...entries.values()];
}

$('paths').addEventListener('click', event => {
  const button = event.target.closest('[data-actor]');
  if (!button) return;
  const returning = button.dataset.actor === 'back';
  const entry = returning ? state.back : state.related[Number(button.dataset.actor)];
  if (!entry) return;
  state.back = returning ? null : { boss: state.boss, id: state.attack.id, variant: state.variant, choices: state.choices,
    time: state.time, target: state.target, sample: state.sample, cue: state.cue, overlay: state.overlay, query: $('bossSearch').value };
  $('bossSearch').value = entry.query ?? entry.boss.actionFile;
  $('attackSearch').value = $('warningFilter').value = '';
  renderBosses();
  openBoss(entry.boss, entry);
});

// ---- Game modes ----
// A warning can be listed for some game modes only. The files number the modes; the names come from what the game
// shows: warnings listed 0 and 4 show in Normal and in Solo / Matchmaking and not in Hard or Nightmare, and raids
// that gained a Solo mode later list 4 alone. Warnings listed 0, 4 and 1 show everywhere but in Nightmare, so 1 is
// Hard. Nightmare's number is not known.
const MODE_NAMES = { 0: 'Normal', 1: 'Hard', 4: 'Solo' };
const modeName = (mode) => MODE_NAMES[mode] ?? `mode ${mode}`;
const modeList = (modes) => modes.map(modeName).join(modes.length === 2 ? ' and ' : ', ');
const pickedModeName = () => (state.gameMode === 'other' ? 'Nightmare' : state.gameMode === 4 ? 'Solo / Matchmaking' : modeName(state.gameMode));
// Whether something listed for `modes` (null: every mode) shows in the picked game mode.
const inMode = (modes) => !modes || state.gameMode === null || modes.includes(state.gameMode);

// Whether the game draws a ground warning for the hits an attack's boss deals itself: none of them, some, all but
// only in the game modes the warnings are listed for, or all. With a game mode picked, as that mode draws them.
// Null for an attack with no such hits.
function warningState(attack) {
  if (!attack.directHits) return null;
  const mode = state.gameMode;
  const hits = attack.stages.flatMap((stage) => stage.events).filter((event) => event.warned === true || event.warned === false);
  const covered = hits.filter((event) => event.warned && inMode(event.modes)).length;
  const where = mode === null ? '' : ` in ${pickedModeName()}`;
  if (covered === 0) return { kind: 'none', text: `no warning${where}`, tip: `None of its ${hits.length} own hits has a ground warning${where}.` };
  if (covered < hits.length) {
    return { kind: 'part', text: `${covered} of ${hits.length} warned`, tip: `${hits.length - covered} of its ${hits.length} own hits have no ground warning${where}.` };
  }
  const limited = hits.filter((event) => event.modes).length;
  if (mode === null && limited > 0) {
    return { kind: 'modes', text: `${attack.warningModes.map(modeName).join(', ')} only`,
      tip: `Every hit has a ground warning, but ${limited} of them only in ${modeList(attack.warningModes)}.` };
  }
  return { kind: 'full', text: 'warned', tip: `Every one of its own hits has a ground warning${mode === null ? ', in every game mode' : where}.` };
}

const cueLabels = { guard: 'Just Guard', counter: 'Counter' };

function updateCueRoutes() {
  for (const attack of state.attacks) {
    const modes = attack.byMode ??= new Map();
    if (!modes.has(state.gameMode)) {
      modes.set(state.gameMode, { routes: bossCueRoutes(attack, state.gameMode), warning: warningState(attack) });
    }
    Object.assign(attack, modes.get(state.gameMode));
  }
}

function searchCue(query) {
  if (query === 'counter' || query === 'counters') return 'counter';
  if (query === 'just guard') return 'guard';
  return null;
}

const evidenceNames = { exclusive: 'named exclusive', label: 'named', variant: 'effect change', rule: 'skill override', candidate: 'unverified' };
function difficultyTip(items) {
  return items.map(item => `${item.mode} (${evidenceNames[item.evidence]}): ${item.detail}`).join('\n');
}

function renderAttacks() {
  const query = $('attackSearch').value.trim().toLowerCase();
  const filter = $('warningFilter').value;
  const mode = $('difficultyFilter').value;
  const unknown = mode === 'unknown';
  const source = $('evidenceFilter');
  source.disabled = unknown;
  source.querySelector('[value="additions"]').hidden = mode !== 'Extreme';
  if (mode !== 'Extreme' && source.value === 'additions') source.value = '';
  const evidence = unknown ? '' : source.value;
  const matches = item => matchesDifficulty(item, mode, evidence);
  const cue = searchCue(query);
  const shown = state.attacks.filter(attack => {
    const items = attack.difficulties ?? [];
    if (unknown ? items.length : (mode || evidence) && !items.some(matches)) return false;
    if (filter && (cueLabels[filter] ? !attack.routes[filter].size : attack.warning?.kind !== filter)) return false;
    if (cue) return attack.routes[cue].size > 0;
    return !query || attack.title.toLowerCase().includes(query) || attack.name.toLowerCase().includes(query) ||
      String(attack.id).includes(query) || (attack.routes.guard.size && 'just guard'.includes(query));
  });
  // Put the event additions before broad overrides, retaining file order in each group.
  if (mode === 'Extreme' && !evidence) {
    const added = attack => attack.difficulties.some(item => matchesDifficulty(item, mode, 'additions'));
    shown.sort((a, b) => Number(added(b)) - Number(added(a)));
  }
  $('attackSearch').hidden = state.attacks.length === 0;
  $('difficultyFilters').hidden = state.attacks.length === 0;
  $('warningFilter').hidden = state.attacks.length === 0;
  const unwarned = state.attacks.filter((attack) => ['none', 'part'].includes(attack.warning?.kind)).length;
  $('attackHeader').textContent = state.attacks.length
    ? `${state.attacks.length} attacks of ${state.boss.name}; ${unwarned} have hits with no ground warning${state.gameMode === null ? '' : ` in ${pickedModeName()}`}. Names are the developers' own, put into English word by word.`
    : `${state.boss?.name ?? 'This boss'} has no attacks in its action file.`;
  if (mode || evidence) $('attackHeader').textContent = `${shown.length} of ${state.attacks.length} attacks · Hover a tag for evidence. Filters do not change playback.`;
  $('attackList').innerHTML = shown.map((attack) => {
    const warning = attack.warning;
    const items = (attack.difficulties ?? []).filter(matches);
    const extreme = (attack.difficulties ?? []).filter(item => difficultyMode(item) === 'Extreme');
    const difficulty = items.map(item => {
      const group = difficultyMode(item) === 'Extreme';
      if (group && item !== extreme.find(matches)) return '';
      const suffix = { candidate: '?', exclusive: ' only', variant: ' Δ', rule: ' rule' }[item.evidence] ?? '';
      const exclusive = !group && item.evidence === 'exclusive';
      const label = group ? 'Extreme' : item.mode + suffix;
      return `<span class="tag difficulty${exclusive ? ' exclusive' : ''}" title="${escapeHtml(difficultyTip(group ? extreme : [item]))}">${escapeHtml(label)}</span> `;
    }).join('');
    const badges = Object.entries(cueLabels).filter(([kind]) => attack.routes[kind].size)
      .map(([kind, label]) => `<button class="tag ${kind}" data-cue="${kind}" title="Show ${label} path">${label}</button> `).join('');
    return `
    <div class="row${attack === state.attack ? ' selected' : ''}" data-id="${attack.id}">
      <span class="count">${attack.hitCount} hit${attack.hitCount === 1 ? '' : 's'}</span>
      <div>${escapeHtml(attack.title)}</div>
      <div class="sub attackInfo">${badges}${warning ? `<span class="tag ${warning.kind}" title="${escapeHtml(warning.tip)}">${escapeHtml(warning.text)}</span> ` : ''}${difficulty}<span class="attackId">${escapeHtml(attack.name)} · ${attack.id}</span></div>
    </div>`;
  }).join('') || '<div class="row muted">No attack matches.</div>';
}

$('attackSearch').addEventListener('input', renderAttacks);
$('warningFilter').addEventListener('change', renderAttacks);
$('difficultyFilter').addEventListener('change', renderAttacks);
$('evidenceFilter').addEventListener('change', renderAttacks);
$('modeSelect').addEventListener('change', () => {
  const value = $('modeSelect').value;
  state.gameMode = value === '' ? null : value === 'other' ? 'other' : Number(value);
  updateCueRoutes();
  renderAttacks();
  renderPaths();
  renderEvents();
  refreshGround();
  draw();
});

// Items the lists and views leave out: effects that deal no damage unless asked for, and warnings the picked game
// mode does not show.
const hidden = (item) => (item.kind === 'other' && !$('otherCheck').checked) || (item.kind === 'warn' && !inMode(item.event?.modes));
$('attackList').addEventListener('click', (event) => {
  const row = event.target.closest('.row[data-id]');
  if (!row) return;
  const filter = $('warningFilter').value;
  const cue = event.target.closest('[data-cue]')?.dataset.cue ??
    (cueLabels[filter] ? filter : searchCue($('attackSearch').value.trim().toLowerCase()));
  selectAttack(state.attacks.find((attack) => attack.id === Number(row.dataset.id)) ?? null, undefined, cue);
  for (const item of $('attackList').querySelectorAll('.row')) item.classList.toggle('selected', item === row);
});

function selectAttack(attack, variant, cue) {
  if (!attack) {
    stopTracking();
    audio.reset();
    native.stop();
    view3d.request++;
    view3d.wanted = '';
    view3d.ready = '';
    view3d.loading = false;
    $('arenaButton').disabled = true;
    $('fitAttack').disabled = true;
    view3d.framed = '';
    showViewStatus('', null);
  }
  if (state.attack !== attack) state.overlay = false;
  state.attack = attack;
  state.sample = 0;
  state.target = 0;
  state.cue = cue ?? (attack?.routes.guard.size ? 'guard' : 'counter');
  const preferred = attack?.routes[state.cue];
  const alternate = state.cue === 'guard' ? attack?.routes.counter : attack?.routes.guard;
  state.variant = variant ?? preferred?.keys().next().value ?? 0;
  state.choices = { ...(preferred?.get(state.variant) ?? alternate?.get(state.variant)) };
  state.time = 0;
  state.selected = null;
  state.view.fitted = false;
  setPlaying(false);
  $('attackTitle').innerHTML = attack ? escapeHtml(attack.title) : 'Boss Attacks <span class="badge">Early Preview</span>';
  $('attackName').textContent = attack ? `${attack.name} · skill ${attack.id} · ${attack.stages.length} stage${attack.stages.length === 1 ? '' : 's'}` : '';
  $('attackName').title = difficultyTip(attack?.difficulties ?? []);
  $('empty').hidden = !!attack;
  for (const id of ['playButton', 'timeSlider', 'copyAttack']) $(id).disabled = !attack;
  rebuild();
}

// ---- The path through the stages ----

// Stages often share an animation, so a stage is named by its number and its animation.
function stageLabel(index) {
  const stage = state.attack?.stages[index];
  return `stage ${index + 1}${stage?.anim ? ` · ${stage.anim}` : ''}`;
}

// The game gives a stage one move at most.
function exitOf(stage) {
  return stage.events.filter((event) => event.kind === 'move').sort((a, b) => a.start - b.start)[0] ?? null;
}

// What choosing an exit's option means: the stage it goes to, or staying (-1) until the stage ends.
function optionLabel(exit, index) {
  const target = exit.stages[index];
  const condition = CONDITIONS[exit.condition];
  const chance = exit.chances?.[index] != null ? `${exit.chances[index]}%` : '';
  const when = exit.hasFallback && index === exit.stages.length - 1 ? 'none match'
    : exit.condition === 'Probability' ? chance
    : exit.stages.length === 2 && condition?.yes ? (index === 0 ? condition.yes : condition.no)
    : [`option ${index + 1}`, chance].filter(Boolean).join(', ');
  return `${when}: ${target === -2 ? 'end of variant' : target < 0 ? 'stays in this stage' : stageLabel(target)}`;
}

// Follow the selected variant, taking the chosen option wherever a stage can move to several.
function buildPath(attack) {
  const path = [];
  const visited = new Set();
  let index = state.variant;
  let time = 0;
  while (attack && index != null && index < attack.stages.length && path.length < 80) {
    // A stage the path has already played starts a loop (a boss repeating a swing towards the most players): the
    // path stops there and says so.
    if (visited.has(index)) {
      path.at(-1).repeats = index;
      break;
    }
    visited.add(index);
    const stage = attack.stages[index];
    const exit = exitOf(stage);
    const options = exit?.stages ?? [];
    const pick = options.length ? Math.min(state.choices[path.length] ?? defaultBranch(options), options.length - 1) : -1;
    const target = pick >= 0 ? options[pick] : null;
    // Moving on cuts the stage at the move's time; staying, or having nowhere to go, plays it out.
    const step = { position: path.length, stage, start: time, end: time + stageLength(stage, exit, target), exit, pick, next: target != null && target >= 0 ? target : null };
    path.push(step);
    time = step.end;
    index = step.next;
  }
  return path;
}

function rebuild() {
  state.path = state.attack ? buildPath(state.attack) : [];
  state.items = collect(state.path);
  if (!state.items.some(item => item.flight?.spread)) state.sample = 0;
  if (!state.items.some(item => item.flight?.trace)) state.target = 0;
  const pathEnd = state.path.at(-1)?.end ?? 0;
  // A stationary decal can outlive the animation by seconds. Keep late hits and missiles, not idle decal time.
  const visualEnd = state.path.reduce((end, step) => Math.max(end, step.start + (step.stage.visualEnd ?? 0)), 0);
  state.total = state.items.reduce((end, item) => {
    const duration = item.kind === 'proj' && !item.flight ? 0 : item.duration ?? 0;
    return Math.max(end, Math.min(item.time + duration, pathEnd + 3));
  }, Math.max(0.5, pathEnd, Math.min(visualEnd, pathEnd + 0.4)));
  state.time = Math.min(state.time, state.total);
  $('timeSlider').max = state.total.toFixed(2);
  if (!state.view.fitted) fitView();
  renderPaths();
  renderEvents();
  request3d();
  draw();
}

function renderPaths() {
  const box = $('paths');
  $('summonKey').hidden = !state.items.some(item => item.kind === 'summon' && !item.unplaced);
  const back = state.back ? `<button data-actor="back">← ${escapeHtml(state.back.boss.name)}</button>` : '';
  if (!state.attack) {
    box.innerHTML = back;
    return;
  }
  state.related = relatedActors();
  const parts = state.related.map((entry, i) => {
    const duplicate = state.related.some(other => other !== entry && other.boss.name === entry.boss.name);
    const label = escapeHtml(entry.boss.name + (duplicate ? ' · ' + entry.boss.actionFile : ''));
    return `<button data-actor="${i}" title="Inspect this actor separately">${entry.match ? 'Related' : 'Summon'}: ${label}</button>`;
  });
  if (state.related.some(entry => entry.match) && state.mode === '3d')
    parts.push(`<label title="Illustration only. Starts the related action at the boss’s starting position. Server timing and placement are unknown."><input type="checkbox" data-overlay ${state.overlay ? 'checked' : ''}> Example overlay</label>`);
  if (back) parts.unshift(back);
  if (state.items.some(item => item.flight?.spread)) {
    const options = ['Base angles', 'Example spread 1', 'Example spread 2', 'Example spread 3'];
    parts.push('<select data-spread aria-label="Projectile angles" title="Random angles: examples assume a centred, uniform arc. Actual rolls and targeting are unknown.">' +
      options.map((label, i) => `<option value="${i}"${state.sample === i ? ' selected' : ''}>${label}</option>`).join('') + '</select>');
  }
  if (state.items.some(item => item.flight?.trace)) {
    const options = ['Homing: launch heading only', 'Example target: ahead', 'Example target: left', 'Example target: right'];
    parts.push('<select data-target aria-label="Homing preview" title="The target and steering are unknown. Examples use a fixed point about 10 m from the boss at launch.">' +
      options.map((label, i) => `<option value="${i}"${state.target === i ? ' selected' : ''}>${label}</option>`).join('') + '</select>');
  }
  const unlinked = unlinkedStages(state.attack);
  if (state.attack.variantStarts.length > 1 || unlinked.length) {
    const options = state.attack.variantStarts.map((start, i) => {
      const labels = Object.entries(cueLabels).filter(([kind]) => state.attack.routes[kind].has(start)).map(([, label]) => label);
      return `<option value="${start}"${start === state.variant ? ' selected' : ''}>${[`Variant ${i + 1}`, ...labels].join(' · ')}</option>`;
    });
    if (unlinked.length) {
      const extra = unlinked.map(stage =>
        `<option value="${stage.index}"${stage.index === state.variant ? ' selected' : ''}>Unlinked · ${escapeHtml(stageLabel(stage.index))}</option>`);
      options.push(`<optgroup label="Unlinked stages">${extra.join('')}</optgroup>`);
    }
    parts.push(`<select aria-label="Attack variant" data-variant>${options.join('')}</select>`);
    if (unlinked.some(stage => stage.index === state.variant))
      parts.push('<span class="muted">Manual start · no recorded path to this stage</span>');
  }
  const outcomes = fusionOutcomes(state.attack, state.variant);
  if (outcomes.length) {
    const current = outcomes.findIndex(route => state.path.some(step => step.stage.index === route.index));
    parts.push('<label>Cones cleared <select aria-label="Cones cleared" data-cones>' +
      outcomes.map((route, i) => `<option value="${i}"${current === i ? ' selected' : ''}>${route.label}</option>`).join('') +
      '</select></label>');
    // Count the actual launches, including the delayed forward blast on full success.
    const explosions = state.path.reduce((count, step) => count + step.stage.events.filter(event =>
      event.kind === 'projectile' && event.projectileId === 430003407 && event.start <= step.end - step.start + .0001).length, 0);
    if (explosions) parts.push(`<span class="muted">${explosions} explosion${explosions === 1 ? '' : 's'}</span>`);
  }
  for (const step of state.path) {
    parts.push(`<span title="${escapeHtml(stageLabel(step.stage.index))}: ${escapeHtml(step.stage.name)}">${escapeHtml(step.stage.anim ?? step.stage.name)}</span>`);
    const exit = step.exit;
    if (exit && exit.stages.length > 1) {
      const options = exit.stages.map((_, index) =>
        `<option value="${index}"${index === step.pick ? ' selected' : ''}>${escapeHtml(optionLabel(exit, index))}</option>`).join('');
      parts.push(`<span title="The server decides this as the fight goes">→ splits ${escapeHtml(conditionText(exit.condition))}:</span>` +
        `<select data-position="${step.position}">${options}</select>`);
    } else if (exit && exit.stages.length === 0 && exit.condition !== 'Next') {
      parts.push(`<span class="muted">→ moves on ${escapeHtml(conditionText(exit.condition))}, to a stage Arkive can't read</span>`);
    } else if (step.next != null) {
      parts.push('→');
    }
    if (step.repeats != null) parts.push(`<span class="muted">${escapeHtml(stageLabel(step.repeats))} again, repeating from there</span>`);
  }
  box.innerHTML = `<span>Path:</span> ${parts.join(' ')}`;
}

$('paths').addEventListener('change', (event) => {
  if (event.target.matches('[data-overlay]')) {
    state.overlay = event.target.checked;
    request3d();
    return;
  }
  if (event.target.matches('select[data-spread], select[data-target]')) {
    if (event.target.matches('[data-target]')) state.target = Number(event.target.value);
    else state.sample = Number(event.target.value);
    state.selected = null;
    state.items = collect(state.path);
    renderEvents();
    sync3d(true);
    draw();
    return;
  }
  if (event.target.matches('select[data-variant]')) {
    selectAttack(state.attack, Number(event.target.value), state.cue);
    return;
  }
  if (event.target.matches('select[data-cones]')) {
    const route = fusionOutcomes(state.attack, state.variant)[Number(event.target.value)];
    if (route) {
      state.choices = { ...route.choices };
      state.view.fitted = false;
      rebuild();
    }
    return;
  }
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

// An area turns by its own angle within the frame it is placed in, and its offset is along and across the way it
// then points: rows that share an offset and differ in angle make a ring, and a rectangle offset by half its length
// lies centred at any angle (a cross slash is two of them).
function place(frame, area) {
  const angle = frame.angle + area.offsetAngle;
  const cos = Math.cos(angle * Math.PI / 180);
  const sin = Math.sin(angle * Math.PI / 180);
  return {
    x: frame.x + area.offsetX * cos - area.offsetY * sin,
    y: frame.y + area.offsetX * sin + area.offsetY * cos,
    angle,
  };
}

// What a hit row that deals no damage does, as far as Arkive knows.
function effectName(hit) {
  if (hit.kind === 'status') return `Puts status ${hit.reference} on`;
  if (hit.kind === 'statusRemoved') return `Takes status ${hit.reference} off`;
  return `Other effect (type ${hit.key})`;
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
          items.push({ ...base, kind: event.kind === 'hit' ? 'hit' : 'other', hit: event.hit,
            frame: event.hit.area.shape === 'none' ? BOSS : place(BOSS, event.hit.area), what: event.kind === 'hit' ? 'Hit' : effectName(event.hit) });
          break;
        case 'warning':
          items.push({ ...base, kind: 'warn', guard: event.justGuard, duration: event.duration, hit: event.hit, frame: place(BOSS, event.hit.area),
            what: event.justGuard ? 'Just Guard warning' : 'Ground warning' });
          break;
        case 'projectile':
          collectProjectile(items, base, event);
          for (const child of event.spawns ?? []) {
            const spawned = { ...base, time: base.time + child.delay, anchor: base.time, parentId: event.projectileId,
              unplaced: child.positionKnown === false || !!child.hit.area.origin };
            const frame = { x: child.x, y: child.y, angle: child.angle, fixedWorld: child.fixedWorld };
            if (child.hit.kind === 'summon') {
              items.push({ ...spawned, kind: 'summon', frame, hit: child.hit, what: `Summons NPC ${child.hit.reference}` });
            } else {
              collectProjectile(items, spawned, { projectileId: child.hit.reference, hit: child.hit }, frame);
            }
          }
          break;
        case 'summon':
          items.push({ ...base, kind: 'summon', frame: event.spawns?.[0] ?? BOSS, hit: event.hit,
            unplaced: !event.spawns?.[0]?.positionKnown, what: `Summons NPC ${event.hit.reference}` });
          break;
        case 'counter':
          items.push({ ...base, kind: 'counter', duration: Math.max(event.duration, 0.05), what: 'Counter window' });
          break;
        case 'stagger':
          items.push({ ...base, kind: 'stagger', duration: Math.max(event.duration, 0.05), what: 'Stagger check' });
          break;
        case 'move':
          if (event === step.exit && event.stages.length > 1)
            items.push({ ...base, kind: 'move', what: `Splits ${conditionText(event.condition)}` });
          break;
      }
    }
  }
  alignFixedWarnings(items);
  return items.sort((a, b) => a.time - b.time);
}

// A projectile appears at its row's place. A FixArea stays there and deals its hits by its timers; a missile flies
// off the way it faces at its speed and deals its hit to whoever it meets on the way.
function collectProjectile(items, base, event, placed) {
  const launch = event.launch;
  const projectile = state.projectiles[event.projectileId];
  const spread = launch && projectile?.kind !== 'FixArea' && event.hit.offsetAngleRandom > 0 && event.hit.offsetAngleRandom <= 360 ? event.hit.offsetAngleRandom : 0;
  const spawn = placed ?? (launch ? { x: launch.x, y: launch.y, angle: launch.angle + exampleTurn(launch, spread, state.sample) }
    : place(BOSS, event.hit.area));
  const kind = projectile?.kind ?? 'Projectile';
  const hits = projectile?.hits ?? [];
  const flies = kind !== 'FixArea';
  const trace = kind === 'Trace';
  const path = trace && tracePath(spawn, projectile.speed, projectile.lifetime, state.target);
  const flight = (kind === 'Missile' || trace) && projectile.speed > 0 && projectile.lifetime > 0
    ? { speed: projectile.speed, lifetime: projectile.lifetime, angle: spawn.angle, spread, trace, path, from: base.time } : null;
  const lasts = flight ? flight.lifetime : Math.max(0.5, ...hits.map((hit) => hit.delay + (hit.repeats - 1) * hit.interval + 0.3));
  items.push({ ...base, event, kind: 'proj', frame: spawn, duration: lasts, projectile, flight, hit: event.hit,
    what: { Missile: 'Missile launched', FixArea: 'Projectile placed', Grenade: 'Grenade thrown', Trace: 'Homing projectile launched' }[kind] ?? `Projectile (${kind})` });
  for (const hit of hits) {
    if (!flies && projectile.certain && (hit.hit.kind === 'summon' || hit.hit.kind === 'projectile' && state.projectiles[hit.hit.reference])) continue;
    if (projectile.lifetime > 0 && hit.delay > projectile.lifetime + .0001) continue;
    const repeats = projectile.lifetime > 0 && hit.interval > 0
      ? Math.min(hit.repeats, 1 + Math.floor((projectile.lifetime - hit.delay + .0001) / hit.interval)) : hit.repeats;
    if (hit.hit.area.shape === 'none' && hit.hit.kind !== 'damage') continue;
    const damage = hit.hit.kind === 'damage';
    const name = flies ? { Missile: 'Missile', Grenade: 'Grenade', Trace: 'Homing projectile' }[kind] ?? 'Projectile' : 'Projectile';
    items.push({ time: base.time + hit.delay, step: base.step, event, kind: damage ? 'hit' : 'other', hit: hit.hit,
      frame: place(spawn, hit.hit.area), parent: projectile, uncertain: !projectile.certain,
      // It lands where the projectile was put, wherever the boss has moved to since.
      anchor: base.anchor ?? base.time,
      // A lasting area hits again and again; a flying projectile's hit lands along its flight.
      lasting: repeats > 1 ? { repeats, interval: hit.interval } : null,
      duration: flight ? Math.max(0, flight.lifetime - hit.delay) : repeats > 1 ? (repeats - 1) * hit.interval : undefined,
      flight, inFlight: flies,
      what: `${name}${damage ? ' hit' : `: ${effectName(hit.hit).toLowerCase()}`}${repeats > 1 ? `, ${repeats} times` : ''}` });
  }
}

// Where a flying projectile's hit is at a time: along the way it faces, from where it was launched.
function flightFrame(item, time) {
  return projectileFrame(item.frame, item.flight, time - item.flight.from);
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

// Where the server places something that does not start from the boss.
function originText(area) {
  if (!area || area.origin === 0) return '';
  if (area.origin === 1) return 'placed on a target';
  if ((area.origin === 5 || area.origin === 6) && (area.originNear > 0 || area.originFar > 0)) {
    const distances = [area.originNear, area.originFar].filter((value) => value > 0).map((value) => +(value / 100).toFixed(2));
    return `placed by the server ${distances.join('–')} m away`;
  }
  return 'placed by the server';
}

function describePlace(item) {
  if (!item.frame) return '';
  if (item.unplaced && !item.hit.area.origin) return item.kind === 'summon' ? 'placement unknown' : 'parent position unknown';
  const area = item.hit?.area;
  if (item.inFlight && item.flight) return `${flightDirection(item)}, up to ${metres(item.flight.speed * item.flight.lifetime)}`;
  if (item.inFlight) return 'where it lands or meets someone';
  let { x, y } = item.frame;
  // A rectangle runs forward from where it is placed: its middle says better where it lands.
  if (area?.shape === 'rectangle') {
    const radians = item.frame.angle * Math.PI / 180;
    x += Math.cos(radians) * area.range / 2;
    y += Math.sin(radians) * area.range / 2;
  }
  const distance = Math.hypot(x, y);
  const at = distance < 5 ? 'at the boss' : `${metres(distance)} ${direction(Math.atan2(y, x) * 180 / Math.PI)}`;
  const turned = Math.abs((((item.frame.angle % 360) + 540) % 360) - 180) > 0.5;
  const facing = area && area.shape !== 'circle' && area.shape !== 'none' && turned ? `, pointing ${direction(item.frame.angle)}` : '';
  // A projectile's own hits follow the projectile, which is what the server places.
  const origin = item.parent ? '' : originText(area);
  if (item.kind === 'proj' && item.flight) return `${origin ? `${origin} (shown ${at})` : at}, ${flightDirection(item)}`;
  return origin ? `${origin} (shown ${at})` : at + facing;
}

function flightDirection(item) {
  const label = item.flight.spread ? (state.sample ? 'example' : 'base') : 'heading';
  return `${label} ${direction(item.flight.angle)}`;
}

function details(item) {
  const parts = [];
  if (item.parentId) parts.push(`from projectile ${item.parentId}`);
  if (item.kind === 'summon') {
    const actor = state.actors?.get(item.hit.reference);
    if (actor) parts.push(actor.name);
    if (item.hit.spawnPoint) parts.push(`arena point ${item.hit.spawnPoint}`);
    parts.push(item.unplaced ? 'spawn position unknown' : item.frame.fixedWorld ? 'fixed on the map' : 'spawn point');
  }
  if (item.kind === 'proj') {
    const projectile = item.projectile;
    if (!projectile) return 'the projectile file is missing';
    if (projectile.kind === 'Trace') parts.push(item.flight?.path ? 'example steering, not a recorded target' : 'target unknown');
    if (projectile.kind !== 'FixArea' || !projectile.certain) {
      const follow = new Set(projectile.hits.filter(h => h.hit.kind === 'projectile' || h.hit.kind === 'summon')
        .map(h => `${h.hit.kind === 'summon' ? 'NPC' : 'projectile'} ${h.hit.reference}`));
      if (follow.size) parts.push(`possible follow-up: ${[...follow].join(', ')} (trigger unknown)`);
    }
    if (item.flight?.spread) parts.push(`random angle ${item.flight.spread}° · ${state.sample ? 'illustrative spread' : 'base shown'}`);
    if (item.event.launch?.turn) parts.push(`action turn ${item.event.launch.turn}°`);
    if (item.flight) parts.push(`flies ${metres(item.flight.speed)} a second for ${+item.flight.lifetime.toFixed(2)} s`);
    else if (projectile.lifetime > 0) parts.push(`lasts ${+projectile.lifetime.toFixed(2)} s`);
    parts.push(`${projectile.hits.length} hit${projectile.hits.length === 1 ? '' : 's'}`, `file ${projectile.id}`);
    if (!projectile.certain) parts.push('one of its timers could not be read');
    return parts.join(' · ');
  }
  if (item.hit && item.kind !== 'summon') {
    const shape = describeShape(item.hit.area);
    if (shape) parts.push(shape);
    if (item.hit.kind === 'damage' && item.hit.power) parts.push(`power ${item.hit.power.toLocaleString('en')}`);
    if (item.lasting) parts.push(`every ${+item.lasting.interval.toFixed(2)} s for ${+((item.lasting.repeats - 1) * item.lasting.interval).toFixed(1)} s`);
    else if (item.duration && item.kind === 'warn') parts.push(`${item.duration.toFixed(2)} s`);
    parts.push(`row ${item.hit.id}`);
  } else if (item.duration) parts.push(`${item.duration.toFixed(2)} s`);
  // The boss's own hits: whether the game draws a ground warning for them.
  if (item.kind === 'hit' && item.event?.warned === false) parts.push('no ground warning');
  if (item.kind === 'hit' && item.event?.warned === true) {
    parts.push(!item.event.modes ? 'has a ground warning'
      : state.gameMode === null ? `warned in ${modeList(item.event.modes)} only`
        : inMode(item.event.modes) ? 'has a ground warning' : `no ground warning in ${pickedModeName()}`);
  }
  if (item.kind === 'warn' && item.event?.modes) parts.push(`shown in ${modeList(item.event.modes)} only`);
  if (item.event?.decal && item.kind === 'warn') {
    parts.push(`${{ Circle: 'circle', Donut: 'ring', FanShape: 'fan', Ractangle: 'rectangle', Ractangle2: 'rectangle', Arrow: 'arrow' }[item.event.decal] ?? item.event.decal} decal`);
  }
  if (item.uncertain) parts.push('one of its timers could not be read, so its time may be off');
  if (item.kind === 'move') parts.push(item.event.stages.map((_, index) => optionLabel(item.event, index)).join(' · '));
  return parts.join(' · ');
}

function renderEvents() {
  const body = $('events').tBodies[0];
  // Effects that deal no damage (statuses, the server's checks) are listed when "Other effects" is ticked, and
  // warnings only when the picked game mode shows them.
  body.innerHTML = state.items.map((item, index) => (hidden(item) ? '' : `
    <tr data-index="${index}">
      <td>${item.time.toFixed(2)} s</td>
      <td><span class="kind" style="background:${item.guard ? COLORS.guard : COLORS[item.kind]}"></span>${escapeHtml(item.what)}</td>
      <td>${escapeHtml(describePlace(item))}</td>
      <td class="muted">${escapeHtml(details(item))}</td>
    </tr>`)).join('') || `<tr><td colspan="4" class="muted">${state.attack ? 'Nothing happens on this path that Arkive can read.' : ''}</td></tr>`;
  markEvents(true);
}

let markedSelection, markedUntil = -Infinity, markedFrom = Infinity;
function markEvents(rebuilt = false) {
  if (!rebuilt && markedSelection === state.selected && state.time > markedFrom && state.time <= markedUntil) return;
  markedSelection = state.selected;
  markedFrom = -Infinity;
  markedUntil = Infinity;
  for (const row of $('events').tBodies[0].rows) {
    const item = state.items[Number(row.dataset.index)];
    if (!item) continue;
    row.classList.toggle('selected', item === state.selected);
    const end = item.time + (item.duration ?? 0) + FLASH;
    row.classList.toggle('past', end < state.time);
    if (end < state.time) markedFrom = Math.max(markedFrom, end);
    else markedUntil = Math.min(markedUntil, end);
  }
}

$('events').addEventListener('click', (event) => {
  const row = event.target.closest('tr[data-index]');
  if (!row) return;
  select(state.items[Number(row.dataset.index)]);
});

function select(item) {
  native.clear();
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
  audio.stop();
  cancelAnimationFrame(state.tick);
  state.playing = playing && !!state.attack;
  $('playButton').textContent = state.playing ? 'Pause' : 'Play';
  if (state.playing) {
    if (state.time >= state.total - 0.01) { state.time = 0; draw(); }
    audio.start(state.time);
    state.last = performance.now();
    state.tick = requestAnimationFrame(tick);
  }
}

function tick(now) {
  if (!state.playing) return;
  state.tick = requestAnimationFrame(tick);
  if (state.mode === '3d' && (view3d.loading || viewerWindow()?.arkiveSkills?.player.loading || native.preparing)) {
    audio.stop();
    state.last = 0;
    return;
  }
  if (!state.last) audio.start(state.time);
  else state.time += Math.max(0, now - state.last) / 1000 * state.speed;
  state.last = now;
  if (state.time > state.total + 0.5) state.time = 0;
  markEvents();
  draw();
}

$('playButton').addEventListener('click', () => setPlaying(!state.playing));
$('speedSelect').addEventListener('change', (event) => {
  state.speed = Number(event.target.value);
  audio.speed(state.speed);
});
$('timeSlider').addEventListener('input', (event) => { state.time = Number(event.target.value); setPlaying(false); markEvents(); draw(); });
$('allCheck').addEventListener('change', () => { sync3d(true); draw(); });
$('warnCheck').addEventListener('change', () => { refreshGround(); draw(); });
$('otherCheck').addEventListener('change', () => { fitView(); renderEvents(); refreshGround(); draw(); });
function playbackKey(event) {
  if (!state.attack || event.defaultPrevented || document.querySelector('dialog[open]')) return;
  const direction = frameDirection(event);
  if (direction && !state.playing) {
    event.preventDefault();
    const player = state.mode === '3d' && view3d.ready === view3d.wanted && viewerWindow()?.arkiveSkills?.player;
    state.time = stepTime(state.time, direction, state.total, player && !player.loading ? player : null);
    markEvents();
    draw();
    return;
  }
  if (event.code === 'Space' && !['INPUT', 'SELECT', 'BUTTON'].includes(event.target.tagName) && state.attack) {
    event.preventDefault();
    setPlaying(!state.playing);
  }
}
document.addEventListener('keydown', playbackKey);

$('copyAttack').addEventListener('click', () => {
  const option = id => $(id).selectedOptions[0]?.textContent;
  copyDetails($('copyAttack'), attackDetails(state, {
    difficulty: option('difficultyFilter'),
    warnings: $('warnCheck').checked ? option('modeSelect') : 'off',
    renderer: native.diagnostics,
    arena: arena.selected < 0 ? 'off' : [arena.name, option('arenaLocation')].filter(Boolean).join(' · ') || 'loading',
  }));
});

// What the map and the 3D view draw for an item at a time: how strongly its area is filled and outlined, or null
// when it does not show. Warnings show while they last; a hit shows faintly in the second before it lands, at full
// while it lands (again and again for a lasting area) and fades after.
function showing(item, time, all) {
  const selected = item === state.selected;
  if (item.kind === 'summon') return all || selected || time >= item.time && time < item.time + .8 ? { fill: .12, line: 1 } : null;
  if (item.flight?.path && time > item.flight.from + item.flight.path.duration) return null;
  if (item.kind === 'warn') {
    if (!$('warnCheck').checked || hidden(item)) return null;
    const on = time >= item.time && time <= item.time + item.duration;
    // As in game, a warning fills up from where it starts until it is over, which is when its hit lands.
    if (on && !all) return { fill: 0.08, line: 0.95, grow: Math.min(1, (time - item.time) / Math.max(0.05, item.duration)) };
    return all || selected ? { fill: 0.05, line: on ? 0.95 : 0.45 } : null;
  }
  if (item.kind !== 'hit' && item.kind !== 'other') return null;
  if (item.kind === 'other' && !$('otherCheck').checked) return null;
  if (all) return { fill: 0.16, line: 0.8 };
  const lands = item.duration ?? 0;
  const age = time - item.time;
  if (age >= -0.02 && age <= lands) return { fill: item.inFlight ? 0.3 : 0.4, line: 1 };
  if (age > lands && age <= lands + FLASH) return { fill: 0.45 * (1 - (age - lands) / FLASH) + 0.05, line: 1 };
  if (age < 0 && age > -1 && !item.inFlight) return { fill: 0, line: 0.35 * (1 + age) };
  return selected ? { fill: 0.1, line: 0.8 } : null;
}

function ramp(fraction) {
  const a = [245, 190, 40];
  const b = [200, 30, 60];
  return `#${a.map((value, index) => Math.round(value + (b[index] - value) * fraction).toString(16).padStart(2, '0')).join('')}`;
}

function colorOf(item, all) {
  if (item.kind === 'summon') return COLORS.summon;
  if (item.kind === 'warn') return item.guard ? COLORS.guard : COLORS.warn;
  if (item.kind === 'other') return COLORS.other;
  return all ? ramp(state.total > 0 ? Math.min(1, item.time / state.total) : 0) : COLORS.hit;
}

// ---- The 3D view ----

// The model viewer's page runs in a frame of this page and talks to Arkive through it: its "ready" and "loaded" go
// out as "viewer" messages, and Arkive's "viewer" messages are handed to the listeners it registered.
const viewerListeners = [];
const native = createNativePlayback($('nativeLive'), $('nativeStatus'), post,
  () => state.mode === '3d' && view3d.ready === view3d.wanted &&
    (!!view3d.wanted || !!viewerWindow()?.arkiveSkills?.player.warm), () => viewerWindow(),
  error => { if (arena.selected >= 0 && (error || arena.loaded)) resetArena(error); },
  floor => {
    if (!arena.loaded || arena.floor === floor) return;
    arena.floor = floor;
    const viewer = viewerWindow()?.arkiveViewer;
    if (viewer) {
      viewer.arenaFloor = floor;
      if (floor === false) viewer.requestRender();
    }
    $('arenaStatus').textContent = arena.name + (floor == null ? ' · Studio fallback' : floor ? '' : ' · No static floor at spawn');
  });

const arena = { request: 0, selected: -1 };
function resetArena(error) {
  if (arena.selected >= 0) post({ type: 'arena', index: -1, request: ++arena.request });
  arena.selected = -1;
  arena.loaded = false;
  clearRaidView();
  $('arenaButton').setAttribute('aria-pressed', 'false');
  $('arenaLocation').hidden = true;
  $('arenaLocation').replaceChildren();
  $('arenaStatus').hidden = !error || state.mode !== '3d';
  $('arenaStatus').textContent = error ? 'Studio · ' + error : '';
  const viewer = viewerWindow()?.arkiveViewer;
  if (viewer) {
    $('lightingButton').disabled = false;
    viewer.arena = false;
    viewer.arenaFloor = undefined;
    viewer.arenaSurface = null;
    viewer.arenaLighting(null);
  }
}

function loadArena(index, variant = 0) {
  if (!state.boss) return;
  if ($('lightingButton').getAttribute('aria-expanded') === 'true') $('lightingButton').click();
  $('lightingButton').disabled = true;
  $('arenaButton').setAttribute('aria-pressed', 'true');
  $('arenaStatus').hidden = false;
  $('arenaStatus').textContent = 'Preparing arena…';
  clearRaidView();
  arena.selected = index;
  post({ type: 'arena', request: ++arena.request, index, variant, actionFile: state.boss.actionFile });
}

function showArena(message) {
  if (message.request !== arena.request || arena.selected < 0) return;
  if (message.error) { resetArena(message.error); native.stop(); native.start(); return; }
  $('arenaStatus').textContent = message.text;
  if (!message.locations) return;
  arena.loaded = true;
  arena.name = message.text;
  arena.floor = undefined;
  arena.camera = message.raidCamera;
  $('raidView').hidden = state.mode !== '3d' || !arena.camera;
  if (arena.camera) $('raidView').title =
    `Centre on the boss from the arena camera angle · ${arena.camera.distance.toFixed(1)} m · ${Math.round(arena.camera.fov)}°\nFit attack restores the full attack framing.`;
  const select = $('arenaLocation');
  select.replaceChildren(...message.locations.map((label, i) => new Option(label, String(i))));
  for (let i = 1; i <= message.alternatives; i++) {
    const label = message.platformNames?.[i - 1] ?? `Alternate platform ${i}`;
    const option = new Option(`${message.selected + 1}. ${label}`, String(message.selected));
    option.dataset.variant = String(i);
    select.add(option);
  }
  select.selectedIndex = message.variant ? message.locations.length + message.variant - 1 : message.selected;
  select.hidden = state.mode !== '3d' || select.options.length < 2;
  const viewer = viewerWindow()?.arkiveViewer;
  if (viewer) {
    viewer.arena = true;
    viewer.arenaFloor = undefined;
    viewer.arenaSurface = null;
    viewer.arenaLighting(message.cubemap, message.cubemapAngle).catch(() => {
      if (message.request === arena.request) $('arenaStatus').textContent = message.text + ' · reflection map unavailable';
    });
  }
  native.enable();
}
$('arenaLocation').addEventListener('change', event => {
  const option = event.target.selectedOptions[0];
  if (option) loadArena(Number(option.value), Number(option.dataset.variant ?? 0));
});
$('arenaButton').addEventListener('click', () => {
  if (arena.selected < 0) loadArena(0);
  else { resetArena(); native.stop(); native.start(); }
});
window.arkiveEmbeddedHost = {
  playbackKey,
  renderNative: native.render,
  get preferNative() { return native.enabled; },
  get awaitingNative() { return native.awaiting; },
  poseUpdated: follow,
  postMessage: (message) => {
    if (message?.type === 'ready') $('lightingButton').disabled = false;
    if (message?.type === 'ready' || message?.type === 'loaded') post({ type: 'viewer', message: { type: message.type } });
  },
  addEventListener: (type, listener) => { if (type === 'message') viewerListeners.push(listener); },
};

function setMode(mode) {
  state.mode = mode;
  if (state.attack) renderPaths();
  $('view2dButton').classList.toggle('active', mode === '2d');
  $('view3dButton').classList.toggle('active', mode === '3d');
  $('map').hidden = mode === '3d';
  $('view3d').hidden = mode !== '3d';
  $('vfxButton').hidden = mode !== '3d';
  $('audioButton').hidden = mode !== '3d';
  if (mode !== '3d') { stopTracking(); audio.show(false); audio.stop(); }
  $('fitAttack').hidden = mode !== '3d';
  $('nativeLive').hidden = mode !== '3d';
  $('arenaButton').hidden = mode !== '3d';
  $('arenaStatus').hidden = mode !== '3d' || !$('arenaStatus').textContent;
  $('raidView').hidden = mode !== '3d' || !arena.camera;
  $('arenaLocation').hidden = mode !== '3d' || arena.selected < 0 || $('arenaLocation').options.length < 2;
  $('lightingButton').hidden = mode !== '3d';
  if (mode !== '3d') native.stop();
  if (mode !== '3d') inspectVfx(false);
  if (mode === '3d' && !view3d.frame) {
    view3d.frame = document.createElement('iframe');
    view3d.frame.title = '3D view';
    view3d.frame.src = `index.html${location.search ? `${location.search}&` : '?'}embedded=1`;
    $('view3d').append(view3d.frame);
  }
  if (mode === '2d') showViewStatus('', null);
  request3d();
  if (mode === '3d') {
    native.start();
    if (view3d.ready === view3d.wanted) sync3d(true);
  }
  draw();
}

$('view2dButton').addEventListener('click', () => setMode('2d'));
$('view3dButton').addEventListener('click', () => setMode('3d'));

function showViewStatus(text, progress) {
  $('viewStatus').hidden = !text || state.mode !== '3d';
  $('viewStatusText').textContent = text ?? '';
  const bar = $('viewProgress');
  bar.hidden = progress === null;
  if (progress === undefined || progress === null) bar.removeAttribute('value');
  else bar.value = Math.max(0, Math.min(1, progress));
}

// Asks Arkive to load the boss's model and this path of the attack into the frame, once per boss, attack and path.
function request3d() {
  if (state.mode !== '3d' || !state.attack || !state.boss) return;
  const steps = state.path.map((step) => ({ stage: step.stage.index, duration: +(step.end - step.start).toFixed(4) }));
  const related = state.overlay && state.related.find(entry => entry.match);
  const overlay = related ? { file: related.boss.actionFile, model: related.boss.model, skill: related.id, match: related.match } : null;
  const wanted = `${state.boss.actionFile}|${state.attack.id}|${overlay?.skill ?? ''}|${steps.map((step) => `${step.stage}:${step.duration}`).join(',')}`;
  // A failed load must be retryable by selecting the same attack or 3D view again.
  if (wanted === view3d.wanted && (view3d.loading || view3d.ready === wanted)) return;
  stopTracking();
  audio.reset();
  native.switchAttack();
  inspectVfx(false);
  view3d.wanted = wanted;
  view3d.ready = '';
  view3d.loading = true;
  $('fitAttack').disabled = true;
  view3d.request++;
  showViewStatus('Preparing the 3D view…', undefined);
  post({ type: 'view3d', request: view3d.request, actionFile: state.boss.actionFile, model: state.boss.model, skill: state.attack.id, steps, overlay });
}

const viewerWindow = () => view3d.frame?.contentWindow ?? null;

$('lightingButton').addEventListener('click', () => {
  const open = $('lightingButton').getAttribute('aria-expanded') !== 'true';
  $('lightingButton').setAttribute('aria-expanded', String(open));
  viewerWindow().document.documentElement.classList.toggle('showLighting', open);
  if (open && !view3d.hasLighting) post({ type: 'lighting' });
});

let vfxRefresh;
function inspectVfx(open) {
  if (open) audio.show(false);
  clearInterval(vfxRefresh);
  $('vfxPanel').hidden = !open;
  $('vfxButton').setAttribute('aria-expanded', String(open));
  const skills = viewerWindow()?.arkiveSkills;
  if (skills) skills.external.solo = null;
  native.clear();
  const list = $('vfxList');
  list.replaceChildren();
  if (!open) return;
  const rows = [];
  let rendered;
  function showMissing(stages, owner = '') {
    stages?.forEach((stage, i) => {
      for (const system of stage.missingSystems ?? []) {
        const line = document.createElement('div');
        line.className = 'muted';
        line.textContent = `Unavailable · ${owner}step ${i + 1} · ${system}`;
        list.append(line);
      }
    });
  }
  function refresh() {
    const current = viewerWindow()?.arkiveSkills;
    if (!current || view3d.ready !== view3d.wanted || !current.player.warm) {
      rendered = null;
      list.textContent = 'Waiting for effects…';
      return;
    }
    if (rendered !== current.player.warm) {
      rendered = current.player.warm;
      rows.length = 0;
      list.replaceChildren();
      showMissing(current.player.data?.stages);
      for (const actor of current.player.data?.summons ?? [])
        showMissing(actor.stages, `Spawn ${actor.npc ?? ''} at step ${actor.stage + 1} · `);
      const screens = current.player.warm.effects.flatMap(effect => effect.emitters.filter(e => e.screenEffect));
      $('screenSummary').textContent = screens.length
        ? `${screens.filter(e => e.visible || e.distortion).length}/${screens.length} screen emitters supported on this path`
        : 'No screen effects on this path.';
      for (const effect of current.player.warm.effects) {
        const system = effect.systemKey ?? effect.model.system;
        const title = document.createElement('strong');
        title.textContent = system;
        const steps = current.player.stages.flatMap((stage, i) =>
          stage.notifies.some(n => n.system === system) ? [i + 1] : []);
        title.title = [state.boss?.actionFile, state.attack?.id, 'Path steps: ' + steps.join(', ')].filter(Boolean).join(' · ');
        list.append(title);
        const source = current.player.data?.substitutions?.[system];
        if (source) {
          const note = document.createElement('div');
          note.className = 'muted';
          note.textContent = `Substitute from skill ${source.skill} · ${source.asset}`;
          list.append(note);
        }
        for (const emitter of effect.emitters) {
          const button = document.createElement('button');
          const index = emitter.model.index;
          button.addEventListener('click', () => {
            current.external.solo = { system, index };
            native.clear();
            refresh();
          });
          list.append(button);
          rows.push({ system, index, button, emitter });
        }
      }
      if (!list.childElementCount) list.textContent = 'No particle emitters in this preview.';
    }
    const solo = current.external.solo;
    for (const { system, index, button, emitter } of rows) {
      const plan = current.external.programs?.[system]?.[index];
      const note = plan?.missingSources?.length ? ' · Missing source: ' + plan.missingSources.join(', ')
        : plan?.inactiveSources?.length ? ' · Inactive source: ' + plan.inactiveSources.join(', ')
        : plan?.waitingForTrack || (emitter.module?.('typedataanimtrail') && !system.includes(':')) ? ' · No animation track' : '';
      const label = `${index + 1}. ${emitter.model.name} · ${emitter.renderPath}${note}\n${emitter.materialName ?? ''}`;
      if (label !== button.textContent) button.textContent = label;
      button.title = [emitter.shaderId, emitter.source && 'Source: ' + emitter.source.model.name].filter(Boolean).join(' · ');
      const excluded = !current.external.substitutions && current.player.data?.substitutions?.[system];
      button.disabled = !!excluded || (!emitter.visible && !(emitter.model.enabled && (emitter.isLight || emitter.distortion)));
      button.setAttribute('aria-pressed', String(solo?.system === system && solo.index === index));
    }
  }
  refresh();
  vfxRefresh = setInterval(refresh, 500);
}

$('vfxButton').addEventListener('click', () => inspectVfx($('vfxPanel').hidden));
$('substitutionFx').addEventListener('change', () => {
  viewerWindow()?.arkiveSkills?.external.setSubstitutions($('substitutionFx').checked);
  native.clear();
});
$('screenFx').addEventListener('change', () => {
  viewerWindow()?.arkiveSkills?.external.setPost($('screenFx').checked);
  native.clear();
});
$('audioButton').addEventListener('click', () => {
  if (!$('vfxPanel').hidden) inspectVfx(false);
  audio.show($('audioPanel').hidden);
});
$('allVfx').addEventListener('click', () => inspectVfx(true));
$('nativeVfx').addEventListener('click', async () => {
  const frame = viewerWindow();
  if (!frame?.arkiveSkills?.player.warm || view3d.ready !== view3d.wanted) return;
  setPlaying(false);
  const request = view3d.request;
  try {
    $('nativeStatus').textContent = 'Drawing effect layer…';
    $('nativeVfx').disabled = true;
    if (native.enabled && frame.arkiveSkills.external.programs) {
      const { width, height, pixels, text } = await native.capture(frame.arkiveViewer, frame.arkiveSkills.player, 5);
      if (request !== view3d.request) return;
      const image = document.createElement('canvas');
      image.width = width;
      image.height = height;
      image.getContext('2d').putImageData(new ImageData(pixels, width, height), 0, 0);
      $('nativeImage').src = image.toDataURL();
      $('nativeStatus').textContent = $('nativeSummary').textContent = text;
      $('nativeDialog').showModal();
      $('nativeVfx').disabled = false;
      return;
    }
    const snapshot = captureFrame(frame.arkiveViewer, frame.arkiveSkills.player);
    post({ type: 'nativeFrame', request: view3d.request, snapshot });
  } catch (error) {
    $('nativeVfx').disabled = false;
    $('nativeStatus').textContent = error.message;
  }
});

function restoreViewFov() {
  stopTracking();
  const viewer = viewerWindow()?.arkiveViewer;
  if (viewer && arena.savedFov != null) {
    viewer.camera.fov = arena.savedFov;
    viewer.camera.updateProjectionMatrix();
    viewer.requestRender();
  }
  arena.savedFov = null;
}

function clearRaidView() {
  restoreViewFov();
  arena.camera = null;
  $('raidView').hidden = true;
}

// Set the initial framing once, leaving orbit and zoom under the normal controls.
// Use the game's horizontal angle at 16:9. A wider preview shows extra width
// without cropping off the top and bottom of a normal gameplay frame.
$('raidView').addEventListener('click', () => {
  const viewer = viewerWindow()?.arkiveViewer;
  const view = arena.camera;
  if (!viewer || !view || state.mode !== '3d') return;
  stopTracking();
  const { camera, controls } = viewer;
  arena.savedFov ??= camera.fov;
  camera.fov = 360 / Math.PI * Math.atan(Math.tan(view.fov * Math.PI / 360) / Math.min(16 / 9, Math.max(1, camera.aspect)));
  const place = viewer.state.model?.position;
  const x = place?.x ?? 0, z = place?.z ?? 0;
  view3d.followed = { x, z };
  const key = state.boss?.actionFile;
  // For edge bosses the party stands several metres forward of the model pivot.
  const ahead = /^mn_rpct_06$/i.test(key) ? 12 : /^mn_(tslc_03|sden_02)$/i.test(key) ? 6 : 0;
  controls.target.set(x + ahead, ahead / 6 + 1, z);
  camera.position.fromArray(view.offset).add(controls.target);
  camera.updateProjectionMatrix();
  controls.update();
  viewer.requestRender();
});

$('fitAttack').addEventListener('click', () => frameCamera(true));

function frameCamera(force = false) {
  const viewer = viewerWindow()?.arkiveViewer;
  const key = state.boss?.actionFile;
  if (!viewer || !state.attack) return;
  // Keep the last world position across clips. The next pose must undo any charge
  // from the previous clip while retaining the user's camera offset and zoom.
  if (!force && view3d.framed === key) return;
  restoreViewFov();
  view3d.framed = key;
  // The first shot stays with the boss across attacks. Arena-wide markers can put that
  // camera well outside the platform. Fit attack still uses the entire attack bounds.
  const { minX, maxX, minY, maxY } = state.view.bounds;
  const extent = Math.hypot(maxX - minX, maxY - minY) / 200;
  const focusBoss = !force && extent > 14;
  const middle = focusBoss ? [0, 0] : [(minX + maxX) / 200, (minY + maxY) / 200];
  const reach = focusBoss ? 14 : Math.max(4, Math.min(extent, 60));
  // The giant forms stand beyond the playable edge. Look back from
  // the party's side so the body doesn't hide the beam and its warning.
  const cardTable = /^mn_rpct_06$/i.test(key);
  const edge = cardTable || /^mn_(tslc_03|sden_02)$/i.test(key);
  if (edge && !force) {
    viewer.controls.target.set(cardTable ? 12 : 6, cardTable ? 3 : 1.5, 0);
    viewer.camera.position.set(cardTable ? 40 : 24, cardTable ? 23 : 16, 0);
  } else {
    viewer.controls.target.set(middle[0], 1, middle[1]);
    viewer.camera.position.set(middle[0] + reach * (edge ? 1.35 : -1.35), reach * 1.15, middle[1] + reach * 0.6);
  }
  viewer.camera.far = Math.max(viewer.camera.far, reach * 20);
  const place = force && viewer.state.model?.position;
  view3d.followed = { x: place?.x ?? 0, z: place?.z ?? 0 };
  viewer.camera.position.x += view3d.followed.x;
  viewer.camera.position.z += view3d.followed.z;
  viewer.controls.target.x += view3d.followed.x;
  viewer.controls.target.z += view3d.followed.z;
  viewer.camera.updateProjectionMatrix();
  viewer.controls.update();
  viewer.requestRender();
}

function refreshGround() {
  if (state.mode !== '3d' || view3d.ready !== view3d.wanted) return;
  native.clear();
  viewerWindow()?.arkiveSkills?.external.refreshGround();
}

// Hands the frame the time to show and, when the path or what is shown changed, the areas to draw on its ground.
function sync3d(areas) {
  if (areas) native.clear();
  const external = viewerWindow()?.arkiveSkills?.external;
  if (state.mode !== '3d' || !external || view3d.ready !== view3d.wanted || !state.attack) return;
  if (areas) {
    const all = $('allCheck').checked;
    external.setGround(state.items.filter((item) => item.kind === 'summon' ? !item.unplaced : item.hit && item.frame && item.hit.area.shape !== 'none' &&
      (item.kind === 'hit' || item.kind === 'warn' || item.kind === 'other') && (!item.inFlight || item.flight)).map((item) => ({
      item, time: item.anchor ?? item.time, color: colorOf(item, all),
      shape: item.kind === 'summon' ? 'circle' : item.hit.area.shape, range: item.kind === 'summon' ? 45 : item.hit.area.range,
      inner: item.kind === 'summon' ? 35 : item.hit.area.inner, width: item.hit.area.angle,
      x: item.frame.x, y: item.frame.y, angle: item.frame.angle, fixedWorld: item.frame.fixedWorld,
      flight: item.inFlight ? item.flight : null,
    })), (entry, time) => showing(entry.item, time, $('allCheck').checked && !entry.flight), state.sample, state.target);
  }
  external.setTime(state.time);
  external.setPost($('screenFx').checked);
  external.setSubstitutions($('substitutionFx').checked);
  const cue = cueAt(state.time);
  external.setFlash(cue ? cueColour(cue) : null, cue?.time);
}

// A single pose change (a seek, charge, or loop) may span many camera frames.
// Keep following after playback pauses, without resampling the animation or VFX.
let trackingFrame = 0, trackingTime = 0;
function stopTracking() {
  cancelAnimationFrame(trackingFrame);
  trackingFrame = trackingTime = 0;
}

function trackPose(now) {
  trackingFrame = 0;
  if (arena.savedFov == null || state.mode !== '3d' || !state.attack || view3d.ready !== view3d.wanted) return;
  const viewer = viewerWindow()?.arkiveViewer;
  const place = viewer?.state?.model?.position;
  if (!place) return;
  const elapsed = (now - trackingTime) / 1000;
  trackingTime = now;
  if (trackRaidCamera(viewer, view3d.followed, place, elapsed))
    trackingFrame = requestAnimationFrame(trackPose);
}

function follow() {
  if (state.mode !== '3d' || !state.attack || view3d.ready !== view3d.wanted) return;
  const viewer = viewerWindow()?.arkiveViewer;
  const place = viewer?.state?.model?.position;
  if (!place) return;
  const dx = place.x - view3d.followed.x;
  const dz = place.z - view3d.followed.z;
  if (!dx && !dz) return;
  if (arena.savedFov != null) {
    if (!trackingFrame) {
      trackingTime = performance.now();
      trackingFrame = requestAnimationFrame(trackPose);
    }
    return;
  }
  view3d.followed = { x: place.x, z: place.z };
  viewer.camera.position.x += dx;
  viewer.camera.position.z += dz;
  viewer.controls.target.x += dx;
  viewer.controls.target.z += dz;
  viewer.controls.update();
}

// ---- The map ----

const map = $('map');
const mapContext = map.getContext('2d');

function fitView() {
  let extent = 1000;
  // What the areas cover around the boss, for the 3D view's camera.
  const bounds = { minX: -300, maxX: 300, minY: -300, maxY: 300 };
  for (const item of state.items) {
    // Other effects (server checks, often 30 m wide) are hidden unless asked for, so they do not set the zoom.
    if (!item.frame || item.inFlight || hidden(item) || item.unplaced) continue;
    const size = item.kind === 'summon' ? 100 :
      Math.min(item.hit?.area.shape === 'rectangle' ? Math.hypot(item.hit.area.range, item.hit.area.angle / 2) : item.hit?.area.range ?? 0, 6000);
    extent = Math.max(extent, Math.min(Math.hypot(item.frame.x, item.frame.y) + size, 6000));
    bounds.minX = Math.min(bounds.minX, item.frame.x - size);
    bounds.maxX = Math.max(bounds.maxX, item.frame.x + size);
    bounds.minY = Math.min(bounds.minY, item.frame.y - size);
    bounds.maxY = Math.max(bounds.maxY, item.frame.y + size);
  }
  state.view.bounds = bounds;
  const width = map.clientWidth || $('stage').clientWidth || 600;
  const height = map.clientHeight || $('stage').clientHeight || 400;
  state.view.extent = extent;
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

function drawArea(context, item, frame, color, look) {
  if (!item.hit || item.hit.area.shape === 'none') return;
  trace(context, item.hit.area, frame);
  // Dashes mark a warning; dots mark something the server places (drawn around the boss).
  context.setLineDash(item.kind === 'warn' ? [8, 6] : item.hit.area.origin !== 0 && !item.parent ? [2, 4] : []);
  if (look.fill > 0) {
    context.fillStyle = rgba(color, look.fill);
    context.fill('evenodd');
  }
  context.strokeStyle = rgba(color, look.line);
  context.lineWidth = item === state.selected ? 3 : 1.5;
  context.stroke();
  context.setLineDash([]);
  if (look.grow > 0) {
    trace(context, grown(item.hit.area, look.grow), frame);
    context.fillStyle = rgba(color, 0.4);
    context.fill('evenodd');
  }
}

// The part of an area a warning has filled so far: out from its middle (or its hole), or along a rectangle.
function grown(area, fraction) {
  return { ...area, range: area.shape === 'rectangle' ? area.range * fraction : area.inner + (area.range - area.inner) * fraction };
}

function draw() {
  if (state.mode === '3d') audio.update(state.time, state.speed, state.playing && !!state.last);
  $('timeSlider').value = Math.min(state.time, state.total).toFixed(2);
  $('timeText').textContent = `${state.time.toFixed(state.playing ? 2 : 3)} s`;
  const time = state.time;
  const activeCue = cueAt(time);
  const stagger = state.items.find((item) => item.kind === 'stagger' && time >= item.time && time <= item.time + item.duration);
  const step = state.path.find((item) => time >= item.start && time < item.end) ?? state.path.at(-1);
  $('mapNote').textContent = state.attack ? [
    step ? `${step.stage.anim ?? step.stage.name}` : '',
    state.mode === '3d' && view3d.ready === view3d.wanted &&
      viewerWindow()?.arkiveSkills?.player.missing?.has(step?.stage.anim?.toLowerCase()) ? 'Animation unavailable' : '',
    activeCue?.kind === 'counter' ? 'COUNTER WINDOW' : '',
    activeCue?.guard ? 'JUST GUARD' : '',
    stagger ? 'STAGGER CHECK' : '',
  ].filter(Boolean).join(' · ') : '';
  drawTimeline();
  if (state.mode === '3d') {
    sync3d(false);
    return;
  }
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
  const all = $('allCheck').checked;
  for (const item of state.items) {
    const selected = item === state.selected;
    if (item.kind === 'proj') {
      const on = time >= item.time && time <= item.time + item.duration;
      if (all || on || selected) drawProjectile(context, item, on || selected ? 1 : 0.5);
    } else if (item.kind === 'summon') {
      if (item.unplaced || !showing(item, time, all)) continue;
      const [x, y] = toScreen(item.frame.x, item.frame.y);
      context.fillStyle = COLORS.summon;
      context.font = '12px Segoe UI';
      context.fillText('summon', x + 6, y - 6);
      context.beginPath();
      context.arc(x, y, 4, 0, Math.PI * 2);
      context.fill();
    } else if (item.inFlight) {
      // A missile's hit travels with it; all at once, the whole way it sweeps shows.
      if (!item.flight) continue;
      const look = showing(item, time, false);
      if (all) drawSweep(context, item);
      else if (look) drawArea(context, item, flightFrame(item, time), colorOf(item, false), look);
    } else {
      const look = showing(item, time, all);
      if (look) drawArea(context, item, item.frame, colorOf(item, all), look);
    }
  }
  drawBoss(context, activeCue ? cueColour(activeCue) : null);
}

function cueAt(time) {
  return bossCueAt(state.items, time, state.gameMode);
}

function cueColour(item) {
  return item.guard ? COLORS.guard : COLORS.counter;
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

function drawBoss(context, flash) {
  const [x, y] = toScreen(0, 0);
  if (flash) {
    // A glow that pulses about three times a second.
    const pulse = 0.55 + 0.45 * Math.sin(state.time * 20);
    const glow = context.createRadialGradient(x, y, 4, x, y, 46);
    glow.addColorStop(0, rgba(flash, 0.75 * pulse));
    glow.addColorStop(1, rgba(flash, 0));
    context.fillStyle = glow;
    context.beginPath();
    context.arc(x, y, 46, 0, Math.PI * 2);
    context.fill();
  }
  // The boss's own marker is drawn in the text colour, so it stands apart from the hit areas under any header.
  const styles = getComputedStyle(document.documentElement);
  context.fillStyle = flash ?? styles.getPropertyValue('--text').trim();
  context.strokeStyle = styles.getPropertyValue('--bg').trim();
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

// Where a projectile appears, and for a missile the way it flies: as far as its speed takes it while it lasts.
function drawProjectile(context, item, alpha) {
  const [x, y] = toScreen(item.frame.x, item.frame.y);
  context.fillStyle = rgba(COLORS.proj, alpha);
  context.strokeStyle = rgba(COLORS.proj, alpha);
  context.lineWidth = item === state.selected ? 3 : 2;
  context.beginPath();
  context.arc(x, y, 5, 0, Math.PI * 2);
  context.fill();
  if (!item.flight) return;
  const radians = item.frame.angle * Math.PI / 180;
  const length = item.flight.speed * item.flight.lifetime;
  const [tx, ty] = toScreen(item.frame.x + Math.cos(radians) * length, item.frame.y + Math.sin(radians) * length);
  context.setLineDash([6, 4]);
  context.beginPath();
  context.moveTo(x, y);
  if (item.flight?.path) {
    for (const point of item.flight.path.points) context.lineTo(...toScreen(point.x, point.y));
  } else context.lineTo(tx, ty);
  context.stroke();
  context.setLineDash([]);
}

// The strip a missile's hit sweeps along its flight: as wide as the hit, as long as the flight.
function drawSweep(context, item) {
  const radius = item.hit.area.range;
  if (item.flight.path) {
    context.beginPath();
    for (const point of item.flight.path.points) {
      if (point.time + item.flight.from < item.time) continue;
      const at = projectileFrame(item.frame, item.flight, point.time);
      context.lineTo(...toScreen(at.x, at.y));
    }
    context.strokeStyle = rgba(colorOf(item, true), .25);
    context.lineWidth = Math.max(1, radius * 2 * state.view.scale);
    context.stroke();
    return;
  }
  const radians = item.flight.angle * Math.PI / 180;
  const forward = [Math.cos(radians), Math.sin(radians)];
  const right = [-Math.sin(radians), Math.cos(radians)];
  const length = item.flight.speed * item.flight.lifetime;
  const start = item.flight.speed * (item.time - item.flight.from);
  const corners = [[start, -radius], [length, -radius], [length, radius], [start, radius]].map(([along, across]) =>
    toScreen(item.frame.x + forward[0] * along + right[0] * across, item.frame.y + forward[1] * along + right[1] * across));
  context.beginPath();
  corners.forEach(([x, y], index) => (index ? context.lineTo(x, y) : context.moveTo(x, y)));
  context.closePath();
  const color = colorOf(item, true);
  context.fillStyle = rgba(color, 0.12);
  context.fill();
  context.strokeStyle = rgba(color, 0.6);
  context.lineWidth = item === state.selected ? 3 : 1;
  context.stroke();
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

// Whether an item shows as a bar on the timeline: something that lasts.
const isBar = (item) => item.duration > 0 && item.kind !== 'proj' && !(item.inFlight && !item.lasting);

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
    if (hidden(item)) continue;
    const y = top + LANES[item.kind] * lane + lane / 2;
    const x = timeToX(item.time);
    context.fillStyle = item.guard ? COLORS.guard : COLORS[item.kind];
    context.strokeStyle = context.fillStyle;
    if (isBar(item)) {
      context.globalAlpha = 0.55;
      context.fillRect(x, y - lane / 3, Math.max(2, timeToX(Math.min(item.time + item.duration, state.total)) - x), lane / 1.5);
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
  const every = state.total > 30 ? 5 : state.total > 12 ? 2 : state.total > 5 ? 1 : 0.5;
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
    if (hidden(item)) continue;
    const ix = timeToX(item.time);
    const iy = top + LANES[item.kind] * lane + lane / 2;
    const inside = isBar(item) && x >= ix && x <= timeToX(item.time + item.duration) && Math.abs(y - iy) < lane / 2;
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

// ---- Resizing the panels ----
// Each bar sets one size, kept for next time: the lists' width, the boss list's height, and the height of the
// timeline and list under the view.
const LAYOUT_KEY = 'arkive.bossAttacks.layout';
const layout = (() => { try { return JSON.parse(localStorage.getItem(LAYOUT_KEY) ?? '{}') ?? {}; } catch { return {}; } })();

function applyLayout() {
  const root = document.documentElement.style;
  if (layout.side) root.setProperty('--side-width', `${layout.side}px`);
  if (layout.bosses) root.setProperty('--boss-height', `${layout.bosses}px`);
  if (layout.lower) root.setProperty('--lower-height', `${layout.lower}px`);
}

function resizable(bar, key, measure) {
  bar.addEventListener('pointerdown', (event) => {
    event.preventDefault();
    bar.setPointerCapture(event.pointerId);
    bar.classList.add('dragging');
    document.body.classList.add('resizing');
    const move = (moved) => {
      layout[key] = Math.round(measure(moved));
      applyLayout();
      draw();
    };
    const done = () => {
      bar.classList.remove('dragging');
      document.body.classList.remove('resizing');
      bar.removeEventListener('pointermove', move);
      try { localStorage.setItem(LAYOUT_KEY, JSON.stringify(layout)); } catch { /* storage is optional */ }
    };
    bar.addEventListener('pointermove', move);
    bar.addEventListener('pointerup', done, { once: true });
    bar.addEventListener('pointercancel', done, { once: true });
  });
}

const clamp = (value, low, high) => Math.max(low, Math.min(high, value));
resizable($('splitSide'), 'side', (event) => clamp(event.clientX, 180, window.innerWidth - 420));
resizable($('splitLists'), 'bosses', (event) => clamp(event.clientY - $('bossList').getBoundingClientRect().top, 60, $('side').clientHeight - 200));
resizable($('splitLower'), 'lower', (event) => clamp(window.innerHeight - event.clientY, 110, window.innerHeight - 220));
applyLayout();

new ResizeObserver(() => draw()).observe($('stage'));
new ResizeObserver(() => drawTimeline()).observe(timeline);
draw();
post({ type: 'ready' });
