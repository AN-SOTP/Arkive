// Arkive particle effect preview: plays one particle system with Arkive's shared simulation (particle-sim.js) and
// applies the edit recipe live as the controls move.
import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { ParticleEffect, EffectAssets, defaultRecipe } from './particle-sim.js';
import { createEffectsPass } from './effects-pass.js';
import { createEffectPreview } from './native-playback.js';
import { createViewport } from './viewport.js';

const host = window.chrome?.webview;
const post = (message) => host?.postMessage(message);
const $ = (id) => document.getElementById(id);

const renderer = createViewport({ canvas: $('canvas'), antialias: true });
const effectsPass = createEffectsPass(renderer);
const scene = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(45, 1, 1, 200000);
camera.position.set(500, 350, 700);
const controls = new OrbitControls(camera, renderer.domElement);
controls.target.set(0, 80, 0);
controls.update();
const grid = new THREE.GridHelper(2000, 40, 0x555a62, 0x3a3f47);
scene.add(grid);
const backgrounds = { dark: 0x22252a, black: 0x000000, grey: 0x5a5f66, light: 0xd8dce2 };
scene.background = new THREE.Color(backgrounds.dark);

const SWATCHES = [
  ['Red', 1, 0.04, 0.02], ['Orange', 1, 0.35, 0.02], ['Gold', 1, 0.75, 0.1], ['Green', 0.1, 1, 0.15], ['Cyan', 0.05, 0.85, 1],
  ['Blue', 0.1, 0.3, 1], ['Purple', 0.6, 0.1, 1], ['Pink', 1, 0.2, 0.65], ['White', 1, 1, 1],
];
const MULTIPLIERS = [
  ['brightness', 'Brightness'], ['opacity', 'Opacity'], ['size', 'Size'], ['lifetime', 'Lifetime'], ['spawnRate', 'Spawn rate'], ['speed', 'Speed'],
];

const assets = new EffectAssets();
// Exposed for Arkive's tests.
const state = window.arkiveParticles = {
  model: null, effect: null, playing: true, speed: 1, loop: true, last: 0, frames: 0, drawn: 0, recipe: defaultRecipe(), assets,
  get emitters() { return this.effect?.emitters ?? []; },
  get time() { return this.effect?.time ?? 0; },
};
state.view = { renderer, camera, controls };

// ---- Drawing ----
// While the effect plays, every frame is new. Paused (or with nothing loaded) a frame is drawn only when something
// changed: whatever changes the picture calls invalidate(), and so does anything the user does and anything the
// host sends. A paused picture is also drawn once a second regardless, so nothing that slips past leaves it stale.
let dirty = true;
let lastDrawn = 0;
const invalidate = () => { dirty = true; };
const viewer = {
  renderer, camera, grid, backdrop: () => scene.background.toArray(), state: { light: 'studio', toggles: {} },
  requestRender: invalidate, centimetres: true, nativeCount: 0,
  readEffectInputs: (w, h, colour, live) => effectsPass.readInputs(scene, camera, w, h, colour, live),
};
const player = { warm: true, revision: 0, effects: [], get time() { return state.time; } };
const external = {
  setSimulation(programs, force = false) {
    if ((!force && this.programs === programs) || !state.effect) return;
    this.programs = programs;
    const time = state.time;
    viewer.nativeCount = 0;
    state.effect.useSimulation(programs?.[state.model.system], false, ++player.revision);
    updateEmitterDetails();
    state.effect.reset();
    state.effect.update(time <= 120 ? time : 0);
    invalidate();
  },
};
const preview = { arkiveViewer: viewer, arkiveSkills: { external } };
const native = createEffectPreview($('effectNative'), host, () => preview);
window.addEventListener('change', () => player.revision++);
controls.addEventListener('change', invalidate);
for (const type of ['input', 'change', 'click', 'keydown', 'pointerdown', 'pointerup', 'wheel'])
  window.addEventListener(type, invalidate, { capture: true, passive: true });
renderer.domElement.addEventListener('webglcontextrestored', invalidate);
// Textures and meshes arrive after the effect that uses them is on screen, and shaders that fail are replaced.
assets.listeners.add(() => {
  player.revision++;
  queueMicrotask(() => {
    native.refresh();
    invalidate();
  });
});
assets.onGeometry = () => { native.refresh(); invalidate(); };
THREE.DefaultLoadingManager.onProgress = invalidate;
THREE.DefaultLoadingManager.onLoad = invalidate;
THREE.DefaultLoadingManager.onError = invalidate;

// ---- Playback ----
function restart() { player.revision++; state.effect?.reset(); invalidate(); }

function tick(now) {
  const dt = state.last ? Math.min(0.05, (now - state.last) / 1000) : 0;
  state.last = now;
  const effect = state.effect;
  const playing = !!effect && state.playing && !native.awaiting;
  if (playing) {
    effect.update(dt * state.speed);
    if (state.loop && effect.time > effect.finishedAt && !effect.alive) restart();
  }
  if (effect && ++state.frames % 30 === 1) assets.checkPrograms(renderer, [effect]);
  if (resize()) invalidate();
  if (playing || dirty || now - lastDrawn >= 1000) {
    dirty = false;
    lastDrawn = now;
    state.drawn++;
    effect?.write();
    $('timeText').textContent = effect ? `${effect.time.toFixed(2)} s · ${effect.particleCount + viewer.nativeCount} particles` : '';
    let drawn = false;
    const drawScene = () => {
      if (!drawn) renderer.render(scene, camera);
      drawn = true;
    };
    if (!native.render(viewer, player, drawScene) && (!native.preferred || drawn)) {
      drawScene();
      effectsPass.render(scene, camera);
    }
  }
  requestAnimationFrame(tick);
}

// True when the canvas changed size.
function resize() {
  const canvas = renderer.domElement;
  const width = canvas.clientWidth, height = canvas.clientHeight;
  if (canvas.width === Math.floor(width * renderer.getPixelRatio()) && canvas.height === Math.floor(height * renderer.getPixelRatio())) return false;
  renderer.setSize(width, height, false);
  camera.aspect = width / Math.max(1, height);
  camera.updateProjectionMatrix();
  return true;
}

async function focus() {
  if (native.preferred && state.effect) {
    const effect = state.effect;
    try {
      effect.write();
      const { focus } = await native.capture(viewer, player, 6);
      if (effect === state.effect) framePoints(new THREE.Vector3(...focus), focus[3]);
      return;
    } catch { if (effect !== state.effect) return; }
  }
  // Frame where most particles are: a few fast ones flying off would otherwise pull the camera far away.
  const points = state.emitters.flatMap((emitter) => emitter.visible ? emitter.particles.map((p) => p.pos) : []);
  let center = new THREE.Vector3(0, 100, 0), radius = 250;
  if (points.length) {
    center = points.reduce((sum, p) => sum.add(p), new THREE.Vector3()).divideScalar(points.length);
    const distances = points.map((p) => p.distanceTo(center)).sort((a, b) => a - b);
    radius = Math.min(3000, Math.max(80, distances[Math.floor(distances.length * 0.85)] ?? 250));
  }
  framePoints(center, radius);
}

function framePoints(center, radius) {
  const direction = camera.position.clone().sub(controls.target).normalize();
  controls.target.copy(center);
  camera.position.copy(center).addScaledVector(direction, radius * 2.6);
  controls.update();
  invalidate();
}

// ---- Controls ----
function readRecipe() {
  const tinted = $('tintCheck').checked;
  const recipe = {
    tint: tinted ? { red: +$('tintRed').value, green: +$('tintGreen').value, blue: +$('tintBlue').value } : null,
    tintStrength: +$('tintStrength').value,
    tintSelection: $('tintSelection').value,
    tintHue: +$('tintHue').value,
    tintRange: +$('tintRange').value,
  };
  for (const [key] of MULTIPLIERS) recipe[key] = +$(`m-${key}`).value;
  return recipe;
}

function showRecipe(recipe) {
  $('tintCheck').checked = !!recipe.tint;
  const tint = recipe.tint ?? { red: 1, green: 1, blue: 1 };
  $('tintRed').value = tint.red; $('tintGreen').value = tint.green; $('tintBlue').value = tint.blue;
  $('tintStrength').value = recipe.tintStrength ?? 1;
  $('tintSelection').value = recipe.tintSelection ?? 'All';
  $('tintHue').value = recipe.tintHue ?? 45;
  $('tintRange').value = recipe.tintRange ?? 25;
  for (const [key] of MULTIPLIERS) $(`m-${key}`).value = recipe[key] ?? 1;
  refreshOutputs();
}

function refreshOutputs() {
  for (const id of ['tintRed', 'tintGreen', 'tintBlue']) $(`${id}Text`).textContent = (+$(id).value).toFixed(2);
  $('tintStrengthText').textContent = `${Math.round(+$('tintStrength').value * 100)}%`;
  for (const [key] of MULTIPLIERS) $(`m-${key}Text`).textContent = `${(+$(`m-${key}`).value).toFixed(2)}×`;
  const [r, g, b] = ['tintRed', 'tintGreen', 'tintBlue'].map((id) => Math.round(Math.pow(+$(id).value, 1 / 2.2) * 255));
  $('tintPreview').style.background = $('tintCheck').checked ? `rgb(${r},${g},${b})` : 'transparent';
  $('tintRangePanel').hidden = $('tintSelection').value !== 'ColourRange';
  $('tintHueText').textContent = `${$('tintHue').value}°`;
  $('tintRangeText').textContent = `±${$('tintRange').value}°`;
  const [hue, width] = [+$('tintHue').value, +$('tintRange').value];
  const stops = [0, 1, 2, 3, 4, 5, 6].map((step) => `hsl(${(hue - width + width * step / 3 + 360) % 360}, 100%, 50%)`);
  $('tintRangeBand').style.background = `linear-gradient(to right, ${stops.join(', ')})`;
}

function recipeChanged() {
  refreshOutputs();
  state.recipe = readRecipe();
  state.effect?.applyRecipe(state.recipe);
  invalidate();
  post({ type: 'recipe', recipe: state.recipe });
  native.reload();
}

function buildControls() {
  for (const [name, r, g, b] of SWATCHES) {
    const button = document.createElement('button');
    button.title = name;
    button.style.background = `rgb(${[r, g, b].map((v) => Math.round(Math.pow(v, 1 / 2.2) * 255)).join(',')})`;
    button.addEventListener('click', () => {
      $('tintCheck').checked = true;
      $('tintRed').value = r; $('tintGreen').value = g; $('tintBlue').value = b;
      recipeChanged();
    });
    $('swatches').appendChild(button);
  }
  for (const [key, label] of MULTIPLIERS) {
    const row = document.createElement('div');
    row.className = 'slider';
    row.innerHTML = `<span>${label}</span><input type="range" id="m-${key}" min="0" max="4" step="0.05" value="1" /><output id="m-${key}Text"></output>`;
    $('multipliers').appendChild(row);
  }
  for (const input of document.querySelectorAll('#panel input[type="range"], #tintCheck, #tintSelection')) input.addEventListener('input', recipeChanged);
  $('resetButton').addEventListener('click', () => { showRecipe(defaultRecipe()); recipeChanged(); });
  $('playButton').addEventListener('click', () => { state.playing = !state.playing; $('playButton').textContent = state.playing ? 'Pause' : 'Play'; });
  $('restartButton').addEventListener('click', restart);
  $('speedSelect').addEventListener('change', (e) => { state.speed = +e.target.value; });
  $('loopCheck').addEventListener('change', (e) => { state.loop = e.target.checked; });
  $('gridCheck').addEventListener('change', (e) => { grid.visible = e.target.checked; });
  $('backgroundSelect').addEventListener('change', (e) => { scene.background = new THREE.Color(backgrounds[e.target.value]); });
  $('focusButton').addEventListener('click', focus);
  window.addEventListener('keydown', (e) => {
    if (e.target instanceof HTMLInputElement || e.target instanceof HTMLSelectElement) return;
    if (e.code === 'Space') { e.preventDefault(); $('playButton').click(); }
    else if (e.key === 'r' || e.key === 'R') restart();
    else if (e.key === 'f' || e.key === 'F') focus();
  });
}

function buildEmitterList() {
  const list = $('emitterList');
  list.innerHTML = '';
  $('emitterCount').textContent = `(${state.emitters.length})`;
  for (const emitter of state.emitters) {
    const label = document.createElement('label');
    const box = document.createElement('input');
    box.type = 'checkbox';
    box.checked = emitter.visible;
    box.addEventListener('change', () => { emitter.visible = box.checked; });
    label.append(box, document.createTextNode(emitter.model.name));
    const detail = document.createElement('span');
    detail.className = 'detail';
    label.append(detail);
    list.appendChild(label);
  }
  updateEmitterDetails();
}

function updateEmitterDetails() {
  const list = $('emitterList');
  state.emitters.forEach((emitter, i) => {
    const label = list.children[i];
    const kind = emitter.isLight ? 'light' : emitter.isDistortion ? 'distortion' : emitter.isMesh ? 'mesh' :
      emitter.isDecal ? 'decal' : emitter.isTrail ? 'trail' : null;
    const note = !emitter.model.enabled ? 'off in game' : emitter.module('typedataanimtrail')
      ? (emitter.nativePlan && !emitter.nativePlan.waitingForTrack ? 'recorded path' : 'requires skill animation')
      : emitter.nativePlan?.missingSources?.length || emitter.nativePlan?.inactiveSources?.length ? emitter.renderPath : null;
    label.title = [kind, note, emitter.materialName].filter(Boolean).join(' · ');
    label.lastElementChild.textContent = label.title;
  });
}

function load(message) {
  if (!window.arkivePalette && message.theme) document.documentElement.dataset.theme = message.theme;
  if (message.theme === 'light') { scene.background = new THREE.Color(backgrounds.light); $('backgroundSelect').value = 'light'; }
  state.effect?.dispose();
  state.model = message.model;
  state.recipe = { ...defaultRecipe(), ...(message.recipe ?? {}) };
  showRecipe(state.recipe);
  state.effect = new ParticleEffect({ model: message.model, root: scene, assets, recipe: state.recipe });
  player.effects = [{ effect: state.effect }];
  buildEmitterList();
  restart();
  $('loading').style.display = 'none';
  $('status').textContent = `${message.model.system} · ${message.model.emitters.length} emitter(s) · ${message.model.packageAlias}`;
  setTimeout(focus, 900);
  post({ type: 'loaded' });
}

let selectedTrack = -1;
function previewTrail(index) {
  $('findTrails').disabled = $('trailSelect').disabled = true;
  $('trailStatus').textContent = index < 0 ? 'Checking skills and recorded animations…' : 'Loading animation path…';
  post({ type: 'previewTrail', index });
}
$('findTrails').onclick = () => previewTrail(-1);
$('trailSelect').onchange = () => previewTrail($('trailSelect').selectedIndex);

host?.addEventListener('message', (event) => {
  const message = event.data;
  if (message?.type === 'nativeResult') return;
  invalidate();
  if (message?.type === 'load') load(message);
  else if (message?.type === 'trailAvailable') $('trailPanel').hidden = false;
  else if (message?.type === 'trailChoices') {
    $('findTrails').hidden = true;
    if (message.choices.length) {
      $('trailSelect').replaceChildren(...message.choices.map(label => new Option(label)));
      $('trailSelect').hidden = false;
      previewTrail(0);
    } else $('trailStatus').textContent = 'No matching motion samples found in the indexed game files.';
  } else if (message?.type === 'trailLoaded') {
    selectedTrack = message.index;
    $('trailSelect').disabled = false;
    $('trailSelect').title = $('trailSelect').selectedOptions[0].text;
    $('trailStatus').textContent = 'Recorded path · preview only';
    restart();
    setTimeout(focus, 500);
  } else if (message?.type === 'trailError') {
    $('findTrails').disabled = $('trailSelect').disabled = false;
    $('trailSelect').selectedIndex = selectedTrack;
    $('trailStatus').textContent = message.text;
  }
  else if (message?.type === 'textures') assets.add({ textures: message.items, meshes: message.meshes, prelude: message.prelude });
  else if (message?.type === 'status') $('status').textContent = message.text;
  else if (message?.type === 'error') { $('loading').style.display = ''; $('loading').textContent = message.text; }
});

buildControls();
refreshOutputs();
requestAnimationFrame(tick);
post({ type: 'ready' });
