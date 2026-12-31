// The model viewer's skill preview: the shown character plays one of its class's skills as the game's action data
// describes it. Each stage plays its animation; each effect the skill starts appears at its time, follows its socket
// (or bone) and takes the colour, size and other values the skill hands it.
import * as THREE from 'three';
import { stepTime } from './playback-tools.js';
import { groundFan, projectileFrame, sampleProjectile, tracePath } from './boss-projectiles.js';
import { ParticleEffect, EffectAssets, attachedTurn, ueRotator as rotator } from './particle-sim.js';

const escapeHtml = (text) => String(text ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);

// The longest effects may play on after the last stage while their particles finish (most are gone well before).
const TAIL = 6;
const MAX_SEEK_HISTORY = 15;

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
  const player = { data: null, clips: new Map(), time: 0, playing: false, paused: false, speed: 1, loop: true, effects: [], fired: new Set(), last: 0, stages: [], weapons: [], bodyParts: [],
    warm: null, frames: 0, sets: [], ground: null, revision: 0 };
  let settled;
  assets.onGeometry = () => { player.revision++; requestRender(); };
  assets.onTexture = requestRender;
  assets.listeners.add(() => { settled = null; });

  // Whether the chosen effect set plays a notify.
  function plays(notify) {
    if (player.data?.fullAction && !$('actionVfx').checked) return false;
    if (notify.post && !external.post) return false;
    if (!external.substitutions && player.data?.substitutions?.[notify.system]) return false;
    return !isOptional(notify.group) || notify.group.toLowerCase() === ui.effectSet;
  }
  // Another page (Boss Attacks, which shows the viewer in a frame) can drive the skill instead of the viewer's own
  // clock: it sets the time to show, forwards or back, and the areas to draw on the ground with how each looks at a time.
  const external = {
    // In a frame, the page around the viewer drives from the start.
    on: document.documentElement.classList.contains('embedded'),
    time: 0,
    solo: null,
    substitutions: true,
    setSubstitutions(enabled) {
      if (external.substitutions === enabled) return;
      external.substitutions = enabled;
      if (player.data?.substitutions?.[external.solo?.system]) external.solo = null;
      settled = null;
      if (player.playing) restart();
      requestRender();
    },
    setPost(enabled) {
      if (!!external.post === enabled) return;
      external.post = enabled;
      settled = null;
      if (player.playing) restart();
      requestRender();
    },
    setSimulation(programs) {
      if (external.programs === programs || (!external.programs && !programs)) return;
      external.programs = programs;
      if (player.playing) {
        const time = player.time;
        restart();
        if (!external.on) {
          player.time = Math.max(0, Math.floor(time * 60) / 60 - MAX_SEEK_HISTORY);
          advanceTo(time);
        }
        requestRender();
      }
    },
    setTime(time) {
      external.on = true;
      external.time = Math.max(0, time);
    },
    setGround(items, look, sample = 0, target = 0) {
      external.on = true;
      if (sample !== (external.sample ?? 0) || target !== (external.target ?? 0)) {
        external.sample = sample;
        external.target = target;
        if (player.playing) restart();
      }
      settled = null;
      player.groundSource = items.map((item) => ({ ...item, look }));
      buildGround(player.groundSource);
      updateGround(external.time);
      requestRender();
    },
    refreshGround() {
      updateGround(external.time);
      requestRender();
    },
    // The colour the monster glows in at the moment (a counter window, a Just Guard warning), or null.
    setFlash(color, start = 0) {
      if (external.flashStart !== start) settled = null;
      external.flashStart = start;
      external.flash = color ?? null;
    },
  };
  window.arkiveSkills = { ui, player, external };

  function updateActionLayers() {
    if (!player.data?.fullAction) return;
    // Replay the visible history to recreate socket trails when toggled while paused.
    restart();
    settled = null;
    requestRender();
  }
  $('actionWeapons')?.addEventListener('change', updateActionLayers);
  $('actionVfx')?.addEventListener('change', updateActionLayers);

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
        ${player.playing && !external.on ? `<button id="skillPause" title="When paused, step one frame with ← / →">${player.paused ? 'Play' : 'Pause'}</button>` : ''}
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
    $('skillSet')?.addEventListener('change', (e) => {
      ui.effectSet = e.target.value;
      const time = player.time;
      restart();
      if (player.playing && player.paused) seek(time);
      renderTimeline();
    });
    $('skillPlay').addEventListener('click', () => { if (player.playing) stop(); else play(); });
    $('skillPause')?.addEventListener('click', togglePause);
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
      `<div>&nbsp;&nbsp;${notify.start.toFixed(2)} s · ${escapeHtml(notify.system.split('.').pop())}${player.data.substitutions?.[notify.system] ? ` (substitute · ${escapeHtml(player.data.substitutions[notify.system].asset)})` : ''}${notify.socket ? ` @ ${escapeHtml(notify.socket)}` : ''}</div>`).join('')).join('');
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
  function findSocket(name, occurrence = 0) {
    const lower = name.toLowerCase();
    // The shown mesh's sockets, then the class skeleton's (sent as a weapon entry without a part).
    const bodySockets = [...(scene()?.sockets ?? []), ...(player.data?.weapons ?? []).filter((item) => !item.part).flatMap((item) => item.sockets ?? [])];
    for (const body of bodySockets.filter((item) => item.name.toLowerCase() === lower)) {
      const bone = bonesIn(model(), false).get(body.bone.toLowerCase());
      if (bone) return { bone, socket: body };
    }
    const matches = new Map();
    for (const weapon of player.weapons) {
      if (!weapon.root.visible && !player.data?.fullAction) continue;
      const socket = weapon.sockets?.find((item) => item.name.toLowerCase() === lower);
      const bone = socket ? bonesIn(weapon.root, true).get(socket.bone.toLowerCase()) : null;
      const mount = weapon.socket.toLowerCase();
      if (bone && !matches.has(mount)) matches.set(mount, { bone, socket });
    }
    if (matches.size) return [...matches.values()][occurrence % matches.size];
    // Some effects name a bone instead (B_Wing_Root, B_EffectRoot).
    const bone = bonesIn(model(), false).get(lower) ?? player.weapons.map((weapon) => bonesIn(weapon.root, true).get(lower)).find(Boolean);
    return bone ? { bone, socket: null } : null;
  }

  // Puts the look's weapons in their sockets: each weapon part of the scene goes in its battle socket (a mesh the
  // look uses in several sockets is in the scene once per socket). They stay there for the model's later skills.
  function attachWeapons(weapons) {
    player.weapons = [];
    player.bodyParts = [];
    const root = model();
    if (!root) return;
    for (const { part, partIndex } of player.data.bodyParts ?? []) {
      const piece = root.children.find(child => child.userData.partName?.toLowerCase() === part.toLowerCase());
      if (piece) player.bodyParts.push({ root: piece, partIndex });
    }
    if (root.userData.skillWeapons) {
      player.weapons = root.userData.skillWeapons;
      return;
    }
    for (const weapon of (weapons ?? []).filter((item) => item.part)) {
      const part = root.children.find((child) => child.userData.partName?.toLowerCase() === weapon.part.toLowerCase() && !child.userData.attached);
      if (!part) continue;
      let holder = findSocket(weapon.socket);
      // Some gauntlets have no class-specific battle socket. Their single
      // b_weapon_l/r root names a generic weapon_l/r socket on the body.
      if (!holder && player.data.fullAction) {
        const bones = bonesIn(part, false);
        const rootName = bones.keys().next().value;
        if (bones.size === 1 && /^b_weapon_[lr]$/.test(rootName)) holder = findSocket(rootName.slice(2));
      }
      // A weapon whose socket the skeleton lacks would hang at the character's feet.
      part.visible = !!holder;
      if (!holder) continue;
      part.userData.attached = true;
      holder.bone.add(part);
      part.position.copy(holder.socket ? socketOffset(holder.socket) : new THREE.Vector3());
      part.quaternion.copy(holder.socket ? rotator(holder.socket.rotation, 65536) : new THREE.Quaternion());
      part.scale.setScalar(1);
      const animatedArm = weapon.partIndex >= 0 && weapon.animations?.list?.length &&
        /^wp_\d+$/i.test(weapon.socket) && /[-_]forearm(?:__ARKIVE_\d+)?$/i.test(holder.bone.name);
      const propIdle = weapons.length > 1 && weapon.partIndex >= 0 && /^wp_\d+$/i.test(weapon.socket) &&
        holder.bone.name.replace(/__ARKIVE_\d+$/, '').toLowerCase() === 'b_' + weapon.socket.toLowerCase() &&
        weapon.animations?.list?.some(item => /^att_/i.test(item.name)) &&
        weapon.animations.list.find(item => /^idle_battle_1$/i.test(item.name))?.name;
      player.weapons.push({ ...weapon, animatedArm, propIdle, root: part, clips: new Map() });
    }
    root.userData.skillWeapons = player.weapons;
    requestRender();
  }

  // The object an effect follows: the named socket or bone, else the character itself, moved by the effect's own
  // offset, rotation and scale. Its scale also turns the effect's Unreal centimetres into the viewer's metres.
  function attachment(notify) {
    const actor = notify.actor != null ? player.actors[notify.actor] : null;
    const root = notify.actor != null ? actor?.root : model();
    if (!root) return null;
    let parent = root;
    const object = new THREE.Object3D();
    if (notify.projectile) {
      const launch = sampleProjectile(notify.projectile, external.sample);
      const at = placedFrame(launch, launch.frame);
      const [sx, sy, sz] = notify.scale ?? [1, 1, 1];
      object.scale.set(sx * 0.01, sz * 0.01, sy * 0.01);
      object.position.set(at.x * 0.01, ground?.() ?? 0, at.y * 0.01);
      object.rotation.y = -at.angle * Math.PI / 180;
      object.userData.forward = new THREE.Vector3(1, 0, 0).applyQuaternion(object.quaternion);
      for (const offset of [notify.offset, notify.lift]) if (offset) {
        object.position.add(new THREE.Vector3(offset[0], offset[2], offset[1]).applyQuaternion(object.quaternion).multiplyScalar(0.01));
      }
      if (notify.rotation) object.quaternion.multiply(rotator(notify.rotation, 360));
      if (external.target && launch.traceAge != null && launch.speed > 0) {
        const radians = launch.angle * Math.PI / 180;
        const distance = launch.speed * launch.traceAge;
        const origin = { x: launch.x - Math.cos(radians) * distance, y: launch.y - Math.sin(radians) * distance, angle: launch.angle };
        const lifetime = launch.traceAge + notify.duration;
        const path = tracePath(origin, launch.speed, lifetime, external.target);
        if (path) {
          const offset = object.position.clone().sub(new THREE.Vector3(at.x * .01, object.position.y, at.y * .01));
          const rotation = object.quaternion.clone();
          const axis = new THREE.Vector3(0, 1, 0);
          const turn = new THREE.Quaternion();
          const rotated = new THREE.Vector3();
          object.userData.trace = {
            duration: Math.max(0, path.duration - launch.traceAge),
            move(age) {
              const pose = placedFrame(projectileFrame(origin, { lifetime, path }, age + launch.traceAge), launch.frame);
              turn.setFromAxisAngle(axis, (at.angle - pose.angle) * Math.PI / 180);
              object.quaternion.copy(turn).multiply(rotation);
              object.position.set(pose.x * .01, object.position.y, pose.y * .01).add(rotated.copy(offset).applyQuaternion(turn));
            },
          };
          object.userData.trace.move(0);
        }
      }
      world.add(object);
      object.updateWorldMatrix(true, false);
      return object;
    }
    const holder = notify.socket ? actor ? actor.socket(notify.socket) : findSocket(notify.socket, notify.socketOccurrence) : null;
    if (holder) {
      parent = holder.bone;
      if (holder.socket) {
        object.position.copy(socketOffset(holder.socket));
        object.quaternion.copy(rotator(holder.socket.rotation, 65536));
      }
    }
    if (holder && notify.actorAligned) {
      // Keep the socket position in the caster's frame. Free placements sample it
      // once, while attached ones follow the bone without inheriting its turn.
      const socket = object.position.clone();
      const bone = parent;
      parent = root;
      object.quaternion.identity();
      object.position.set(0, 0, 0);
      if (notify.attach) {
        object.userData.followSocket = (offset) => {
          bone.updateWorldMatrix(true, false);
          root.worldToLocal(object.position.copy(socket).applyMatrix4(bone.matrixWorld)).add(offset);
        };
      } else {
        object.position.copy(root.worldToLocal(bone.localToWorld(socket)));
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
    // The turn does not rotate the positional offsets. A free effect, a
    // bone without a socket or an actor-aligned track keeps its own frame.
    if (notify.rotation?.some(value => value)) {
      if (notify.attach && !notify.actorAligned && holder?.socket?.rotation) {
        object.quaternion.copy(attachedTurn(holder.socket.rotation, notify.rotation));
      } else object.quaternion.multiply(rotator(notify.rotation, 360));
    }
    object.scale.set(units * effectScale[0], units * effectScale[2], units * effectScale[1]);
    if (object.userData.followSocket) {
      object.userData.actorOffset = object.position.clone();
      object.userData.followSocket(object.userData.actorOffset);
    }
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
    const names = new Map(Object.keys(data.systems).map(name => [name.toLowerCase(), name]));
    const spawned = data.stages.map(() => []);
    for (const [actor, summon] of (data.summons ?? []).entries()) {
      let start = summon.start;
      for (const stage of summon.stages) {
        for (const effect of stage.effects ?? [])
          spawned[summon.stage].push({ ...effect, actor, start: start + effect.start });
        for (const effect of stage.projectiles ?? [])
          spawned[summon.stage].push({ ...effect, actor, start: start + effect.start,
            projectile: { ...effect.projectile, anchor: start + effect.projectile.anchor } });
        start += stage.duration;
      }
    }
    data = { ...data, stages: data.stages.map((stage, index) => {
      const notifies = [...(stage.notifies ?? []), ...(stage.projectiles ?? []), ...spawned[index]].map(notify => ({
        ...notify, system: names.get(notify.system?.toLowerCase()) ?? notify.system,
        post: /^FX_Post\./i.test(notify.system),
        projectile: notify.projectile ? { ...notify.projectile } : undefined,
      }));
      return { ...stage, bladeMount: data.bladeMounts?.[index], notifies, projectiles: [] };
    }) };
    external.solo = null;
    player.data = data;
    const key = player.pendingKey;
    player.loadedKey = null;
    player.missing = null;
    player.motion = null;
    player.origin = null;
    attachWeapons(data.weapons);
    if (data.fullAction) {
      $('actionWeaponsGroup').hidden = !player.weapons.length;
      $('actionVfxGroup').hidden = !Object.keys(data.systems).length;
      external.setTime(0);
    }
    assets.replace({ textures: data.assets?.items, meshes: data.assets?.meshes, prelude: data.assets?.prelude });
    prewarm(data);
    let at = 0;
    // Stages with neither an animation nor effects are the game waiting on the player (a held key, a follow-up press);
    // the preview moves straight on.
    player.stages = data.stages.filter((stage) => stage.timed || stage.anim || stage.notifies.length || stage.ground?.length).map((stage) => {
      const begins = at;
      at += Math.max(stage.timed ? 0.01 : 0.05, stage.duration);
      return { ...stage, begins, notifies: distributeSockets(stage.notifies) };
    });
    player.length = at;
    const sets = new Set(data.stages.flatMap((stage) => stage.notifies.filter((notify) => isOptional(notify.group))
      .map((notify) => notify.group.toLowerCase())));
    if (sets.size) sets.add(DEFAULT_SET);
    player.sets = [...sets].sort();
    if (!player.sets.includes(ui.effectSet)) ui.effectSet = DEFAULT_SET;
    renderTimeline();
    player.clips.clear();
    const sources = data.fullAction ? [] : Array.isArray(data.animations) ? data.animations : [data.animations];
    const wanted = [...new Set(player.stages.map((stage) => stage.anim).filter(Boolean))];
    for (const [index, anim] of wanted.entries()) {
      progress(`Loading ${data.name}'s animations (${index + 1} of ${wanted.length})…`, 0.95 + 0.05 * index / wanted.length);
      for (const source of sources) {
        const info = source.list.find((item) => item.name.toLowerCase() === anim.toLowerCase());
        if (!info) continue;
        const clip = await animation.load(source.baseUrl, source.bones, info);
        if (player.data !== data) return;
        if (!clip) continue;
        player.clips.set(anim, clip);
        break;
      }
    }
    // A part with animations of its own (a boss's coffin) plays the one named like its owner's.
    for (const weapon of player.weapons) {
      if (!weapon.animations || !animation.loadPart) continue;
      for (const anim of weapon.propIdle ? [...wanted, weapon.propIdle] : wanted) {
        const info = weapon.animations.list.find((item) => item.name.toLowerCase() === anim.toLowerCase());
        if (info && !weapon.clips.has(anim)) {
          const clip = await animation.loadPart(weapon.animations.baseUrl, weapon.animations.bones, info, weapon.root);
          if (player.data !== data) return;
          weapon.clips.set(anim, clip);
        }
      }
    }
    if (player.data !== data) return;
    const stances = data.stances ?? [];
    const references = new Set(stances.map(s => s.anim));
    if (player.weapons.some(w => w.propIdle)) references.add('Idle_Battle_1');
    const poses = references.size ? new Map(player.clips) : player.clips;
    for (const anim of references) {
      if (poses.has(anim)) continue;
      for (const source of sources) {
        const info = source.list.find(item => item.name.toLowerCase() === anim.toLowerCase());
        if (!info) continue;
        const clip = await animation.load(source.baseUrl, source.bones, info);
        if (player.data !== data) return;
        if (clip) { poses.set(anim, clip); break; }
      }
    }
    resolvePartVisibility(player.stages, player.weapons, poses, stances, data.equipment);
    placeModel(null);
    const path = sequenceMotion(player.stages, player.clips);
    player.motion = path.motion;
    player.origin = path.origin;
    player.actors = [];
    for (const summon of data.summons ?? []) {
      const actor = await loadActor(summon, data);
      if (player.data !== data) return;
      player.actors.push(actor);
    }
    const launchFrames = new Map();
    for (const stage of player.stages) for (const { projectile, actor } of stage.notifies) {
      if (!projectile) continue;
      const time = stage.begins + (projectile.anchor ?? 0);
      const key = actor == null ? time : actor + ':' + time;
      if (!launchFrames.has(key))
        launchFrames.set(key, actor == null ? bossFrame(time) : player.actors[actor]?.frame(time));
      projectile.frame = launchFrames.get(key);
    }
    // The areas stand where the monster is when each appears, which is known now that its animations are.
    if (external.on ? player.groundSource : true) buildGround(external.on ? player.groundSource : undefined);
    const missing = data.fullAction ? [] : wanted.filter(anim => !player.clips.has(anim));
    player.missing = new Set(missing.map(name => name.toLowerCase()));
    status(`${data.name}${data.branch && data.branch !== 'Default' ? ` (${data.branch})` : ''}: ${player.stages.length} stage(s), ` +
      `${player.stages.reduce((n, s) => n + s.notifies.length, 0)} effect(s)${missing.length ? `, ${missing.length} animation(s) not found: ${missing.join(', ')}` : ''}.`);
    player.loadedKey = key;
    replay();
  }

  function replay() {
    restart();
    player.playing = true;
    player.paused = false;
    if (!player.data.fullAction) animation.begin();
    render();
    if (!external.on && $('animationPlay')) $('animationPlay').textContent = 'Pause';
  }

  function togglePause() {
    if (!player.playing || external.on) return;
    // Keep playing=true: the skill still owns the skeleton and native scene.
    player.paused = !player.paused;
    player.last = 0;
    for (const id of ['skillPause', 'animationPlay']) {
      const button = $(id);
      if (button) button.textContent = player.paused ? 'Play' : 'Pause';
    }
  }

  // ---- Where the monster stands ----
  // An attack's animations move the monster by its root bone (a dash, a leap back). Each stage's clip starts again
  // from the origin, so the model is moved to where the stage before left it, turned the way it was left facing:
  // one flat move and turn per stage, worked out once the clips are loaded.
  // Stage duration and notify timestamps arrive in playback seconds. Convert
  // those seconds back to clip time just once, for the pose and root motion.
  function repeats(stage, period) {
    if (!stage.loop || !(period > 0)) return 0;
    const count = Math.floor((stage.duration - .0001) / period);
    return count > 0 && count <= 4096 ? count : 0;
  }

  // The shared animation sampler wraps at frames - 1. Stay just inside
  // that boundary so repeated root movement loses less than one millionth of a key per cycle.
  const lastSample = clip => Math.max(0, (clip.frames - 1 - 1e-7) / clip.rate);
  const periodOf = (stage, clip) => (clip.frames - 1) / (clip.rate * (stage.rate || 1));
  function clipTime(stage, clip, local) {
    const t = Math.min(Math.max(0, local), stage.duration);
    const period = periodOf(stage, clip);
    const count = repeats(stage, period);
    const offset = count ? Math.min(count, Math.floor(t / period)) * period : 0;
    return Math.min((t - offset) * (stage.rate || 1), lastSample(clip));
  }

  function moveAt(move, local) {
    if (!move?.cycles || local < move.period) return move;
    return move.cycles[Math.min(move.cycles.length, Math.floor(local / move.period)) - 1];
  }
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

  function sequenceMotion(stages, clips) {
    const still = { position: new THREE.Vector3(), yaw: 0 };
    const motion = [];
    let origin = null;
    let move = still;
    let leftAt = null;
    for (const stage of stages) {
      const clip = stage.anim ? clips.get(stage.anim) : null;
      const bone = rootOf(clip);
      if (!clip || !bone) {
        motion.push(move);
        continue;
      }
      // The root bone's place in the world with the model at the origin.
      const rootAt = (sample) => {
        animation.posePart(clip, sample);
        bone.updateWorldMatrix(true, false);
        return bone.matrixWorld.clone();
      };
      const begins = rootAt(0);
      origin ??= begins;
      if (leftAt) move = flat(leftAt.clone().multiply(begins.clone().invert()));
      const period = periodOf(stage, clip);
      const count = repeats(stage, period);
      if (count) {
        // Join the next opening key to the previous closing key in the
        // ground plane. The vertical channel belongs to the clip itself.
        const delta = rootAt(lastSample(clip)).multiply(begins.clone().invert());
        const cycles = [];
        motion.push({ ...move, cycles, period });
        for (let i = 0; i < count; i++) {
          move = flat(flatMatrix(move).multiply(delta));
          cycles.push(move);
        }
      } else motion.push(move);
      leftAt = flatMatrix(move).multiply(rootAt(clipTime(stage, clip, stage.duration)));
    }
    return { motion, origin };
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
    const move = moveAt(player.motion?.[index], time - stage.begins);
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
    const placed = placedFrame(item, at);
    group.scale.setScalar(0.01);
    group.position.set(placed.x * 0.01, (ground?.() ?? 0) + 0.02, placed.y * 0.01);
    group.rotation.y = -placed.angle * Math.PI / 180;
    group.renderOrder = 2;
    group.visible = false;
    return { group, fill, grow, lines, at };
  }

  function placedFrame(item, at) {
    const turn = at.angle * Math.PI / 180;
    return {
      x: at.x + item.x * Math.cos(turn) - item.y * Math.sin(turn),
      y: at.y + item.x * Math.sin(turn) + item.y * Math.cos(turn),
      angle: at.angle + item.angle,
    };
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
      const made = groundMesh(item, item.fixedWorld ? { x: 0, y: 0, angle: 0 } : bossFrame(item.time ?? 0));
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
        const pose = placedFrame(projectileFrame(item, item.flight, t - item.flight.from), item.at);
        item.group.position.x = pose.x * .01;
        item.group.position.z = pose.y * .01;
        item.group.rotation.y = -pose.angle * Math.PI / 180;
      }
    }
  }

  const flash = player.flash = context.flash ?? new THREE.Vector4(0, 0, 0, 0);
  const tint = new THREE.Color();

  function updateFlash(time) {
    if (!external.flash || !model()) {
      flash.w = 0;
      return;
    }
    const age = Math.max(0, time - external.flashStart);
    tint.set(external.flash);
    const luminance = .2126 * tint.r + .7152 * tint.g + .0722 * tint.b;
    const strength = (.72 + .28 * Math.exp(-age * 8)) * .33 / Math.max(.33, luminance);
    flash.set(tint.r, tint.g, tint.b, strength);
  }

  // Every effect the skill starts is made once up front, drawing nothing, and its shaders are compiled then, so the
  // first time an effect appears it does not stall the frame. They stay until playback stops so the compiled
  // programs are kept.
  function prewarm(data) {
    disposeWarm();
    const group = new THREE.Group();
    world.add(group);
    const systems = new Set(data.stages.flatMap((stage) => stage.notifies.map((notify) => notify.system)));
    const effects = [...systems].filter((system) => data.systems[system]).map(system => {
      const effect = new ParticleEffect({ model: data.systems[system], root: group, assets });
      effect.systemKey = system;
      return effect;
    });
    player.warm = { group, effects };
    if (renderer && camera && renderer.usingWebGL !== false) {
      const backend = renderer.compatibility?.() ?? renderer;
      const compiled = backend.compileAsync ? backend.compileAsync(world, camera) : Promise.resolve(backend.compile(world, camera));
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
    animation?.resetSprings?.();
    player.revision++;
    for (const item of player.effects) item.effect.deactivate();
    player.fired = new Set();
    for (const item of player.effects) item.startedAt = 0;
    player.time = 0;
  }

  function restart() {
    animation?.resetSprings?.();
    player.revision++;
    for (const { effect, anchor } of player.effects) { effect.dispose(); anchor.removeFromParent(); }
    player.effects = [];
    player.fired = new Set();
    player.time = 0;
    player.last = 0;
  }

  function stop() {
    if (!player.playing) return;
    player.playing = false;
    player.paused = false;
    restart();
    updateGround(-10);
    placeModel(null);
    flash.w = 0;
    for (const weapon of player.weapons) weapon.root.visible = true;
    for (const actor of player.actors ?? []) if (actor) actor.root.visible = false;
    for (const part of player.bodyParts) part.root.visible = true;
    if (!player.data?.fullAction) animation.end();
    requestRender();
    render();
  }


  async function loadActor(summon, data) {
    const owner = model(), parent = player.stages[summon.stage];
    if (!owner || !parent) return null;
    let root = owner.children.find(c => c.userData.summonStart === summon.firstPart);
    if (!root) {
      const parts = owner.children.filter(c => c.userData.summonPart >= summon.firstPart &&
        c.userData.summonPart < summon.firstPart + summon.partCount);
      if (parts.length !== summon.partCount) return null;
      root = new THREE.Group();
      root.userData.attached = true;
      root.userData.summonStart = summon.firstPart;
      root.visible = false;
      root.matrixAutoUpdate = false;
      owner.add(root);
      for (const part of parts) { part.visible = true; root.add(part); }
    }
    const clips = new Map();
    for (const { anim } of summon.stages) {
      if (!anim || clips.has(anim)) continue;
      for (const source of summon.animations) {
        const info = source.list.find(entry => entry.name.toLowerCase() === anim.toLowerCase());
        if (!info) continue;
        const clip = await animation.loadPart(source.baseUrl, source.bones, info, root);
        if (player.data !== data) return null;
        if (clip?.bones.some(Boolean)) { clips.set(anim, clip); break; }
      }
    }
    if (!clips.size) return null;
    const at = summon.fixedWorld ? summon : placedFrame(summon, bossFrame(parent.begins + summon.anchor));
    const base = new THREE.Matrix4().makeRotationY(-at.angle * Math.PI / 180)
      .setPosition(at.x * .01, ground?.() ?? 0, at.y * .01);
    const scale = owner.scale.clone().multiplyScalar(summon.scale);
    placeModel(null);
    root.matrix.makeScale(summon.scale, summon.scale, summon.scale);
    root.matrixWorldNeedsUpdate = true;
    const { motion, origin } = sequenceMotion(summon.stages, clips);
    let end = parent.begins + summon.start;
    const stages = summon.stages.map((stage, index) => {
      const begins = end;
      end += stage.duration;
      const placement = move => base.clone().multiply(flatMatrix(move)).scale(scale);
      const move = motion[index];
      const world = { matrix: placement(move), period: move.period, cycles: move.cycles?.map(m => ({ matrix: placement(m) })) };
      return { ...stage, clip: clips.get(stage.anim), begins, end, world };
    });
    const bones = bonesIn(root, true);
    function socket(name) {
      const socket = summon.sockets?.find(s => s.name.toLowerCase() === name.toLowerCase());
      const bone = bones.get((socket?.bone ?? name).toLowerCase());
      return bone ? { bone, socket } : null;
    }
    function frame(time) {
      const stage = stages.findLast(s => time >= s.begins);
      const bone = rootOf(stage?.clip);
      if (!bone || !origin) return at;
      animation.posePart(stage.clip, clipTime(stage, stage.clip, time - stage.begins));
      root.updateWorldMatrix(true, false);
      bone.updateWorldMatrix(false, false);
      const world = moveAt(stage.world, time - stage.begins).matrix;
      const now = flat(world.clone().multiply(root.matrixWorld.clone().invert()).multiply(bone.matrixWorld));
      const began = flat(base.clone().multiply(origin));
      return { x: at.x + (now.position.x - began.position.x) * 100,
        y: at.y + (now.position.z - began.position.z) * 100, angle: at.angle - (now.yaw - began.yaw) * 180 / Math.PI };
    }
    return { root, stages, npc: summon.npc, socket, frame };
  }

  function poseActors(time) {
    if (!player.actors?.length) return;
    const owner = model();
    owner.updateWorldMatrix(true, false);
    for (const actor of player.actors) {
      if (!actor) continue;
      const stage = actor.stages.find(s => time >= s.begins && time < s.end);
      const local = stage ? time - stage.begins : 0;
      actor.root.visible = !!stage?.clip && !stage.hidden?.some(h => local >= h.start && local < h.end);
      // The native scene shares a model root, but a summon stays where the caster was when it appeared.
      actor.root.matrix.copy(owner.matrixWorld).invert().multiply(moveAt((stage ?? actor.stages.at(-1)).world, local).matrix);
      actor.root.matrixWorldNeedsUpdate = true;
      if (stage?.clip) animation.posePart(stage.clip, clipTime(stage, stage.clip, local));
    }
  }

  function poseWeapons(stage, local) {
    for (const part of player.bodyParts) part.root.visible = !hiddenPart(stage, local, part.partIndex);
    for (const weapon of player.weapons) {
      const clip = stage.anim ? weapon.clips?.get(stage.anim) : null;
      if (clip) animation.posePart(clip, clipTime(stage, clip, local));
      else if (weapon.propIdle && weapon.clips.has(weapon.propIdle)) animation.posePart(weapon.clips.get(weapon.propIdle), 0);
      const bone = weapon.root.parent;
      const replaced = (stage.bladeMount === 'pair' && /^wp_3$/i.test(weapon.socket)) ||
        (stage.bladeMount === 'combined' && /^wp_[12]$/i.test(weapon.socket)) ||
        (player.data?.replacesHandWeapons && /^wp_\d+$/i.test(weapon.socket)) ||
        (player.data?.unarmed && (/^wp_[12]$/i.test(weapon.socket) ||
          (/^wp_3$/i.test(weapon.socket) && weapon.sockets?.some(s => /^startcontrol1$/i.test(s.name)))));
      const inactiveArm = weapon.animatedArm && stage.anim && !clip?.tracks?.some(t => t.rotations > 1 || t.positions > 1);
      weapon.root.visible = (!player.data.fullAction || $('actionWeapons').checked) &&
        !replaced && !inactiveArm && !hiddenPart(stage, local, weapon.partIndex) &&
        !(bone?.isBone && !stage.trackedParts?.includes(weapon.partIndex) && animation.parked?.(bone));
    }
  }

  function stageAt(time) {
    for (let index = player.stages.length - 1; index >= 0; index--) if (time >= player.stages[index].begins) return index;
    return 0;
  }

  function tick(now) {
    requestAnimationFrame(tick);
    if (!player.playing || !player.data || player.paused) return;
    if (player.data.fullAction) {
      const time = animation.actionTime();
      if (time == null) {
        if (settled || player.effects.length) {
          restart();
          settled = null;
          for (const weapon of player.weapons) weapon.root.visible = false;
          requestRender();
        }
        return;
      }
      external.setTime(time);
    }
    if (context.awaitingNative?.()) { player.last = now; return; }
    const dt = player.last ? Math.min(0.05, (now - player.last) / 1000) * player.speed : 0;
    player.last = now;
    const t = external.on ? external.time : player.time + dt;
    if (!Number.isFinite(t)) return;
    if (external.on && settled?.revision === player.revision && t === player.time &&
        settled.solo === external.solo && settled.flash === external.flash) return;
    seek(t);
  }

  function seek(t) {
    if (t < player.time - 1e-6 || t > player.time + 0.5) {
      restart();
      // Recreate the recent trail at its historical socket poses, without rendering intermediate frames.
      // A notify can finish emitting well before its final particles expire. Rewind to an
      // integral simulation step, preserving the tail as well as the original random sequence.
      player.time = Math.max(0, Math.floor(t * 60) / 60 - MAX_SEEK_HISTORY);
      player.stages.forEach((stage, s) => stage.notifies.forEach((notify, n) => {
        const start = stage.begins + notify.start;
        if (notify.duration > 0 && start + notify.duration + TAIL < player.time) player.fired.add(`${s}:${n}`);
      }));
    }
    advanceTo(t);
    updateFlash(t);
    if (external.on) context.poseUpdated?.();
    if (external.on) settled = { revision: player.revision, solo: external.solo, flash: external.flash };
    finishFrame(t);
  }

  function advanceTo(t) {
    const last = Math.ceil(t * 60 - 1e-7);
    for (let step = Math.floor(player.time * 60 + 1e-7) + 1; step < last; step++) advance(step / 60);
    advance(t, true);
    updateGround(t);
    for (const item of player.effects) item.effect.write(external.solo);
  }

  function advance(t, final = false) {
    const dt = Math.max(0, t - player.time);
    player.time = t;
    if (player.data.fullAction) {
      // The stitched body already carries the ground translation and yaw of
      // preceding sections. Sample it at each simulation step, not a second clip.
      const stage = player.stages[stageAt(t)];
      animation.actionPose(t, final);
      poseWeapons(stage, t - stage.begins);
    } else if (t > player.length) {
      // After the last stage the character holds its final pose while the effects play out.
      const last = [...player.stages].reverse().find((stage) => stage.anim && player.clips.has(stage.anim));
      const clip = last ? player.clips.get(last.anim) : null;
      placeModel(moveAt(player.motion?.[player.stages.indexOf(last)], last?.duration));
      if (clip) animation.pose(clip, clipTime(last, clip, last.duration), dt);
      if (last) poseWeapons(last, last.duration);
    } else {
      const index = stageAt(t);
      const stage = player.stages[index];
      const local = t - stage.begins;
      const clip = stage.anim ? player.clips.get(stage.anim) : null;
      placeModel(moveAt(player.motion?.[index], local));
      if (clip) animation.pose(clip, clipTime(stage, clip, local), dt);
      poseWeapons(stage, local);
    }
    poseActors(t);
    // Effects due in this stage (and any stage skipped over in a long frame).
    const current = stageAt(t);
    for (let s = 0; s <= current; s++) {
      player.stages[s].notifies.forEach((notify, n) => {
        const key = `${s}:${n}`;
        const start = player.stages[s].begins + notify.start;
        if (player.fired.has(key) || t < start) return;
        player.fired.add(key);
        if (!plays(notify)) return;
        const model = player.data.systems[notify.system];
        const anchor = model ? attachment(notify) : null;
        if (!model || !anchor) return;
        const trace = anchor.userData.trace;
        if (trace?.duration === 0) { anchor.removeFromParent(); return; }
        const effect = new ParticleEffect({ model, root: world, parent: anchor, assets, seed: 1 + s * 65537 + n,
          parameters: notify.parameters, ground: ground?.() ?? 0, surface: context.surface });
        const speed = notify.projectile?.speed;
        effect.systemKey = notify.system;
        if (notify.actor == null && notify.projectile?.fixedId && effect.emitters.some(e =>
          e.model.enabled && /eraseparticle/i.test(e.materialName)))
          effect.groundFan = groundFan(player.ground?.items, notify.projectile, player.stages[s].begins + notify.projectile.anchor);
        const moving = notify.projectile ? !!speed : (notify.attach ?? notify.duration > 0);
        effect.useSimulation(external.programs?.[notify.system], moving, player.revision);
        // Look attachments are already running when the attack starts, even on a paused first frame.
        if (notify.appearance) effect.update(0.5);
        const stopAt = trace ? start + trace.duration : notify.duration > 0 ? start + notify.duration : Infinity;
        const skipped = Math.min(stopAt, t - dt) - start;
        if (trace && skipped > 0) trace.move(skipped);
        else if (speed && skipped > 0) anchor.position.addScaledVector(anchor.userData.forward, speed * .01 * skipped);
        player.effects.push({ effect, anchor, speed, trace, stopAt, startedAt: start });
      });
    }
    for (const item of player.effects) {
      const binding = item.anchor.userData;
      binding.followSocket?.(binding.actorOffset);
      const elapsed = Math.min(dt, Math.max(0, t - item.startedAt));
      if (item.speed && item.effect.active) {
        const moving = Math.min(elapsed, Math.max(0, item.stopAt - t + elapsed));
        if (item.trace) item.trace.move(Math.min(item.stopAt, t) - item.startedAt);
        else item.anchor.position.addScaledVector(item.anchor.userData.forward, item.speed * 0.01 * moving);
      }
      if (item.effect.active && t >= item.stopAt) {
        const active = Math.max(0, item.stopAt - (t - elapsed));
        item.effect.update(active);
        item.effect.deactivate();
        item.effect.update(elapsed - active);
      } else item.effect.update(elapsed);
    }
  }

  function finishFrame(t) {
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
    if (external.on || player.paused) { /* manually driven */ }
    else if (player.loop && t > player.length + 0.4) loopAgain();
    else if (!player.loop && t > player.length + 0.25) {
      // The skill is over: its effects stop emitting and what they have already emitted lives out its life.
      for (const item of player.effects) if (item.effect.active) item.effect.deactivate();
      if (t > player.length + TAIL || !player.effects.some(item => item.effect.alive)) stop();
    }
    requestRender();
  }
  requestAnimationFrame(tick);

  return {
    togglePause,
    step(direction) {
      if (!player.playing || !player.paused || external.on) return false;
      const end = player.length + (player.loop ? 0.4 : TAIL);
      seek(stepTime(player.time, direction, end, player));
      return true;
    },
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
      else if (message?.type === 'skill') {
        const load = player.loading = start(message);
        load.catch((error) => status(`Could not play it: ${error.message}`))
          .finally(() => { if (player.loading === load) player.loading = null; });
      }
      else if (message?.type === 'load' && !message.keepView) {
        if (player.data?.fullAction) {
          external.on = false;
          $('actionWeaponsGroup').hidden = $('actionVfxGroup').hidden = true;
        }
        player.loading = null;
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

function hiddenPart(stage, local, index) {
  if (!(index >= 0)) return false;
  const parked = stage.parkedParts?.includes(index) ?? false;
  if (!stage.visibility?.length) return parked || (stage.initialHidden?.includes(index) ?? false);
  const time = Math.min(local, Math.max(0, (stage.visibilityEnd ?? stage.duration) - 0.0001));
  let hidden = parked || (stage.initialHidden?.includes(index) ?? false);
  let explicit = false;
  for (const cue of stage.visibility) {
    if (time < cue.start) break;
    if (cue.duration > 0 && time >= cue.start + cue.duration) continue;
    if (!explicit && cue.hide) {
      hidden = parked;
      explicit = true;
    }
    if (cue.parts.includes(-1) || cue.parts.includes(index)) hidden = cue.hide;
  }
  return hidden;
}

// A prop can be keyed on every frame just to cancel its moving parents. Look at
// the whole bone chain, without posing or changing the live skeleton. A missing
// parent track is inconclusive, not evidence that the prop should be hidden.
function fixedPropAnchor(clip, bone) {
  if (!bone?.isBone || !(clip?.frames > 1)) return null;
  const chain = [];
  for (let node = bone; node?.isBone; node = node.parent) {
    const track = clip.tracks[clip.bones.findIndex(group => group?.includes(node))];
    if (!track?.position || !track.rotation) return null;
    chain.push(track);
  }
  if (chain.length < 2) return null;
  const p = new THREE.Vector3(), q = new THREE.Quaternion(), offset = new THREE.Vector3();
  const anchor = new THREE.Vector3();
  for (let i = 0; i < clip.frames; i++) {
    p.set(0, 0, 0);
    for (const t of chain) {
      q.fromArray(t.rotation, t.rotations > 1 ? i * 4 : 0).normalize();
      offset.fromArray(t.position, t.positions > 1 ? i * 3 : 0);
      p.applyQuaternion(q).add(offset);
    }
    if (!i) anchor.copy(p);
    else if (!(anchor.distanceToSquared(p) <= .001 ** 2)) return null;
  }
  return anchor;
}

export function resolvePartVisibility(stages, weapons, clips, stances, equipment) {
  const mounts = [...new Set(weapons.filter(w => w.partIndex >= 0).map(w => w.root.parent))];
  if (!mounts.length) return;
  const track = (clip, bone) => clip?.tracks?.[clip.bones.findIndex(group => group?.includes(bone))];
  const props = weapons.filter(w => w.propIdle).map(w =>
    ({ weapon: w, idle: track(clips.get('Idle_Battle_1'), w.root.parent),
      anchor: fixedPropAnchor(clips.get('Idle_Battle_1'), w.root.parent) }));
  function grip(clip) {
    if (!clip?.tracks) return null;
    const tracks = mounts.map(bone => track(clip, bone));
    return tracks.every(Boolean) ? tracks.flatMap(t => Array.from(t.position.slice(0, 3))) : null;
  }
  const references = stances.map(s => ({ ...s, grip: grip(clips.get(s.anim)) })).filter(s => s.grip);
  const alternate = references.length > 1 && mounts.length < weapons.length;
  const idle = references.find(s => /^idle_battle_/i.test(s.anim));
  let previous;
  for (const stage of stages) {
    const pose = grip(clips.get(stage.anim));
    const matches = pose && references.filter(s => s.grip.every((value, i) => Math.abs(value - pose[i]) < .001));
    const match = matches?.length && matches.every(s => s.hidden.join() === matches[0].hidden.join()) ? matches[0] : null;
    const cues = stage.visibility ?? [];
    // A few actions repeat the idle's hidden list with the opposite flag. Require a matching
    // grip on every mount and an identical list before treating that lone flag as inverted.
    if (match && cues.length === 1 && !cues[0].hide && cues[0].start === 0 &&
        [...cues[0].parts].sort((a, b) => a - b).join() === match.hidden.join()) {
      stage.visibility = [{ ...cues[0], hide: true }];
    }
    const stance = equipment && /^(?:att|idle|move|turn)_(battle|status\d+)_/i.exec(stage.anim)?.[1].toLowerCase();
    const inferred = stance && !cues.length ? equipment[stance] : null;
    stage.initialHidden = match?.hidden ?? inferred ?? (alternate ? previous ?? (stage.anim ? idle?.hidden : null) : null);
    // Independent props can be parked at the origin or on the idle's first key. A held
    // pose elsewhere, a moving mount or a matching part clip still belongs to the attack.
    if (/^(att|turn)_/i.test(stage.anim) && !match && !inferred) for (const { weapon, idle, anchor } of props) {
      const mount = track(clips.get(stage.anim), weapon.root.parent);
      if (!mount || !idle || !(idle.positions > 1 || idle.rotations > 1)) continue;
      (stage.trackedParts ??= []).push(weapon.partIndex);
      if (weapon.clips.get(stage.anim)) continue;
      const fixed = mount.positions === 1 && mount.rotations === 1;
      const parked = fixed && (Math.hypot(...mount.position) < .02 ||
          mount.position.every((value, i) => Math.abs(value - idle.position[i]) < .001));
      // Root motion can shift the parked position slightly between sections.
      // Only infer a stowed prop near the centreline at the idle parking height.
      const at = !fixed && anchor && Math.hypot(anchor.x, anchor.z) < .001 && anchor.y > 0
        ? fixedPropAnchor(clips.get(stage.anim), weapon.root.parent) : null;
      if (parked || (at && Math.abs(at.y - anchor.y) < .001 && at.distanceTo(anchor) < anchor.y * .2))
        (stage.parkedParts ??= []).push(weapon.partIndex);
    }
    if (alternate && (stage.initialHidden || cues.length)) {
      if (cues.length) stage.visibilityEnd = Math.min(stage.duration,
        Math.max(...cues.map(c => c.duration > 0 ? c.start + c.duration : stage.duration)));
      previous = weapons.filter(w => hiddenPart(stage, Infinity, w.partIndex)).map(w => w.partIndex);
    }
  }
  const first = stages.find(s => s.anim || s.visibility?.length);
  const initial = first ? weapons.filter(w => hiddenPart(first, 0, w.partIndex)).map(w => w.partIndex) : idle?.hidden;
  for (const stage of stages) {
    if (stage === first) break;
    stage.initialHidden = initial;
  }
}

export function distributeSockets(notifies) {
  const occurrences = new Map();
  return notifies.map(notify => {
    if (!notify.socket || !notify.attach) return notify;
    const key = JSON.stringify(notify);
    const socketOccurrence = occurrences.get(key) ?? 0;
    occurrences.set(key, socketOccurrence + 1);
    return socketOccurrence ? { ...notify, socketOccurrence } : notify;
  });
}
