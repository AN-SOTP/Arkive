// The model viewer's skill preview: the shown character plays one of its class's skills as the game's action data
// describes it. Each stage plays its animation; each effect the skill starts appears at its time, follows its socket
// (or bone) and takes the colour, size and other values the skill hands it.
import * as THREE from 'three';
import { ParticleEffect, EffectAssets, ueRotator as rotator } from './particle-sim.js';

const escapeHtml = (text) => String(text ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);

// The longest effects may play on after the last stage while their particles finish (most are gone well before).
const TAIL = 6;

// A skill lists the same moment's effects once per effect set (FX-00, FX-01, FX-Exmove...): the game plays one set,
// FX-00 unless the character's build calls for another, along with the effects every set shares (FX, or none).
const isOptional = (group) => /^fx-./i.test(group ?? '');
const DEFAULT_SET = 'fx-00';

export function createSkillPreview(context) {
  const { world, $, post, requestRender, model, scene, socketOffset, animation, renderer, camera, ground } = context;
  const tab = document.querySelector('[data-tab="skills"]');
  const panel = $('tab-skills');
  const ui = { offer: null, loadingOffer: false, classFile: '', skill: 0, branch: 0, effectSet: DEFAULT_SET, progress: null, ground: true };
  const assets = new EffectAssets();
  const player = { data: null, clips: new Map(), time: 0, playing: false, speed: 1, loop: true, effects: [], fired: new Set(), last: 0, stages: [], weapons: [],
    warm: null, frames: 0, sets: [], ground: null };

  // Whether the chosen effect set plays a notify.
  function plays(notify) { return !isOptional(notify.group) || notify.group.toLowerCase() === ui.effectSet; }
  // Another page (Boss Attacks, which shows the viewer in a frame) can drive the skill instead of the viewer's own
  // clock: it sets the time to show, forwards or back, and the areas to draw on the ground with how each looks at a time.
  const external = {
    // In a frame, the page around the viewer drives from the start.
    on: document.documentElement.classList.contains('embedded'),
    time: 0,
    setTime(time) {
      external.on = true;
      external.time = Math.max(0, time);
    },
    setGround(items, look) {
      external.on = true;
      player.groundSource = items.map((item) => ({ ...item, look }));
      buildGround(player.groundSource);
      updateGround(external.time);
      requestRender();
    },
    // The colour the monster glows in at the moment (a counter window, a Just Guard warning), or null.
    setFlash(color) {
      external.flash = color ?? null;
    },
  };
  window.arkiveSkills = { ui, player, external };

  function render() {
    const offer = ui.offer;
    if (!offer) {
      panel.innerHTML = ui.loadingOffer
        ? `<p class="muted">Reading the game's skill list…</p><progress class="skill-progress"></progress>` : '';
      return;
    }
    const classes = offer.classes;
    const current = classes.find((item) => item.file === ui.classFile) ?? classes[0];
    const skill = current?.skills.find((item) => item.id === ui.skill) ?? current?.skills[0];
    ui.classFile = current?.file ?? '';
    ui.skill = skill?.id ?? 0;
    ui.branch = Math.min(ui.branch, Math.max(0, (skill?.branches.length ?? 1) - 1));
    panel.innerHTML = `
      <p class="muted">Plays a skill as the game's own skill data describes it: its animations, and each effect at its time and
        socket with the colours and sizes the skill gives it. Effects are drawn with their materials' own game shaders where the
        game's shader cache has them.${offer.npc ? " NPC skills have no names in the game's text: they show the developers' (Korean) names and their first animation." : ""}</p>
      <label class="field">${offer.npc ? 'NPC' : 'Class'} <select id="skillClass">${classes.map((item) =>
        `<option value="${escapeHtml(item.file)}"${item.file === ui.classFile ? ' selected' : ''}>${escapeHtml(item.name)}</option>`).join('')}</select></label>
      <label class="field">Skill <select id="skillSelect">${(current?.skills ?? []).map((item) =>
        `<option value="${item.id}"${item.id === ui.skill ? ' selected' : ''}>${escapeHtml(item.name)}</option>`).join('')}</select></label>
      ${skill && skill.branches.length > 1 ? `<label class="field">Version <select id="skillBranch">${skill.branches.map((name, index) =>
        `<option value="${index}"${index === ui.branch ? ' selected' : ''}>${index + 1}. ${escapeHtml(name)}</option>`).join('')}</select></label>` : ''}
      <div class="skill-row">
        <button id="skillPlay">${player.playing ? 'Stop' : 'Play skill'}</button>
        <label class="field">Speed <select id="skillSpeed">${[0.1, 0.25, 0.5, 1].map((v) =>
          `<option value="${v}"${v === player.speed ? ' selected' : ''}>${v}×</option>`).join('')}</select></label>
        <label class="field"><input type="checkbox" id="skillLoop"${player.loop ? ' checked' : ''}> Loop</label>
        ${offer.npc ? `<label class="field" title="Draws where each hit lands on the ground, from the game's hit data: red when it hits, amber for the ground warnings before it."><input type="checkbox" id="skillGround"${ui.ground ? ' checked' : ''}> Hit areas</label>` : ''}
      </div>
      ${player.sets.length > 1 ? `<label class="field">Effects <select id="skillSet">${player.sets.map((set) =>
        `<option value="${escapeHtml(set)}"${set === ui.effectSet ? ' selected' : ''}>${set === DEFAULT_SET ? 'Standard (FX-00)' : escapeHtml(set.toUpperCase())}</option>`).join('')}</select></label>` : ''}
      <div class="skill-row">
        <button id="skillAddOne" title="Adds every effect this skill starts to the mod open in Edit mods, to tint there.">Add this skill's effects to my mod</button>
        <button id="skillAddAll" title="Adds the effects of all its skills, and the ones it always shows (an aura, glowing wings), to the mod open in Edit mods.">Add all its effects</button>
      </div>
      <div class="skill-row">
        <button id="skillRecolour" title="Adds this model's pictures and materials (body, parts and weapons) and every effect of all its forms to the mod open in Edit mods (or a new mod named after it), then opens Recolour on all of them.">Recolour this model and its effects…</button>
      </div>
      <progress id="skillBar" class="skill-progress" max="1"${ui.progress == null ? ' hidden' : ''}></progress>
      <div id="skillStatus" class="muted"></div>
      <div id="skillTimeline" class="mono"></div>`;
    // Choosing another skill while one plays switches to it.
    const switchTo = () => { const playing = player.playing; render(); if (playing) { stop(); play(); } };
    $('skillClass').addEventListener('change', (e) => { ui.classFile = e.target.value; ui.skill = 0; ui.branch = 0; switchTo(); });
    $('skillSelect').addEventListener('change', (e) => { ui.skill = Number(e.target.value); ui.branch = 0; ui.effectSet = DEFAULT_SET; switchTo(); });
    $('skillBranch')?.addEventListener('change', (e) => { ui.branch = Number(e.target.value); switchTo(); });
    $('skillGround')?.addEventListener('change', (e) => { ui.ground = e.target.checked; updateGround(player.time); requestRender(); });
    $('skillSpeed').addEventListener('change', (e) => { player.speed = Number(e.target.value); });
    $('skillLoop').addEventListener('change', (e) => { player.loop = e.target.checked; });
    $('skillSet')?.addEventListener('change', (e) => { ui.effectSet = e.target.value; restart(); renderTimeline(); });
    $('skillPlay').addEventListener('click', () => { if (player.playing) stop(); else play(); });
    $('skillAddOne').addEventListener('click', () => post({ type: 'addSkillEffects', classFile: ui.classFile, skill: ui.skill }));
    $('skillAddAll').addEventListener('click', () => post({ type: 'addSkillEffects', classFile: ui.classFile, skill: null }));
    $('skillRecolour').addEventListener('click', () => post({ type: 'recolourModel', classFile: ui.classFile }));
    renderTimeline();
  }

  function play() {
    // The skill already loaded plays again straight away.
    const key = `${ui.classFile}|${ui.skill}|${ui.branch}`;
    if (player.data && player.loadedKey === key) { replay(); return; }
    player.pendingKey = key;
    progress('Preparing the skill…', 0);
    post({ type: 'playSkill', classFile: ui.classFile, skill: ui.skill, branch: ui.branch });
  }

  function status(text) { progress(text, null); }

  // The status line and, while something loads, a bar (fraction 0-1; undefined for one of unknown length).
  function progress(text, fraction) {
    ui.progress = fraction;
    const element = $('skillStatus');
    if (element) element.textContent = text;
    const bar = $('skillBar');
    if (!bar) return;
    bar.hidden = fraction === null;
    if (fraction === undefined) bar.removeAttribute('value');
    else if (fraction !== null) bar.value = Math.max(0, Math.min(1, fraction));
  }

  function renderTimeline() {
    const element = $('skillTimeline');
    if (!element || !player.data) return;
    element.innerHTML = player.stages.map((stage, index) => `<div><b>${index + 1}. ${escapeHtml(stage.anim ?? 'no animation')}</b>
      ${stage.duration.toFixed(2)} s</div>` + stage.notifies.filter(plays).map((notify) =>
      `<div>&nbsp;&nbsp;${notify.start.toFixed(2)} s · ${escapeHtml(notify.system.split('.').pop())}${notify.socket ? ` @ ${escapeHtml(notify.socket)}` : ''}</div>`).join('')).join('');
  }

  // ---- Playback ----
  function bonesIn(root, attached) {
    const bones = new Map();
    const visit = (object, inAttached) => {
      const here = inAttached || !!object.userData.attached;
      if (object.isBone && here === attached) {
        const name = object.name.replace(/__ARKIVE_\d+$/, '').toLowerCase();
        if (!bones.has(name)) bones.set(name, object);
      }
      for (const child of object.children) visit(child, here);
    };
    if (root) visit(root, attached && !!root.userData.attached);
    return bones;
  }

  // Where a socket is: its bone, offset and rotation. The character's own sockets come first, then its weapons'.
  function findSocket(name) {
    const lower = name.toLowerCase();
    // The shown mesh's sockets, then the class skeleton's (sent as a weapon entry without a part).
    const bodySockets = [...(scene()?.sockets ?? []), ...(player.data?.weapons ?? []).filter((item) => !item.part).flatMap((item) => item.sockets ?? [])];
    for (const body of bodySockets.filter((item) => item.name.toLowerCase() === lower)) {
      const bone = bonesIn(model(), false).get(body.bone.toLowerCase());
      if (bone) return { bone, socket: body };
    }
    for (const weapon of player.weapons) {
      const socket = weapon.sockets?.find((item) => item.name.toLowerCase() === lower);
      const bone = socket ? bonesIn(weapon.root, true).get(socket.bone.toLowerCase()) : null;
      if (bone) return { bone, socket };
    }
    // Some effects name a bone instead (B_Wing_Root, B_EffectRoot).
    const bone = bonesIn(model(), false).get(lower) ?? player.weapons.map((weapon) => bonesIn(weapon.root, true).get(lower)).find(Boolean);
    return bone ? { bone, socket: null } : null;
  }

  // Puts the look's weapons in their sockets: each weapon part of the scene goes in its battle socket (a mesh the
  // look uses in several sockets is in the scene once per socket). They stay there for the model's later skills.
  function attachWeapons(weapons) {
    player.weapons = [];
    const root = model();
    if (!root) return;
    if (root.userData.skillWeapons) {
      player.weapons = root.userData.skillWeapons;
      return;
    }
    for (const weapon of (weapons ?? []).filter((item) => item.part)) {
      const part = root.children.find((child) => child.userData.partName?.toLowerCase() === weapon.part.toLowerCase() && !child.userData.attached);
      const holder = findSocket(weapon.socket);
      if (!part) continue;
      // A weapon whose socket the skeleton lacks would hang at the character's feet.
      part.visible = !!holder;
      if (!holder) continue;
      part.userData.attached = true;
      holder.bone.add(part);
      part.position.copy(holder.socket ? socketOffset(holder.socket) : new THREE.Vector3());
      part.quaternion.copy(holder.socket ? rotator(holder.socket.rotation, 65536) : new THREE.Quaternion());
      part.scale.setScalar(1);
      player.weapons.push({ ...weapon, root: part, clips: new Map() });
    }
    root.userData.skillWeapons = player.weapons;
    requestRender();
  }

  // The object an effect follows: the named socket or bone, else the character itself, moved by the effect's own
  // offset, rotation and scale. Its scale also turns the effect's Unreal centimetres into the viewer's metres.
  function attachment(notify) {
    const root = model();
    if (!root) return null;
    let parent = root;
    const object = new THREE.Object3D();
    const holder = notify.socket ? findSocket(notify.socket) : null;
    if (holder) {
      parent = holder.bone;
      if (holder.socket) {
        object.position.copy(socketOffset(holder.socket));
        object.quaternion.copy(rotator(holder.socket.rotation, 65536));
      }
    }
    parent.add(object);
    parent.updateWorldMatrix(true, false);
    const scale = new THREE.Vector3().setFromMatrixScale(parent.matrixWorld).x || 1;
    const units = 0.01 / scale;
    const effectScale = notify.scale ?? [1, 1, 1];
    // The offset is in the socket's frame, in Unreal units.
    if (notify.offset) {
      const [x, y, z] = notify.offset;
      object.position.add(new THREE.Vector3(x, z, y).multiplyScalar(units).applyQuaternion(object.quaternion));
    }
    // The second offset lifts the effect (skills use only its Z): upright in the world, whichever way its socket turns.
    if (notify.lift?.some((value) => value)) {
      const [x, y, z] = notify.lift;
      const frame = parent.getWorldQuaternion(new THREE.Quaternion()).invert().multiply(root.getWorldQuaternion(new THREE.Quaternion()));
      object.position.add(new THREE.Vector3(x, z, y).multiplyScalar(units).applyQuaternion(frame));
    }
    // The effect's own turn (pitch, yaw, roll in degrees) within that frame: a giant sword laid along the small one
    // it grows from, a slash tipped over. The offsets above are not turned by it.
    if (notify.rotation?.some((value) => value)) object.quaternion.multiply(rotator(notify.rotation, 360));
    object.scale.set(units * effectScale[0], units * effectScale[2], units * effectScale[1]);
    // An effect the skill does not attach (UE3's bAttach off: dust, decals, impacts) is only placed at its socket when
    // it starts and stays there in the world while the character and its weapon move on. Actions that do not say
    // attach the effects that last a while.
    const attached = notify.attach ?? notify.duration > 0;
    if (!attached) {
      object.updateWorldMatrix(true, false);
      world.attach(object);
    }
    return object;
  }

  async function start(data) {
    stop();
    player.data = data;
    player.loadedKey = player.pendingKey;
    player.motion = null;
    player.origin = null;
    player.height = 0;
    attachWeapons(data.weapons);
    assets.add({ textures: data.assets?.items, meshes: data.assets?.meshes, prelude: data.assets?.prelude });
    prewarm(data);
    let at = 0;
    // Stages with neither an animation nor effects are the game waiting on the player (a held key, a follow-up press);
    // the preview moves straight on.
    player.stages = data.stages.filter((stage) => stage.anim || stage.notifies.length || stage.ground?.length).map((stage) => {
      const begins = at;
      at += Math.max(0.05, stage.duration);
      return { ...stage, begins };
    });
    player.length = at;
    const sets = new Set(data.stages.flatMap((stage) => stage.notifies.filter((notify) => isOptional(notify.group))
      .map((notify) => notify.group.toLowerCase())));
    if (sets.size) sets.add(DEFAULT_SET);
    player.sets = [...sets].sort();
    if (!player.sets.includes(ui.effectSet)) ui.effectSet = DEFAULT_SET;
    renderTimeline();
    player.clips.clear();
    const list = data.animations.list;
    const wanted = [...new Set(player.stages.map((stage) => stage.anim).filter(Boolean))];
    for (const [index, anim] of wanted.entries()) {
      progress(`Loading ${data.name}'s animations (${index + 1} of ${wanted.length})…`, 0.95 + 0.05 * index / wanted.length);
      const info = list.find((item) => item.name.toLowerCase() === anim.toLowerCase());
      if (info) player.clips.set(anim, await animation.load(data.animations.baseUrl, data.animations.bones, info));
    }
    // A part with animations of its own (a boss's coffin) plays the one named like its owner's.
    for (const weapon of player.weapons) {
      if (!weapon.animations || !animation.loadPart) continue;
      for (const anim of wanted) {
        const info = weapon.animations.list.find((item) => item.name.toLowerCase() === anim.toLowerCase());
        if (info && !weapon.clips.has(anim)) weapon.clips.set(anim, await animation.loadPart(weapon.animations.baseUrl, weapon.animations.bones, info, weapon.root));
      }
    }
    if (player.data !== data) return;
    computeMotion();
    // The areas stand where the monster is when each appears, which is known now that its animations are.
    if (external.on ? player.groundSource : true) buildGround(external.on ? player.groundSource : undefined);
    const missing = player.stages.filter((stage) => stage.anim && !player.clips.has(stage.anim)).length;
    status(`${data.name}${data.branch && data.branch !== 'Default' ? ` (${data.branch})` : ''}: ${player.stages.length} stage(s), ` +
      `${player.stages.reduce((n, s) => n + s.notifies.length, 0)} effect(s)${missing ? `, ${missing} animation(s) not found` : ''}.`);
    replay();
  }

  function replay() {
    restart();
    player.playing = true;
    animation.begin();
    render();
  }

  // ---- Where the monster stands ----
  // An attack's animations move the monster by its root bone (a dash, a leap back). Each stage's clip starts again
  // from the origin, so the model is moved to where the stage before left it, turned the way it was left facing:
  // one flat move and turn per stage, worked out once the clips are loaded.
  const clipTime = (stage, clip, local) => Math.min(Math.max(0, local) * (stage.rate || 1), Math.max(0, (clip.frames - 1.01) / clip.rate));
  const rootOf = (clip) => clip?.bones?.find(Boolean)?.[0] ?? null;

  // The flat part of a transform: its move along the ground and its turn about the upright.
  function flat(matrix) {
    const position = new THREE.Vector3(), quaternion = new THREE.Quaternion(), scale = new THREE.Vector3();
    matrix.decompose(position, quaternion, scale);
    const ahead = new THREE.Vector3(1, 0, 0).applyQuaternion(quaternion);
    return { position: new THREE.Vector3(position.x, 0, position.z), yaw: Math.atan2(-ahead.z, ahead.x) };
  }

  const flatMatrix = (move) => new THREE.Matrix4().compose(move.position, new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3(0, 1, 0), move.yaw), new THREE.Vector3(1, 1, 1));

  function placeModel(move) {
    const root = model();
    if (!root) return;
    root.position.copy(move?.position ?? new THREE.Vector3());
    root.quaternion.setFromAxisAngle(new THREE.Vector3(0, 1, 0), move?.yaw ?? 0);
  }

  function computeMotion() {
    const still = { position: new THREE.Vector3(), yaw: 0 };
    player.motion = player.stages.map(() => still);
    player.origin = null;
    placeModel(null);
    let move = still;
    let leftAt = null;
    for (const [index, stage] of player.stages.entries()) {
      const clip = stage.anim ? player.clips.get(stage.anim) : null;
      const bone = rootOf(clip);
      if (!clip || !bone) {
        player.motion[index] = move;
        continue;
      }
      // The root bone's place in the world with the model at the origin.
      const rootAt = (local) => {
        animation.posePart(clip, clipTime(stage, clip, local));
        bone.updateWorldMatrix(true, false);
        return bone.matrixWorld.clone();
      };
      const begins = rootAt(0);
      player.origin ??= begins.clone();
      if (leftAt) move = flat(leftAt.clone().multiply(begins.clone().invert()));
      player.motion[index] = move;
      leftAt = flatMatrix(move).multiply(rootAt(stage.duration));
    }
  }

  // Where the monster is and which way it faces at a time, from where it started: in game units (X forward, Y to its
  // right) and degrees clockwise seen from above.
  function bossFrame(time) {
    const still = { x: 0, y: 0, angle: 0 };
    if (!player.stages.length || !player.origin) return still;
    const index = stageAt(Math.min(Math.max(0, time), player.length));
    const stage = player.stages[index];
    const clip = stage.anim ? player.clips.get(stage.anim) : null;
    const bone = rootOf(clip);
    const move = player.motion?.[index];
    if (!clip || !bone || !move) return still;
    placeModel(null);
    animation.posePart(clip, clipTime(stage, clip, time - stage.begins));
    bone.updateWorldMatrix(true, false);
    const now = flat(flatMatrix(move).multiply(bone.matrixWorld));
    const began = flat(player.origin);
    return { x: (now.position.x - began.position.x) * 100, y: (now.position.z - began.position.z) * 100, angle: -(now.yaw - began.yaw) * 180 / Math.PI };
  }

  // ---- Hit areas on the ground (monster skills) ----
  // The game's hit data gives each hit's area in the monster's frame, in Unreal units: X forward, Y to its right. The
  // viewer's model is in metres with Unreal X along x and Unreal Y along z, so an area lies flat at the grid's height,
  // around where the monster stands when the area appears.
  const GROUND_COLORS = { hit: 0xe5484d, warning: 0xff8f3d, other: 0x8e8ef0 };

  // An area's outline (and its hole's) around its own middle, pointing along +x.
  function groundOutline(item) {
    const steps = 48;
    const arc = (radius, from, to) => Array.from({ length: steps + 1 }, (_, i) => {
      const angle = (from + (to - from) * i / steps) * Math.PI / 180;
      return new THREE.Vector2(radius * Math.cos(angle), radius * Math.sin(angle));
    });
    if (item.shape === 'circle' || (item.shape === 'fan' && item.width >= 359.5)) {
      return { outer: arc(item.range, 0, 360), inner: item.inner > 0 ? arc(item.inner, 360, 0) : null };
    }
    if (item.shape === 'fan') {
      const inner = item.inner > 0 ? arc(item.inner, item.width / 2, -item.width / 2) : [new THREE.Vector2(0, 0)];
      return { outer: [...arc(item.range, -item.width / 2, item.width / 2), ...inner], inner: null };
    }
    if (item.shape === 'rectangle') {
      const half = item.width / 2;
      return { outer: [[0, -half], [item.range, -half], [item.range, half], [0, half]].map(([along, across]) => new THREE.Vector2(along, across)), inner: null };
    }
    return null;
  }

  // The area as a flat group at its place on the ground: a faint fill, its outline, and a second fill that grows
  // from the area's start as a warning runs out. `at` is where the monster stands when the area appears.
  function groundMesh(item, at) {
    const outline = groundOutline(item);
    if (!outline) return null;
    const shape = new THREE.Shape(outline.outer);
    if (outline.inner) shape.holes.push(new THREE.Path(outline.inner));
    const color = item.color ? new THREE.Color(item.color) : new THREE.Color(GROUND_COLORS[item.kind] ?? GROUND_COLORS.other);
    const geometry = new THREE.ShapeGeometry(shape, 1).rotateX(Math.PI / 2);
    const material = () => new THREE.MeshBasicMaterial({ color, transparent: true, opacity: 0.3, depthWrite: false, side: THREE.DoubleSide });
    const fill = new THREE.Mesh(geometry, material());
    const grow = new THREE.Mesh(geometry, material());
    grow.position.y = 0.5;
    grow.visible = false;
    const lines = [outline.outer, ...(outline.inner ? [outline.inner] : [])].map((points) => new THREE.LineLoop(
      new THREE.BufferGeometry().setFromPoints(points.map((point) => new THREE.Vector3(point.x, 0, point.y))),
      new THREE.LineBasicMaterial({ color, transparent: true, opacity: 0.9, depthWrite: false })));
    const group = new THREE.Group();
    group.add(fill, grow, ...lines);
    // The monster's place and facing then, and the area's own within that.
    const turn = at.angle * Math.PI / 180;
    const placed = {
      x: at.x + item.x * Math.cos(turn) - item.y * Math.sin(turn),
      y: at.y + item.x * Math.sin(turn) + item.y * Math.cos(turn),
      angle: at.angle + item.angle,
    };
    group.scale.setScalar(0.01);
    group.position.set(placed.x * 0.01, (ground?.() ?? 0) + 0.02, placed.y * 0.01);
    group.rotation.y = -placed.angle * Math.PI / 180;
    group.renderOrder = 2;
    group.visible = false;
    return { group, fill, grow, lines, placed };
  }

  function clearGround() {
    if (!player.ground) return;
    player.ground.group.traverse((object) => { object.geometry?.dispose(); object.material?.dispose(); });
    player.ground.group.removeFromParent();
    player.ground = null;
  }

  // The areas to draw: the played stages' own (each from its time for its length), or the ones another page hands
  // over, each with the time it appears and a function saying how it looks at a time.
  function buildGround(items) {
    clearGround();
    const shapes = items ?? player.stages.flatMap((stage) => (stage.ground ?? []).map((item) =>
      ({ ...item, time: stage.begins + item.start, from: stage.begins + item.start, to: stage.begins + item.start + item.duration })));
    if (!shapes.length) return;
    const group = new THREE.Group();
    world.add(group);
    player.ground = { group, items: [] };
    for (const item of shapes) {
      const made = groundMesh(item, bossFrame(item.time ?? 0));
      if (!made) continue;
      group.add(made.group);
      player.ground.items.push({ ...item, ...made });
    }
  }

  // The viewer's own look: a warning fills up while it lasts; a hit shows faintly in the second before it lands,
  // then fades once it has.
  function ownLook(item, t) {
    if (!ui.ground) return null;
    if (item.kind === 'warning') return t >= item.from && t <= item.to ? { fill: 0.08, line: 0.95, grow: (t - item.from) / Math.max(0.05, item.to - item.from) } : null;
    if (t >= item.from - 1 && t < item.from) return { fill: 0, line: 0.5 * (1 - (item.from - t)) };
    if (t >= item.from && t <= item.to) return { fill: 0.15 + 0.4 * (1 - (t - item.from) / Math.max(0.01, item.to - item.from)), line: 1 };
    return null;
  }

  function updateGround(t) {
    if (!player.ground) return;
    for (const item of player.ground.items) {
      const look = item.look ? item.look(item, t) : ownLook(item, t);
      item.group.visible = !!look && look.line > 0;
      if (!look) continue;
      item.fill.material.opacity = look.fill;
      item.fill.visible = look.fill > 0;
      for (const loop of item.lines) loop.material.opacity = look.line;
      // The grown part: out from the middle for a circle or a fan, along its length for a rectangle.
      item.grow.visible = look.grow > 0;
      if (item.grow.visible) {
        item.grow.material.opacity = 0.4;
        item.grow.scale.set(look.grow, 1, item.shape === 'rectangle' ? 1 : look.grow);
      }
      if (item.flight) {
        const along = Math.max(0, Math.min(t - item.flight.from, item.flight.lifetime)) * item.flight.speed;
        const radians = item.placed.angle * Math.PI / 180;
        item.group.position.x = (item.placed.x + Math.cos(radians) * along) * 0.01;
        item.group.position.z = (item.placed.y + Math.sin(radians) * along) * 0.01;
      }
    }
  }

  // ---- The monster's flash ----
  // As in game, the monster glows blue while it can be countered and yellow while a Just Guard warning shows: a soft
  // light around it that pulses.
  let flash = null;

  function updateFlash(now) {
    const root = model();
    if (!external.flash || !root) {
      if (flash) flash.visible = false;
      return;
    }
    if (!flash) {
      const canvas = document.createElement('canvas');
      canvas.width = canvas.height = 128;
      const context = canvas.getContext('2d');
      const glow = context.createRadialGradient(64, 64, 4, 64, 64, 64);
      glow.addColorStop(0, 'rgba(255, 255, 255, 1)');
      glow.addColorStop(0.45, 'rgba(255, 255, 255, 0.45)');
      glow.addColorStop(1, 'rgba(255, 255, 255, 0)');
      context.fillStyle = glow;
      context.fillRect(0, 0, 128, 128);
      flash = new THREE.Sprite(new THREE.SpriteMaterial({ map: new THREE.CanvasTexture(canvas), blending: THREE.AdditiveBlending, depthWrite: false, transparent: true }));
      flash.renderOrder = 3;
      world.add(flash);
    }
    // Around the monster's middle, a little larger than it stands.
    if (!player.height) player.height = Math.max(1, new THREE.Box3().setFromObject(root).getSize(new THREE.Vector3()).y);
    flash.visible = true;
    flash.material.color.set(external.flash);
    flash.material.opacity = 0.45 + 0.35 * Math.sin(now / 50);
    flash.scale.setScalar(player.height * 1.5);
    flash.position.set(root.position.x, (ground?.() ?? 0) + player.height * 0.5, root.position.z);
  }

  // Every effect the skill starts is made once up front, drawing nothing, and its shaders are compiled then, so the
  // first time an effect appears it does not stall the frame. They stay until playback stops so the compiled
  // programs are kept.
  function prewarm(data) {
    disposeWarm();
    const group = new THREE.Group();
    world.add(group);
    const systems = new Set(data.stages.flatMap((stage) => stage.notifies.map((notify) => notify.system)));
    const effects = [...systems].filter((system) => data.systems[system])
      .map((system) => new ParticleEffect({ model: data.systems[system], root: group, assets }));
    player.warm = { group, effects };
    if (renderer && camera) {
      const compiled = renderer.compileAsync ? renderer.compileAsync(world, camera) : Promise.resolve(renderer.compile(world, camera));
      compiled.then(() => requestRender()).catch(() => {});
    }
  }

  function disposeWarm() {
    if (!player.warm) return;
    player.warm.effects.forEach((effect) => effect.dispose());
    player.warm.group.removeFromParent();
    player.warm = null;
  }

  function loopAgain() {
    for (const item of player.effects) item.effect.deactivate();
    player.fired = new Set();
    player.time = 0;
  }

  function restart() {
    for (const { effect, anchor } of player.effects) { effect.dispose(); anchor.removeFromParent(); }
    player.effects = [];
    player.fired = new Set();
    player.time = 0;
    player.last = 0;
  }

  function stop() {
    if (!player.playing) return;
    player.playing = false;
    restart();
    updateGround(-10);
    placeModel(null);
    if (flash) flash.visible = false;
    for (const weapon of player.weapons) weapon.root.visible = true;
    animation.end();
    requestRender();
    render();
  }

  // The parts with animations of their own play the one named like the stage's. A part whose bone the body's
  // animation has put away is not drawn.
  function poseWeapons(stage, local) {
    for (const weapon of player.weapons) {
      const clip = stage.anim ? weapon.clips?.get(stage.anim) : null;
      if (clip) animation.posePart(clip, clipTime(stage, clip, local));
      const bone = weapon.root.parent;
      weapon.root.visible = !(bone?.isBone && animation.parked?.(bone));
    }
  }

  function stageAt(time) {
    for (let index = player.stages.length - 1; index >= 0; index--) if (time >= player.stages[index].begins) return index;
    return 0;
  }

  function tick(now) {
    requestAnimationFrame(tick);
    if (!player.playing || !player.data) return;
    let dt = player.last ? Math.min(0.05, (now - player.last) / 1000) * player.speed : 0;
    player.last = now;
    if (external.on) {
      // The other page's clock: small steps forward play on; a step back or a jump starts the effects over from
      // there, without replaying the ones that began before it.
      const step = external.time - player.time;
      if (step < -1e-3 || step > 0.5) {
        for (const { effect, anchor } of player.effects) { effect.dispose(); anchor.removeFromParent(); }
        player.effects = [];
        player.fired = new Set(player.stages.flatMap((stage, s) => stage.notifies
          .map((notify, n) => (stage.begins + notify.start < external.time ? `${s}:${n}` : null)).filter(Boolean)));
        dt = 0;
      } else dt = Math.max(0, step);
      player.time = external.time;
    } else player.time += dt;
    const t = player.time;
    updateGround(t);
    updateFlash(now);
    if (t > player.length) {
      // After the last stage the character holds its final pose while the effects play out.
      const last = [...player.stages].reverse().find((stage) => stage.anim && player.clips.has(stage.anim));
      const clip = last ? player.clips.get(last.anim) : null;
      if (clip) animation.pose(clip, Math.max(0, (clip.frames - 1.01) / clip.rate));
      if (last) poseWeapons(last, Infinity);
      placeModel(player.motion?.[player.stages.indexOf(last)]);
    } else {
      const index = stageAt(t);
      const stage = player.stages[index];
      const local = t - stage.begins;
      const clip = stage.anim ? player.clips.get(stage.anim) : null;
      if (clip) animation.pose(clip, clipTime(stage, clip, local));
      poseWeapons(stage, local);
      placeModel(player.motion?.[index]);
      // Effects due in this stage (and any stage skipped over in a long frame).
      for (let s = 0; s <= index; s++) {
        player.stages[s].notifies.forEach((notify, n) => {
          const key = `${s}:${n}`;
          if (player.fired.has(key) || t < player.stages[s].begins + notify.start) return;
          player.fired.add(key);
          if (!plays(notify)) return;
          const model = player.data.systems[notify.system];
          const anchor = model ? attachment(notify) : null;
          if (!model || !anchor) return;
          const effect = new ParticleEffect({ model, root: world, parent: anchor, assets, parameters: notify.parameters, ground: ground?.() ?? 0 });
          player.effects.push({ effect, anchor, stopAt: notify.duration > 0 ? t + notify.duration : Infinity, startedAt: t });
        });
      }
    }
    for (const item of player.effects) {
      if (item.effect.active && t >= item.stopAt) item.effect.deactivate();
      item.effect.update(dt);
      item.effect.write();
    }
    // A game shader the browser could not compile falls back to the approximation.
    if (renderer && ++player.frames % 30 === 1) assets.checkPrograms(renderer, [...player.effects.map((item) => item.effect), ...(player.warm?.effects ?? [])]);
    // Effects that are done: stopped or past their emitters' end, with no particles left.
    player.effects = player.effects.filter((item) => {
      const done = (!item.effect.active || item.effect.time > item.effect.finishedAt) && !item.effect.alive && item.effect.time > 0.1;
      if (done) { item.effect.dispose(); item.anchor.removeFromParent(); }
      return !done;
    });
    // Looping, the skill starts again just after its last stage, as a player recasting it would; effects still
    // playing carry on and fade out. Without looping it stops once its effects have played out.
    if (external.on) { /* the other page loops and stops */ }
    else if (player.loop && t > player.length + 0.4) loopAgain();
    else if (!player.loop && t > player.length + 0.25) {
      // The skill is over: its effects stop emitting and what they have already emitted lives out its life.
      for (const item of player.effects) if (item.effect.active) item.effect.deactivate();
      if (t > player.length + TAIL || !player.effects.some((item) => item.effect.particleCount > 0)) stop();
    }
    requestRender();
  }
  requestAnimationFrame(tick);

  return {
    handle(message) {
      if (message?.type === 'skills') {
        ui.offer = message;
        ui.loadingOffer = false;
        ui.classFile = message.defaultClass;
        tab.hidden = false;
        render();
      } else if (message?.type === 'skillsLoading') {
        // A player body: the tab shows at once and fills in when the game's skill list has been read.
        ui.loadingOffer = true;
        tab.hidden = false;
        render();
      } else if (message?.type === 'skillsUnavailable') {
        ui.loadingOffer = false;
        tab.hidden = true;
        render();
      } else if (message?.type === 'skillStatus') progress(message.text, message.progress ?? null);
      else if (message?.type === 'skill') start(message).catch((error) => status(`Could not play it: ${error.message}`));
      else if (message?.type === 'load' && !message.keepView) {
        stop();
        disposeWarm();
        clearGround();
        player.data = null;
        ui.offer = null;
        ui.loadingOffer = false;
        tab.hidden = true;
        render();
      }
    },
  };
}
