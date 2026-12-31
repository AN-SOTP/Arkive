// Positions are shared between GLTF material sections. Upload each vertex stream and section index list once.
function vertices({ geometry, morphTargetInfluences, userData }, gameInputs) {
  const { attributes, morphAttributes, morphTargetsRelative } = geometry;
  const weights = morphTargetInfluences?.some(w => w !== 0) ? morphTargetInfluences : null;
  const data = new Float32Array(attributes.position.count * 30);
  let at = 0;
  const fields = [
    ['position', [0, 0, 0]], ['normal', [0, 1, 0]], ['tangent', [1, 0, 0, 1]],
    ['uv', [0, 0]], ['uv1', [0, 0]], ['uv2', [0, 0]], ['uv3', [0, 0]],
    ['color', [1, 1, 1, 1]], ['skinIndex', [0, 0, 0, 0]], ['skinWeight', [1, 0, 0, 0]],
  ];
  for (let i = 0; i < attributes.position.count; i++) {
    for (const [name, fallback] of fields) {
      const attr = attributes[name];
      const targets = weights && morphAttributes[name];
      for (let c = 0; c < fallback.length; c++) {
        const base = attr && c < attr.itemSize ? attr.getComponent(i, c) : fallback[c];
        let value = base;
        if (targets) for (let k = 0; k < targets.length; k++) {
          const target = targets[k];
          if (weights[k] && c < target.itemSize)
            value += weights[k] * (target.getComponent(i, c) - (morphTargetsRelative ? 0 : base));
        }
        data[at++] = value;
      }
    }
  }
  if (gameInputs && geometry.userData?.arkiveNative) {
    const id = userData?.arkiveStableVertexIdUvSet;
    for (let i = 0; i < data.length; i += 30) {
      // The decoder swaps UE Y/Z but retains the UE sign for lossless editing.
      // In the reflected viewer frame B = -sign * cross(N,T).
      if (attributes.tangent) data[i + 9] *= -1;
      if (Number.isInteger(id) && id > 0 && id < 4)
        data[i + 10 + 2 * id] = data[i + 11 + 2 * id] = 0;
    }
  }
  return data;
}

function build({ model, lods, lod, geometryRevision }) {
  const streams = new Map(), sections = [];
  if (!model) return { model, lod, sections, streams, geometryRevision };
  for (const o of lods.get(lod) ?? []) {
    if (!o.isMesh || o.userData.isCompanion || !o.layers.isEnabled(0)) continue;
    const attributes = o.geometry.attributes;
    const keys = Object.keys(attributes);
    const stream = o.morphTargetInfluences?.length ? o : [...streams.keys()].find(other =>
      !other.isMesh &&
      keys.length === Object.keys(other).length && keys.every(k => {
        const a = attributes[k], b = other[k];
        return b && a.array.buffer === b.array.buffer && a.array.byteOffset === b.array.byteOffset &&
          a.count === b.count && a.itemSize === b.itemSize && a.normalized === b.normalized &&
          a.array.constructor === b.array.constructor && a.offset === b.offset && a.data?.stride === b.data?.stride;
      })) ?? attributes;
    if (!streams.has(stream)) streams.set(stream, streams.size);
    sections.push({ mesh: o, stream: streams.get(stream), weights: o.morphTargetInfluences?.slice() });
  }
  if (!sections.length || sections.length > 256 || streams.size > 64) throw new Error('unsupported scene size');
  return { model, lod, sections, streams, geometryRevision };
}

function visible(mesh) {
  for (let p = mesh; p; p = p.parent) if (!p.visible) return false;
  return true;
}

function overlays(player, { grid, arena, arenaFloor, state, centimetres }) {
  const items = [];
  function add(o, lines) {
    const { attributes, index } = o.geometry;
    const a = attributes.position;
    const n = index?.count ?? a.count;
    const data = new Float32Array((n + Number(!!o.isLineLoop)) * 7);
    const m = o.matrixWorld.elements;
    for (let i = 0; i < data.length / 7; i++) {
      const j = index ? index.getX(i % n) : i % n;
      const x = a.getX(j), y = a.getY(j), z = a.getZ(j), k = i * 7;
      for (let c = 0; c < 3; c++) {
        data[k+c] = m[c]*x + m[c+4]*y + m[c+8]*z + m[c+12];
        data[k+3+c] = attributes.color?.getComponent(j,c) ?? o.material.color['rgb'[c]];
      }
      data[k+6] = o.material.opacity;
    }
    items.push({ data, lines, loop: o.isLineLoop, onTop: lines && o.material.depthTest === false });
  }
  grid?.updateMatrixWorld();
  if (grid?.visible && !arena) add(grid, true);
  for (const helper of state.helpers ?? []) {
    helper.update?.();
    helper.updateMatrixWorld(true);
    if (helper.visible) add(helper, true);
  }
  if (arena && arenaFloor !== false && !centimetres && player.ground?.group.visible && player.ground.items) {
    for (const { group, fill, grow, lines, shape, range, width, inner } of player.ground.items) {
      if (!group.visible) continue;
      const { x, z } = group.position, angle = -group.rotation.y;
      const rectangle = shape === 'rectangle';
      const arc = shape === 'fan' && width < 359.5 ? width * Math.PI / 360 : Math.PI;
      const { r, g, b } = fill.material.color;
      items.push({ ground: true, data: new Float32Array([
        x, z, Math.cos(angle), Math.sin(angle),
        range * .01, (inner ?? 0) * .01, rectangle ? width * .005 : arc, rectangle ? 1 : 0,
        r, g, b, lines[0].material.opacity,
        fill.visible ? fill.material.opacity : 0, grow.visible ? grow.scale.x : 0,
        grow.visible ? grow.material.opacity : 0, 0,
      ]) });
    }
  } else {
    player.ground?.group.updateMatrixWorld(true);
    player.ground?.group.traverseVisible(o => { if (o.isMesh || o.isLine) add(o, !!o.isLine); });
  }
  if (centimetres) for (const { data } of items)
    for (let i = 0; i < data.length; i++) if (i % 7 < 3) data[i] *= .01;
  if (player.flash?.w > 0) items.push({ data: player.flash.toArray(new Float32Array(4)), flash: true });
  return items;
}

export function sceneLights(player) {
  const lights = [];
  for (const { effect } of player.effects) {
    for (const e of effect.emitters) {
      if (!e.lightCount || e.light?.benabled === false) continue;
      const tint = e.lightTint;
      const intensity = e.light?.brightness ?? 1;
      const exponent = e.light?.falloffexponent ?? 2;
      e.object.updateWorldMatrix(true, false);
      const m = e.object.matrixWorld.elements;
      const scale = Math.hypot(m[0], m[1], m[2]);
      for (let i = 0; i < e.lightCount * 4; i += 4) {
        const [x,y,z] = e.positions.subarray(i, i+3);
        const radius = Math.abs(e.sizes[i]) * scale;
        const a = Math.min(1, e.colors[i+3]) * intensity / Math.max(1, e.colors[i], e.colors[i+1], e.colors[i+2]);
        if (!(radius > 0 && a > 0)) continue;
        for (let j = 0; j < 3; j++) lights.push(x*m[j] + y*m[j+4] + z*m[j+8] + m[j+12]);
        lights.push(radius, Math.max(0,e.colors[i])*a*(tint?.[0] ?? 1), Math.max(0,e.colors[i+1])*a*(tint?.[1] ?? 1),
          Math.max(0,e.colors[i+2])*a*(tint?.[2] ?? 1), exponent);
        if (lights.length >= 32 * 8) return lights;
      }
    }
  }
  return lights;
}

function captureLighting(viewer, cached) {
  const creator = viewer.state.light === 'creator' && !!viewer.state.creatorLighting;
  const mode = creator ? 0 : ['studio', 'headlight', 'flat', 'game'].indexOf(viewer.state.light);
  if (mode < 0) throw new Error('unknown lighting mode');
  const light = viewer.nativeLighting?.();
  const maps = [light?.target, light?.sky];
  const legacy = !!viewer.state.legacyMaterials;
  const pixels = maps.map((map, i) => {
    if (!map || (map === cached?.maps?.[i] && legacy === cached.legacy)) return null;
    if (!legacy && i === 0 && map.kind === 3 && map.width === 128 && map.height === 768 &&
        map.reflection?.byteLength === 524268) return { ...map, kind: 5, pixels: map.reflection };
    if (![2, 3, 4].includes(map.kind) || map.values?.length !== 6 ||
        map.pixels?.byteLength !== map.width * map.height * 4) throw new Error('unsupported environment map');
    return map;
  });
  return { mode, creator, maps, pixels, legacy, grade: light?.grade, background: light?.background ?? 0, blur: light?.blur ?? 0,
    sun: light?.sun ?? [0, 1, 0], colour: light?.colour ?? [1, 1, 1] };
}

export function captureScene(viewer, player, cached) {
  const { model } = viewer.state;
  if (!model && !viewer.centimetres && !viewer.map) return null;
  model?.updateMatrixWorld(true);
  const gameInputs = !viewer.state.legacyMaterials && (viewer.state.shading ?? 'game') === 'game';
  const upload = !cached || cached.model !== model || cached.lod !== viewer.state.lod ||
    (cached.gameInputs !== gameInputs && cached.sections.some(({ mesh }) => mesh.geometry.userData?.arkiveNative)) ||
    cached.geometryRevision !== viewer.state.geometryRevision ||
    cached.sections.some(({ mesh, weights }) => weights?.some((w, i) => w !== mesh.morphTargetInfluences[i]));
  const scene = upload ? build(viewer.state) : cached;
  const poses = new Map();
  const parts = scene.sections.map(({ mesh }) => {
    if (!viewer.baking && !visible(mesh)) return null;
    const skin = mesh.skeleton;
    if (skin && !poses.has(skin)) {
      skin.update();
      poses.set(skin, skin.boneMatrices.subarray(0, skin.bones.length * 16));
    }
    const matrix = skin ? mesh.matrixWorld.clone().multiply(mesh.bindMatrixInverse) : mesh.matrixWorld;
    return { matrix, bind: skin ? mesh.bindMatrix : null, bones: poses.get(skin),
      constants: mesh.material.userData.nativeConstants?.(player.time, viewer.baking) ?? [] };
  });
  const lighting = captureLighting(viewer, cached);
  const mode = ['game', 'recipe', 'stored', 'materialIds', 'vertexColors', 'clay'].indexOf(viewer.state.shading ?? 'game');
  if (mode < 0) throw new Error('unknown material mode');
  const { wireframe, backfaces } = viewer.state.toggles;
  lighting.flags = mode | (wireframe ? 8 : 0) | (backfaces ? 16 : 0);
  const output = /^o([0235])\.([xyzw])$/.exec(viewer.state.debugOutput);
  if (output) lighting.channel = 1 + 4 * '0235'.indexOf(output[1]) + 'xyzw'.indexOf(output[2]);
  const lights = sceneLights(player);
  if (viewer.centimetres) for (let i = 0; i < lights.length; i++) if (i % 8 < 4) lights[i] *= .01;
  const orbit = viewer.arena && viewer.controls?.target
    ? viewer.camera.position.distanceTo(viewer.controls.target) * (viewer.centimetres ? .01 : 1) : 0;
  return { scene: { ...scene, gameInputs, maps: lighting.maps, legacy: lighting.legacy }, lighting, upload, parts, orbit,
    gridY: (viewer.grid?.position.y ?? 0) * (viewer.centimetres ? .01 : 1), background: viewer.backdrop(),
    overlays: overlays(player, viewer), lights, map: viewer.map?.() };
}

const identity = [1,0,0,0, 0,1,0,0, 0,0,1,0, 0,0,0,1];
export function writeScene(sceneData, int, float, array, indices, pixels) {
  const { scene, upload, parts, gridY, background, overlays } = sceneData;
  float(gridY);
  array(background);
  int(upload ? scene.streams.size : 0);
  if (upload) {
    const sent = new Set();
    for (const { mesh, stream } of scene.sections) {
      if (sent.has(stream)) continue;
      sent.add(stream);
      const data = vertices(mesh, scene.gameInputs);
      int(data.length); array(data);
    }
  }
  int(scene.sections.length);
  const skeletons = new Map();
  scene.sections.forEach(({ mesh, stream }, i) => {
    if (upload) {
      const slot = mesh.material.userData.gameSlot;
      int(stream); int(slot >= 0 ? slot : 4095);
      indices(mesh.geometry.index?.array ?? Uint32Array.from({ length: mesh.geometry.attributes.position.count }, (_, i) => i));
    }
    const part = parts[i];
    int(!!part);
    if (!part) return;
    array(part.matrix.elements);
    array(part.bind?.elements ?? identity);
    const shared = skeletons.get(part.bones);
    if (shared !== undefined) int(-1 - shared);
    else {
      int(part.bones?.length ?? 0);
      if (part.bones) {
        skeletons.set(part.bones, i);
        array(part.bones);
      }
    }
    int(part.constants.length); array(part.constants);
  });
  int(overlays.length);
  for (const o of overlays) {
    int(o.ground ? 5 : o.flash ? 3 : o.onTop ? 4 : o.loop ? 2 : o.lines ? 1 : 0);
    int(o.data.length); array(o.data);
  }
  int(sceneData.lights.length / 8); array(sceneData.lights);
  const l = sceneData.lighting;
  int(l.mode | (l.flags << 2) | (sceneData.map ? 128 : 0) | (l.channel << 8) | (l.legacy ? 8192 : 0) |
    (l.grade ? 16384 : 0) | (l.creator ? 32768 : 0) | (sceneData.orbit > 0 ? 65536 : 0));
  int(l.background); float(l.blur); array(l.sun); array(l.colour);
  if (sceneData.orbit > 0) float(sceneData.orbit);
  if (l.grade) array(l.grade);
  for (const map of l.pixels) {
    int(map?.kind ?? 0);
    if (map) { int(map.width); int(map.height); array(map.values); pixels(map.pixels); }
  }
  if (sceneData.map) {
    const m = sceneData.map;
    int(m.environment + 1); int(m.baked); float(m.clip); array(m.focus); array(m.tint);
    for (const values of [m.visible, m.hidden, m.layers, m.materials]) indices(values);
  }
}
