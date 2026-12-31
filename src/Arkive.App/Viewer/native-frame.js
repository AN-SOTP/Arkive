import { writeScene } from './native-scene.js';

// Capture simulation inputs, not rendered pixels. The host resolves all files and shader IDs.
const geometryCache = new WeakMap();
const editorAnchor = [0.01, 0, 0, 0, 0, 0.01, 0, 0, 0, 0, 0.01, 0, 0, 0, 0, 1];

function shaderHints(effects) {
  const pairs = new Map();
  for (const effect of effects ?? []) {
    for (const e of effect.drawEmitters ?? effect.emitters) {
      const factory = e.distortion ? 'distort:' + e.distortion.factory : e.factory;
      if (!factory || !e.materialName || !e.model.enabled) continue;
      const key = e.materialKey ?? e.materialName;
      pairs.set(factory + ':' + key, [key, factory]);
      if (pairs.size === 128) return [...pairs.values()];
    }
  }
  return [...pairs.values()];
}

export function captureFrame(viewer, player, live = false, scene = null) {
  const { camera } = viewer;
  camera.updateMatrixWorld();
  const groups = [], meshes = [];
  const center = camera.position.clone();
  const geometryIds = new Map();
  // Static geometry is shared across instances and frames; it must not consume the simulation allowance.
  let meshWords = 2_400_000, budget = 65_536 * 20, omitted = 0, needsColour = false;
  let omission, pendingMesh = false;
  function omit(effect, emitter, reason) {
    omitted++;
    omission ??= `${reason} · ${effect.systemKey ?? effect.model?.system ?? 'effect'} · ${emitter.model.name}`;
  }
  for (const { effect } of player.effects) {
    const emitters = effect.drawEmitters ?? effect.emitters;
    const maskWave = scene && effect.groundFan && emitters.some(e => e.planar && !e.drawMesh &&
      !e.distortion && e.object.visible && /wave/i.test(e.materialName) &&
      (live && e.nativeVisible && e.nativePlan || e.geometry?.instanceCount > 0));
    for (const e of emitters) {
      const offset = live && e.distortion;
      const sim = live && e.nativeVisible ? e.nativePlan : null;
      const n = sim ? 0 : offset ? e.distortionCount : e.geometry?.instanceCount ?? 0;
      if ((!n && !sim) || !e.object.visible) continue;
      if (e.meshPending) { pendingMesh = true; continue; }
      if (sim) effect.parent?.updateWorldMatrix(true, false);
      e.object.updateWorldMatrix(true, false);
      e.object.userData.prepareParticles?.(camera);
      const mesh = e.drawMesh;
      const fan = maskWave && e.planar && !mesh && !offset &&
        /wave|eraseparticle/i.test(e.materialName) ? effect.groundFan : null;
      if (fan && /eraseparticle/i.test(e.materialName)) continue;
      const factory = sim?.light ? 'light' : offset ? offset.factory : e.factory;
      const ribbon = factory?.startsWith('fparticlebeamtrail');
      if (!factory || !!(sim?.ribbon || e.ribbon) !== !!ribbon || (e.isTrail && !ribbon) ||
          (n + Number(!!ribbon)) * 20 > budget) {
        omit(effect, e, !factory ? 'No native shader' :
          (n + Number(!!ribbon)) * 20 > budget ? 'Particle limit' : 'Unsupported trail');
        continue;
      }
      let meshIndex = -1;
      if (mesh) {
        const source = live && e.meshTurn ? e.meshSource : null;
        const { position, normal, uv } = (source ?? e.geometry).attributes;
        const { arkColor, arkTangent, arkUv1, arkUv2, arkUv3 } = e.geometry.attributes;
        if (!position || !normal || !uv) { omit(effect, e, 'Missing mesh attributes'); continue; }
        const key = source ?? e.meshGeometry ?? e.geometry;
        if (!geometryIds.has(key)) {
          const indices = e.geometry.index?.array;
          const stride = arkUv2 || arkUv3 ? 24 : 20;
          const size = position.count * stride + (indices?.length ?? 0);
          if (size > meshWords || indices?.length > 120000) { omit(effect, e, 'Mesh limit'); continue; }
          let packed = geometryCache.get(key);
          if (!packed) {
            const vertices = [];
            for (let i = 0; i < position.count; i++) {
              const append = (attr, defaults) => defaults.forEach((value, j) =>
                vertices.push(attr && j < attr.itemSize ? attr.getComponent(i, j) : value));
              append(position, [0, 0, 0, 1]);
              append(source?.attributes.tangent ?? arkTangent, [1, 0, 0, 1]);
              append(normal, [0, 1, 0, 1]);
              append(arkColor, [1, 1, 1, 1]);
              append(uv, [0, 0]);
              append(arkUv1, [0, 0]);
              if (stride === 24) {
                append(arkUv2, [0, 0]);
                append(arkUv3, [0, 0]);
              }
            }
            packed = { vertices, stride, indices: indices ? Array.from(indices) : [] };
            geometryCache.set(key, packed);
          }
          geometryIds.set(key, meshes.length);
          meshes.push(packed);
          meshWords -= size;
        }
        meshIndex = geometryIds.get(key);
      }
      const count = !sim && ribbon ? n + 1 : n;
      budget -= count * 20;
      const depth = sim ? 0 : center.copy(e.geometry.boundingSphere.center).applyMatrix4(e.object.matrixWorld)
        .applyMatrix4(camera.matrixWorldInverse).z;
      const instances = [];
      for (let i = 0; i < count; i++) {
        const put = (array, stride) => {
          for (let j = 0; j < stride; j++) instances.push(array[i * stride + j]);
        };
        put(e.positions, 4); put(e.colors, 4); put(e.dynamics, 4);
        if (mesh) { put(e.scales, 3); put(e.quats, 4); instances.push(0); }
        else if (ribbon) {
          const { before, uv } = e.ribbonFields;
          const knot = i === n ? (i - 1) * 4 + 1 : i * 4;
          put(e.sizes, 4);
          instances.push(uv[knot], uv[knot + 2], i === n ? 0 : before[knot + 3], 0);
        } else { put(e.sizes, 4); put(e.velocities, 3); instances.push(e.nextFrames[i]); }
      }
      const vectors = offset ? offset.vectors : e.material.uniforms.ark_cb0?.value;
      const constants = sim?.light
        ? [...(e.lightTint ?? [1, 1, 1]).map(c => c * (e.light?.brightness ?? 1)), e.light?.falloffexponent ?? 2]
        : new Array((vectors?.length ?? 0) * 4);
      if (!sim?.light) for (let i = 0; i < constants.length; i += 4) vectors[i / 4].toArray(constants, i);
      needsColour ||= !!e.material.userData.sceneColour;
      const matrix = e.object.matrixWorld.toArray();
      if (viewer.centimetres && (!sim || e.localSpace))
        for (let i = 0; i < 16; i++) if (i % 4 !== 3) matrix[i] *= 0.01;
      groups.push({ material: e.materialKey ?? e.materialName, factory, depth: viewer.centimetres ? depth * 0.01 : depth, distortion: !!offset, matrix,
        socket: sim?.socket, simulation: sim ? { id: sim.id, seed: effect.seed, tick: effect.steps, stop: effect.stopStep ?? 2147483647,
          ground: effect.ground, anchor: effect.parent?.matrixWorld.elements ?? editorAnchor, generation: effect.generation,
          history: !sim.movable ? effect.history : null } : null,
        meshIndex, meshTurn: live && mesh ? e.meshTurn : null, instances, constants, fan, alignment: e.alignMode, u: e.lockU, v: e.lockV, lift: e.lift,
        pivot: e.pivotOffset.toArray(), frames: e.subImages, blend: !!e.material.uniforms.blendFrames.value });
    }
  }
  groups.sort((a, b) => a.depth - b.depth);
  const sockets = [];
  if (scene && groups.some(g => g.socket) && viewer.state?.model && viewer.socketOffset) {
    for (const socket of viewer.state.scene?.sockets ?? []) {
      const bone = viewer.state.model.getObjectByName(socket.bone);
      if (!bone) continue;
      const matrix = bone.matrixWorld.clone().setPosition(bone.localToWorld(viewer.socketOffset(socket)));
      sockets.push(matrix.elements);
      if (sockets.length === 512) break;
    }
  }
  const limit = !live ? 1280 : Math.min(scene ? 3840 : 2560, viewer.renderer.domElement.width);
  const width = Math.max(1, Math.floor(Math.min(limit, (!live ? 900 : scene ? 2160 : 1440) * camera.aspect)));
  const height = Math.max(1, Math.round(width / camera.aspect));
  const inputs = !scene && groups.length && !(live && omitted) && viewer.readEffectInputs?.(width, height, live || needsColour, live);
  function encode(bytes) {
    if (!bytes) return undefined;
    let raw = '';
    for (let i = 0; i < bytes.length; i += 32768)
      raw += String.fromCharCode(...bytes.subarray(i, i + 32768));
    return btoa(raw);
  }
  const view = camera.matrixWorldInverse.toArray(), projection = camera.projectionMatrix.toArray();
  if (viewer.centimetres) {
    for (let i = 12; i <= 14; i++) view[i] *= 0.01;
    projection[14] *= 0.01;
  }
  return { view, projection, sockets,
    aspect: camera.aspect, time: player.time, groups, meshes, omitted, omission, pendingMesh, width, height, scene,
    shaders: live && scene?.upload ? shaderHints(player.warm?.effects ?? (viewer.centimetres ? player.effects.map(item => item.effect) : [])) : null,
    depth: live ? inputs?.depth : encode(inputs?.depth), colour: live ? inputs?.colour : encode(inputs?.colour) };
}


const encoder = new TextEncoder();
const labels = new Map();

// Single-owner exchange: the host may reuse the same memory for the composed image after nativeDraw.
export function writeFrame(buffer, frame, previousMeshes, offset = 0, capacity = buffer.byteLength) {
  const bytes = new Uint8Array(buffer, offset, capacity);
  const ints = new Int32Array(buffer, offset, capacity / 4), floats = new Float32Array(buffer, offset, capacity / 4);
  let at = 0;
  const int = n => { ints[at++] = n; };
  const float = x => { floats[at++] = x; };
  const array = a => { floats.set(a, at); at += a.length; };
  const name = s => {
    let text = labels.get(s);
    if (!text) {
      text = encoder.encode(s);
      if (labels.size >= 1024) labels.clear();
      if (text.length <= 1024) labels.set(s, text);
    }
    int(text.length);
    bytes.set(text, at * 4);
    at += (text.length + 3) >> 2;
  };
  const simulated = frame.groups.some(g => g.simulation);
  const reuse = previousMeshes?.size && frame.meshes.length;
  const extraUvs = frame.meshes.some(m => m.stride === 24);
  const fans = frame.groups.some(g => g.fan);
  const turns = frame.groups.some(g => g.meshTurn);
  int((frame.scene ? 3 : 1) | (simulated ? 12 : 0) | (reuse ? 16 : 0) | (frame.shaders?.length ? 32 : 0) |
    (frame.output ? 64 : 0) | (extraUvs ? 128 : 0) | (frame.sockets?.length ? 256 : 0) | (frame.resolve2x ? 512 : 0) |
    (fans ? 1024 : 0) | (turns ? 2048 : 0));
  if (frame.output) { int(frame.output); int(frame.bakeSlot ?? 0); }
  int(frame.width); int(frame.height); float(frame.aspect); float(frame.time);
  array(frame.view); array(frame.projection);
  if (frame.shaders?.length) {
    int(frame.shaders.length);
    for (const [material, factory] of frame.shaders) { name(material); name(factory); }
  }
  int(frame.meshes.length);
  for (const m of frame.meshes) {
    if (reuse) {
      const prior = previousMeshes.get(m);
      int(prior === undefined ? 0 : prior + 1);
      if (prior !== undefined) continue;
    }
    if (extraUvs) int(m.stride ?? 20);
    int(m.vertices.length); array(m.vertices);
    int(m.indices.length); ints.set(m.indices, at); at += m.indices.length;
  }
  const histories = new Map();
  if (simulated) {
    for (const { simulation: sim } of frame.groups)
      if (sim?.history && !histories.has(sim.history)) histories.set(sim.history, { id: histories.size + 1, tick: sim.tick });
    int(histories.size);
    for (const [history, { tick }] of histories) {
      const length = Math.min(tick + 1, 7201);
      const first = (tick + 1) % length;
      int(length);
      array(history.subarray(first * 16, length * 16));
      if (first) array(history.subarray(0, first * 16));
    }
  }
  int(frame.groups.length);
  for (const g of frame.groups) {
    name(g.material); name(g.distortion ? 'distort:' + g.factory : g.factory); array(g.matrix); int(g.meshIndex);
    int(g.instances.length); array(g.instances); int(g.constants.length); array(g.constants);
    int(g.alignment); array(g.u); array(g.v); float(g.lift); array(g.pivot);
    int(g.frames[0]); int(g.frames[1]); int(g.blend);
    if (fans) { int(g.fan ? 1 : 0); if (g.fan) array(g.fan); }
    if (turns && g.meshIndex >= 0) array(g.meshTurn ?? [0, 0, 0, 1]);
    if (simulated) {
      const sim = g.simulation;
      float(g.depth); int(sim?.id ?? 0);
      if (sim) {
        int(sim.seed); int(sim.tick); int(sim.stop); float(sim.ground); array(sim.anchor);
        int(sim.generation); int(histories.get(sim.history)?.id ?? 0);
      }
    }
  }
  if (frame.scene) {
    if (frame.sockets?.length) {
      int(frame.sockets.length);
      for (const socket of frame.sockets) array(socket);
    }
    writeScene(frame.scene, int, float, array, a => { int(a.length); ints.set(a, at); at += a.length; },
      map => { bytes.set(new Uint8Array(map.buffer, map.byteOffset, map.byteLength), at * 4); at += map.byteLength / 4; });
    if (at > ints.length) throw new RangeError('Scene buffer is full');
    return at * 4;
  }
  bytes.set(frame.depth, at * 4);
  bytes.set(frame.colour, at * 4 + frame.depth.length);
  return at * 4 + frame.depth.length + frame.colour.length;
}
