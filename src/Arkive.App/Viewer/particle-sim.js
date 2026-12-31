// Arkive's particle simulation, shared by the particle effect window and the model viewer's skill preview. It plays a
// particle system's emitters from the settings Arkive read out of the game package (the baked value tables the game
// itself samples) with the engine's defaults for settings the package leaves out, and draws them the way the game
// does: camera-facing or velocity-aligned sprites with flipbook frames, flat decals and mesh particles, each shaded by
// its material's own compiled pixel shader from the game's shader cache (translated to GLSL), fed the particle's
// colour, dynamic parameters and texture coordinates as the game's vertex factories feed them. Materials the cache
// has no shader for are approximated by their first texture and blend mode.
import * as THREE from 'three';
import { animateUniforms } from './uniform-animation.js';
import { ribbonStrip, ribbonVertex, ribbonBuffers, writeRibbon } from './particle-ribbon.js';
import { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
import { mergeGeometries } from 'three/addons/utils/BufferGeometryUtils.js';
import { EFFECTS_LAYER, SCENE_DEPTH, SCENE_COLOUR } from './effects-pass.js';

export function wrapping(mode) {
  switch (mode?.toLowerCase()) {
    case 'ta_clamp': return THREE.ClampToEdgeWrapping;
    case 'ta_mirror': return THREE.MirroredRepeatWrapping;
    default: return THREE.RepeatWrapping;
  }
}

export const MAX_PARTICLES = 8192;
// Instance buffers start small and double as an emitter needs more, so spawning an effect allocates little.
const FIRST_CAPACITY = 16;

export function defaultRecipe() {
  return { tint: null, tintStrength: 1, brightness: 1, opacity: 1, size: 1, lifetime: 1, spawnRate: 1, speed: 1,
    tintSelection: 'All', tintHue: 45, tintRange: 25 };
}

// ---- Edit recipe, the same rules as Arkive's ParticleEffects.Apply ----
export function applyRecipe(table, property, recipe) {
  if (table.modes) return { ...table, base: table.base ? applyRecipe(table.base, property, recipe) : null };
  if (!table.kind) return table;
  const values = table.values.slice();
  const tint = recipe.tint;
  const base = !property.includes('scale');
  if (table.kind === 'Color' && tint && recipe.tintStrength > 0) {
    const peak = Math.max(tint.red, tint.green, tint.blue);
    const [r, g, b] = [tint.red / peak, tint.green / peak, tint.blue / peak];
    for (let i = 2; i + 2 < values.length; i += 3) {
      const strongest = Math.max(values[i], values[i + 1], values[i + 2]);
      if (strongest <= 0) continue;
      const weight = selectionWeight(recipe, values[i], values[i + 1], values[i + 2], base) * recipe.tintStrength;
      if (weight <= 0) continue;
      values[i] += (strongest * r - values[i]) * weight;
      values[i + 1] += (strongest * g - values[i + 1]) * weight;
      values[i + 2] += (strongest * b - values[i + 2]) * weight;
    }
  }
  const scale = { Color: base ? recipe.brightness : 1, Alpha: base ? recipe.opacity : 1, Size: recipe.size,
    Lifetime: recipe.lifetime, SpawnRate: recipe.spawnRate, Speed: recipe.speed }[table.kind] ?? 1;
  if (scale !== 1) for (let i = 0; i < values.length; i++) values[i] *= scale;
  return { ...table, values };
}

// How much the tint changes a colour, as ColourSelections.Weight: every colour, colours near tintHue (± tintRange
// degrees, fading over 12 more), or light, nearly white ones. In a scale-over-life table a white entry means
// "unchanged", so light areas are never picked there.
function selectionWeight(recipe, r, g, b, base) {
  const selection = recipe.tintSelection ?? 'All';
  if (selection === 'All') return 1;
  const strongest = Math.max(r, g, b), weakest = Math.min(r, g, b);
  if (strongest <= 0 || weakest < 0) return 0;
  const saturation = (strongest - weakest) / strongest;
  const ramp = (value, from, to) => Math.min(1, Math.max(0, (value - from) / (to - from)));
  if (selection === 'LightAreas') return base ? ramp(0.25 - saturation, 0, 0.12) : 0;
  const delta = strongest - weakest;
  if (delta <= 0) return 0;
  let hue = strongest === r ? ((g - b) / delta) % 6 : strongest === g ? (b - r) / delta + 2 : (r - g) / delta + 4;
  hue = (hue * 60 + 360) % 360;
  const distance = Math.abs((((hue - (recipe.tintHue ?? 45)) % 360) + 540) % 360 - 180);
  return ramp((recipe.tintRange ?? 25) + 12 - distance, 0, 12) * ramp(saturation, 0.08, 0.2);
}

// ---- Baked value tables: two header floats, then samples of ChunkSize floats ----
// A one-dimensional table gives a number; a vector table fills `out` (a new array when none is given).
function sampleCurve({ curve, values, dimensions }, time, result) {
  let lo = 0, hi = curve.length;
  while (lo + 1 < hi) {
    const mid = (lo + hi) >> 1;
    if (curve[mid].time <= time) lo = mid;
    else hi = mid;
  }
  const a = curve[lo], b = curve[hi];
  const span = b ? b.time - a.time : 0;
  const t = span > 0 ? Math.max(0, (time - a.time) / span) : 0;
  for (let d = 0; d < dimensions; d++) {
    const x = values[2 + lo * dimensions + d];
    if (!t || a.mode === 'cim_constant') { result[d] = x; continue; }
    const y = values[2 + hi * dimensions + d];
    result[d] = a.mode === 'cim_linear' ? x + (y - x) * t :
      x + (y - x) * t * t * (3 - 2 * t) + span * t * (1 - t) * ((1 - t) * a.leave[d] - t * b.arrive[d]);
  }
  return dimensions === 1 ? result[0] : result;
}

export function sample(table, time, random, out = null) {
  if (table.curve) return sampleCurve(table, time, out ?? new Array(3));
  const dims = table.dimensions, chunk = table.chunkSize, v = table.values;
  const entries = Math.max(1, Math.floor((v.length - 2) / chunk));
  const position = Math.max(0, (time - table.startTime) * table.timeScale);
  const i0 = Math.min(entries - 1, Math.floor(position));
  const i1 = Math.min(entries - 1, i0 + 1);
  const t = Math.min(1, position - i0);
  const ranged = chunk >= dims * 2;
  const extreme = table.operation === 3;
  const o0 = 2 + i0 * chunk, o1 = 2 + i1 * chunk;
  if (dims === 1) {
    let a = v[o0], b = v[o1];
    if (ranged) {
      const r = extreme ? Number(random[0] >= .5) : random[0];
      a += (v[o0 + 1] - a) * r; b += (v[o1 + 1] - b) * r;
    }
    return a + (b - a) * t;
  }
  const result = out ?? new Array(dims);
  for (let d = 0; d < dims; d++) {
    let a = v[o0 + d], b = v[o1 + d];
    if (ranged) {
      const lock = table.axisLock & 7;
      const axis = lock === 4 || lock === 1 && d === 1 || lock === 2 && d === 2 ? 0 : lock === 3 && d === 2 ? 1 : d;
      const r = extreme ? Number(random[0] >= .5) : random[axis % random.length];
      a += (v[o0 + dims + d] - a) * r;
      b += (v[o1 + dims + d] - b) * r;
    }
    result[d] = a + (b - a) * t;
  }
  return result;
}

// A setting handed in by whoever starts the effect (see ParticleParameterModel): mapped from the value a skill
// passes under its name, or the distribution's constant when none is passed.
function sampleParameter(model, time, random, parameters, out = null) {
  const given = parameters?.[model.name?.toLowerCase()];
  const dims = model.dimensions;
  const result = dims === 1 ? [0] : (out ?? new Array(dims));
  for (let d = 0; d < dims; d++) {
    // As in UE3, a parameter the effect is not given reads as the distribution's constant, mapped the same way.
    const input = given === undefined ? model.constant[d] : Array.isArray(given) ? given[d] ?? given[0] : given;
    const mode = model.modes[d];
    let value;
    if (mode === 'dpm_direct') value = input;
    else {
      const x = mode === 'dpm_abs' ? Math.abs(input) : input;
      const span = model.maxInput[d] - model.minInput[d];
      const t = span === 0 ? (x >= model.maxInput[d] ? 1 : 0) : Math.min(1, Math.max(0, (x - model.minInput[d]) / span));
      value = model.minOutput[d] + (model.maxOutput[d] - model.minOutput[d]) * t;
    }
    result[d] = value;
  }
  if (model.multiply && model.base) {
    if (dims === 1) return sample(model.base, time, random) * result[0];
    const base = sample(model.base, time, random);
    for (let d = 0; d < dims; d++) result[d] *= base[d];
    return result;
  }
  return dims === 1 ? result[0] : result;
}

// Unreal is Z-up; three.js is Y-up.
export const toThree = (v) => new THREE.Vector3(v[0], v[2], v[1]);

// An Unreal rotator (pitch, yaw, roll; degrees, or 65536 units a turn) as a three.js rotation. Unreal is left-handed
// with Z up and the viewer maps (X, Y, Z) to (X, Z, Y): yaw turns about Y the other way, pitch about Z and roll about
// X the other way, applied roll first, then pitch, then yaw.
const AXIS_X = new THREE.Vector3(1, 0, 0), AXIS_Y = new THREE.Vector3(0, 1, 0), AXIS_Z = new THREE.Vector3(0, 0, 1);
export function ueRotator(values, perTurn = 360) {
  const [pitch, yaw, roll] = (values ?? [0, 0, 0]).map((value) => (value ?? 0) * Math.PI * 2 / perTurn);
  return new THREE.Quaternion().setFromAxisAngle(AXIS_Y, -yaw)
    .multiply(new THREE.Quaternion().setFromAxisAngle(AXIS_Z, pitch))
    .multiply(new THREE.Quaternion().setFromAxisAngle(AXIS_X, -roll));
}

// An attached effect adds the action's rotator to the socket's relative
// rotator in the bone frame. In particular, a 90-degree socket roll must
// not redirect a yaw correction into the already-rolled particle frame.
export function attachedTurn(socket, turn) {
  return ueRotator(socket.map((value, index) => value * (360 / 65536) + (turn[index] ?? 0)));
}

// The values a skill passes to an effect it starts, by name. As in the game they reach only the effect settings that
// read a parameter of that name (a particle parameter distribution); nothing else is scaled. 0 is a value like any
// other (a Scale of 0 switches an emitter's particles off).
export function effectParameters(parameters) {
  const named = {};
  for (const p of parameters ?? []) named[p.name.toLowerCase()] = p.isVector ? [p.x ?? 0, p.y ?? 0, p.z ?? 0] : p.value ?? 0;
  return named;
}

// A mesh particle's rotation module gives turns about Unreal's X (roll), Y (pitch) and Z (yaw); as angles about the
// viewer's X, Y and Z axes (see ueRotator for the signs).
const meshTurns = (v) => new THREE.Vector3(-v[0], -v[2], v[1]).multiplyScalar(Math.PI * 2);

// WebGL bakes the type-data turn into each distinct orientation. A native
// frame instead sends the original mesh once and the turn with each draw.
const meshRotations = new WeakMap();
function rotatedMesh(source, { pitch = 0, yaw = 0, roll = 0 }) {
  if (!pitch && !yaw && !roll) return source;
  let rotations = meshRotations.get(source);
  if (!rotations) meshRotations.set(source, rotations = new Map());
  const key = `${pitch}:${yaw}:${roll}`;
  if (!rotations.has(key)) {
    rotations.set(key, source.clone().applyQuaternion(ueRotator([pitch, yaw, roll])));
  }
  return rotations.get(key);
}

// glTF primitives can reference different ranges of the same large attribute
// buffers. Merging four whole copies for a material override quadruples the
// vertex count. Retain each primitive's range, including seams and all UVs.
export function particleSection(source) {
  const indices = source.index?.array;
  const count = source.attributes.position?.count;
  if (!indices?.length || !count || Object.keys(source.morphAttributes).length ||
      Object.values(source.attributes).some(a => a.isInterleavedBufferAttribute || a.count !== count))
    return source.clone();
  let first = count, last = -1;
  for (const i of indices) { first = Math.min(first, i); last = Math.max(last, i); }
  if (first < 0 || last >= count || (first === 0 && last === count - 1)) return source.clone();
  const section = new THREE.BufferGeometry();
  for (const [key, a] of Object.entries(source.attributes)) {
    const values = a.array.slice(first * a.itemSize, (last + 1) * a.itemSize);
    section.setAttribute(key, new THREE.BufferAttribute(values, a.itemSize, a.normalized));
  }
  section.setIndex(new THREE.BufferAttribute(indices.map(i => i - first), 1));
  return section;
}

const NO_PARAMETERS = {};
// The game's post materials are named for it: FX_T_Po_RedNoise_01, as particles are _Pa_ and meshes _Me_.
const POST_MATERIAL = /^b?fx_[a-z]_po_/i;

const WHITE = [1, 1, 1];

// ---- Assets: textures, meshes and shaders by material and mesh name, loaded once and shared ----
export class EffectAssets {
  constructor() {
    this.textures = {};
    this.meshes = {};
    this.prelude = '';
    this.loadedTextures = new Map();
    this.gameTextures = new Map();
    this.loadedMeshes = new Map();
    this.brokenShaders = new Set();
    this.listeners = new Set();
    this.textureLoader = new THREE.TextureLoader().setCrossOrigin('anonymous');
    this.gltfLoader = new GLTFLoader().setCrossOrigin('anonymous');
  }

  // A complete skill has its own material and mesh names. Preserve URL-based
  // caches, but never resolve the next skill against the previous bindings.
  replace(batch) {
    this.textures = {};
    this.meshes = {};
    this.prelude = '';
    this.add(batch);
  }

  add({ textures, meshes, prelude }) {
    Object.assign(this.textures, textures ?? {});
    Object.assign(this.meshes, meshes ?? {});
    if (prelude) this.prelude = prelude;
    this.listeners.forEach((listener) => listener());
  }

  key(items, name, alias) {
    if (!name || !alias) return name;
    const qualified = (name + '@' + alias).toLowerCase();
    return Object.hasOwn(items, qualified) ? qualified : name;
  }

  // The approximation's texture: sRGB colour, flipped as three.js flips images.
  texture(material, done) {
    const found = this.textures[material ?? ''];
    if (!found?.url) return null;
    let entry = this.loadedTextures.get(found.url);
    if (!entry) {
      entry = { texture: null, waiting: [] };
      this.loadedTextures.set(found.url, entry);
      this.textureLoader.load(found.url, (texture) => {
        texture.colorSpace = THREE.SRGBColorSpace;
        entry.texture = texture;
        entry.waiting.forEach((callback) => callback(texture));
        entry.waiting = [];
        this.onTexture?.();
      });
    }
    if (entry.texture) done(entry.texture);
    else entry.waiting.push(done);
    return found;
  }

  // A game shader's texture: raw values (the shader decodes sRGB itself), unflipped.
  gameTexture(url, sampling) {
    const x = wrapping(sampling?.addressX), y = wrapping(sampling?.addressY);
    const key = `${x}:${y}:${url}`;
    let texture = this.gameTextures.get(key);
    if (!texture) {
      texture = this.textureLoader.load(url, () => this.onTexture?.());
      texture.colorSpace = THREE.NoColorSpace;
      texture.flipY = false;
      texture.wrapS = x;
      texture.wrapT = y;
      this.gameTextures.set(key, texture);
    }
    return texture;
  }

  mesh(name, done, overrideMaterial = false) {
    const url = this.meshes[name ?? ''];
    if (!url) return false;
    let entry = this.loadedMeshes.get(url);
    if (!entry) {
      entry = { geometry: null, waiting: [] };
      this.loadedMeshes.set(url, entry);
      this.gltfLoader.load(url, (gltf) => {
        const geometries = [];
        gltf.scene.updateMatrixWorld(true);
        gltf.scene.traverse((node) => {
          if (!node.isMesh) return;
          const geometry = particleSection(node.geometry);
          geometry.applyMatrix4(node.matrixWorld);
          // glTF positions are in metres; particles size meshes in Unreal units (centimetres).
          geometry.scale(100, 100, 100);
          geometries.push(geometry);
        });
        entry.geometry = geometries[0] ?? null;
        if (geometries.length > 1) entry.sections = geometries;
        entry.waiting.forEach((callback) => callback());
        entry.waiting = [];
        entry.failed = !entry.geometry;
        this.onGeometry?.();
      }, undefined, () => {
        entry.failed = true;
        entry.waiting.forEach((callback) => callback());
        entry.waiting = [];
        this.onGeometry?.();
      });
    }
    const deliver = () => {
      if (overrideMaterial && entry.sections) entry.combined ??= mergeGeometries(entry.sections);
      done(overrideMaterial && entry.combined ? entry.combined : entry.geometry, entry.sections);
    };
    if (entry.geometry || entry.failed) deliver();
    else entry.waiting.push(deliver);
    return true;
  }

  // Game shaders the browser could not compile (found after a frame is drawn) fall back to the approximation.
  checkPrograms(renderer, effects) {
    if (renderer.usingWebGL === false) return;
    renderer = renderer.compatibility?.() ?? renderer;
    let broken = false;
    for (const effect of effects) {
      for (const emitter of effect.drawEmitters ?? effect.emitters) {
        if (!emitter.shaderId || this.brokenShaders.has(emitter.shaderId)) continue;
        const program = renderer.properties.get(emitter.material)?.currentProgram;
        if (program?.diagnostics && program.diagnostics.runnable === false) {
          this.brokenShaders.add(emitter.shaderId);
          console.warn(`Arkive: game shader ${emitter.shaderId} (${emitter.materialName}) did not compile; using the approximation.`,
            program.diagnostics.fragmentShader?.log ?? '');
          broken = true;
        }
      }
    }
    if (broken) this.listeners.forEach((listener) => listener());
  }
}

// ---- Shaders ----
// Every particle passes what the game's vertex factories pass its pixel shader: its colour, dynamic parameters, both
// flipbook frames' texture coordinates, its clip-space position and the camera direction in its tangent space.
const COMMON_VARYINGS = `
  varying vec4 vColor; varying vec4 vDyn; varying vec4 vUv; varying vec4 vClip; varying vec3 vCam; varying vec2 vLocal; varying float vFacing;
  varying float vSub;
  varying vec4 vBasisX; varying vec4 vBasisZ;`;

const SPRITE_VERTEX = `
  attribute vec4 iPos; attribute vec4 iSize; attribute vec3 iVel; attribute vec4 iColor; attribute vec4 iDyn;
  attribute float iNextFrame;
  uniform float alignMode; uniform vec2 subImages; uniform float flipUv; uniform vec3 lockU; uniform vec3 lockV; uniform float lift;
  uniform float blendFrames; uniform vec2 pivotOffset;
  ${COMMON_VARYINGS}
  vec2 frameUv(float frame, vec2 uv, float columns, float rows) {
    frame = mod(floor(frame), columns * rows);
    vec2 cell = vec2(mod(frame, columns), floor(frame / columns));
    vec2 at = (cell + uv) / vec2(columns, rows);
    return flipUv > 0.5 ? vec2(at.x, 1.0 - at.y) : at;
  }
  void main() {
    vec2 corner = position.xy + pivotOffset;
    vLocal = position.xy;
    vFacing = 1.0;
    vec3 center3 = iPos.xyz; float rotation = iPos.w;
    vec4 center = modelViewMatrix * vec4(center3, 1.0);
    float unit = length(modelMatrix[0].xyz);
    center.xyz -= center.xyz * (iSize.w * unit / max(length(center.xyz), 1e-6));
    // Some strips lock their plane but use the projected velocity for the long axis.
    // The pivot shifts along that same axis. Retain the spin for a stationary particle.
    if (alignMode > 3.5) {
      vec2 motion = vec2(dot(iVel, lockU), dot(iVel, lockV));
      if (dot(motion, motion) > 1e-12) rotation = -atan(motion.x, motion.y);
    }
    float s0 = sin(rotation), c0 = cos(rotation);
    vec2 scaled = corner * abs(iSize.xy);
    vec2 turned = vec2(c0 * scaled.x - s0 * scaled.y, s0 * scaled.x + c0 * scaled.y);
    if (alignMode > 2.5 && alignMode < 3.5) {
      // Turns about a locked axis (lockU) to face the camera as far as it can.
      vec3 axis = normalize((modelViewMatrix * vec4(lockU, 0.0)).xyz);
      vec3 side = cross(axis, normalize(-center.xyz));
      side = length(side) > 1e-4 ? normalize(side) : vec3(1.0, 0.0, 0.0);
      center.xyz += (side * scaled.x + axis * scaled.y) * unit;
    } else if (alignMode > 1.5) {
      // Locked to a plane of the effect (lockU, lockV): flat on the ground for decals and Z locks, lifted by lift
      // centimetres (in local or world space alike: world space is in metres) so it does not fight the floor.
      vec3 up = vec3(0.0, lift * 0.01 / max(length(modelMatrix[1].xyz), 1e-6), 0.0);
      center.xyz += mat3(modelViewMatrix) * (lockU * turned.x + lockV * turned.y + up);
    } else if (alignMode > 0.5) {
      vec3 velocity = mat3(modelViewMatrix) * iVel;
      vec3 axis = length(velocity) > 1e-6 ? normalize(velocity) : vec3(0.0, 1.0, 0.0);
      vec3 side = cross(axis, -center.xyz);
      side = length(side) > 1e-5 ? normalize(side) : vec3(1.0, 0.0, 0.0);
      center.xyz += (side * scaled.x + axis * scaled.y) * unit;
    } else {
      center.xy += turned * unit;
    }
    gl_Position = projectionMatrix * center;
    #ifdef ARK_WORLD_POSITION
      vClip = vec4(((center.xyz - viewMatrix[3].xyz) * mat3(viewMatrix)).xzy * 100.0, 1.0);
    #else
      vClip = gl_Position * 100.0;
    #endif
    vCam = vec3(0.0, 0.0, 1.0);
    vBasisX = vec4(1.0, 0.0, 0.0, 0.0);
    vBasisZ = vec4(0.0, 0.0, 1.0, 1.0);
    vColor = iColor;
    vDyn = iDyn;
    // Texture coordinates run right and down from the texture's top left, as the game lays out flipbook frames.
    float columns = max(1.0, subImages.x), rows = max(1.0, subImages.y);
    vec2 uv = vec2(position.x + 0.5, 0.5 - position.y);
    if (iSize.x < 0.0) uv.x = 1.0 - uv.x;
    if (iSize.y < 0.0) uv.y = 1.0 - uv.y;
    // The SubUV factory passes TEXCOORD0 through: current UV in xy, next UV in zw.
    float frame = floor(iSize.z);
    vec2 next = frameUv(iNextFrame, uv, columns, rows);
    vUv = vec4(frameUv(frame, uv, columns, rows), next);
    vSub = blendFrames > 0.5 ? fract(iSize.z) : 0.0;
    vBasisX.w = vSub;
  }`;

const MESH_VERTEX = `
  attribute vec4 iPos; attribute vec3 iScale; attribute vec4 iQuat; attribute vec4 iColor; attribute vec4 iDyn;
  uniform float flipUv;
  attribute vec2 arkUv1; attribute vec4 arkColor; attribute vec4 arkTangent;
  ${COMMON_VARYINGS}
  vec3 rotate(vec4 q, vec3 v) { return v + 2.0 * cross(q.xyz, cross(q.xyz, v) + q.w * v); }
  void main() {
    vec3 local = rotate(iQuat, position * iScale);
    vec4 view = modelViewMatrix * vec4(iPos.xyz + local, 1.0);
    gl_Position = projectionMatrix * view;
    vClip = gl_Position * 100.0;
    vec3 n = normalize(normalMatrix * rotate(iQuat, normal / max(iScale, vec3(1e-4))));
    float facing = dot(n, normalize(-view.xyz));
    vFacing = abs(facing);
    vBasisZ = vec4(normalize(n * mat3(viewMatrix)), 1.0);
    #ifdef ARK_TANGENT
      vec3 t = normalize(mat3(modelViewMatrix) * rotate(iQuat, arkTangent.xyz * iScale));
      vBasisX = vec4(normalize(t * mat3(viewMatrix)), 0.0);
      vBasisZ.w = arkTangent.w;
      #ifdef ARK_LOCAL_MESH
        vec3 ray = rotate(vec4(-iQuat.xyz, iQuat.w), (inverse(modelViewMatrix) * vec4(-view.xyz, 0.0)).xyz);
        vec3 bitangent = cross(normal, arkTangent.xyz) * arkTangent.w;
        vCam = (ray / max(iScale, vec3(1e-4))) * mat3(cross(bitangent, normal) * arkTangent.w, bitangent, normal);
      #else
        vCam = normalize(-view.xyz) * mat3(t, cross(n, t) * arkTangent.w, n);
      #endif
    #else
      vBasisX = vec4(1.0, 0.0, 0.0, 0.0);
      vCam = vec3(sqrt(max(0.0, 1.0 - facing * facing)), 0.0, facing);
    #endif
    vColor = iColor; vDyn = iDyn; vLocal = vec2(0.0); vSub = 0.0;
    vec2 at = flipUv > 0.5 ? vec2(uv.x, 1.0 - uv.y) : uv;
    #ifdef ARK_VERTEX_COLOR
      vColor *= arkColor;
    #endif
    #ifdef ARK_UV1
      vUv = vec4(at, arkUv1);
    #else
      vUv = vec4(at, at);
    #endif
  }`;

// The approximation: the material's first texture as a mask, its colour and blend mode.
const FRAGMENT = `
  uniform sampler2D map; uniform float hasMap; uniform float roundEdge; uniform float coverage;
  uniform float texturePower; uniform float strength; uniform float fresnelPower; uniform float fresnelStrength;
  ${COMMON_VARYINGS}
  void main() {
    vec4 tex = hasMap > 0.5 ? texture2D(map, vUv.xy) : vec4(1.0);
    float edge = roundEdge > 0.5 ? smoothstep(0.5, 0.3, length(vLocal)) : 1.0;
    // Exported effect textures are mostly grey masks without alpha: their brightness is the coverage, sharpened by
    // the material's power and scaled by its strength.
    float strongest = max(tex.r, max(tex.g, tex.b));
    float mask = (hasMap > 0.5 ? tex.a * pow(strongest, texturePower) : 1.0) * edge * strength;
    // Fresnel materials show mostly towards a mesh's edges.
    if (fresnelStrength > 0.0) mask *= clamp(pow(1.0 - vFacing, max(0.25, fresnelPower)) * fresnelStrength, 0.0, 1.0);
    float a = min(1.0, vColor.a * mask);
    if (a <= 0.002) discard;
    // The game's colours are HDR (often far above 1); the effects pass brings them into range.
    vec3 hdr = vColor.rgb * (hasMap > 0.5 ? tex.rgb / max(0.001, strongest) : vec3(1.0));
    gl_FragColor = vec4(hdr * a, a * coverage);
  }`;

// What each input of a game particle shader reads, by semantic. The sprite factories pass the particle colour in
// TEXCOORD1 and dynamic parameters in TEXCOORD2; the flipbook, beam, trail and mesh factories pass colour in COLOR0,
// dynamic parameters in COLOR1 and how far between flipbook frames in TEXCOORD1.
function gameInput(input, colorLayout) {
  const register = `ark_in${input.register}`;
  const value = {
    TEXCOORD0: 'vUv', TEXCOORD1: colorLayout ? 'vec4(vSub, 0.0, 0.0, 0.0)' : 'vColor', TEXCOORD2: 'vDyn',
    COLOR0: 'vColor', COLOR1: 'vDyn',
    // Height fog: colour added in xyz, the share that survives in w. The preview has no fog.
    TEXCOORD4: 'vec4(0.0, 0.0, 0.0, 1.0)',
    // Clip-space position (soft particles read the scene depth there; see ParticleShaderPlanner).
    TEXCOORD5: 'vClip',
    TEXCOORD6: 'vec4(vCam, 0.0)',
    TEXCOORD10: 'vBasisX', TEXCOORD11: 'vBasisZ',
  }[`${input.semantic}${input.index}`];
  if (input.semantic === 'SV_IsFrontFace') return `${register} = gl_FrontFacing ? uvec4(0xFFFFFFFFu) : uvec4(0u);`;
  return `${register} = floatBitsToUint(${value ?? 'vec4(0.0, 0.0, 1.0, 1.0)'});`;
}

// Mesh emitters normally update constants for each draw. Instancing needs the corresponding particle attributes.
function meshInputs(shader) {
  let body = shader.function;
  if (shader.meshDynamicRegister != null)
    body = body.replaceAll(`floatBitsToUint(ark_cb0[${shader.meshDynamicRegister}])`, 'floatBitsToUint(vDyn)');
  const color0 = shader.inputs.find((input) => input.semantic === 'COLOR' && input.index === 0);
  const usesColor0 = color0 && body.includes(`ark_in${color0.register}.`);
  if (usesColor0 || !(shader.firstParameter >= 2)) return body;
  return body.replaceAll('floatBitsToUint(ark_cb0[1])', 'floatBitsToUint(vColor)');
}

function gameFragment(shader, prelude, blend, mesh = false) {
  const uniforms = Object.entries(shader.constantBuffers).map(([name, values]) => `uniform vec4 ${name}[${Math.max(1, values.length / 4)}];`)
    .concat(Object.keys(shader.samplers).map((name) => `uniform sampler2D ${name};`));
  // Linear, unclamped light (the effects pass brings it into range); modulate darkens what is behind by its brightness.
  const output = {
    additive: 'vec3 c = max(o.rgb, vec3(0.0)); if (max(c.r, max(c.g, c.b)) < 0.0005) discard; gl_FragColor = vec4(c, 0.0);',
    composite: 'gl_FragColor = vec4(max(o.rgb, vec3(0.0)), clamp(o.a, 0.0, 1.0));',
    modulate: 'float k = dot(clamp(o.rgb, 0.0, 1.0), vec3(0.2126, 0.7152, 0.0722)); gl_FragColor = vec4(0.0, 0.0, 0.0, 1.0 - k);',
    opaque: 'gl_FragColor = vec4(max(o.rgb, vec3(0.0)), 1.0);',
  }[blend] ?? 'float a = clamp(o.a, 0.0, 1.0); if (a < 0.002) discard; gl_FragColor = vec4(max(o.rgb, vec3(0.0)) * a, a);';
  return `${uniforms.join('\n')}
  ${COMMON_VARYINGS}
  ${shader.declarations}
  ${prelude}
  ${mesh ? meshInputs(shader) : shader.function}
  void main() {
    #ifdef ARK_COPY_SPRITE
      if (vColor.a <= 0.0) discard;
    #endif
    ${shader.inputs.map((input) => gameInput(input, shader.inputs.some((item) => item.semantic === 'COLOR'))).join('\n    ')}
    ark_game_shader();
    vec4 o = uintBitsToFloat(ark_o0);
    ${output}
  }`;
}

const QUAD = (() => {
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute('position', new THREE.Float32BufferAttribute([-0.5, -0.5, 0, 0.5, -0.5, 0, 0.5, 0.5, 0, -0.5, 0.5, 0], 3));
  geometry.setIndex([0, 1, 2, 0, 2, 3]);
  return geometry;
})();

// Blend modes by their (lower-case) engine names.
// Effects are drawn into the effects pass's high-dynamic-range buffer premultiplied: translucent colour scaled by its
// coverage, which goes in alpha; additive light with no coverage, so it only adds (see effects-pass.js).
function premultiplied(material) {
  material.blending = THREE.CustomBlending;
  material.blendEquation = THREE.AddEquation;
  material.blendSrc = THREE.OneFactor;
  material.blendDst = THREE.OneMinusSrcAlphaFactor;
  material.blendSrcAlpha = THREE.OneFactor;
  material.blendDstAlpha = THREE.OneMinusSrcAlphaFactor;
  return material;
}

const BLEND = {
  blend_additive: 'additive', blend_translucent: 'translucent', blend_alphacomposite: 'composite',
  blend_modulate: 'modulate', blend_modulateandadd: 'additive', blend_opaque: 'opaque', blend_masked: 'opaque',
};

// The engine's dynamic parameter value methods.
const DYNAMIC_METHODS = ['edpv_userset', 'edpv_velocityx', 'edpv_velocityy', 'edpv_velocityz', 'edpv_velocitymag'];

// Scratch values for writing particles without allocating.
const scratch = { color: [0, 0, 0], scale: [0, 0, 0], size: [0, 0, 0], m: [0, 0, 0], v: [0, 0, 0] };
scratch.delta = new THREE.Vector3();
scratch.transform = new THREE.Matrix3();
scratch.view = new THREE.Matrix4();
const euler = new THREE.Euler(), quat = new THREE.Quaternion(), heading = new THREE.Quaternion();

// Cascade's mesh type data is independent of the sprite billboard plane.
// A mesh can face the eye, or keep its X axis on an axis or velocity and
// turn a different axis towards the eye. UE Y is viewer Z, UE Z is viewer Y.
function meshAlignment(type, alignment) {
  if (!type) return null;
  const axis = { epal_x: AXIS_X, epal_y: AXIS_Z, epal_z: AXIS_Y,
    epal_negative_x: AXIS_X, epal_negative_y: AXIS_Z, epal_negative_z: AXIS_Y }[type.axislockoption];
  const lock = axis && type.axislockoption.includes('negative') ? axis.clone().negate() : axis;
  if (type.bcamerafacing) {
    const key = type.camerafacingoption ?? 'xaxisfacing_noup';
    return { lock: key.startsWith('lockedaxis_') ? lock ?? AXIS_X : null,
      travel: key.startsWith('velocityaligned_'), free: key === 'xaxisfacing_noup',
      side: /y(axisfacing|up)$/.test(key), negative: key.includes('negative'),
      spin: type.bapplyparticlerotationasspin };
  }
  if (lock) return { lock, free: true };
  if (alignment !== 'psa_typespecific') return null;
  return { tangent: type.meshalignment === 'psma_meshfacecamerawithspin',
    upright: type.meshalignment === 'psma_meshfacecamerawithlockedaxis' };
}

const meshEye = new THREE.Vector3(), toEye = new THREE.Vector3(), basis = new THREE.Matrix4();
const forward = new THREE.Vector3(), up = new THREE.Vector3(), side = new THREE.Vector3();
function faceMesh(rule, positions, index, particle) {
  toEye.fromArray(positions, index).subVectors(meshEye, toEye);
  if (toEye.lengthSq() < 1e-16) toEye.copy(AXIS_X);
  toEye.normalize();
  forward.copy(rule.lock ?? (rule.travel ? particle.vel : toEye));
  if (rule.upright) forward.y = 0;
  if (forward.lengthSq() < 1e-16) forward.copy(AXIS_X);
  forward.normalize();
  if (rule.free) {
    if (forward.x < -.999999) heading.set(0, 1, 0, 0);
    else heading.setFromUnitVectors(AXIS_X, forward);
  } else {
    up.copy(rule.lock || rule.travel ? toEye : AXIS_Y);
    if (Math.abs(up.dot(forward)) > .999999) up.copy(Math.abs(forward.y) < .99 ? AXIS_Y : AXIS_Z);
    if (rule.negative) up.negate();
    side.crossVectors(forward, up).normalize();
    up.crossVectors(side, forward);
    heading.setFromRotationMatrix(rule.side ? basis.makeBasis(forward, side.negate(), up) :
      basis.makeBasis(forward, up, side));
  }
  quat.premultiply(heading);
  if (particle.rot) {
    const axis = rule.tangent ? side : rule.free || rule.spin || rule.upright ? forward : toEye;
    quat.premultiply(heading.setFromAxisAngle(axis, particle.rot));
  }
}

function directed(v, positive, negative) {
  if (positive === false) return negative === false ? 0 : -Math.abs(v);
  return negative === false ? Math.abs(v) : v;
}

export function surfaceHeight(grid, x, z) {
  if (!grid) return null;
  const side = Math.sqrt(grid.length);
  const u = x * 2 + (side - 1) / 2, v = z * 2 + (side - 1) / 2;
  if (u < 0 || v < 0 || u > side - 1 || v > side - 1) return null;
  const i = Math.floor(u), j = Math.floor(v), index = j * side + i;
  const a = grid[index], b = grid[index + 1], c = grid[index + side], d = grid[index + side + 1];
  if (i === side - 1 || j === side - 1 || a == null || b == null || c == null || d == null ||
      Math.max(a,b,c,d) - Math.min(a,b,c,d) > 60) {
    const nearest = grid[Math.round(v) * side + Math.round(u)];
    return nearest == null ? null : nearest * .01;
  }
  const top = a + (b - a) * (u - i), bottom = c + (d - c) * (u - i);
  return (top + (bottom - top) * (v - j)) * .01;
}

// ---- One emitter ----
class Emitter {
  constructor(model, effect, section = null) {
    this.spawnDisabled = model.modules.some(m => m.class === 'particlemodulespawn' && m.values.benabled === false);
    if (model.modules.some(m => m.values.benabled === false))
      model = { ...model, modules: model.modules.filter(m => m.values.benabled !== false || m.class === 'particlemodulerequired') };
    this.model = model;
    this.effect = effect;
    this.visible = model.enabled;
    const required = this.module('required');
    const value = (module, name, fallback) => module?.values?.[name] ?? fallback;
    this.duration = Math.max(0.05, value(required, 'emitterduration', 1),
      value(required, 'bemitterdurationuserange', false) ? value(required, 'emitterdurationlow', 0) : 0);
    this.loops = value(required, 'emitterloops', 0);
    this.delay = Math.max(value(required, 'emitterdelay', 0),
      value(required, 'bemitterdelayuserange', false) || value(required, 'bdelayuserange', false)
        ? value(required, 'emitterdelaylow', 0) : 0);
    this.delayFirstOnly = value(required, 'bdelayfirstlooponly', false);
    this.killOnDeactivate = value(required, 'bkillondeactivate', false);
    this.sortMode = value(required, 'sortmode', 'psortmode_none');
    this.viewSorted = this.sortMode === 'psortmode_distancetoview' || this.sortMode === 'psortmode_viewprojdepth';
    this.drawLimit = value(required, 'busemaxdrawcount', true) ? value(required, 'maxdrawcount', 500) : MAX_PARTICLES;
    this.killOnCompleted = value(required, 'bkilloncompleted', false);
    this.localSpace = value(required, 'buselocalspace', false);
    this.accelModule = this.module('moduleacceleration')?.values;
    if (this.localSpace && effect.parent && this.accelModule?.balwaysinworldspace)
      this.worldToLocal = new THREE.Matrix3();
    this.subImages = [value(required, 'subimages_horizontal', 1), value(required, 'subimages_vertical', 1)];
    this.interpolation = value(required, 'interpolationmethod', 'psuvim_none');
    this.randomChanges = Math.max(0, value(required, 'randomimagechanges', 0));
    this.frameInterval = value(required, 'randomimagetime', 1 / (this.randomChanges + 1));
    this.offsetCenter = value(required, 'boffsetcenter', false);
    this.pivotOffset = this.offsetCenter
      ? new THREE.Vector2(0.5 - value(required, 'offsetcenterx', 0.5), value(required, 'offsetcentery', 0.5) - 0.5)
      : new THREE.Vector2();
    const alignment = value(required, 'screenalignment', 'psa_square');
    this.velocityMesh = alignment === 'psa_velocity';
    this.materialKey = this.materialName = model.material;
    this.meshName = model.mesh;
    this.isMesh = !!model.mesh;
    this.meshFacing = this.isMesh && meshAlignment(this.module('typedatamesh')?.values, alignment);
    this.ribbon = !this.isMesh && this.module('typedataribbon')?.values;
    if (this.ribbon && !this.localSpace && effect.parent &&
        (this.ribbon.bclipsourcesegement ?? this.ribbon.bclipsourcesegment) === false)
      this.ribbonHead = new THREE.Vector3();
    this.perUnit = this.module('spawnperunit')?.values;
    this.directLocation = !!this.module('locationdirect');
    if (effect.parent && (this.perUnit || (this.ribbon && !this.localSpace))) {
      this.lastOrigin = new THREE.Vector3();
      this.movement = new THREE.Vector3();
    }
    this.isDecal = model.modules.some((module) => module.class.includes('typedatadecal'));
    this.isTrail = model.modules.some((module) => /typedata(beam|trail|ribbon|animtrail)/.test(module.class));
    // Light emitters light the scene and distortion materials bend what is behind them; neither is drawn as particles.
    this.isLight = model.modules.some((module) => module.class.includes('typedatalight'));
    this.isDistortion = /(^|_)(dist|distort|distortion|circledisort|worldoffset)(_|\d)|defaultparticle/.test(model.material ?? '') ||
      /distort|(^|[_-])dist([_-]|$)/i.test(model.name ?? '');
    if (this.isLight || this.isDistortion || !model.material || /^(null|none)$/i.test(model.material)) this.visible = false;
    // Wait for a verified scene-colour binding before drawing a screen material.
    this.screenEffect = effect.model?.packageAlias?.toLowerCase() === 'fx_post';
    if (this.screenEffect || POST_MATERIAL.test(model.material ?? '')) { this.isDistortion = true; this.visible = false; }
    this.alignMode = this.isDecal ? 2 : alignment === 'psa_velocity' ? 1 : 0;
    // Axis locks: a locked plane (epal_x/y/z, its two in-plane axes as lockU and lockV in the viewer's axes) or an axis
    // the sprite turns about (epal_rotate_*).
    this.lockU = [1, 0, 0]; this.lockV = [0, 0, 1]; this.lift = this.isDecal ? 0.5 : 0;
    this.decal = this.module('typedatadecal')?.values;
    if (this.decal?.rotation) {
      const rotation = ueRotator(this.decal.rotation, 65536);
      this.lockU = AXIS_X.clone().applyQuaternion(rotation).toArray();
      this.lockV = AXIS_Z.clone().applyQuaternion(rotation).toArray();
    }
    this.light = this.module('typedatalight')?.values.light;
    // A named colour distribution drives the light itself, not a filter over its template colour.
    if (this.light?.lightcolor && !model.modules.some(m => {
      const colour = m.values.startcolor ?? m.values.coloroverlife;
      return colour?.dimensions === 3 && Array.isArray(effect.parameters[colour.name?.toLowerCase()]);
    }))
      this.lightTint = new THREE.Color().fromArray(this.light.lightcolor).convertSRGBToLinear().toArray();
    // UE3's colour modules clamp alpha to 0-1 unless told not to (bClampAlpha defaults to true): the start alpha at
    // spawn, the alpha over life each frame.
    const colorModule = model.modules.find((module) => /^particlemodulecolor(_seeded)?$/.test(module.class));
    this.initialColor = colorModule ? [0, 0, 0] : WHITE;
    this.allowFlip = value(required, 'ballowimageflipping', false);
    // Some velocity strips store a negative length and a pivot near the
    // opposite end. The size is made positive at spawn when image flipping
    // is disabled. Mirror the pivot as well, without changing the UVs.
    if (alignment === 'psa_velocity' && this.offsetCenter && !this.allowFlip) {
      const size = model.modules.find(m => m.class === 'particlemodulesize' || m.class === 'particlemodulesize_seeded')
        ?.values?.startsize;
      if (size?.chunkSize === 3 && size.dimensions === 3 && size.values?.length === 8 &&
          size.values[3] < 0 && size.values[3] === size.values[6]) this.pivotOffset.y *= -1;
    }
    const overLifeModule = model.modules.find((module) => module.class === 'particlemodulecoloroverlife');
    this.clampStartAlpha = colorModule?.values?.bclampalpha !== false;
    this.clampLifeAlpha = overLifeModule?.values?.bclampalpha !== false;
    const lock = this.module('orientationaxislock')?.values?.lockaxisflags ?? 'epal_none';
    const PLANES = {
      epal_x: [[0, 0, 1], [0, 1, 0]], epal_y: [[1, 0, 0], [0, 1, 0]], epal_z: [[1, 0, 0], [0, 0, 1]],
      epal_negative_x: [[0, 0, -1], [0, 1, 0]], epal_negative_y: [[-1, 0, 0], [0, 1, 0]], epal_negative_z: [[1, 0, 0], [0, 0, -1]],
    };
    const AXES = { epal_rotate_x: [1, 0, 0], epal_rotate_y: [0, 0, 1], epal_rotate_z: [0, 1, 0] };
    if (PLANES[lock] && !this.isDecal) {
      [this.lockU, this.lockV] = PLANES[lock];
      this.alignMode = alignment === 'psa_velocity' ? 4 : 2;
      // The paired beam cards have an upright and a ground layer. When an
      // end-pivoted upright card travels exactly along its own face normal,
      // projecting its velocity gives zero and the authored spin sends it
      // sideways. Keep it upright and span the travel axis (as in RPTM 06).
      if (this.alignMode === 4 && this.localSpace && this.lockV[1] === 1 && Math.abs(this.pivotOffset.y) === .5) {
        const velocity = model.modules.find(m => m.class === 'particlemodulevelocity' || m.class === 'particlemodulevelocity_seeded')
          ?.values?.startvelocity;
        const a = velocity?.values;
        if (velocity?.dimensions === 3 && velocity.chunkSize === 3 && a?.length === 8 &&
            a[2] === a[5] && a[3] === a[6] && a[4] === 0 && a[7] === 0) {
          if (this.lockU[2] && a[2] && !a[3]) this.lockU = [this.lockU[2], 0, 0];
          else if (this.lockU[0] && a[3] && !a[2]) this.lockU = [0, 0, this.lockU[0]];
        }
      }
    }
    else if (AXES[lock]) { this.lockU = AXES[lock]; this.alignMode = 3; }
    this.planar = this.alignMode === 2 || this.alignMode === 4;
    this.cameraOffsets = model.modules.filter(m => m.class.includes('cameraoffset') && m.values.cameraoffset);
    this.onGround = this.module('locationonground');
    this.collision = this.module('particlemodulecollision')?.values;
    this.killHeight = this.module('killheight')?.values;
    const kill = this.module('efparticlemodulekilllength')?.values;
    this.killLength = kill?.length;
    this.scaleLength = kill?.bapplypsysscale === true;
    this.vortex = this.module('efparticlemodulevortex')?.values;
    if (this.vortex) {
      const v = this.vortex;
      this.vortexAxis = new THREE.Vector3(v.dirx ?? 0, v.dirz ?? 1, v.diry ?? 0).normalize();
      this.vortexOffset = new THREE.Vector3(v.posx ?? 0, v.posz ?? 0, v.posy ?? 0);
      this.vortexPivot = new THREE.Vector3();
      this.turnAxis = new THREE.Vector3();
    }
    this.movie = this.module('subuvmovie')?.values;
    if (effect.parent && (this.killLength || this.vortex) && !this.localSpace)
      this.centre = new THREE.Vector3();
    if (effect.parent && model.modules.some(m => m.values.veloverlife && !!m.values.binworldspace === this.localSpace)) {
      this.velocityBasis = new THREE.Matrix3();
      this.inverseBasis = new THREE.Matrix3();
    }
    if (this.collision || this.killHeight) this.plane = new THREE.Plane();
    // Glows locked flat on the ground sit a little above the preview's floor, as decals do.
    if (this.onGround && this.planar) this.lift = Math.max(this.lift, 1);
    this.squareSprites = !this.isDecal && (alignment === 'psa_square' || alignment === 'psa_typespecific');
    this.cylinder = this.module('locationprimitivecylinder') ?? this.module('circlesurface');
    const info = this.cylinder?.values.randomseedinfo;
    if (info) {
      const supplied = info.bgetseedfrominstance ? effect.parameters[info.parametername?.toLowerCase()] : null;
      const seeds = info.randomseeds ?? [];
      const index = info.binstanceseedisindex && Number.isFinite(supplied) ? Math.trunc(supplied)
        : info.brandomlyselectseedarray && seeds.length ? Math.abs(effect.seed % seeds.length) : 0;
      this.spinSeed = !info.binstanceseedisindex && Number.isFinite(supplied) ? Math.trunc(supplied) : seeds[index] ?? seeds[0];
      this.repeatSeed = info.bresetseedonemitterlooping !== false;
    }
    // Up to four values per particle the material reads (dissolve, panning...); 1 when the emitter sets none.
    const dynamic = this.module('parameterdynamic');
    this.dynamic = (dynamic?.values?.dynamicparams ?? []).slice(0, 4).map((param) => ({
      table: param.paramvalue && (Array.isArray(param.paramvalue.values) || param.paramvalue.modes) ? param.paramvalue : null,
      method: Math.max(0, DYNAMIC_METHODS.indexOf(param.valuemethod ?? 'edpv_userset')),
      scaleVelocity: !!param.bscalevelocitybyparamvalue,
      emitterTime: !!param.buseemittertime,
      spawnOnly: !!param.bspawntimeonly,
    }));
    this.hasDynamic = !!dynamic;
    this.particles = [];
    this.seed = effect.seed ^ Math.imul(model.index + 1, 0x9e3779b1);
    this.capacity = 0;
    this.meshRequested = !!section;
    this.buildRenderer(section);
    this.applyRecipe(effect.recipe);
    this.reset();
  }

  module(fragment) { return this.model.modules.find((module) => module.class.includes(fragment)); }

  startAlpha(value) { return this.clampStartAlpha ? Math.min(1, Math.max(0, value)) : value; }

  applyRecipe(recipe) {
    // Each setting is the first table of that name among the modules; over-life multipliers stack.
    const tables = {}, primitives = [];
    const lists = { lifemultiplier: [], colorscaleoverlife: [], alphascaleoverlife: [], startlocation: [], veloverlife: [],
      rotationratelife: [], meshrotationratelife: [], startrotation: [], startvelocity: [], startvelocityradial: [] };
    for (const module of this.model.modules) {
      const shape = /locationprimitive(sphere|cylinder)|locationcirclesurface/.test(module.class) ? { module } : null;
      if (shape) primitives.push(shape);
      for (const [property, value] of Object.entries(module.values)) {
        if (!value || (!Array.isArray(value.values) && !value.modes)) continue;
        // Size, sprite spin and mesh spin over life all name their curve LifeMultiplier.
        const name = property !== 'lifemultiplier' ? property
          : module.class.includes('meshrotationratemultiplylife') ? 'meshrotationratelife'
          : module.class.includes('rotationratemultiplylife') ? 'rotationratelife' : property;
        const effective = applyRecipe(value, name, recipe);
        if (shape) shape[name] = effective;
        const isSpawnRate = name === 'rate' || name === 'spawnrate';
        if (name in lists) lists[name].push({ table: effective, module });
        else if (!(name in tables) || (isSpawnRate && module.class.includes('spawn'))) tables[name] = effective;
      }
    }
    this.tables = tables;
    this.primitives = primitives;
    this.lists = lists;
    const spawn = this.module('particlemodulespawn') ?? this.module('required');
    this.bursts = (this.spawnDisabled ? [] : spawn?.values?.burstlist ?? this.module('required')?.values?.burstlist ?? [])
      .map((burst) => ({ count: burst.count ?? 0, low: burst.countlow ?? -1, time: burst.time ?? 0 }));
  }

  value(table, time, random, out = null) {
    return table.modes ? sampleParameter(table, time, random, this.effect.parameters, out) : sample(table, time, random, out);
  }

  random() {
    this.state = (Math.imul(this.state, 1664525) + 1013904223) >>> 0;
    return this.state / 4294967296;
  }

  primitiveRandom() {
    if (this.spinState == null) return this.random();
    this.spinState = (Math.imul(this.spinState, 196314165) + 907633515) | 0;
    return (this.spinState & 0x7fffff) / 8388608;
  }

  reset() {
    this.state = this.seed;
    this.spinState = this.spinSeed;
    this.sourceIndex = 0;
    for (const link of this.eventLinks ?? []) link.sequence = 0;
    this.particles.length = 0;
    this.spawnIndex = 0;
    this.emitTime = 0;
    this.spawnCarry = 0;
    this.unitCarry = 0;
    if (this.lastOrigin) this.effect.parent.getWorldPosition(this.lastOrigin);
    this.loopIndex = 0;
    this.burstsFired = new Set();
    this.done = false;
  }

  get finishedAt() {
    return this.loops === 0 ? Infinity : this.duration * this.loops + this.delay * (this.delayFirstOnly ? 1 : this.loops);
  }

  spawnRate(time) {
    if (this.spawnDisabled) return 0;
    const rate = this.tables.rate ?? this.tables.spawnrate;
    // An emitter whose spawn rate the package leaves out emits the engine's default 20 a second.
    let value = rate ? this.value(rate, time, [0.5]) : 20 * this.effect.recipe.spawnRate;
    if (this.tables.ratescale) value *= this.value(this.tables.ratescale, time, [0.5]);
    return Math.max(0, value);
  }

  // A particle's dynamic parameters at its relative age (or the emitter's time).
  dynamicValues(p, life) {
    for (let i = 0; i < this.dynamic.length; i++) {
      const param = this.dynamic[i];
      if (param.spawnOnly && p.age > 0) continue;
      let value = param.table ? this.value(param.table, param.emitterTime ? this.emitTime : life, p.seeds) : 1;
      if (Array.isArray(value)) value = value[0];
      if (param.method) value = (param.scaleVelocity ? value : 1) * (this.localSpace || !this.effect.parent ? 1 : 100);
      if (param.method === 1) value *= p.vel.x;
      else if (param.method === 2) value *= p.vel.z;
      else if (param.method === 3) value *= p.vel.y;
      else if (param.method === 4) value *= p.vel.length();
      p.dyn[i] = value;
    }
  }

  spawn(fraction, eventOrigin, inherited) {
    if (this.particles.length >= MAX_PARTICLES) return;
    const rnd = () => [this.random(), this.random(), this.random()];
    const t = this.tables, time = this.emitTime;
    // A particle without a lifetime lives until its emitter is done; without a size it is one unit across (mesh
    // particles keep their mesh's size).
    const life = t.lifetime ? Math.max(0.01, this.value(t.lifetime, time, rnd())) : Infinity;
    const size = t.startsize ? this.value(t.startsize, time, rnd()) :
      this.decal?.defaultsize ?? (this.light ? [this.light.radius ?? 200, 1, 1] : [1, 1, 1]);
    const sized = [0, 1, 2].map((axis) => this.allowFlip ? size[axis] ?? size[0] : Math.abs(size[axis] ?? size[0]));
    // Every location module moves the particle by its own offset.
    const location = [0, 0, 0];
    for (const { table, module } of this.lists.startlocation) {
      const offset = this.value(table, time, module === this.cylinder && this.spinSeed != null
        ? [this.primitiveRandom(), this.primitiveRandom(), this.primitiveRandom()] : rnd());
      location[0] += offset[0]; location[1] += offset[1]; location[2] += offset[2];
    }
    let rotation = 0, spriteTurns = 0;
    for (const { table } of this.lists.startrotation) {
      const turn = this.value(table, time, rnd());
      if (Array.isArray(turn)) rotation = Array.isArray(rotation) ? rotation.map((v, i) => v + turn[i]) : turn;
      else if (this.meshFacing) spriteTurns += turn;
      else if (!Array.isArray(rotation)) rotation += turn;
    }
    const spin = t.startrotationrate ? this.value(t.startrotationrate, time, rnd()) : 0;
    const p = {
      age: 0, life, birthFraction: fraction ?? 0,
      size: sized,
      pos: toThree(location),
      vel: this.lists.startvelocity.length ? toThree(this.value(this.lists.startvelocity[0].table, time, rnd())) : new THREE.Vector3(),
      color: t.startcolor ? this.value(t.startcolor, time, rnd()) : this.initialColor,
      alpha: t.startalpha ? this.startAlpha(this.value(t.startalpha, time, rnd())) : 1,
      rot: (this.meshFacing ? spriteTurns : Array.isArray(rotation) ? 0 : rotation) * Math.PI * 2,
      rotRate: Array.isArray(spin) ? 0 : spin * Math.PI * 2,
      meshRot: Array.isArray(rotation) ? meshTurns(rotation) : new THREE.Vector3(0, rotation * Math.PI * 2, 0),
      meshRotRate: Array.isArray(spin) ? meshTurns(spin) : new THREE.Vector3(),
      frame: this.interpolation.startsWith('psuvim_random') ? Math.floor(this.random() * this.subImages[0] * this.subImages[1]) : 0,
      seeds: rnd(),
      dyn: [1, 1, 1, 1],
      worldScale: 1,
    };
    // Orbit (sampled at spawn, the module's default): an offset in Unreal units, a rotation in turns about X, Y and Z
    // and a rate in turns a second; the particle is drawn at the offset turned by the rotation.
    if (t.offsetamount || t.rotationamount || t.rotationrateamount) {
      p.orbit = {
        offset: t.offsetamount ? this.value(t.offsetamount, time, rnd()) : [0, 0, 0],
        rotation: t.rotationamount ? this.value(t.rotationamount, time, rnd()) : [0, 0, 0],
        rate: t.rotationrateamount ? this.value(t.rotationrateamount, time, rnd()) : [0, 0, 0],
        frame: null, scale: 1,
      };
    }
    const parent = this.effect.parent;
    for (let i = 0; i < this.lists.startvelocity.length; i++) {
      const { table, module } = this.lists.startvelocity[i];
      const velocity = i ? toThree(this.value(table, time, rnd())) : p.vel;
      if (parent && module.values.binworldspace) {
        parent.updateWorldMatrix(true, false);
        scratch.transform.setFromMatrix4(parent.matrixWorld).invert();
        velocity.multiplyScalar(.01).applyMatrix3(scratch.transform);
      }
      if (i) p.vel.add(velocity);
    }
    const accel = t.acceleration ?? t.acceldata;
    if (accel) {
      p.acceleration = toThree(this.value(accel, time, p.seeds));
      if (parent) {
        parent.updateWorldMatrix(true, false);
        const scale = this.accelModule?.bapplyownerscale ? scratch.delta.setFromMatrixScale(parent.matrixWorld).x : .01;
        if (this.accelModule?.balwaysinworldspace) p.acceleration.multiplyScalar(scale);
        else if (!this.localSpace) p.acceleration.applyMatrix3(scratch.transform.setFromMatrix4(parent.matrixWorld));
      }
    }
    for (const shape of this.primitives) {
      const sphere = shape.module.class.includes('sphere');
      const cylinder = sphere ? null : shape.module;
      const spin = cylinder?.class.includes('cylinderspin');
      const primitive = shape.module.values;
      const circle = cylinder?.class.includes('circlesurface');
      const scalar = (table, fallback) => table ? this.value(table, time, this.spinSeed == null ? rnd() : [this.primitiveRandom()]) : fallback;
      const radius = Math.abs(scalar(shape.startradius, circle ? 1 : 50));
      const direction = new THREE.Vector3();
      if (sphere) {
        direction.setFromSphericalCoords(1, Math.acos(2 * this.random() - 1), this.random() * 2 * Math.PI);
      } else if (spin) {
        const start = scalar(shape.startcylinderrot, 0);
        const sweep = scalar(shape.spinangle, 0);
        const a = (start + (sweep ? sweep * this.primitiveRandom() : 0)) * Math.PI / 180;
        if (cylinder.values.spinaxis === 'pmlpcs_axis_x') direction.set(0, Math.cos(a), Math.sin(a));
        else if (cylinder.values.spinaxis === 'pmlpcs_axis_y') direction.set(Math.cos(a), Math.sin(a), 0);
        else direction.set(Math.cos(a), 0, Math.sin(a));
      } else if (circle) {
        // Lost Ark's circle surface: a full or half circle from its start angle, at random or split evenly.
        const values = cylinder.values;
        const span = values.bhalfmode ? Math.PI : Math.PI * 2;
        const split = values.splitcirclecount ?? 6;
        const share = split > 0 ? ((this.spawnIndex++ % split) + 0.5) / split : this.random();
        const start = scalar(shape.startrot, 0) * Math.PI / 180;
        const a = start + (values.bnegativeaxis ? -1 : 1) * share * span;
        if (values.surfaceaxis === 'pmlcs_circle_axis_yz') direction.set(0, Math.sin(a), Math.cos(a));
        else if (values.surfaceaxis === 'pmlcs_circle_axis_zx') direction.set(Math.sin(a), Math.cos(a), 0);
        else direction.set(Math.cos(a), 0, Math.sin(a));
      } else {
        const a = this.random() * Math.PI * 2;
        direction.set(Math.cos(a), 0, Math.sin(a));
      }
      const surface = primitive.surfaceonly ?? circle ?? false;
      const distance = radius * (surface ? 1 : sphere ? Math.cbrt(this.random()) : Math.sqrt(this.primitiveRandom()));
      const offset = direction.clone().multiplyScalar(distance);
      if (cylinder && shape.startheight) {
        const height = (this.primitiveRandom() - 0.5) * scalar(shape.startheight, 0);
        if (cylinder.values.spinaxis === 'pmlpcs_axis_x') offset.x += height;
        else if (cylinder.values.spinaxis === 'pmlpcs_axis_y') offset.z += height;
        else offset.y += height;
      }
      if (primitive.heightaxis === 'pmlpc_heightaxis_x') offset.set(offset.y, offset.x, offset.z);
      if (primitive.heightaxis === 'pmlpc_heightaxis_y') offset.set(offset.x, offset.z, offset.y);
      if (!spin) {
        offset.x = directed(offset.x, primitive.positive_x, primitive.negative_x);
        offset.z = directed(offset.z, primitive.positive_y, primitive.negative_y);
        offset.y = directed(offset.y, primitive.positive_z, primitive.negative_z);
      }
      // Keep the same spin basis as the native Cascade simulation.
      const worldAxes = spin && !this.localSpace && parent && !primitive.badjustforworldspace;
      const inverse = worldAxes && parent.getWorldQuaternion(new THREE.Quaternion()).invert();
      p.pos.add(worldAxes ? offset.clone().applyQuaternion(inverse) : offset);
      if (primitive.velocity) {
        const vscale = scalar(shape.velocityscale, 1);
        if (cylinder && primitive.radialvelocity !== false) {
          if (primitive.heightaxis === 'pmlpc_heightaxis_x' || primitive.spinaxis === 'pmlpcs_axis_x') offset.x = 0;
          else if (primitive.heightaxis === 'pmlpc_heightaxis_y' || primitive.spinaxis === 'pmlpcs_axis_y') offset.z = 0;
          else offset.y = 0;
        }
        if (worldAxes) offset.applyQuaternion(inverse);
        p.vel.addScaledVector(circle ? direction : offset, vscale);
      }
    }
    for (const { table } of this.lists.startvelocityradial) {
      const radial = this.value(table, time, rnd());
      if (p.pos.lengthSq() > 0) p.vel.add(p.pos.clone().normalize().multiplyScalar(radial));
    }
    if (this.source) {
      const sources = this.source.particles;
      if (!sources.length) return;
      const link = this.sourceSpec;
      const index = this.direct ? this.particles.length % sources.length :
        link.selectionmethod?.endsWith('_sequential') ? this.sourceIndex++ % sources.length : Math.floor(this.random() * sources.length);
      const source = sources[index];
      const origin = source.pos.clone().add(this.sourceOffset);
      if (this.direct) {
        p.source = source;
        p.sourcePosition = origin.clone();
      }
      if (!this.source.localSpace && this.effect.parent) this.effect.parent.worldToLocal(origin);
      p.pos.add(origin);
      if (link.inheritsourcevelocity) {
        const velocity = scratch.delta.copy(source.vel);
        if (!this.source.localSpace && parent)
          velocity.applyMatrix3(scratch.transform.setFromMatrix4(parent.matrixWorld).invert());
        p.vel.addScaledVector(velocity, link.inheritsourcevelocityscale ?? 1);
      }
      if (link.binheritsourcerotation) {
        const scale = link.inheritsourcerotationscale ?? 1;
        p.rot += source.rot * scale;
        p.meshRot.addScaledVector(source.meshRot, scale);
      }
    }
    if (this.directLocation && t.location) {
      p.pathOffset = t.locationoffset ? this.value(t.locationoffset, time, rnd()) : [0, 0, 0];
      this.placeOnPath(p, 0);
    }
    // World-space emitters leave their particles where they were spawned when the effect moves on.
    if (!this.localSpace && this.effect.parent) {
      const parent = this.effect.parent;
      parent.updateWorldMatrix(true, false);
      p.pos.applyMatrix4(parent.matrixWorld);
      if (this.movement && fraction != null) p.pos.addScaledVector(this.movement, fraction - 1);
      const scale = new THREE.Vector3().setFromMatrixScale(parent.matrixWorld).x;
      const speed = p.vel.length();
      p.vel.transformDirection(parent.matrixWorld).multiplyScalar(speed * scale);
      p.size = p.size.map((v) => v * scale);
      p.worldScale = scale;
      if (p.orbit) { p.orbit.frame = parent.getWorldQuaternion(new THREE.Quaternion()); p.orbit.scale = scale; }
    }
    if (this.movie) {
      const first = this.movie.startingframe ?? 1;
      const frames = this.subImages[0] * this.subImages[1];
      p.frame = first === 0 ? Math.floor(this.random() * frames) : Math.max(0, first - 1);
    }
    if (this.killLength) {
      const scale = this.effect.parent?.getWorldScale(scratch.delta).x ?? .01;
      const unit = this.localSpace || !this.effect.parent ? 1 : scale;
      const limit = this.value(this.killLength, time, p.seeds) * unit * (this.scaleLength ? 1 : .01 / Math.max(1e-8, scale));
      p.limitSquared = limit > 0 ? limit * limit : Infinity;
    }
    if (this.vortex) {
      p.turn = this.vortex.power ?? 100;
      p.spinUp = t.poweracceleration ? this.value(t.poweracceleration, time, p.seeds) : 0;
    }
    if (eventOrigin) {
      p.pos.add(eventOrigin);
      p.fromEvent = true;
      if (inherited) p.vel.add(inherited);
    }
    if (this.collision) {
      p.initialBounces = p.bounces = t.maxcollisions ? Math.max(1, Math.floor(this.value(t.maxcollisions, time, p.seeds))) : 1;
      p.damping = t.dampingfactor ? toThree(this.value(t.dampingfactor, time, p.seeds)) : new THREE.Vector3(.5, .5, .5);
      p.angularDamping = t.dampingfactorrotation ? toThree(this.value(t.dampingfactorrotation, time, p.seeds)) : new THREE.Vector3(1, 1, 1);
      p.delay = t.delayamount ? this.value(t.delayamount, time, p.seeds) : 0;
    }
    if (this.onGround && !(t.skiplocation && this.value(t.skiplocation, time, p.seeds) > 0)) {
      p.groundAdjust = t.adjustlocation ? toThree(this.value(t.adjustlocation, time, p.seeds)) : null;
      p.surface = this.effect.surface?.();
      p.groundPending = !this.placeOnGround(p, true) && this.onGround.values.bcontinouscheck;
    }
    p.cameraOffset = 0;
    for (const { values } of this.cameraOffsets) {
      const offset = this.value(values.cameraoffset, time, rnd());
      if (values.updatemethod === 'epcoum_additive') p.cameraOffset += offset;
      else if (values.updatemethod === 'epcoum_scalar') p.cameraOffset *= offset;
      else p.cameraOffset = offset;
    }
    p.cameraOffset *= p.worldScale;
    if (this.dynamic.length) this.dynamicValues(p, 0);
    this.particles.push(p);
    if (this.eventLinks) this.queueEvent('epet_spawn', p);
  }

  queueEvent(type, p) {
    if (!this.effect.active || p.fromEvent && type === 'epet_spawn') return;
    for (const link of this.eventLinks) {
      if (link.type !== type || ++link.sequence % link.frequency || this.effect.spawnEvents.length >= MAX_PARTICLES) continue;
      if (link.first && p.bounces !== p.initialBounces - 1 || link.last && p.bounces > 0) continue;
      const origin = p.pos.clone();
      const velocity = link.inherit ? p.vel.clone() : null;
      if (!this.localSpace && this.effect.parent) {
        this.effect.parent.worldToLocal(origin);
        velocity?.applyMatrix3(scratch.transform.setFromMatrix4(this.effect.parent.matrixWorld).invert());
      }
      this.effect.spawnEvents.push({ link, origin, velocity, time: this.emitTime, life: Math.min(1, p.age / p.life) });
    }
  }

  receiveSpawn({ spec }, { link, origin, velocity, time, life }) {
    if (this.done || this.particles.length >= MAX_PARTICLES) return;
    const t = link.type === 'epet_death' && spec.buseparticletime ? life : time;
    const amount = spec.spawncount ? this.value(spec.spawncount, t, [this.random()]) : 0;
    const count = Math.min(MAX_PARTICLES - this.particles.length, Math.floor(amount));
    const offset = spec.busepsyslocation ? new THREE.Vector3() : origin.clone();
    const inherited = spec.binheritvelocity && velocity ? velocity.clone() : null;
    if (inherited && spec.inheritvelocityscale)
      inherited.multiply(toThree(this.value(spec.inheritvelocityscale, t, [this.random(), this.random(), this.random()])));
    if (!this.localSpace && this.effect.parent) {
      offset.applyMatrix3(scratch.transform.setFromMatrix4(this.effect.parent.matrixWorld));
      inherited?.applyMatrix3(scratch.transform);
    }
    for (let i = 0; i < count; i++) this.spawn(undefined, offset, inherited);
  }

  placeOnGround(p, initial) {
    const spec = this.onGround.values, parent = this.effect.parent;
    const frame = this.localSpace || !parent ? this.effect.group : null;
    const unit = parent ? .01 : this.effect.group.getWorldScale(scratch.delta).y;
    const world = scratch.delta.copy(p.pos);
    if (frame) frame.localToWorld(world);
    const sampled = surfaceHeight(p.surface, world.x, world.z);
    const height = sampled ?? this.effect.ground;
    const distance = Math.abs(world.y - height);
    if ((sampled != null && distance > (spec.fcheckbounds ?? 400) * unit) ||
        (spec.benableskipheight && distance > (spec.fskipheight ?? 100) * unit)) return false;
    world.y = height + (spec.foffsetheight ?? 0) * unit;
    if (frame) frame.worldToLocal(world);
    p.pos.copy(world);
    if (p.groundAdjust) {
      if (!frame && initial) p.groundAdjust.applyMatrix3(scratch.transform.setFromMatrix4(parent.matrixWorld));
      if (initial) p.pos.add(p.groundAdjust);
      else p.pos.y += p.groundAdjust.y;
    }
    return true;
  }

  preparePlane() {
    const frame = this.localSpace || !this.effect.parent ? this.effect.group : this.effect.worldGroup;
    frame.updateWorldMatrix(true, false);
    const m = frame.matrixWorld.elements;
    const plane = this.plane;
    plane.normal.set(m[1], m[5], m[9]);
    const scale = plane.normal.length();
    if (scale < 1e-9) return false;
    plane.normal.divideScalar(scale);
    plane.constant = (m[13] - this.effect.ground) / scale;
    if (this.killHeight) {
      const base = this.killHeight.babsolute ? this.effect.ground : this.effect.group.getWorldPosition(scratch.delta).y;
      const height = this.tables.height ? this.value(this.tables.height, this.emitTime, [.5]) : 0;
      const unit = this.effect.parent ? .01 : scale;
      this.limit = (base - this.effect.ground + height * unit) / scale;
    }
    return true;
  }

  hitGround(p, distance) {
    p.pos.addScaledVector(this.plane.normal, -distance);
    p.vel.reflect(this.plane.normal).multiply(p.damping);
    p.meshRotRate.multiply(p.angularDamping);
    p.rotRate *= p.angularDamping.x;
    p.bounces--;
    if (this.eventLinks) this.queueEvent('epet_collision', p);
    if (p.bounces > 0) return true;
    const mode = this.collision.collisioncompletionoption ?? 'epcc_kill';
    if (mode === 'epcc_kill') return false;
    p.resting = mode === 'epcc_freeze' || mode === 'epcc_freezemovement' || mode === 'epcc_freezetranslation';
    if (p.resting) p.vel.setScalar(0);
    if (mode === 'epcc_freeze' || mode === 'epcc_freezemovement' || mode === 'epcc_freezerotation') {
      p.rotRate = 0;
      p.meshRotRate.setScalar(0);
      if (p.orbit) p.orbit.rate = [0, 0, 0];
    }
    return true;
  }

  placeOnPath(p, life) {
    const point = this.value(this.tables.location, life, p.seeds, scratch.v);
    const d = p.pathOffset;
    p.pos.set(point[0] + d[0], point[2] + d[2], point[1] + d[1]);
  }

  update(frameTime, effectTime, active) {
    if (!this.done && active && this.model.enabled) {
      if (this.movement) {
        this.effect.parent.getWorldPosition(this.movement);
        this.movement.sub(this.lastOrigin);
        this.lastOrigin.add(this.movement);
      }
      const period = this.duration + (this.delayFirstOnly ? 0 : this.delay);
      const loop = Math.max(0, Math.floor((effectTime - (this.delayFirstOnly ? this.delay : 0)) / period + 1e-7));
      const loopTime = effectTime - loop * period - this.delay;
      if (loop !== this.loopIndex) {
        this.loopIndex = loop;
        this.burstsFired.clear();
        if (this.repeatSeed) this.spinState = this.spinSeed;
      }
      if (this.loops > 0 && loop >= this.loops) {
        this.done = true;
        // Particles without a lifetime last as long as their emitter; the rest live out their lives unless the
        // emitter kills them when it completes.
        if (this.killOnCompleted) this.particles.length = 0;
        else this.keep((p) => Number.isFinite(p.life));
      } else if (loopTime >= -1e-7) {
        this.emitTime = Math.max(0, loopTime);
        if (!this.perUnit || this.spawnAlongPath()) {
          const rate = this.spawnRate(this.emitTime) * frameTime;
          this.spawnCarry = this.spawnOverStep(this.spawnCarry, rate);
        }
        for (let i = 0; i < this.bursts.length && this.perUnit?.bprocessburstlist !== false; i++) {
          const burst = this.bursts[i];
          if (this.burstsFired.has(i) || this.emitTime < burst.time) continue;
          this.burstsFired.add(i);
          const count = burst.low >= 0 ? burst.low + Math.floor(this.random() * (burst.count - burst.low + 1)) : burst.count;
          this.spawnBatch(count);
        }
      }
    }
    const t = this.tables;
    if (this.worldToLocal && this.particles.length) {
      this.effect.parent.updateWorldMatrix(true, false);
      this.worldToLocal.setFromMatrix4(this.effect.parent.matrixWorld).invert();
    }
    const { veloverlife, rotationratelife, meshrotationratelife } = this.lists;
    if (this.centre) this.effect.parent.getWorldPosition(this.centre);
    if (this.vortex) {
      this.turnAxis.copy(this.vortexAxis);
      this.vortexPivot.copy(this.vortexOffset);
      if (this.centre) {
        this.vortexPivot.applyMatrix4(this.effect.parent.matrixWorld);
        this.turnAxis.transformDirection(this.effect.parent.matrixWorld);
      }
    }
    if (this.velocityBasis && this.particles.length) {
      this.effect.parent.updateWorldMatrix(true, false);
      this.velocityBasis.setFromMatrix4(this.effect.parent.matrixWorld);
      if (!this.localSpace) this.velocityBasis.invert();
      this.inverseBasis.copy(this.velocityBasis).invert();
    }
    const checkPlane = this.plane && this.particles.length && this.preparePlane();
    this.keep((p) => {
      const dt = frameTime * (1 - p.birthFraction);
      p.birthFraction = 0;
      p.age += dt;
      if (p.age >= p.life) return this.die(p);
      const collide = checkPlane && p.bounces > 0 && p.age >= p.delay;
      const previous = collide ? this.plane.distanceToPoint(p.pos) : 0;
      if (p.source) {
        if (p.source.age >= p.source.life || !this.source.particles.length) return false;
        const delta = scratch.delta.copy(p.source.pos).add(this.sourceOffset).sub(p.sourcePosition);
        p.sourcePosition.add(delta);
        const parent = this.effect.parent;
        if (parent && this.localSpace !== this.source.localSpace) {
          parent.updateWorldMatrix(true, false);
          scratch.transform.setFromMatrix4(parent.matrixWorld);
          if (this.localSpace) scratch.transform.invert();
          delta.applyMatrix3(scratch.transform);
        }
        p.pos.add(delta);
      }
      if (p.acceleration && !p.resting) {
        const a = this.worldToLocal ? scratch.delta.copy(p.acceleration).applyMatrix3(this.worldToLocal) : p.acceleration;
        p.vel.addScaledVector(a, dt);
      }
      const life = Number.isFinite(p.life) ? p.age / p.life : 0;
      if (p.pathOffset && !p.resting) {
        scratch.delta.copy(p.pos);
        this.placeOnPath(p, life);
        if (!this.localSpace && this.effect.parent) this.effect.parent.localToWorld(p.pos);
        if (dt > 0) p.vel.subVectors(p.pos, scratch.delta).multiplyScalar(1 / dt);
      } else if (veloverlife.length) {
        // Unreal X, Y, Z are the viewer's X, Z, Y.
        const velocity = scratch.delta.copy(p.vel);
        for (const { table, module } of veloverlife) {
          const m = this.value(table, life, p.seeds, scratch.v);
          if (!Array.isArray(m)) { velocity.multiplyScalar(m); continue; }
          if (module.values.absolute) {
            velocity.set(m[0], m[2], m[1]);
            if (this.effect.parent) {
              if (module.values.binworldspace) velocity.multiplyScalar(.01);
              if (!!module.values.binworldspace === this.localSpace) velocity.applyMatrix3(this.inverseBasis);
            }
            continue;
          }
          const changeSpace = this.velocityBasis && !!module.values.binworldspace === this.localSpace && (m[0] !== m[1] || m[0] !== m[2]);
          if (changeSpace) velocity.applyMatrix3(this.velocityBasis);
          velocity.x *= m[0]; velocity.y *= m[2]; velocity.z *= m[1];
          if (changeSpace) velocity.applyMatrix3(this.inverseBasis);
        }
        p.pos.addScaledVector(velocity, dt);
      } else p.pos.addScaledVector(p.vel, dt);
      if (this.vortex && !p.resting && this.turnAxis.lengthSq() > 0) {
        // EF's exact integrator isn't serialized. Rotate both the radius and the radial velocity
        // so a converging spiral doesn't gain energy or drift outwards with a longer step.
        const angle = (p.turn + .5 * p.spinUp * dt) * dt * Math.PI / 180;
        p.turn += p.spinUp * dt;
        quat.setFromAxisAngle(this.turnAxis, -angle);
        p.pos.sub(this.vortexPivot).applyQuaternion(quat).add(this.vortexPivot);
        p.vel.applyQuaternion(quat);
      }
      if ('surface' in p && (p.groundPending || this.onGround.values.btickupdate || p.surface !== this.effect.surface?.())) {
        p.surface = this.effect.surface?.();
        if (this.placeOnGround(p, p.groundPending)) p.groundPending = false;
      }
      if (this.killLength && (this.centre ? p.pos.distanceToSquared(this.centre) : p.pos.lengthSq()) > p.limitSquared)
        return this.die(p);
      if (checkPlane && (collide || this.killHeight)) {
        const distance = this.plane.distanceToPoint(p.pos);
        if (this.killHeight && (this.killHeight.bfloor ? distance < this.limit : distance > this.limit)) return this.die(p);
        if (collide && previous >= -1e-5 && distance < 0 && distance < previous && !this.hitGround(p, distance)) return this.die(p);
      }
      let spin = 1;
      for (const { table } of rotationratelife) {
        const m = this.value(table, life, p.seeds, scratch.v);
        spin *= Array.isArray(m) ? m[0] : m;
      }
      p.rot += p.rotRate * spin * dt;
      if (this.isMesh) {
        let x = 1, y = 1, z = 1;
        for (const { table } of meshrotationratelife) {
          const m = this.value(table, life, p.seeds, scratch.v);
          if (Array.isArray(m)) { x *= m[0]; y *= m[2]; z *= m[1]; } else { x *= m; y *= m; z *= m; }
        }
        p.meshRot.x += p.meshRotRate.x * x * dt; p.meshRot.y += p.meshRotRate.y * y * dt; p.meshRot.z += p.meshRotRate.z * z * dt;
      }
      if (p.orbit) for (let axis = 0; axis < 3; axis++) p.orbit.rotation[axis] += p.orbit.rate[axis] * dt;
      return true;
    });
  }

  die(p) {
    if (this.eventLinks) this.queueEvent('epet_death', p);
    return false;
  }

  spawnAlongPath() {
    const spec = this.perUnit;
    const unit = spec.unitscalar ?? 50;
    const d = this.movement;
    const distance = d ? 100 * Math.hypot(spec.bignoremovementalongx ? 0 : d.x,
      spec.bignoremovementalongy ? 0 : d.z, spec.bignoremovementalongz ? 0 : d.y) : 0;
    if (unit > 0 && distance > 0 && this.tables.spawnperunit &&
        !(spec.maxframedistance > 0 && distance > spec.maxframedistance)) {
      const rate = this.value(this.tables.spawnperunit, this.emitTime, [0.5]);
      this.unitCarry = this.spawnOverStep(this.unitCarry, rate * distance / unit);
    }
    return spec.bprocessspawnrate !== false &&
      !(spec.bignorespawnratewhenmoving && distance > unit * (spec.movementtolerance ?? 0.1));
  }

  spawnOverStep(carry, amount) {
    if (!(amount > 0) || !Number.isFinite(amount)) return carry;
    const count = Math.floor(carry + amount + 1e-7);
    const limit = Math.min(count, MAX_PARTICLES - this.particles.length);
    for (let i = 1; i <= limit; i++) this.spawn(Math.min(1, (i - carry) / amount));
    return Math.max(0, carry + amount - count);
  }

  spawnBatch(count) {
    const limit = Math.min(count, MAX_PARTICLES - this.particles.length);
    for (let i = 0; i < limit; i++) this.spawn();
  }

  // Keeps the particles that pass, in place.
  keep(test) {
    const list = this.particles;
    let kept = 0;
    for (let i = 0; i < list.length; i++) if (test(list[i])) list[kept++] = list[i];
    list.length = kept;
  }

  get nativeAlive() {
    const end = this.nativePlan?.persistent ? Infinity : this.finishedAt;
    return !!this.nativePlan && !this.nativePlan.waitingForTrack && this.effect.time <= Math.min(end, (this.effect.stopStep ?? Infinity) / 60)
      + this.nativePlan.tail + 1 / 60;
  }

  get renderPath() {
    if (!this.model.enabled) return 'Disabled';
    if (this.nativePlan?.waitingForTrack) return 'Requires an animation track';
    if (this.nativePlan?.inactiveSources?.length) return 'Disabled source: ' + this.nativePlan.inactiveSources.join(', ');
    if (this.nativePlan?.missingSources?.length) return 'Missing source: ' + this.nativePlan.missingSources.join(', ');
    if (this.isLight) return 'Point light · native scene';
    if (this.materialName === 'defaultparticle') return 'Source only';
    if (this.isDistortion) return this.distortion ? 'Distortion · native scene' : 'Screen effect skipped';
    if (!this.visible) return 'Hidden';
    if (this.isMesh && !this.drawMesh) return 'Mesh unavailable';
    if (!this.shaderId) return 'Approximation';
    return this.effect.assets.textures[this.materialKey].shader.exactVariant ? 'Game shader' : 'Nearest shader';
  }

  orderForView(camera) {
    if (this.nativePlan || (!this.geometry.instanceCount && !this.distortionCount)) return;
    const transform = scratch.view.multiplyMatrices(camera.matrixWorldInverse, this.object.matrixWorld);
    const face = this.drawMesh && this.meshFacing && transform.determinant() !== 0;
    if (face) meshEye.setFromMatrixPosition(basis.copy(transform).invert());
    if (!this.viewSorted) return this.write(true, this.particles, face);
    const depth = this.sortMode === 'psortmode_viewprojdepth';
    const list = this.viewOrder ??= [];
    list.length = this.particles.length;
    for (let i = 0; i < list.length; i++) {
      const p = list[i] = this.particles[i];
      const pos = scratch.delta.copy(p.pos).applyMatrix4(transform);
      p.distance = depth ? -pos.z : pos.lengthSq();
    }
    list.sort((a, b) => b.distance - a.distance);
    this.write(true, list, face);
  }

  write(show = true, ordered = this.particles, face = false) {
    this.nativeVisible = show && (this.visible || (this.isLight || !!this.distortion) && this.model.enabled) && this.nativeAlive;
    if (this.nativePlan) {
      this.geometry.instanceCount = this.lightCount = this.distortionCount = 0;
      if (this.nativeVisible) this.updateUniforms();
      return;
    }
    let count = show && (this.visible || ((this.isLight || this.distortion) && this.model.enabled)) ? Math.min(this.particles.length, MAX_PARTICLES,
      this.drawLimit < 0 ? MAX_PARTICLES : this.drawLimit) : 0;
    const connect = count > 0 && count < MAX_PARTICLES && this.ribbonHead && this.effect.active && !this.done;
    const required = count + (connect ? 1 : 0);
    if (required > this.capacity) this.allocate(Math.min(MAX_PARTICLES, Math.max(required, this.capacity * 2)));
    const t = this.tables;
    const frames = this.subImages[0] * this.subImages[1];
    const linearFrames = frames > 1 && (this.interpolation === 'psuvim_linear' || this.interpolation === 'psuvim_linear_blend');
    const tint = this.materialTint ?? WHITE;
    const { positions, colors, dynamics } = this;
    for (let i = 0; i < count; i++) {
      const p = ordered[!this.isTrail && this.sortMode === 'psortmode_age_newestfirst' ? ordered.length - 1 - i : i];
      // Settings over life read the particle's relative age; ones that never die stay at their start.
      const life = Number.isFinite(p.life) ? p.age / p.life : 0;
      const color = t.coloroverlife ? this.value(t.coloroverlife, life, p.seeds, scratch.color) : p.color;
      let alpha = t.alphaoverlife ? this.value(t.alphaoverlife, life, p.seeds) : p.alpha;
      if (t.alphaoverlife && this.clampLifeAlpha) alpha = Math.min(1, Math.max(0, alpha));
      let r = color[0] * tint[0], g = color[1] * tint[1], b = color[2] * tint[2];
      for (const { table, module } of this.lists.colorscaleoverlife) {
        const time = module.values.bemittertime || module.values.buseemittertime ? this.emitTime : life;
        const scale = this.value(table, time, p.seeds, scratch.scale);
        r *= scale[0]; g *= scale[1]; b *= scale[2];
      }
      for (const { table, module } of this.lists.alphascaleoverlife) {
        const time = module.values.bemittertime || module.values.buseemittertime ? this.emitTime : life;
        alpha *= this.value(table, time, p.seeds);
      }
      const size = scratch.size;
      size[0] = p.size[0]; size[1] = p.size[1]; size[2] = p.size[2];
      if (t.sizescalebytime) {
        const scale = this.value(t.sizescalebytime, p.age, p.seeds, scratch.m);
        for (let axis = 0; axis < 3; axis++) size[axis] *= Array.isArray(scale) ? scale[axis] : scale;
      }
      for (const { table, module } of this.lists.lifemultiplier) {
        const m = this.value(table, life, p.seeds, scratch.m);
        const array = Array.isArray(m);
        if (module.values.multiplyx !== false) size[0] *= array ? m[0] : m;
        if (module.values.multiplyy !== false) size[1] *= array ? m[1] : m;
        if (module.values.multiplyz !== false) size[2] *= array ? m[2] : m;
      }
      if (this.dynamic.length) this.dynamicValues(p, life);
      const i3 = i * 3, i4 = i * 4;
      positions[i4] = p.pos.x; positions[i4 + 1] = p.pos.y; positions[i4 + 2] = p.pos.z;
      if (p.orbit) {
        const { offset, rotation } = p.orbit;
        // A rotation in turns about Unreal's X (roll), Y (pitch) and Z (yaw).
        const turned = toThree(offset).applyQuaternion(ueRotator([rotation[1], rotation[2], rotation[0]], 1));
        if (p.orbit.frame) turned.applyQuaternion(p.orbit.frame).multiplyScalar(p.orbit.scale);
        positions[i4] += turned.x; positions[i4 + 1] += turned.y; positions[i4 + 2] += turned.z;
      }
      colors[i4] = this.shaderId ? r : Math.max(0, r);
      colors[i4 + 1] = this.shaderId ? g : Math.max(0, g);
      colors[i4 + 2] = this.shaderId ? b : Math.max(0, b);
      colors[i4 + 3] = Math.max(0, alpha);
      dynamics[i4] = p.dyn[0]; dynamics[i4 + 1] = p.dyn[1]; dynamics[i4 + 2] = p.dyn[2]; dynamics[i4 + 3] = p.dyn[3];
      if (this.drawMesh) {
        positions[i4 + 3] = 0;
        // Unreal sizes are X, Y, Z with Z up.
        this.scales[i3] = size[0]; this.scales[i3 + 1] = size[2]; this.scales[i3 + 2] = size[1];
        quat.setFromEuler(euler.set(p.meshRot.x, p.meshRot.y, p.meshRot.z, 'YZX'));
        if (face) faceMesh(this.meshFacing, positions, i4, p);
        else if (this.velocityMesh && p.vel.lengthSq() > 1e-16) {
          const { x, y, z } = p.vel;
          quat.premultiply(heading.setFromEuler(euler.set(0, -Math.atan2(z, x), Math.atan2(y, Math.hypot(x, z)), 'YZX')));
        }
        this.quats[i4] = quat.x; this.quats[i4 + 1] = quat.y; this.quats[i4 + 2] = quat.z; this.quats[i4 + 3] = quat.w;
      } else {
        positions[i4 + 3] = p.rot;
        let frame = p.frame;
        // Fractional frames: the part past a frame blends towards the next where the emitter blends frames.
        if (linearFrames) frame = Math.min(life * frames, frames - 1);
        if (t.subimageindex) frame = this.value(t.subimageindex, life, p.seeds);
        if (this.movie && frames > 1) {
          const time = this.movie.buseemittertime ? this.emitTime : life;
          const rate = t.framerate ? this.value(t.framerate, time, p.seeds) : 30;
          frame = ((p.frame + p.age * rate) % frames + frames) % frames;
        }
        this.nextFrames[i] = Math.min(Math.floor(frame) + 1, frames - 1);
        if (this.movie) this.nextFrames[i] = (Math.floor(frame) + 1) % frames;
        else if (frames > 1 && this.interpolation.startsWith('psuvim_random')) {
          const phase = this.frameInterval > 0 ? life / this.frameInterval : this.effect.steps;
          const index = this.frameInterval > 0 ? Math.min(Math.floor(phase), this.randomChanges) : this.effect.steps;
          // Derive frames from the particle seed; drawing or seeking never advances the emitter RNG.
          const pick = n => n === 0 ? p.frame : Math.floor(((Math.imul(n, 0x9e3779b1) ^
            Math.floor(p.seeds[0] * 4294967296)) >>> 0) / 4294967296 * frames);
          frame = pick(index);
          this.nextFrames[i] = frame;
          if (this.frameInterval > 0 && index < this.randomChanges) {
            this.nextFrames[i] = pick(index + 1);
            frame += phase - index;
          }
        }
        this.sizes[i4] = size[0]; this.sizes[i4 + 1] = this.squareSprites ? size[0] : this.isDecal && !size[1] ? size[0] : size[1]; this.sizes[i4 + 2] = frame;
        this.sizes[i4 + 3] = p.cameraOffset;
        this.velocities[i3] = p.vel.x; this.velocities[i3 + 1] = p.vel.y; this.velocities[i3 + 2] = p.vel.z;
      }
    }
    if (this.isLight) {
      this.lightCount = count;
      this.geometry.instanceCount = 0;
      return;
    }
    if (connect) {
      const end = count * 4;
      this.effect.parent.getWorldPosition(this.ribbonHead).toArray(positions, end);
      positions[end + 3] = 0;
      for (const values of [this.sizes, colors, dynamics]) values.copyWithin(end, end - 4, end);
      count++;
    }
    const instances = this.ribbon ? writeRibbon(this, count) : count;
    this.distortionCount = this.distortion ? instances : 0;
    this.geometry.instanceCount = this.visible ? instances : 0;
    if (instances) {
      const center = this.geometry.boundingSphere.center.set(0, 0, 0);
      const points = this.ribbon ? instances + 1 : instances;
      for (let i = 0; i < points * 4; i += 4) {
        center.x += positions[i];
        center.y += positions[i + 1];
        center.z += positions[i + 2];
      }
      center.multiplyScalar(1 / points);
    }
    if (count) this.updateUniforms();
    if (count > 0 || this.lastCount > 0) {
      for (const attribute of this.instanced) {
        attribute.clearUpdateRanges();
        attribute.addUpdateRange(0, Math.max(1, count) * attribute.itemSize);
        attribute.needsUpdate = true;
      }
    }
    this.lastCount = count;
  }

  updateUniforms() {
    this.distortion?.animate?.(this.effect.time);
    if (this.animate) this.animate(this.effect.time);
    else if (this.timeRates) {
      const { base, rates, vectors } = this.timeRates;
      const now = this.effect.time;
      for (let i = 0; i < vectors.length; i++) {
        const at = i * 4;
        vectors[i].set(base[at] + rates[at] * now, (base[at + 1] ?? 0) + (rates[at + 1] ?? 0) * now,
          (base[at + 2] ?? 0) + (rates[at + 2] ?? 0) * now, (base[at + 3] ?? 0) + (rates[at + 3] ?? 0) * now);
      }
    }
  }

  // (Re)creates the instance buffers for `capacity` particles.
  allocate(capacity) {
    const geometry = this.geometry;
    if (this.capacity > 0) geometry.dispose();
    this.capacity = capacity;
    this.instanced = [];
    const instanced = (name, size) => {
      const array = new Float32Array(capacity * size);
      const attribute = new THREE.InstancedBufferAttribute(array, size).setUsage(THREE.DynamicDrawUsage);
      geometry.setAttribute(name, attribute);
      this.instanced.push(attribute);
      return array;
    };
    this.positions = instanced('iPos', 4);
    this.colors = instanced('iColor', 4);
    this.dynamics = instanced('iDyn', 4);
    if (this.drawMesh) {
      this.scales = instanced('iScale', 3);
      this.quats = instanced('iQuat', 4);
    } else {
      this.sizes = instanced('iSize', 4);
      this.nextFrames = instanced('iNextFrame', 1);
      this.velocities = instanced('iVel', 3);
      if (this.ribbon) this.ribbonFields = ribbonBuffers(instanced);
    }
  }

  buildRenderer(meshGeometry = null) {
    if (this.object) {
      this.object.removeFromParent();
      this.geometry.dispose();
      this.material.dispose();
    }
    const geometry = new THREE.InstancedBufferGeometry();
    // Both renderers sort translucent emitters by their live particles, not the unit quad at the origin.
    geometry.boundingSphere = new THREE.Sphere(new THREE.Vector3(), Infinity);
    // A mesh emitter's type data turns its mesh (pitch, yaw, roll in degrees) before particles place it.
    const turn = this.module('typedatamesh')?.values;
    this.meshSource = meshGeometry;
    if (meshGeometry && turn) meshGeometry = rotatedMesh(meshGeometry, turn);
    this.meshTurn = meshGeometry !== this.meshSource
      ? ueRotator([turn.pitch ?? 0, turn.yaw ?? 0, turn.roll ?? 0]).toArray() : null;
    this.meshGeometry = meshGeometry;
    const base = meshGeometry ?? (this.ribbon ? ribbonStrip : QUAD);
    geometry.index = base.index;
    geometry.setAttribute('position', base.attributes.position);
    if (base.attributes.uv) geometry.setAttribute('uv', base.attributes.uv);
    if (base.attributes.normal) geometry.setAttribute('normal', base.attributes.normal);
    if (base.attributes.uv1) geometry.setAttribute('arkUv1', base.attributes.uv1);
    if (base.attributes.uv2) geometry.setAttribute('arkUv2', base.attributes.uv2);
    if (base.attributes.uv3) geometry.setAttribute('arkUv3', base.attributes.uv3);
    if (base.attributes.tangent) geometry.setAttribute('arkTangent', base.attributes.tangent);
    if (base.attributes.color) geometry.setAttribute('arkColor', base.attributes.color);
    this.drawMesh = !!meshGeometry;
    this.geometry = geometry;
    this.capacity = 0;
    this.allocate(Math.max(FIRST_CAPACITY, Math.min(MAX_PARTICLES, this.particles.length)));
    geometry.instanceCount = 0;
    this.lastCount = 0;
    this.material = this.createMaterial();
    this.object = new THREE.Mesh(geometry, this.material);
    this.object.frustumCulled = false;
    if ((this.viewSorted || (this.drawMesh && this.meshFacing)) && !this.isTrail)
      this.object.userData.prepareParticles = camera => this.orderForView(camera);
    this.object.layers.set(EFFECTS_LAYER);
    (this.localSpace || !this.effect.parent ? this.effect.group : this.effect.worldGroup).add(this.object);
    this.applyAssets();
  }

  // The material's game shader for this kind of emitter, as the game picks its vertex factory: meshes draw with the
  // local factory, beams and trails with theirs, and sprites with the one for their flipbook and dynamic parameters.
  pickShader(distortion = false, screen = false) {
    const assets = this.effect.assets;
    const set = assets?.textures[this.materialKey ?? '']?.shader;
    const factories = distortion ? set?.distortionFactories : set?.factories;
    if (!factories || this.isLight || (!distortion && !screen && this.isDistortion)) return null;
    let names;
    if (this.drawMesh) names = ['fparticleinstancedmeshvertexfactory', 'flocalvertexfactory'];
    else if (this.isDecal) names = ['flocaldecalvertexfactory', 'flandscapedecalvertexfactory', 'fparticlevertexfactory'];
    else if (this.isMesh) return null;
    else {
      const dynamic = this.hasDynamic ? 'dynamicparameter' : '';
      const subUv = this.interpolation !== 'psuvim_none' ? 'subuv' : '';
      names = this.isTrail ? [`fparticlebeamtrail${dynamic}vertexfactory`, 'fparticlebeamtrailvertexfactory'] : [];
      if (this.offsetCenter) {
        // Some shaders declare a dynamic input even when the emitter only
        // uses defaults. A plain dynamic factory loses the off-centre pivot.
        names.push(`fparticle${subUv}offsetcenter${dynamic}vertexfactory`, `fparticle${subUv}offsetcentervertexfactory`,
          `fparticle${subUv}offsetcenterdynamicparametervertexfactory`, `fparticleoffsetcenter${dynamic}vertexfactory`,
          'fparticleoffsetcentervertexfactory', 'fparticleoffsetcenterdynamicparametervertexfactory');
      }
      names.push(`fparticle${subUv}${dynamic}vertexfactory`, `fparticle${subUv}offsetcenter${dynamic}vertexfactory`);
      // A material can require a dynamic input even when the emitter supplies only its
      // defaults. Keep both flipbook UVs and the frame blend before trying a plain sprite.
      if (subUv && !dynamic) {
        names.push('fparticlesubuvdynamicparametervertexfactory', 'fparticlesubuvoffsetcenterdynamicparametervertexfactory');
      }
      names.push(`fparticle${dynamic}vertexfactory`, `fparticleoffsetcenter${dynamic}vertexfactory`, 'fparticlevertexfactory',
        'fparticledynamicparametervertexfactory', 'fparticlesubuvvertexfactory', 'fparticlepointspritevertexfactory');
      names.push(...Object.keys(factories).filter((name) => name.startsWith('fparticle') && !name.includes('mesh')));
      // Decal and mesh materials used on sprites (ground marks laid flat) have only their own factories.
      names.push('flocaldecalvertexfactory', 'flandscapedecalvertexfactory', 'flocalvertexfactory');
    }
    for (const name of names) {
      const id = factories[name];
      if (id && set.shaders[id] && !assets.brokenShaders.has(id)) return { id, factory: name, shader: set.shaders[id], set };
    }
    return null;
  }

  createMaterial() {
    this.timeRates = null;
    this.animate = null;
    const picked = this.pickShader();
    this.shaderId = picked?.id ?? null;
    this.factory = picked?.factory;
    const shared = {
      pivotOffset: { value: this.pivotOffset },
      alignMode: { value: this.alignMode }, subImages: { value: new THREE.Vector2(this.subImages[0], this.subImages[1]) },
      lockU: { value: new THREE.Vector3(...this.lockU) }, lockV: { value: new THREE.Vector3(...this.lockV) }, lift: { value: this.lift },
      blendFrames: { value: /_blend$/.test(this.interpolation) ? 1 : 0 },
    };
    const vertexShader = this.drawMesh ? MESH_VERTEX : this.ribbon ? ribbonVertex(COMMON_VARYINGS) : SPRITE_VERTEX;
    if (picked) {
      const assets = this.effect.assets;
      const blend = BLEND[(picked.set.blendMode ?? '').toLowerCase()] ?? (assets.textures[this.materialKey]?.blend === 'additive' ? 'additive' : 'translucent');
      const uniforms = { ...shared, flipUv: { value: 0 } };
      for (const [name, values] of Object.entries(picked.shader.constantBuffers)) {
        const vectors = [];
        for (let i = 0; i < values.length; i += 4) vectors.push(new THREE.Vector4(values[i], values[i + 1] ?? 0, values[i + 2] ?? 0, values[i + 3] ?? 0));
        uniforms[name] = { value: vectors.length ? vectors : [new THREE.Vector4()] };
        // Time-driven values (panning, scrolling) move on at their own rate as the game's clock runs.
        if (name === 'ark_cb0' && picked.shader.animations?.length) this.animate = animateUniforms(picked.shader.animations, vectors);
        else if (name === 'ark_cb0' && picked.shader.timeRates?.length) this.timeRates = { base: values.slice(), rates: picked.shader.timeRates, vectors };
      }
      let sceneTexture = false;
      const decal = this.isDecal && picked.factory === 'flocaldecalvertexfactory';
      if (decal && picked.shader.firstParameter >= 3 && uniforms.ark_cb0?.value[2]) {
        const planes = this.module('typedatadecal').values;
        const limits = uniforms.ark_cb0.value[2];
        limits.x = planes.nearplane ?? -200;
        limits.y = planes.farplane ?? 300;
      }
      for (const [name, url] of Object.entries(picked.shader.samplers)) {
        if (url === 'scene:depth' || url === 'scene:colour') {
          uniforms[name] = url === 'scene:depth' ? SCENE_DEPTH : SCENE_COLOUR;
          sceneTexture = true;
        } else uniforms[name] = { value: assets.gameTexture(url, picked.shader.sampling?.[name]) };
      }
      const defines = {};
      const sceneColour = Object.values(picked.shader.samplers).includes('scene:colour');
      if (sceneColour && !this.drawMesh && !this.ribbon && !decal) defines.ARK_COPY_SPRITE = 1;
      if (sceneTexture && uniforms.ark_cb1?.value.length === 4) {
        if (!this.drawMesh && !this.ribbon && !decal && this.planar) defines.ARK_WORLD_POSITION = 1;
        else uniforms.ark_cb1.value.forEach((row, i) => row.set(0, 0, 0, 0).setComponent(i, 1));
      }
      const attributes = this.geometry.attributes;
      if (this.drawMesh && picked.factory === 'flocalvertexfactory') defines.ARK_LOCAL_MESH = 1;
      if (attributes.arkUv1) defines.ARK_UV1 = 1;
      if (attributes.arkTangent) defines.ARK_TANGENT = 1;
      if (attributes.arkColor) defines.ARK_VERTEX_COLOR = 1;
      const material = new THREE.ShaderMaterial({
        defines, uniforms, vertexShader, fragmentShader: gameFragment(picked.shader, assets.prelude, blend, this.drawMesh || decal),
        transparent: true, depthWrite: false, side: this.drawMesh && picked.set.twoSided === false ? THREE.FrontSide : THREE.DoubleSide,
      });
      premultiplied(material);
      material.name = this.materialName ?? '';
      material.userData.sceneTexture = sceneTexture;
      material.userData.sceneColour = sceneColour;
      return material;
    }
    return premultiplied(new THREE.ShaderMaterial({
      uniforms: {
        ...shared, flipUv: { value: 1 },
        map: { value: null }, hasMap: { value: 0 }, coverage: { value: 0 },
        roundEdge: { value: this.drawMesh || this.ribbon ? 0 : 1 },
        texturePower: { value: 1 }, strength: { value: 1 }, fresnelPower: { value: 1 }, fresnelStrength: { value: 0 },
      },
      vertexShader,
      fragmentShader: FRAGMENT,
      transparent: true, depthWrite: false, side: THREE.DoubleSide,
    }));
  }

  applyAssets() {
    const assets = this.effect.assets;
    if (!assets) return;
    this.materialKey = assets.key(assets.textures, this.materialName, this.model.materialPackage);
    const meshKey = assets.key(assets.meshes, this.meshName, this.model.meshPackage);
    // Requested once: a mesh already loaded calls back at once, and its renderer applies the assets again.
    if (this.isMesh && !this.meshRequested && assets.meshes[meshKey ?? '']) {
      this.meshRequested = true;
      this.meshPending = true;
      const override = this.module('typedatamesh')?.values.boverridematerial && !this.module('meshmaterial');
      assets.mesh(meshKey, (geometry, sections) => {
        this.meshPending = false;
        if (!geometry || this.drawMesh || this.disposed) return;
        this.buildRenderer(geometry);
        if (!sections || !this.model.meshMaterials?.length || override) return;
        this.parts = [];
        for (let i = 1; i < Math.min(sections.length, 64); i++) {
          const slot = this.model.meshMaterials[i] ?? this.model.meshFallback;
          if (!slot?.name) continue;
          const model = { ...this.model, material: slot.name, materialPackage: slot.package };
          this.parts.push(new Emitter(model, this.effect, sections[i]));
        }
        this.effect.drawList = null;
      }, override);
    }
    const found = assets.textures[this.materialKey ?? ''];
    if (!found) return;
    const master = found.shader?.materialMap ?? '';
    const post = this.screenEffect || POST_MATERIAL.test(this.materialName) || POST_MATERIAL.test(master);
    if (post || /distort/i.test(master)) this.isDistortion = true;
    // Some heat shimmers have no distortion tag. Their additive pass writes
    // an unmasked quad while only the offset program reads the noise texture.
    // Test the actual programs for this vertex factory. Both can have texture
    // bindings in the metadata even when the base program never samples them.
    const unmasked = !this.isDistortion && found.shader?.blendMode?.toLowerCase() === 'blend_additive' &&
      found.shader.distortionFactories && this.pickShader();
    const offset = (this.isDistortion || unmasked) && this.pickShader(true);
    if (unmasked && offset?.factory === unmasked.factory && offset.shader.zeroOffset === false &&
        unmasked.shader.function && !/\bark_gt\d+\b/.test(unmasked.shader.function) &&
        /\bark_gt\d+\b/.test(offset.shader.function)) this.isDistortion = true;
    if (post && !offset && Object.values(this.pickShader(false, true)?.shader.samplers ?? {}).includes('scene:colour')) {
      this.isDistortion = false;
      this.visible = this.model.enabled;
    }
    if (this.isDistortion && !post && this.materialName !== 'defaultparticle' &&
        (offset?.shader.zeroOffset || (!offset && found.shader?.blendMode?.toLowerCase() === 'blend_additive')) &&
        Object.keys(found.shader.factories).length) {
      this.isDistortion = false;
      this.visible = this.model.enabled && !this.isLight;
    }
    if (this.isDistortion) this.visible = false;
    // A shader that arrived (or broke) since the material was made replaces it.
    const picked = this.pickShader();
    if ((picked?.id ?? null) !== this.shaderId) {
      this.material.dispose();
      this.material = this.createMaterial();
      this.object.material = this.material;
    }
    this.materialTint = this.shaderId ? null : found.tint ?? null;
    const scalars = found.scalars ?? {};
    if (!this.isMesh && !this.shaderId && scalars.distortion > 0 && found.blend !== 'additive') {
      this.isDistortion = true; this.visible = false;
    }
    if (this.isDistortion && offset) {
      const constants = offset.shader.constantBuffers.ark_cb0 ?? [];
      const vectors = [];
      for (let i = 0; i < constants.length; i += 4) vectors.push(new THREE.Vector4().fromArray(constants, i));
      const rates = offset.shader.timeRates;
      const animate = offset.shader.animations?.length ? animateUniforms(offset.shader.animations, vectors)
        : rates?.length ? time => {
          for (let i = 0; i < constants.length; i++)
            vectors[i >> 2].setComponent(i % 4, constants[i] + (rates[i] ?? 0) * time);
        } : null;
      this.distortion = { factory: offset.factory, vectors, animate };
      this.materialTint = null;
    } else this.distortion = null;
    if (this.shaderId) return;
    const uniforms = this.material.uniforms;
    uniforms.texturePower.value = scalars.power > 0 ? Math.min(scalars.power, 8) : 1;
    uniforms.strength.value = scalars.strength > 0 ? Math.min(scalars.strength, 4) : 1;
    uniforms.fresnelStrength.value = this.isMesh && scalars.fresnelStrength > 0 ? scalars.fresnelStrength : 0;
    uniforms.fresnelPower.value = scalars.fresnelPower > 0 ? scalars.fresnelPower : 1;
    uniforms.coverage.value = found.blend === 'additive' ? 0 : 1;
    // Mesh particles draw a texture only once their mesh (and so its UVs) is loaded.
    if (this.isMesh && !this.drawMesh) return;
    assets.texture(this.materialKey, (texture) => {
      if (this.shaderId || !this.material.uniforms.map) return;
      this.material.uniforms.map.value = texture;
      this.material.uniforms.hasMap.value = 1;
      // Edges matter only for textureless sprites; textures carry their own shape.
      this.material.uniforms.roundEdge.value = this.isMesh ? 0 : 1;
    });
  }

  dispose() {
    this.disposed = true;
    this.parts?.forEach(part => part.dispose());
    this.object.removeFromParent();
    this.geometry.dispose();
    this.material.dispose();
  }
}

// ---- One particle system instance ----
export class ParticleEffect {
  // parent: the Object3D the effect follows (null for a fixed effect at the scene origin); root: where world-space
  // particles are drawn.
  // ground: the world height particles placed on the ground sit at.
  constructor({ model, root, parent = null, assets = null, recipe = defaultRecipe(), parameters = null, ground = 0, surface = null, seed = 1 }) {
    this.model = model;
    this.seed = seed;
    this.ground = ground;
    this.surface = surface;
    this.parent = parent;
    this.assets = assets;
    this.recipe = recipe;
    this.parameters = parameters ? effectParameters(parameters) : NO_PARAMETERS;
    this.group = new THREE.Group();
    (parent ?? root).add(this.group);
    this.worldGroup = parent ? new THREE.Group() : this.group;
    if (parent) root.add(this.worldGroup);
    this.time = 0;
    this.steps = 0;
    this.active = true;
    this.emitters = model.emitters.map((emitter) => new Emitter(emitter, this));
    this.updateOrder = [];
    const sources = new Map(this.emitters.map((e) => [e.model.name.toLowerCase(), e]));
    const visiting = new Set(), visited = new Set();
    const visit = (emitter) => {
      if (visited.has(emitter)) return;
      visiting.add(emitter);
      const link = emitter.module('locationemitter');
      const name = link?.values.emittername?.toLowerCase();
      let source = sources.get(name);
      if (source === emitter) {
        const others = this.emitters.filter(e => e !== emitter && e.model.name.toLowerCase() === name);
        if (others.length === 1) source = others[0];
      }
      if (source?.model.enabled && !visiting.has(source)) {
        visit(source);
        emitter.source = source;
        emitter.sourceSpec = link.values;
        emitter.direct = link.class.includes('locationemitterdirect');
        emitter.sourceOffset = toThree(link.values.offsetpos ?? [0, 0, 0]);
      }
      visiting.delete(emitter);
      visited.add(emitter);
      this.updateOrder.push(emitter);
    };
    this.emitters.forEach(visit);
    this.spawnEvents = [];
    const receivers = new Map();
    for (const emitter of this.emitters) {
      if (!emitter.model.enabled) continue;
      for (const { class: type, values: spec } of emitter.model.modules) {
        if (!type.endsWith('eventreceiverspawn') || !spec.eventname) continue;
        const key = spec.eventname.toLowerCase();
        if (!receivers.has(key)) receivers.set(key, []);
        receivers.get(key).push({ emitter, spec });
      }
    }
    for (const emitter of this.emitters) {
      for (const event of emitter.module('eventgenerator')?.values.events ?? []) {
        if (!['epet_spawn', 'epet_death', 'epet_collision'].includes(event.type)) continue;
        const targets = receivers.get(event.customname?.toLowerCase())?.filter(({ spec }) =>
          !spec.eventgeneratortype || spec.eventgeneratortype === 'epet_any' || spec.eventgeneratortype === event.type);
        if (!targets?.length) continue;
        (emitter.eventLinks ??= []).push({ type: event.type, targets, sequence: 0, frequency: Math.max(1, event.frequency ?? 1),
          inherit: targets.some(({ spec }) => spec.binheritvelocity), first: event.firsttimeonly ?? event.bfirsttimeonly,
          last: event.lasttimeonly ?? event.blasttimeonly });
      }
    }
    this.onAssets = () => this.drawEmitters.forEach((emitter) => emitter.applyAssets());
    assets?.listeners.add(this.onAssets);
  }

  get finishedAt() {
    const ends = this.emitters.map((emitter) => emitter.finishedAt);
    const finite = ends.filter(Number.isFinite);
    return finite.length === ends.length && finite.length ? Math.max(...finite) : 3;
  }

  get drawEmitters() {
    return this.drawList ??= this.emitters.flatMap(e => e.parts?.length ? [e, ...e.parts] : e);
  }

  useSimulation(programs, moving, generation = 0) {
    this.nativeOnly = false;
    this.history = null;
    for (const e of this.drawEmitters) {
      e.nativePlan = null;
      e.nativeVisible = false;
    }
    if (!programs || (moving && !this.parent)) return;
    if (programs.variants) {
      const names = Object.keys(this.parameters);
      const variant = programs.variants.find(({ values }) => names.length === Object.keys(values).length && names.every(name => {
        const supplied = this.parameters[name], expected = values[name];
        return Array.isArray(supplied) ? expected?.length === 3 && supplied.every((v, i) => v === expected[i])
          : expected?.length === 1 && supplied === expected[0];
      }));
      if (variant) programs = variant.programs;
    }
    this.generation = generation;
    for (const e of this.emitters) {
      const plan = programs[e.model.index];
      if (plan?.waitingForTrack) { e.nativePlan = plan; continue; }
      const sourceOnly = !e.visible && !e.isLight && !e.distortion &&
        (!e.materialName || /^(defaultparticle|null|none)$/i.test(e.materialName));
      const offset = e.distortion?.factory;
      const supportedOffset = offset && e.model.enabled && !e.isDecal && (e.isMesh
        ? offset === 'flocalvertexfactory' || offset === 'fparticleinstancedmeshvertexfactory'
        : offset.startsWith('fparticle') && offset.startsWith('fparticlebeamtrail') === e.isTrail);
      if (plan && !plan.parameters?.some(name => Object.hasOwn(this.parameters, name)) &&
          (sourceOnly || (e.isLight ? plan.light && e.light?.benabled !== false :
            e.distortion ? supportedOffset : e.visible && e.factory && e.shaderId)) &&
          !e.parts?.some(p => !p.visible || !p.factory || !p.shaderId || p.distortion) &&
          e.isMesh === e.drawMesh && (!e.isTrail || (plan.ribbon && (offset ?? e.factory)?.startsWith('fparticlebeamtrail'))) &&
          (!e.source || plan.source === e.source.model.index))
        e.nativePlan = plan;
    }
    // A browser receiver needs its whole upstream chain running on the browser clock.
    const upstream = new Map();
    const link = (source, target) => {
      if (!upstream.has(target)) upstream.set(target, []);
      upstream.get(target).push(source);
    };
    for (const e of this.emitters) {
      if (e.source) link(e.source, e);
      for (const event of e.eventLinks ?? []) for (const target of event.targets) link(e, target.emitter);
    }
    const queue = this.emitters.filter(e => !e.nativePlan);
    while (queue.length) for (const source of upstream.get(queue.pop()) ?? []) {
      if (!source.nativePlan) continue;
      source.nativePlan = null;
      queue.push(source);
    }
    this.nativeOnly = this.updateOrder.every(e => !!e.nativePlan || !e.model.enabled);
    if (moving && this.emitters.some(e => e.nativePlan && !e.nativePlan.movable)) {
      this.history = new Float32Array(16 * 64);
      this.recordPose(0);
    }
  }

  recordPose(index) {
    const slot = index % 7201;
    if (slot * 16 >= this.history.length) {
      const larger = new Float32Array(Math.min(this.history.length * 2, 7201 * 16));
      larger.set(this.history);
      this.history = larger;
    }
    this.parent.updateWorldMatrix(true, false);
    this.history.set(this.parent.matrixWorld.elements, slot * 16);
  }

  get alive() {
    return this.emitters.some(e => e.particles.length > 0 || e.nativeAlive);
  }

  get particleCount() { return this.emitters.reduce((n, e) => n + (e.visible ? e.particles.length : 0), 0); }

  applyRecipe(recipe) {
    this.recipe = recipe;
    this.drawEmitters.forEach((emitter) => emitter.applyRecipe(recipe));
  }

  // Stops spawning; particles that would never die are cleared, the rest live out their lives.
  deactivate() {
    this.active = false;
    this.stopStep ??= this.steps;
    for (const emitter of this.emitters) {
      if (emitter.killOnDeactivate) emitter.particles.length = 0;
      else emitter.keep((p) => Number.isFinite(p.life));
    }
  }

  reset() {
    this.time = 0;
    this.spawnEvents.length = 0;
    this.steps = 0;
    this.stopStep = undefined;
    this.active = true;
    this.emitters.forEach((emitter) => emitter.reset());
  }

  update(dt) {
    if (!Number.isFinite(dt) || dt < 0) return;
    this.time += dt;
    const target = Math.floor(this.time * 60 + 1e-7);
    if (this.nativeOnly && !this.history) this.steps = target;
    while (this.steps < target) {
      const time = this.steps++ / 60;
      if (this.history && this.emitters.some(e => !e.nativePlan?.movable && e.nativeAlive)) this.recordPose(this.steps);
      if (!this.nativeOnly) for (const emitter of this.updateOrder)
        if (!emitter.nativePlan && emitter.model.enabled) emitter.update(1 / 60, time, this.active);
      for (const event of this.spawnEvents) {
        for (const target of event.link.targets) target.emitter.receiveSpawn(target, event);
      }
      this.spawnEvents.length = 0;
    }
  }

  write(solo = null) {
    for (const emitter of this.emitters) {
      const show = !solo || (solo.system === (this.systemKey ?? this.model.system) && solo.index === emitter.model.index);
      emitter.write(show);
      if (emitter.parts) for (const part of emitter.parts) {
        part.particles = emitter.particles;
        part.nativePlan = emitter.nativePlan;
        part.emitTime = emitter.emitTime;
        part.write(show);
      }
    }
  }

  dispose() {
    this.assets?.listeners.delete(this.onAssets);
    this.emitters.forEach((emitter) => emitter.dispose());
    this.group.removeFromParent();
    this.worldGroup.removeFromParent();
  }
}
