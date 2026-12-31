import * as THREE from 'three';
import { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { VertexNormalsHelper } from 'three/addons/helpers/VertexNormalsHelper.js';
import { VertexTangentsHelper } from 'three/addons/helpers/VertexTangentsHelper.js';
import { secondaryMotion } from './secondary-motion.js';
import { bodyMotion } from './body-motion.js';
import { createSkillPreview } from './skill-preview.js';
import { wrapping } from './particle-sim.js';
import { animateUniforms, applyPreviewLighting } from './uniform-animation.js';
import { createEffectsPass } from './effects-pass.js';

const $ = (id) => document.getElementById(id);
// Shown in a frame of another Arkive page (Boss Attacks' 3D view), the viewer talks to Arkive through that page and
// shows only its 3D view: the page around it has the controls.
import { createEffectPreview } from './native-playback.js';
import { adjacentFrame, frameDirection } from './playback-tools.js';
import { createViewport, studio, environmentProbe, prepareCubePixels } from './viewport.js';

const embeddedHost = window.parent !== window ? window.parent.arkiveEmbeddedHost ?? null : null;
if (embeddedHost) document.documentElement.classList.add('embedded');
const host = embeddedHost ?? window.chrome?.webview;
const post = (message) => host?.postMessage(message);

const state = {
  scene: null,
  base: '',
  model: null,
  lods: new Map(),
  lod: 0,
  uvSet: 0,
  shading: 'recipe',
  light: 'studio',
  toggles: { wireframe: false, normals: false, tangents: false, skeleton: false, boneNames: false, sockets: false, uvs: false, grid: true, backfaces: false },
  isolatedSection: null,
  selectedMaterial: null,
  helpers: [],
  textures: new Map(),
  materialCache: new Map(),
  bounds: new THREE.Box3(),
};

// The viewer remembers its choices between sessions: lighting, sky and sun, colour mode, view toggles and the
// animation. Arkive's off-screen colour bakes load with remember: false, so their output never depends on them.
const preferencesKey = 'arkive.viewer.v1';
const preferences = {
  remember: true,
  restored: false,
  saved: (() => {
    try { return JSON.parse(localStorage.getItem(preferencesKey) ?? '{}') ?? {}; } catch { return {}; }
  })(),
};

function savePreferences(changes) {
  if (!preferences.remember) return;
  Object.assign(preferences.saved, changes);
  try { localStorage.setItem(preferencesKey, JSON.stringify(preferences.saved)); } catch { /* storage is optional */ }
}

// Renderer, camera and lights.
const canvas = $('view3d');
const overlay = $('overlay2d');
const overlayContext = overlay.getContext('2d');
const renderer = createViewport({ canvas, antialias: true, alpha: true, preserveDrawingBuffer: true });
const world = new THREE.Scene();
// Skill effects are drawn in their own high-dynamic-range pass over the scene.
const effectsPass = createEffectsPass(renderer, { ground: () => (state.model ? grid.position.y : null) });
// A photo-studio environment for reflections: dark floor, grey walls, a few softboxes. Metals reflect it,
// so it needs contrast; an evenly bright room makes every metal read as white.
function studioEnvironment() {
  const scene = new THREE.Scene();
  const dome = new THREE.SphereGeometry(10, 48, 24);
  const colours = [];
  const position = dome.attributes.position;
  for (let i = 0; i < position.count; i++) {
    const y = position.getY(i) / 10;
    const shade = .055 + y * (y < 0 ? .04 : .125);
    colours.push(shade * .90, shade * .96, shade * 1.1);
  }
  dome.setAttribute('color', new THREE.Float32BufferAttribute(colours, 3));
  scene.add(new THREE.Mesh(dome, new THREE.MeshBasicMaterial({ vertexColors: true, side: THREE.BackSide })));
  const softbox = (width, height, intensity, x, y, z) => {
    const panel = new THREE.Mesh(new THREE.PlaneGeometry(width, height),
      new THREE.MeshBasicMaterial({ color: new THREE.Color(intensity, intensity, intensity), side: THREE.DoubleSide }));
    panel.position.set(x, y, z);
    panel.lookAt(0, 0, 0);
    scene.add(panel);
  };
  softbox(4, 3, 4, 5, 5, 5);
  softbox(3, 4, 1.6, -6, 2, 3);
  softbox(6, 1.2, 2.5, 0, 6, -5);
  const generator = new THREE.PMREMGenerator(renderer);
  const target = generator.fromScene(scene, 0.03);
  generator.dispose();
  dome.dispose();
  return target;
}
let environment = null;
renderer.onFallback = backend => {
  environment = studioEnvironment().texture;
  pmrem = new THREE.PMREMGenerator(backend);
  if (state.light === 'game') rebuildEnvironment().catch(console.warn);
  applyLighting();
};
const camera = new THREE.PerspectiveCamera(35, 1, 0.01, 1000);
const controls = new OrbitControls(camera, canvas);
controls.enableDamping = true;
controls.screenSpacePanning = true;
const lights = {
  hemi: new THREE.HemisphereLight(0xffffff, 0x404048, 1.2),
  key: new THREE.DirectionalLight(0xffffff, 2.2),
  fill: new THREE.DirectionalLight(0xdfe8ff, 0.8),
  rim: new THREE.DirectionalLight(0xffffff, 1.0),
  head: new THREE.DirectionalLight(0xffffff, 2.6),
  ambient: new THREE.AmbientLight(0xffffff, Math.PI),
};
lights.key.position.set(2, 3, 4);
lights.fill.position.set(-4, 1, 2);
lights.rim.position.set(0, 3, -4);
camera.add(lights.head);
world.add(camera, lights.hemi, lights.key, lights.fill, lights.rim, lights.ambient);
const grid = new THREE.GridHelper(4, 40, 0x888888, 0x555555);
grid.material.transparent = true;
grid.material.opacity = 0.35;
world.add(grid);

function applyLighting() {
  state.lightingRevision = (state.lightingRevision ?? 0) + 1;
  markLightingPreset();
  if (state.light === 'game') { applyGameLighting(); return; }
  restoreStudioKey();
  // The WebGL fallback uses studio illumination if native lighting is unavailable.
  const studio = state.light === 'studio' || state.light === 'creator';
  lights.hemi.visible = lights.key.visible = lights.fill.visible = lights.rim.visible = studio;
  lights.head.visible = state.light === 'headlight';
  lights.ambient.visible = state.light === 'flat';
  world.environment = state.light === 'flat' ? null : environment;
  if (state.light === 'headlight') lights.hemi.visible = true;
}

function resize() {
  const { clientWidth: w, clientHeight: h } = canvas;
  if (canvas.width !== Math.floor(w * devicePixelRatio) || canvas.height !== Math.floor(h * devicePixelRatio)) {
    renderer.setSize(w, h, false);
    overlay.width = Math.floor(w * devicePixelRatio);
    overlay.height = Math.floor(h * devicePixelRatio);
    camera.aspect = w / Math.max(1, h);
    camera.updateProjectionMatrix();
  }
}

// Textures are sampled as stored; recipes decode sRGB themselves.
function texture(url, sampling) {
  if (!url) return null;
  const x = wrapping(sampling?.addressX), y = wrapping(sampling?.addressY);
  const key = x === THREE.RepeatWrapping && y === THREE.RepeatWrapping ? url : `${x}:${y}:${url}`;
  if (!state.textures.has(key)) {
    const t = new THREE.TextureLoader().load(state.base + url, () => requestRender());
    t.colorSpace = THREE.NoColorSpace;
    t.flipY = false;
    t.wrapS = x;
    t.wrapT = y;
    t.anisotropy = renderer.usingWebGL ? renderer.capabilities.getMaxAnisotropy() : 8;
    state.textures.set(key, t);
  }
  return state.textures.get(key);
}

function slotColor(slot) {
  const hue = (slot * 0.61803398875) % 1;
  return new THREE.Color().setHSL(hue, 0.6, 0.55);
}

// Inputs of the game's pixel shader, by semantic. World-space vectors are approximated in view space.
function gameInput(input) {
  const register = `ark_in${input.register}`;
  switch (`${input.semantic}${input.index}`) {
    case 'SV_IsFrontFace0': return `${register} = gl_FrontFacing ? uvec4(0xFFFFFFFFu) : uvec4(0u);`;
    case 'TEXCOORD0': return `${register} = floatBitsToUint(vec4(vUv, ark_vUv1));`;
    case 'TEXCOORD10': return `${register} = floatBitsToUint(vec4(1.0, 0.0, 0.0, 0.0));`;
    case 'TEXCOORD11': return `${register} = floatBitsToUint(vec4(normalize(vNormal), 1.0));`;
    case 'COLOR0': return `${register} = floatBitsToUint(vec4(1.0));`;
    case 'COLOR1': return `${register} = floatBitsToUint(vec4(0.0));`;
    // Height fog: colour in xyz, the share of the surface that survives in w. The viewer has no fog.
    case 'TEXCOORD4': return `${register} = floatBitsToUint(vec4(0.0, 0.0, 0.0, 1.0));`;
    default: return `${register} = floatBitsToUint(vec4(0.0, 0.0, 1.0, 1.0));`;
  }
}

const isTranslucent = (info) => /Translucent|Additive|Modulate|AlphaComposite/i.test(info?.blendMode ?? '');

/// Standard material whose base colour comes from a colour recipe, or from the game's own
/// translated pixel shader when `game` is given (its roughness and metalness too, when it writes them).
/// Translucent materials are drawn like the game's auto-sorting: an `opaque` part (nearly opaque pixels,
/// writing depth) and a `blend` part (the rest, blended over it), so hair and layered cloth sort correctly.
// Texture-space bakes render once per UV tile; the shift is shared by every bake material.
const bakeTile = { value: new THREE.Vector2() };
const bakePosition = 'gl_Position = vec4((uv.x + ark_bakeTile.x) * 2.0 - 1.0, 1.0 - (uv.y + ark_bakeTile.y) * 2.0, 0.0, 1.0);';

// bake: false for display, true for a colour (albedo) bake, 'lit' for a bake of the lit colour as the viewer shows it,
// 'surface' for a bake of roughness (red) and metalness (green) as the material computes them.
function recipeMaterial(info, plan, game, bake = false, part = null) {
  const albedoBake = bake === true;
  const material = new THREE.MeshStandardMaterial({ color: 0xffffff, roughness: 0.7, metalness: 0 });
  material.name = info.name;
  material.side = info.twoSided || state.toggles.backfaces ? THREE.DoubleSide : THREE.FrontSide;
  if (isTranslucent(info) && part !== 'opaque') {
    material.transparent = true;
    material.depthWrite = false;
  } else if (info.masked && !game) {
    material.alphaTest = Math.max(0.01, info.opacityMaskClipValue || 0.333);
  }
  if (plan.normalTextureParameter && info.textureUrls[plan.normalTextureParameter]) {
    material.normalMap = texture(info.textureUrls[plan.normalTextureParameter]);
    material.normalScale.set(1, plan.flipNormalGreen ? -1 : 1);
  }
  const uniforms = {};
  for (const [uniform, parameter] of Object.entries(plan.samplers)) uniforms[uniform] = { value: texture(info.textureUrls[parameter]) };
  for (const u of plan.uniforms) uniforms[u.uniform] = { value: u.kind === 'vec4' ? new THREE.Vector4(...u.value) : u.value[0] };
  let declarations = Object.keys(plan.samplers).map((name) => `uniform sampler2D ${name};`)
    .concat(plan.uniforms.map((u) => `uniform ${u.kind} ${u.uniform};`)).join('\n');
  let baseColour = `diffuseColor.rgb *= ${plan.baseColorGlsl};`;
  let opacity = plan.opacityGlsl ? `diffuseColor.a *= ${plan.opacityGlsl};` : null;
  // Auto-sorting shaders draw in two engine passes chosen by a constant they compare with zero; the
  // second pass writes the full opacity to o0.w and discards what the first drew. The viewer runs the
  // second pass with that discard removed and sorts opaque and blended pixels itself.
  const passFlag = game && isTranslucent(info) && /AutoSorting/i.test(game.materialMap)
    ? /equal\(uintBitsToFloat\(floatBitsToUint\(ark_cb0\[(\d+)\]\)\.([xyzw])\2\2\2\), uintBitsToFloat\(uvec4\(0u\)\)\)/.exec(game.function)
    : null;
  if (game) {
    for (const [name, original] of Object.entries(game.constantBuffers)) {
      const values = [...original];
      if (!bake && !state.debugOutput && name === 'ark_cb0' && game.writesSurface && !game.unlit) {
        applyPreviewLighting(values, game);
      }
      if (passFlag && name === 'ark_cb0') values[Number(passFlag[1]) * 4 + 'xyzw'.indexOf(passFlag[2])] = 1;
      const vectors = [];
      for (let i = 0; i < values.length; i += 4) vectors.push(new THREE.Vector4(values[i], values[i + 1], values[i + 2], values[i + 3]));
      uniforms[name] = { value: vectors };
      if (!bake && name === 'ark_cb0') {
        const values = new Float32Array(vectors.length * 4);
        material.userData.nativeConstants = (_, baking) => {
          material.onBeforeRender();
          vectors.forEach((v, i) => v.toArray(values, i * 4));
          if (baking || (!state.legacyMaterials && (game.directional || game.realPbr))) {
            if (game.rimIntensitySlot != null) values[game.rimIntensitySlot] = original[game.rimIntensitySlot];
            if (game.emissiveIntensitySlot != null) values[game.emissiveIntensitySlot] = original[game.emissiveIntensitySlot];
          }
          return values;
        };
      }
      if (!albedoBake && name === 'ark_cb0' && game.animations?.length) {
        const update = animateUniforms(game.animations, vectors);
        material.onBeforeRender = () => {
          const player = window.arkiveSkills?.player;
          update(player?.data ? player.time : animation.time);
        };
      }
      declarations += `\nuniform vec4 ${name}[${vectors.length}];`;
    }
    for (const [name, url] of Object.entries(game.samplers)) {
      uniforms[name] = { value: texture(url, game.sampling?.[name]) };
      declarations += `\nuniform sampler2D ${name};`;
    }
    declarations += `\n${game.declarations}\n${state.scene.glslPrelude}\n${passFlag ? game.function.replaceAll('discard;', '{}') : game.function}`;
    // Translucent shaders write their opacity to o0.w (negative on back faces of auto-sorted parts).
    const translucent = isTranslucent(info);
    baseColour = `{\n${game.inputs.map(gameInput).join('\n')}\nark_game_shader();\n` +
      `vec4 ark_albedo = uintBitsToFloat(ark_o${game.albedoOutput});\n` +
      // An effect material is all emitted light: nothing of it is lit (a bake keeps its colour).
      `diffuseColor.rgb = ${game.unlit && !albedoBake ? 'vec3(0.0)' : 'clamp(ark_albedo.rgb, 0.0, 16.0)'};\n` +
      (translucent ? 'diffuseColor.a = clamp(abs(uintBitsToFloat(ark_o0).w), 0.0, 1.0);\n' : '') + '}';
    opacity = null;
  }
  // With a separate albedo target, the game's o0 is the base pass's own scene colour: emissive, glow and rim
  // light. Arkive's engine constants (sky and ambient light) are zero, so it adds only what the material emits.
  // Diagnostics: window.arkiveViewer.showOutput('o5.y') shows one game shader output channel as grey.
  if (game && state.debugOutput) {
    const [register, channel] = state.debugOutput.split('.');
    baseColour = baseColour.replace(/\}$/, `diffuseColor.rgb = vec3(0.0);\nark_debug = ${channel === 'nan' ? `(any(isnan(uintBitsToFloat(ark_${register}))) || any(isinf(uintBitsToFloat(ark_${register})))) ? 1.0 : 0.0` : `uintBitsToFloat(ark_${register}).${channel}`};\n}`);
    declarations += '\nfloat ark_debug = 0.0;';
  }
  const gameEmissive = game && state.debugOutput ? 'totalEmissiveRadiance = vec3(ark_debug);' : game?.unlit || game?.emitsSceneColour
    // The viewer has no tone mapping, so bright (HDR) glow is scaled into range keeping its hue.
    ? '{ vec3 ark_glow = max(uintBitsToFloat(ark_o0).rgb, vec3(0.0));' +
      ' totalEmissiveRadiance += ark_glow / max(1.0, max(ark_glow.r, max(ark_glow.g, ark_glow.b))); }' : null;
  const usesSecondUv = plan.usesSecondUv || !!game;
  material.defines = { USE_UV: '' };
  if (usesSecondUv) material.defines.USE_UV1 = '';
  const secondUv = usesSecondUv ? 'varying vec2 ark_vUv1;' : '';
  material.onBeforeCompile = (shader) => {
    Object.assign(shader.uniforms, uniforms);
    if (usesSecondUv) {
      shader.vertexShader = shader.vertexShader
        .replace('#include <common>', `#include <common>\n${secondUv}`)
        .replace('#include <uv_vertex>', '#include <uv_vertex>\nark_vUv1 = uv1;');
    }
    if (bake) {
      // Rasterise in texture space: each triangle lands where its UV set 0 coordinates are (shifted by whole tiles,
      // so islands laid out beyond 0..1 on a repeating texture land on the texels they use).
      shader.uniforms.ark_bakeTile = bakeTile;
      shader.vertexShader = shader.vertexShader
        .replace('#include <common>', '#include <common>\nuniform vec2 ark_bakeTile;')
        .replace('#include <project_vertex>', `#include <project_vertex>\n${bakePosition}`);
    }
    let fs = shader.fragmentShader.replace('#include <common>', `#include <common>\n${secondUv}\n${game ? '' : state.scene.glslPrelude}\n${declarations}`);
    fs = fs.replace('#include <map_fragment>', baseColour);
    if (opacity) fs = fs.replace('#include <alphamap_fragment>', opacity);
    if (plan.roughnessGlsl) fs = fs.replace('#include <roughnessmap_fragment>', `float roughnessFactor = clamp(${plan.roughnessGlsl}, 0.04, 1.0);`);
    if (plan.metalnessGlsl) fs = fs.replace('#include <metalnessmap_fragment>', `float metalnessFactor = clamp(${plan.metalnessGlsl}, 0.0, 1.0);`);
    if (game?.writesSurface && !game.unlit && !state.debugOutput) {
      fs = fs.replace('#include <roughnessmap_fragment>', 'float roughnessFactor = clamp(uintBitsToFloat(ark_o2).z, 0.04, 1.0);');
      fs = fs.replace('#include <metalnessmap_fragment>', 'float metalnessFactor = clamp(uintBitsToFloat(ark_o2).w, 0.0, 1.0);');
    }
    if (part === 'opaque') fs = fs.replace('#include <alphatest_fragment>', 'if (diffuseColor.a < 0.98) discard;');
    if (part === 'blend') fs = fs.replace('#include <alphatest_fragment>', 'if (diffuseColor.a >= 0.98 || diffuseColor.a < 0.004) discard;');
    if (gameEmissive) fs = fs.replace('#include <emissivemap_fragment>', gameEmissive);
    else if (plan.emissiveGlsl) fs = fs.replace('#include <emissivemap_fragment>', `totalEmissiveRadiance += ${plan.emissiveGlsl};`);
    if (plan.occlusionGlsl) fs = fs.replace('#include <aomap_fragment>', `reflectedLight.indirectDiffuse *= clamp(${plan.occlusionGlsl}, 0.0, 1.0);`);
    if (game && state.debugOutput) fs = fs.replace('#include <dithering_fragment>', 'gl_FragColor = vec4(vec3(ark_debug), 1.0);');
    if (bake) {
      if (!game) fs = fs.replace('#include <common>', `#include <common>\n${state.scene.glslPrelude}`);
      // A lit bake keeps every face's own outside (texture space has no front or back) and its lit colour.
      if (bake === 'lit') fs = fs.replace('#include <normal_fragment_begin>', THREE.ShaderChunk.normal_fragment_begin.replace('gl_FrontFacing ? 1.0 : - 1.0', '1.0'));
      fs = fs.replace('#include <dithering_fragment>', bake === 'surface'
        ? '#include <dithering_fragment>\ngl_FragColor = vec4(roughnessFactor, metalnessFactor, 0.0, diffuseColor.a);'
        : `#include <dithering_fragment>\ngl_FragColor = vec4(ark_encode_srgb(${albedoBake ? 'diffuseColor.rgb' : 'gl_FragColor.rgb'}), diffuseColor.a);`);
    }
    if (!bake && !state.debugOutput) {
      shader.uniforms.ark_cue = { value: skillCue };
      fs = 'uniform vec4 ark_cue;\n' + fs.replace('#include <opaque_fragment>', `
        if (ark_cue.a > 0.0) {
          float rim = 1.0 - clamp(abs(dot(normal,normalize(vViewPosition))),0.0,1.0);
          float highlight = rim*rim;
          outgoingLight += mix(ark_cue.rgb,vec3(1.0),.24*highlight) * ark_cue.a * (.42 + 3.5*highlight);
        }
        #include <opaque_fragment>`);
    }
    shader.fragmentShader = fs;
  };
  if (bake) {
    material.blending = THREE.NoBlending;
    material.transparent = false;
    material.depthTest = false;
    material.depthWrite = false;
    material.side = THREE.DoubleSide;
  }
  material.customProgramCacheKey = () => [bake, plan.familyId, game?.shaderId, !!gameEmissive, usesSecondUv, plan.baseColorGlsl, plan.opacityGlsl,
    plan.roughnessGlsl, plan.metalnessGlsl, plan.emissiveGlsl, plan.occlusionGlsl, declarations.length, game?.albedoOutput,
    state.debugOutput, part, game?.writesSurface, !!passFlag].join('|');
  return material;
}

function materialFor(slot, part = null) {
  const info = state.scene.materials[slot];
  const key = `${state.shading}:${slot}:${state.toggles.backfaces}:${part}`;
  if (state.materialCache.has(key)) return state.materialCache.get(key);
  let material;
  switch (state.shading) {
    case 'materialIds': material = new THREE.MeshBasicMaterial({ color: slotColor(slot), side: THREE.DoubleSide }); break;
    case 'vertexColors': material = new THREE.MeshBasicMaterial({ vertexColors: true, side: THREE.DoubleSide }); break;
    case 'clay': material = new THREE.MeshStandardMaterial({ color: 0xb8b2a8, roughness: 0.8, side: THREE.DoubleSide }); break;
    default:
      if (!info) material = new THREE.MeshStandardMaterial({ color: slotColor(slot) });
      else if (state.shading === 'game' && info.gameShader && !info.gameShaderBroken) {
        material = recipeMaterial(info, info.recipe, info.gameShader, false, part);
        material.userData.gameSlot = slot;
      }
      else material = recipeMaterial(info, state.shading === 'stored' ? info.storedTexture : info.recipe, null, false, part);
  }
  state.materialCache.set(key, material);
  return material;
}

function slotOf(mesh) {
  if (mesh.userData.slot !== undefined) return mesh.userData.slot;
  const original = mesh.userData.originalMaterial;
  const byExtras = original?.userData?.arkiveMaterialSlot;
  let slot = byExtras;
  if (slot === undefined) {
    const name = original?.name?.replace(/\.\d{3}$/, '');
    slot = state.scene.materials.findIndex((m) => m.name === name || m.reference === name || m.name === original?.name);
  }
  mesh.userData.slot = slot;
  return slot;
}

const LAYERED_SHADINGS = new Set(['game', 'recipe', 'stored']);

// The blended part of a translucent mesh: a child mesh sharing its geometry (and skeleton), drawn after it.
function blendCompanion(mesh) {
  if (mesh.userData.companion) return mesh.userData.companion;
  const companion = mesh.isSkinnedMesh ? new THREE.SkinnedMesh(mesh.geometry, mesh.material) : new THREE.Mesh(mesh.geometry, mesh.material);
  if (mesh.isSkinnedMesh) {
    companion.bindMode = mesh.bindMode;
    companion.bind(mesh.skeleton, mesh.bindMatrix);
  }
  companion.frustumCulled = false;
  companion.renderOrder = 1;
  companion.userData.isCompanion = true;
  mesh.add(companion); // inherits the mesh's transform and visibility
  mesh.userData.companion = companion;
  return companion;
}

function applyMaterials() {
  for (const meshes of state.lods.values()) {
    for (const mesh of meshes) {
      const slot = slotOf(mesh);
      const layered = LAYERED_SHADINGS.has(state.shading) && isTranslucent(state.scene.materials[slot]);
      const material = materialFor(slot, layered ? 'opaque' : null);
      material.wireframe = state.toggles.wireframe;
      mesh.material = material;
      material.userData.gameSlot = slot;
      const section = mesh.geometry.userData.arkiveSection;
      mesh.visible = state.isolatedSection === null || section === state.isolatedSection;
      if (layered || mesh.userData.companion) {
        const companion = blendCompanion(mesh);
        companion.material = layered ? materialFor(slot, 'blend') : material;
        companion.material.wireframe = state.toggles.wireframe;
        companion.visible = layered && mesh.visible;
      }
    }
  }
  requestRender();
}

function clearHelpers() {
  for (const helper of state.helpers) {
    world.remove(helper);
    helper.geometry?.dispose();
  }
  state.helpers = [];
}

function rebuildHelpers() {
  clearHelpers();
  const meshes = state.lods.get(state.lod) ?? [];
  const size = state.bounds.getSize(new THREE.Vector3()).length() * 0.008;
  if (state.toggles.normals) for (const mesh of meshes) state.helpers.push(new VertexNormalsHelper(mesh, size, 0x33ddff));
  if (state.toggles.tangents) {
    for (const mesh of meshes) if (mesh.geometry.attributes.tangent) state.helpers.push(new VertexTangentsHelper(mesh, size, 0xffaa33));
  }
  if (state.toggles.skeleton && state.model) {
    const helper = new THREE.SkeletonHelper(state.model);
    helper.material.depthTest = false;
    state.helpers.push(helper);
  }
  for (const helper of state.helpers) world.add(helper);
  requestRender();
}

function showLod(index) {
  state.lod = index;
  for (const [lod, meshes] of state.lods) for (const mesh of meshes) mesh.userData.lodNode.visible = lod === index;
  $('lodSelect').value = String(index);
  rebuildHelpers();
  renderInfo();
}

function focus() {
  const meshes = state.lods.get(state.lod) ?? [];
  const box = new THREE.Box3();
  for (const mesh of meshes) if (!mesh.userData.summoned) box.expandByObject(mesh);
  if (box.isEmpty()) return;
  state.bounds.copy(box);
  const portrait = state.studioAngle !== undefined && /_face_sk$/i.test(state.scene?.parts?.[0]?.objectName);
  if (portrait) {
    const head = new THREE.Box3();
    for (const mesh of meshes) if (mesh.userData.part === 0) head.expandByObject(mesh);
    if (!head.isEmpty()) box.copy(head);
  }
  const center = box.getCenter(new THREE.Vector3());
  const radius = box.getSize(new THREE.Vector3()).length() / 2;
  const distance = radius / Math.sin(THREE.MathUtils.degToRad(camera.fov / 2));
  camera.near = Math.max(0.001, radius / 500);
  camera.far = state.studioAngle ? Math.max(800, radius * 100) : radius * 100;
  camera.updateProjectionMatrix();
  const view = new THREE.Vector3(1, portrait ? 0 : 0.15, state.studioAngle === undefined ? 0.35 : 0).normalize();
  if (state.studioAngle) view.applyAxisAngle(new THREE.Vector3(0, 1, 0), state.studioAngle);
  // Leave room for weapon swings and forward motion in stitched actions.
  if (state.fullAction) view.set(.55, .48, .9).normalize();
  camera.position.copy(center).add(view.multiplyScalar(distance * (state.fullAction ? 2.1 : 1.05)));
  controls.target.copy(center);
  controls.update();
  // Boss attacks and arena geometry share the spawn origin. The rest-pose bounds may
  // include hanging cloth or weapons well below the collision plane.
  grid.position.set(center.x, embeddedHost ? 0 : state.bounds.min.y, center.z);
  grid.scale.setScalar(Math.max(0.25, radius));
  requestRender();
}

async function loadModel() {
  const scene = state.scene;
  if (!scene.modelUrl) return;
  // A whole outfit (proportion editor): one GLB per piece, each with its own run of materials.
  const parts = scene.parts?.length ? scene.parts : [{ modelUrl: scene.modelUrl, materialOffset: 0, materialCount: scene.materials.length }];
  const root = new THREE.Group();
  for (const [partIndex, part] of parts.entries()) {
    const loader = new GLTFLoader();
    if (state.savedMod) {
      // Saved mods only need the embedded mesh and local viewer resources.
      const base = new URL(state.base);
      loader.manager = new THREE.LoadingManager();
      loader.manager.setURLModifier(url => {
        const source = new URL(url, base);
        if (source.protocol !== 'blob:' && source.protocol !== 'data:' && source.origin !== base.origin)
          throw new Error('External mesh resource in saved mod.');
        return url;
      });
    }
    const gltf = await loader.loadAsync(state.base + part.modelUrl);
    // Only Arkive's native exporters keep the original UE tangent determinant
    // and append a stable editing ID after the material's UV sets.
    if (gltf.parser.json.asset.generator?.startsWith('Arkive native Lost Ark ')) {
      gltf.scene.traverse(mesh => {
        if (mesh.isMesh) mesh.geometry.userData.arkiveNative = true;
      });
    }
    const summoned = partIndex >= (scene.summonStart ?? Infinity);
    if (summoned) {
      gltf.scene.userData.attached = true;
      gltf.scene.userData.summonPart = partIndex;
      gltf.scene.visible = false;
    } else gltf.scene.userData.partName = part.objectName;
    root.add(gltf.scene);
    if (!scene.parts?.length) continue;
    gltf.scene.traverse((object) => {
      if (!object.isMesh) return;
      const original = object.material;
      let local = original?.userData?.arkiveMaterialSlot;
      if (local === undefined) {
        const name = original?.name?.replace(/\.\d{3}$/, '');
        const materials = scene.materials.slice(part.materialOffset, part.materialOffset + part.materialCount);
        local = materials.findIndex((m) => m.name === name || m.reference === name || m.name === original?.name);
        if (local < 0 && state.savedMod && name) {
          const tail = name.replace(/'$/, '').split('.').pop().toLowerCase();
          const match = m => m.name.toLowerCase() === tail;
          if (materials.filter(match).length === 1) local = materials.findIndex(match);
        }
      }
      object.userData.slot = local < 0 ? -1 : local + part.materialOffset;
      object.userData.part = partIndex;
      object.userData.summoned = summoned;
      object.userData.gltfMesh = gltf.parser.associations.get(object)?.meshes;
    });
  }
  if (scene.geometryUnits === 'unreal') {
    // UModel's glTF is in Unreal centimetres with Z up.
    root.scale.setScalar(0.01);
  }
  root.traverse((object) => {
    if (!object.isMesh) return;
    object.userData.originalMaterial = object.material;
    object.frustumCulled = false;
    let lodNode = object;
    while (lodNode && lodNode.userData.arkiveLod === undefined) lodNode = lodNode.parent;
    let lod = lodNode?.userData.arkiveLod;
    // An edited GLB may have lost Arkive's extras; its mesh names still end in _LOD#.
    for (let node = object; lod === undefined && node; node = node.parent) {
      const match = /_LOD(\d+)/i.exec(node.name ?? '');
      if (match) { lod = Number(match[1]); lodNode = node; }
    }
    lod ??= 0;
    // The node to show or hide for this LOD: a one-section mesh is its own node, so its parent may hold every LOD.
    object.userData.lodNode = lodNode ?? object;
    if (!state.lods.has(lod)) state.lods.set(lod, []);
    state.lods.get(lod).push(object);
  });
  world.add(root);
  state.model = root;
  root.updateMatrixWorld(true);
}

// 2D overlay: bone names, sockets and UV layout.
function drawOverlay() {
  const ctx = overlayContext;
  ctx.setTransform(1, 0, 0, 1, 0, 0);
  ctx.clearRect(0, 0, overlay.width, overlay.height);
  ctx.scale(devicePixelRatio, devicePixelRatio);
  const w = overlay.width / devicePixelRatio;
  const h = overlay.height / devicePixelRatio;
  const bones = new Map();
  if (state.model && (state.toggles.boneNames || state.toggles.sockets)) {
    state.model.traverse((object) => { if (object.isBone) bones.set(object.name.replace(/__ARKIVE_\d+$/, ''), object); });
  }
  const projectPoint = (point) => {
    const p = point.clone().project(camera);
    return p.z > 1 ? null : [(p.x + 1) / 2 * w, (1 - p.y) / 2 * h];
  };
  const project = (object) => projectPoint(object.getWorldPosition(new THREE.Vector3()));
  ctx.font = '11px Consolas, monospace';
  if (state.toggles.boneNames) {
    ctx.fillStyle = '#ffe680';
    for (const [name, bone] of bones) {
      const p = project(bone);
      if (p) ctx.fillText(name, p[0] + 3, p[1] - 3);
    }
  }
  if (state.toggles.sockets) {
    for (const socket of state.scene.sockets) {
      const bone = bones.get(socket.bone);
      if (!bone) continue;
      const p = projectPoint(bone.localToWorld(socketOffset(socket)));
      if (!p) continue;
      ctx.strokeStyle = ctx.fillStyle = '#ff7de0';
      ctx.strokeRect(p[0] - 4, p[1] - 4, 8, 8);
      ctx.fillText(`${socket.name} (${socket.bone})`, p[0] + 7, p[1] + 4);
    }
  }
  if (state.toggles.uvs) drawUvs(ctx, w, h);
}

function drawUvs(ctx, w, h) {
  const size = Math.min(w, h) - 40;
  const x0 = w - size - 20;
  const y0 = 20;
  ctx.fillStyle = 'rgba(0,0,0,0.55)';
  ctx.fillRect(x0, y0, size, size);
  const info = state.selectedMaterial !== null ? state.scene.materials[state.selectedMaterial] : null;
  const backgroundUrl = info && (info.textureUrls[info.recipe.samplers?.ark_t0] ?? Object.values(info.textureUrls)[0]);
  const image = backgroundUrl ? state.textures.get(backgroundUrl)?.image : null;
  if (image?.complete) {
    ctx.globalAlpha = 0.6;
    ctx.drawImage(image, x0, y0, size, size);
    ctx.globalAlpha = 1;
  }
  ctx.strokeStyle = 'rgba(120,200,255,0.55)';
  ctx.lineWidth = 0.5;
  const attribute = state.uvSet === 0 ? 'uv' : `uv${state.uvSet}`;
  for (const mesh of state.lods.get(state.lod) ?? []) {
    if (!mesh.visible || (state.selectedMaterial !== null && slotOf(mesh) !== state.selectedMaterial)) continue;
    const uv = mesh.geometry.attributes[attribute];
    const index = mesh.geometry.index;
    if (!uv || !index) continue;
    ctx.beginPath();
    for (let i = 0; i < index.count; i += 3) {
      for (let k = 0; k <= 3; k++) {
        const v = index.getX(i + (k % 3));
        const px = x0 + (uv.getX(v) % 1 + 1) % 1 * size;
        const py = y0 + (uv.getY(v) % 1 + 1) % 1 * size;
        if (k === 0) ctx.moveTo(px, py); else ctx.lineTo(px, py);
      }
    }
    ctx.stroke();
  }
  ctx.strokeStyle = '#888';
  ctx.strokeRect(x0, y0, size, size);
}

// Socket offsets are Unreal centimetres in bone space; Arkive's GLB maps Unreal (X,Y,Z) to (X,Z,Y) metres.
function socketOffset(socket) {
  const l = socket.location ?? [0, 0, 0];
  return state.scene.geometryUnits === 'unreal'
    ? new THREE.Vector3(l[0], l[1], l[2])
    : new THREE.Vector3(l[0], l[2], l[1]).multiplyScalar(0.01);
}

function activeMaterials(scene, lod) {
  if (!lod?.sections.length) return scene.materials;
  return [...new Set(lod.sections.filter(s => s.triangles > 0).map(s => s.materialSlot))].map(i => scene.materials[i]);
}

function hudText() {
  const scene = state.scene;
  const lod = scene.lods.find((l) => l.index === state.lod);
  const active = activeMaterials(scene, lod);
  const lines = [
    `${scene.object.className}  ${scene.object.packageAlias}.${scene.object.objectName}`,
    lod ? `LOD     : ${state.lod + 1}/${scene.lods.length}` : 'LOD     : n/a',
    lod ? `Verts   : ${lod.vertices.toLocaleString()}` : '',
    lod ? `Tris    : ${lod.triangles.toLocaleString()}` : '',
    lod ? `UV Set  : ${state.uvSet + 1}/${lod.uvSets}` : '',
    `Colors  : ${scene.hasVertexColors === null ? 'unknown' : scene.hasVertexColors ? 'present' : 'none'}`,
    scene.bones.length ? `Bones   : ${scene.bones.length}` : '',
    scene.sockets.length ? `Sockets : ${scene.sockets.length}` : '',
    lod ? `Sections: ${lod.sections.length}` : '',
    `Colours : ${$('shadingSelect').selectedOptions[0].text}` +
      (state.shading === 'recipe' ? ` (${active.filter(m => m && m.recipe.status !== 'fallback').length}/${active.length} recipes)` : '') +
      (state.shading === 'game' ? ` (${active.filter(m => m?.gameShader && !m.gameShaderBroken).length}/${active.length} active game shaders)` : ''),
  ];
  return lines.filter(Boolean).join('\n');
}

let renderQueued = false;
function requestRender() {
  if (renderQueued) return;
  renderQueued = true;
  requestAnimationFrame(render);
}

// A translated shader that the browser refuses to compile falls back to the material's colour recipe.
function replaceBrokenGameShaders() {
  let replaced = false;
  for (const [key, material] of state.materialCache) {
    const slot = material.userData.gameSlot;
    if (slot === undefined) continue;
    const program = renderer.properties.get(material).currentProgram;
    if (!program?.diagnostics || program.diagnostics.runnable) continue;
    const info = state.scene.materials[slot];
    info.gameShaderBroken = true;
    info.gameShaderFailure = `The browser could not compile this shader: ${program.diagnostics.fragmentShader.log || program.diagnostics.programLog}`.slice(0, 400);
    state.materialCache.delete(key);
    replaced = true;
  }
  if (replaced) {
    applyMaterials();
    renderMaterials();
  }
}

function render() {
  renderQueued = false;
  resize();
  grid.visible = state.toggles.grid;
  let drawn = false;
  const drawScene = () => {
    if (!drawn) renderer.render(world, camera);
    drawn = true;
  };
  const nativeRender = embeddedHost?.renderNative ?? effectPreview?.render;
  const player = window.arkiveSkills?.player;
  const preview = !embeddedHost && !player?.playing ? modelPreview : player;
  const preferNative = embeddedHost?.preferNative ?? effectPreview?.preferred;
  if (!nativeRender?.(window.arkiveViewer, preview, drawScene) && (!preferNative || drawn)) {
    drawScene();
    effectsPass.render(world, camera);
  }
  if (drawn && state.shading === 'game') replaceBrokenGameShaders();
  if (state.scene) {
    drawOverlay();
    $('hud').textContent = hudText();
  }
}
controls.addEventListener('change', () => {
  const distance = controls.getDistance();
  const near = THREE.MathUtils.clamp(distance / 500, 0.001, 0.2);
  const far = Math.max(camera.far, distance * 2);
  if (near !== camera.near || far !== camera.far) {
    camera.near = near;
    camera.far = far;
    camera.updateProjectionMatrix();
  }
  requestRender();
});
(function loop() { if (controls.update()) requestRender(); requestAnimationFrame(loop); })();
new ResizeObserver(requestRender).observe(canvas);

// Side panel.
const escapeHtml = (text) => String(text ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const kv = (rows) => `<table class="kv">${rows.filter((r) => r[1] !== undefined && r[1] !== null && r[1] !== '')
  .map(([k, v]) => `<tr><td>${escapeHtml(k)}</td><td>${v}</td></tr>`).join('')}</table>`;
const badge = (status) => `<span class="badge ${status}" title="${{ verified: 'Checked against the game', inferred: 'Not yet checked against the game', fallback: 'No recipe: shown as stored, like UModel' }[status]}">${status}</span>`;
const linearToCss = (v) => {
  const c = (x) => Math.round(255 * Math.min(1, Math.max(0, x <= 0.0031308 ? 12.92 * x : 1.055 * x ** (1 / 2.4) - 0.055)));
  return `rgb(${c(v[0])},${c(v[1])},${c(v[2])})`;
};

function renderInfo() {
  const scene = state.scene;
  const lod = scene.lods.find((l) => l.index === state.lod);
  let html = `<h3>Object</h3>${kv([
    ['Package', `<span class="mono">${escapeHtml(scene.object.packageAlias)}</span>`],
    ['File', `<span class="mono">${escapeHtml(scene.object.packageFile)}</span>`],
    ['Class', escapeHtml(scene.object.className)],
    ['Object', `<span class="mono">${escapeHtml(scene.object.objectName)}</span>`],
    ['Export', `#${scene.object.exportIndex}`],
    ['Geometry', { 'arkive-native': 'Arkive native decoder (all LODs)', 'umodel-gltf': 'UModel glTF (LOD 0)', edited: 'Your edited mesh' }[scene.geometrySource] ?? 'none'],
  ])}`;
  if (scene.edits) {
    html += `<h3>Your edits · ${escapeHtml(scene.edits.label)}</h3>`;
    html += scene.edits.applied.map((line) => `<div class="row">${escapeHtml(line)}</div>`).join('') ||
      '<div class="row muted">None of the edits belong to this object.</div>';
    html += scene.edits.problems.map((line) => `<div class="row warning">${escapeHtml(line)}</div>`).join('');
    html += '<div class="row muted">Saving a working file refreshes this view.</div>';
  }
  html += `<h3>LODs</h3>`;
  for (const l of scene.lods) {
    const hasGeometry = state.lods.has(l.index);
    html += `<div class="row ${l.index === state.lod ? 'selected' : ''}" ${hasGeometry ? `data-lod="${l.index}"` : 'title="Only LOD 0 geometry is available for this object"'}>LOD ${l.index}
      <span class="muted">${l.vertices.toLocaleString()} verts · ${l.triangles.toLocaleString()} tris · ${l.sections.length} sections · ${l.uvSets} UV${hasGeometry ? '' : ' · statistics only'}</span></div>`;
  }
  if (lod) {
    html += `<h3>Sections in LOD ${lod.index}</h3>`;
    for (const s of lod.sections) {
      const m = scene.materials[s.materialSlot];
      html += `<div class="row ${state.isolatedSection === s.index ? 'selected' : ''}" data-section="${s.index}" title="Click to isolate this section">
        <span class="swatch" style="background:${slotColor(s.materialSlot).getStyle()}"></span>
        ${s.index}: ${escapeHtml(m?.name ?? s.material ?? 'unresolved')}<span class="muted">${s.triangles.toLocaleString()} tris</span></div>`;
    }
  }
  html += `<h3>Skeleton</h3>${kv([['Bones', scene.bones.length], ['Sockets', scene.sockets.length],
    ['Vertex colours', scene.hasVertexColors === null ? 'unknown' : scene.hasVertexColors ? 'present' : 'none']])}`;
  if (scene.sockets.length) {
    html += `<h3>Sockets</h3>` + scene.sockets.map((s) => `<div class="mono" title="${s.location ? `offset ${s.location.join(', ')} cm; rotation ${s.rotation?.join(', ')}` : ''}">${escapeHtml(s.name)} → ${escapeHtml(s.bone)}</div>`).join('');
  }
  if (scene.diagnostics.length) html += `<h3>Notes</h3>${scene.diagnostics.map((d) => `<div class="note">${escapeHtml(d)}</div>`).join('')}`;
  html += `<h3>Prepared</h3><div class="muted">${scene.preparationSeconds}s · ${new Date(scene.createdUtc).toLocaleString()}</div>`;
  $('tab-info').innerHTML = html;
}

function renderMaterials() {
  const scene = state.scene;
  $('tab-materials').innerHTML = scene.materials.map((m) => {
    const plan = m.recipe;
    const vectors = Object.entries(m.vectors).map(([k, v]) => [k, `<span class="swatch" style="display:inline-block;vertical-align:middle;background:${linearToCss(v)}"></span> <span class="mono">${v.map((x) => +x.toFixed(4)).join(', ')}</span>`]);
    const scalars = Object.entries(m.scalars).map(([k, v]) => [k, `<span class="mono">${+v.toFixed(4)}</span>`]);
    const textures = Object.entries(m.textures).map(([k, v]) => [k, m.textureUrls[k]
      ? `<a href="#" data-texture="${escapeHtml(m.textureUrls[k])}" data-name="${escapeHtml(v)}" class="mono">${escapeHtml(v)}</a>`
      : `<span class="mono muted">${escapeHtml(v)} (not exported)</span>`]);
    return `<details ${state.selectedMaterial === m.slot ? 'open' : ''} data-material="${m.slot}">
      <summary><span class="swatch" style="background:${slotColor(m.slot).getStyle()}"></span>${m.slot}: ${escapeHtml(m.name)} ${badge(plan.status)}</summary>
      <div>
        ${kv([
          ['Class', escapeHtml(m.className)],
          ['Parents', m.parentChain.map(escapeHtml).join(' → ') || '—'],
          ['Blend', `${escapeHtml(m.blendMode)}${m.masked ? ` (clip ${m.opacityMaskClipValue})` : ''}${m.twoSided ? ', two-sided' : ''}`],
          ['Recipe', `${escapeHtml(plan.familyLabel)} ${plan.matchedMaster ? `<span class="muted">via ${escapeHtml(plan.matchedMaster)}</span>` : ''}`],
        ])}
        ${m.gameShader && !m.gameShaderBroken ? `<div>Game shader: <span class="mono">${escapeHtml(m.gameShader.materialMap)}</span> <span class="badge verified">${m.gameShader.exactVariant ? 'exact variant' : 'nearest variant'}</span> <span class="muted">${m.gameShader.instructionCount} instructions</span></div>${m.gameShader.notes.map((n) => `<div class="note">${escapeHtml(n)}</div>`).join('')}`
          : m.gameShaderFailure ? `<div class="note">Game shader unavailable: ${escapeHtml(m.gameShaderFailure)}</div>` : ''}
        ${plan.evidence ? `<div class="muted">${escapeHtml(plan.evidence)}</div>` : ''}
        ${plan.warnings.length ? plan.warnings.map((w) => `<div class="note">${escapeHtml(w)}</div>`).join('') : ''}
        ${textures.length ? `<h3>Texture parameters</h3>${kv(textures)}` : ''}
        ${vectors.length ? `<h3>Vector parameters</h3>${kv(vectors)}` : ''}
        ${scalars.length ? `<h3>Scalar parameters</h3>${kv(scalars)}` : ''}
      </div></details>`;
  }).join('');
}

function renderTextures() {
  $('tab-textures').innerHTML = `<div class="thumbs">${state.scene.textures.map((t) => `
    <div class="thumb" data-texture="${escapeHtml(t.url)}" data-name="${escapeHtml(t.name)}" title="${escapeHtml(t.name)}">
      <img loading="lazy" src="${escapeHtml(state.base + t.url)}" alt="">
      <span>${escapeHtml(t.name)}</span><span class="muted">${t.width}×${t.height} ${escapeHtml(t.pixelFormat)}</span>
    </div>`).join('')}</div>`;
}

// Texture pane with channel isolation, zoom and pan.
const texView = { image: null, channel: 'rgb', zoom: 1, panX: 0, panY: 0, name: '' };
function openTexture(url, name) {
  const image = new Image();
  image.onload = () => {
    texView.image = image; texView.zoom = 0; texView.panX = 0; texView.panY = 0; texView.name = name;
    const info = state.scene.textures.find((t) => t.url === url);
    $('textureTitle').textContent = `${name}  ${info ? `${info.width}×${info.height} ${info.pixelFormat}` : ''}`;
    $('texturePane').hidden = false;
    drawTexture();
  };
  image.src = state.base + url;
}

function drawTexture() {
  const view = $('textureCanvas');
  const image = texView.image;
  if (!image) return;
  view.width = view.clientWidth * devicePixelRatio;
  view.height = view.clientHeight * devicePixelRatio;
  const ctx = view.getContext('2d');
  ctx.fillStyle = '#555';
  ctx.fillRect(0, 0, view.width, view.height);
  const fit = Math.min(view.width / image.width, view.height / image.height) * 0.95;
  const scale = texView.zoom || fit;
  const w = image.width * scale;
  const h = image.height * scale;
  const x = (view.width - w) / 2 + texView.panX;
  const y = (view.height - h) / 2 + texView.panY;
  if (texView.channel === 'rgba') {
    ctx.fillStyle = ctx.createPattern(checker(), 'repeat');
    ctx.fillRect(x, y, w, h);
  }
  ctx.imageSmoothingEnabled = scale < 1;
  ctx.drawImage(textureSource(), x, y, w, h);
}

// The image with the chosen channel picked out. Made once for an image and a channel: zooming and panning only
// draw it again.
let texSource = { image: null, channel: null, canvas: null };
function textureSource() {
  const image = texView.image;
  if (texSource.image === image && texSource.channel === texView.channel) return texSource.canvas;
  const source = document.createElement('canvas');
  source.width = image.width;
  source.height = image.height;
  const sctx = source.getContext('2d', { willReadFrequently: true });
  sctx.drawImage(image, 0, 0);
  if (texView.channel !== 'rgba') {
    const data = sctx.getImageData(0, 0, image.width, image.height);
    const p = data.data;
    const pick = { r: 0, g: 1, b: 2, a: 3 }[texView.channel];
    for (let i = 0; i < p.length; i += 4) {
      if (pick !== undefined) { const v = p[i + pick]; p[i] = p[i + 1] = p[i + 2] = v; }
      p[i + 3] = 255;
    }
    sctx.putImageData(data, 0, 0);
  }
  texSource = { image, channel: texView.channel, canvas: source };
  return source;
}

function checker() {
  const c = document.createElement('canvas');
  c.width = c.height = 16;
  const x = c.getContext('2d');
  x.fillStyle = '#777'; x.fillRect(0, 0, 16, 16);
  x.fillStyle = '#999'; x.fillRect(0, 0, 8, 8); x.fillRect(8, 8, 8, 8);
  return c;
}

// Events.
document.querySelectorAll('.tabs button').forEach((button) => button.addEventListener('click', () => {
  document.querySelectorAll('.tabs button').forEach((b) => b.classList.toggle('active', b === button));
  document.querySelectorAll('.tab').forEach((t) => t.classList.toggle('active', t.id === `tab-${button.dataset.tab}`));
}));

document.querySelectorAll('[data-toggle]').forEach((button) => button.addEventListener('click', () => toggle(button.dataset.toggle)));

function toggle(name, value) {
  state.toggles[name] = value ?? !state.toggles[name];
  document.querySelector(`[data-toggle="${name}"]`)?.setAttribute('aria-pressed', String(state.toggles[name]));
  savePreferences({ toggles: { ...state.toggles } });
  if (name === 'wireframe' || name === 'backfaces') applyMaterials();
  if (['normals', 'tangents', 'skeleton'].includes(name)) rebuildHelpers();
  requestRender();
}

$('lodSelect').addEventListener('change', (e) => showLod(Number(e.target.value)));
$('meshDetail').addEventListener('click', () => {
  if (state.detailPartner) post({ type: 'changeDetail', name: state.detailPartner });
});
$('editsToggle').addEventListener('click', () => post({ type: 'showEdits', value: $('editsToggle').getAttribute('aria-pressed') !== 'true' }));
$('uvSelect').addEventListener('change', (e) => { state.uvSet = Number(e.target.value); requestRender(); });
$('shadingSelect').addEventListener('change', (e) => { state.shading = e.target.value; savePreferences({ shading: state.shading }); applyMaterials(); });
$('lightSelect').addEventListener('change', (e) => {
  state.light = e.target.value;
  saveLightingChoice();
  applyLighting();
  requestRender();
});
$('focusButton').addEventListener('click', focus);
$('screenshotButton').addEventListener('click', (e) => screenshot(e.altKey));
$('umodelButton').addEventListener('click', () => post({ type: 'openUmodel' }));
$('bakeButton').addEventListener('click', () => post({ type: 'requestBake' }));
$('textureClose').addEventListener('click', () => {
  $('texturePane').hidden = true;
  texSource = { image: null, channel: null, canvas: null };
});
document.querySelectorAll('[data-channel]').forEach((button) => button.addEventListener('click', () => {
  texView.channel = button.dataset.channel;
  document.querySelectorAll('[data-channel]').forEach((b) => b.classList.toggle('active', b === button));
  drawTexture();
}));
$('textureCanvas').addEventListener('wheel', (e) => {
  e.preventDefault();
  const view = $('textureCanvas');
  const fit = Math.min(view.width / texView.image.width, view.height / texView.image.height) * 0.95;
  texView.zoom = Math.min(32, Math.max(0.02, (texView.zoom || fit) * (e.deltaY < 0 ? 1.2 : 1 / 1.2)));
  drawTexture();
}, { passive: false });
$('textureCanvas').addEventListener('pointermove', (e) => {
  if (e.buttons !== 1) return;
  texView.panX += e.movementX * devicePixelRatio;
  texView.panY += e.movementY * devicePixelRatio;
  drawTexture();
});

$('panel').addEventListener('click', (e) => {
  const target = e.target.closest('[data-lod],[data-section],[data-texture],details[data-material] > summary');
  if (!target) return;
  if (target.dataset.lod !== undefined) showLod(Number(target.dataset.lod));
  else if (target.dataset.section !== undefined) {
    const section = Number(target.dataset.section);
    state.isolatedSection = state.isolatedSection === section ? null : section;
    applyMaterials();
    renderInfo();
  } else if (target.dataset.texture) {
    e.preventDefault();
    openTexture(target.dataset.texture, target.dataset.name);
  } else {
    const slot = Number(target.parentElement.dataset.material);
    state.selectedMaterial = state.selectedMaterial === slot ? null : slot;
    requestRender();
  }
});

$('propertySearch').addEventListener('input', renderProperties);
let propertyLines = [];
function renderProperties() {
  const filter = $('propertySearch').value.trim().toLowerCase();
  $('propertyText').textContent = filter ? propertyLines.filter((l) => l.toLowerCase().includes(filter)).join('\n') : propertyLines.join('\n');
}

function cycle(select, step = 1) {
  const count = select.options.length;
  for (let i = 1; i <= count; i++) {
    const index = (select.selectedIndex + step * i + count * count) % count;
    if (select.options[index].disabled) continue;
    select.selectedIndex = index;
    select.dispatchEvent(new Event('change'));
    return;
  }
}

window.addEventListener('keydown', (e) => {
  if (embeddedHost) embeddedHost.playbackKey?.(e);
  else {
    const direction = frameDirection(e);
    if (direction && stepAnimation(direction)) e.preventDefault();
  }
  if (e.defaultPrevented) return;
  if (e.target instanceof HTMLInputElement) return;
  const key = e.key.toLowerCase();
  if (key === 'escape') { $('texturePane').hidden = true; return; }
  if (e.ctrlKey && key === 's') { e.preventDefault(); screenshot(false); return; }
  if (e.altKey && key === 's') { e.preventDefault(); screenshot(true); return; }
  if (e.ctrlKey && key === 'b') { e.preventDefault(); toggle('boneNames'); return; }
  if (e.ctrlKey && key === 'u') { e.preventDefault(); cycle($('uvSelect')); return; }
  if (e.ctrlKey && key === 'l') { e.preventDefault(); cycle($('lightSelect')); return; }
  if (key === 'pageup' || key === 'pagedown') { e.preventDefault(); post({ type: 'browse', delta: key === 'pageup' ? -1 : 1 }); return; }
  if (e.ctrlKey || e.altKey || e.metaKey) return;
  const actions = {
    l: () => cycle($('lodSelect')), w: () => toggle('wireframe'), n: () => toggle('normals'), t: () => toggle('tangents'),
    b: () => toggle('skeleton'), s: () => toggle('sockets'), u: () => toggle('uvs'), g: () => toggle('grid'), f: focus,
    c: () => cycle($('shadingSelect')),
    e: () => { if (!$('editsToggle').hidden) $('editsToggle').click(); },
    m: () => { $('shadingSelect').value = state.shading === 'materialIds' ? 'recipe' : 'materialIds'; $('shadingSelect').dispatchEvent(new Event('change')); },
    v: () => { $('shadingSelect').value = state.shading === 'vertexColors' ? 'recipe' : 'vertexColors'; $('shadingSelect').dispatchEvent(new Event('change')); },
  };
  if (actions[key]) { e.preventDefault(); actions[key](); }
});

async function screenshot(transparent) {
  if (transparent && effectPreview && host) {
    try {
      const player = window.arkiveSkills?.player;
      const { width, height, pixels } = await effectPreview.capture(window.arkiveViewer, player?.playing ? player : modelPreview, 1);
      const image = document.createElement('canvas');
      image.width = width;
      image.height = height;
      image.getContext('2d').putImageData(new ImageData(pixels, width, height), 0, 0);
      window.arkiveViewer.lastExport = 'D3D11 · transparent';
      post({ type: 'screenshot', dataUrl: image.toDataURL('image/png'), name: `${state.scene.object.objectName}_lod${state.lod}_alpha` });
      return;
    } catch (error) { window.arkiveViewer.lastExport = 'WebGL · ' + error.message; }
  }
  const native = !transparent && $('nativeScene');
  if (native && !native.hidden) {
    post({ type: 'screenshot', dataUrl: native.toDataURL('image/png'), name: `${state.scene.object.objectName}_lod${state.lod}` });
    return;
  }
  const external = window.arkiveSkills?.external;
  const restore = external?.programs;
  if (restore) external.setSimulation(null);
  const previous = grid.visible;
  if (transparent) { grid.visible = false; renderer.setClearColor(0x000000, 0); }
  renderer.render(world, camera);
  effectsPass.render(world, camera);
  const data = canvas.toDataURL('image/png');
  if (restore) external.setSimulation(restore);
  grid.visible = previous;
  requestRender();
  post({ type: 'screenshot', dataUrl: data, name: `${state.scene.object.objectName}_lod${state.lod}${transparent ? '_alpha' : ''}` });
}

// Frees the vertex buffers and bone textures of a model that is being replaced; the browser keeps them otherwise.
function disposeModel(root) {
  const geometries = new Set();
  const skeletons = new Set();
  root.traverse((object) => {
    if (object.geometry) geometries.add(object.geometry);
    if (object.skeleton) skeletons.add(object.skeleton);
  });
  for (const geometry of geometries) geometry.dispose();
  for (const skeleton of skeletons) skeleton.dispose();
}

// Loading.
async function load(message) {
  configureSprings(null);
  // A refresh of the same object (its files changed) keeps the camera and view settings.
  const keep = message.keepView && state.scene && state.model ? {
    position: camera.position.clone(), target: controls.target.clone(), lod: state.lod, uvSet: state.uvSet,
    shading: state.shading, isolatedSection: state.isolatedSection,
  } : null;
  $('loading').hidden = false;
  $('loading').textContent = `Loading ${message.scene.object.objectName}…`;
  if (message.remember === false) preferences.remember = false;
  if (!preferences.restored) restorePreferences();
  configureCreatorLighting(message.creatorLighting === true);
  state.modStill = !!message.modStill;
  state.savedMod = state.modStill || !!message.savedMod;
  state.fullAction = !!message.fullAction;
  if (state.savedMod) $('umodelButton').hidden = true; // UModel would open the package, not this archive.
  if (message.modStill) {
    state.toggles.grid = false;
    resize();
  }
  if (Number.isFinite(message.studioYaw)) {
    const previous = state.studioAngle ?? 0;
    state.studioAngle = -message.studioYaw * Math.PI / 32768;
    window.arkiveViewer.arena = message.studioYaw !== 0;
    document.querySelector('[data-toggle="grid"]').disabled = window.arkiveViewer.arena;
    if (keep && previous !== state.studioAngle) {
      const up = new THREE.Vector3(0, 1, 0);
      keep.position.applyAxisAngle(up, state.studioAngle - previous);
      keep.target.applyAxisAngle(up, state.studioAngle - previous);
    }
  }
  if (!window.arkivePalette && message.theme) document.documentElement.dataset.theme = message.theme;
  for (const t of state.textures.values()) t.dispose();
  for (const m of state.materialCache.values()) m.dispose();
  if (state.model) {
    disposeModel(state.model);
    world.remove(state.model);
  }
  clearHelpers();
  resetAnimation();
  $('animationSelect').value = '';
  Object.assign(state, { scene: message.scene, base: message.baseUrl, model: null, lod: 0, uvSet: 0, isolatedSection: null, selectedMaterial: null });
  state.lods = new Map();
  state.textures = new Map();
  state.materialCache = new Map();
  const scene = state.scene;
  const hasGame = scene.materials.some((m) => m.gameShader);
  $('shadingSelect').querySelector('option[value="game"]').disabled = !hasGame;
  const usable = (mode) => mode && $('shadingSelect').querySelector(`option[value="${mode}"]`) && (mode !== 'game' || hasGame);
  const remembered = preferences.remember ? preferences.saved.shading : null;
  state.shading = keep && usable(keep.shading) ? keep.shading : usable(remembered) ? remembered : hasGame ? 'game' : 'recipe';
  $('shadingSelect').value = state.shading;
  state.detailPartner = message.detailPartner;
  $('meshDetail').hidden = !state.detailPartner;
  if (state.detailPartner) {
    $('meshDetail').textContent = /_high_sk$/i.test(state.detailPartner) ? 'View High mesh' : 'View standard mesh';
    $('meshDetail').title = `Open ${state.detailPartner} from this package. Materials and geometry may differ.`;
  }
  $('editsToggle').hidden = !message.hasEdits;
  $('editsToggle').setAttribute('aria-pressed', String(!!scene.edits));
  $('lodSelect').innerHTML = scene.lods.map((l) => `<option value="${l.index}">${l.index}</option>`).join('');
  const uvSets = Math.max(1, ...scene.lods.map((l) => l.uvSets));
  $('uvSelect').innerHTML = Array.from({ length: uvSets }, (_, i) => `<option value="${i}">${i}</option>`).join('');
  try {
    await loadModel();
    if (state.studioAngle && state.model) {
      state.model.rotation.y += state.studioAngle;
      state.model.updateMatrixWorld(true);
    }
    for (const option of $('lodSelect').options) option.disabled = !state.lods.has(Number(option.value));
    applyMaterials();
    applyLighting();
    if (keep && state.lods.has(keep.lod)) {
      state.uvSet = Math.min(keep.uvSet, Math.max(0, $('uvSelect').options.length - 1));
      $('uvSelect').value = String(state.uvSet);
      showLod(keep.lod);
      camera.position.copy(keep.position);
      controls.target.copy(keep.target);
      controls.update();
    } else {
      showLod(scene.lods[0]?.index ?? 0);
      focus();
      if (message.modStill) {
        // Fit the projected bounds, not the enclosing sphere; fit sleeves and long skirts as well.
        const size = state.bounds.getSize(new THREE.Vector3());
        const half = size.multiplyScalar(0.5);
        const direction = camera.position.clone().sub(controls.target).normalize();
        const right = new THREE.Vector3().crossVectors(direction, camera.up).normalize();
        const up = new THREE.Vector3().crossVectors(right, direction);
        const tan = Math.tan(THREE.MathUtils.degToRad(camera.fov / 2));
        const extent = axis => half.x * Math.abs(axis.x) + half.y * Math.abs(axis.y) + half.z * Math.abs(axis.z);
        const distance = Math.max(extent(up), extent(right) / camera.aspect) * 1.06 / tan + extent(direction);
        if (Number.isFinite(distance) && distance > 0) {
          camera.position.copy(controls.target).addScaledVector(direction, distance);
          controls.update();
        }
      }
    }
  } catch (error) {
    $('statusbar').textContent = `Could not load the model: ${error.message}`;
    if (state.savedMod) { post({ type: state.modStill ? 'modStillFailed' : 'savedModFailed' }); return; }
  }
  if (!embeddedHost && !state.modStill) {
    renderMaterials();
    renderTextures();
    try {
      propertyLines = (await (await fetch(state.base + scene.propertiesUrl)).text()).split(/\r?\n/);
    } catch { propertyLines = ['UModel properties are unavailable.']; }
    renderProperties();
  }
  const counts = scene.materials.reduce((a, m) => (a[m.recipe.status] = (a[m.recipe.status] ?? 0) + 1, a), {});
  const games = scene.materials.filter((m) => m.gameShader).length;
  $('statusbar').textContent = (message.motionPreview ? 'Motion preview · ' : state.savedMod ? 'Saved mod · ' : scene.edits ? `With your edits (${scene.edits.applied.length}) · ` : '') +
    `${scene.object.packageAlias}.${scene.object.objectName} · ${scene.materials.length} materials ` +
    `(${games} using the game's shader; recipes: ${counts.verified ?? 0} verified, ${counts.inferred ?? 0} inferred, ${counts.fallback ?? 0} stored-texture) · ` +
    `${scene.textures.length} textures · prepared in ${scene.preparationSeconds}s`;
  // The skill preview's scene adds the outfit's other half: stand the grid at its feet.
  if (!embeddedHost && message.skillScene && state.model) grid.position.y = new THREE.Box3().setFromObject(state.model).min.y;
  $('loading').hidden = true;
  requestRender();
  if (message.bodySprings) configureSprings(message.bodySprings, message.response);
  post({ type: 'loaded' });
}

host?.addEventListener('message', (event) => {
  const message = event.data;
  if (message?.type === 'load') load(message);
  if (message?.type === 'studioReflection') arenaLighting(message.name, message.angle);
  if (message?.type === 'progress') { $('loading').hidden = false; $('loading').textContent = message.text; }
  if (message?.type === 'error') { $('loading').hidden = false; $('loading').textContent = message.text; }
});

// Proportion editor: each slider moves the outfit's vertices by its precomputed offsets (per +100%), live.
// Arkive applies the same offsets when it saves the mod, so the preview is what the game gets.
const proportions = { zones: [], values: {}, layout: [], bases: null, targets: [], timer: 0, message: null };
// Each position buffer's game positions, kept so offsets always apply to the original shape.
const originalPositions = new WeakMap();

async function setProportions(message) {
  configureSprings(message.bodySprings, message.response);
  $('bodyPulse').hidden = true;
  Object.assign(proportions, { zones: message.zones, values: { ...message.values }, layout: message.layout, message });
  proportions.bases = new Float32Array(await (await fetch(message.basesUrl)).arrayBuffer());
  proportions.targets = [];
  const seen = new Set();
  for (const meshes of state.lods.values()) {
    for (const mesh of meshes) {
      const entry = proportions.layout.find((e) => e.part === mesh.userData.part && e.mesh === mesh.userData.gltfMesh);
      const attribute = mesh.geometry.attributes.position;
      if (!entry || seen.has(attribute) || attribute.count !== entry.vertexCount) continue;
      seen.add(attribute);
      if (!originalPositions.has(attribute)) {
        const original = new Float32Array(attribute.count * 3);
        for (let i = 0; i < attribute.count; i++) {
          original[i * 3] = attribute.getX(i);
          original[i * 3 + 1] = attribute.getY(i);
          original[i * 3 + 2] = attribute.getZ(i);
        }
        originalPositions.set(attribute, original);
      }
      // Every mesh section drawing from this buffer contributes its triangles, for turning normals.
      const sections = meshes.filter((other) => other.geometry.attributes.position === attribute);
      proportions.targets.push({ attribute, entry, shading: shadingFor(attribute, sections) });
    }
  }
  // Buttons that act on one game object (UModel, colour export) do not apply to a reshaped outfit.
  $('umodelButton').hidden = true;
  $('bakeButton').hidden = true;
  $('statusbar').textContent = `${message.bodyName} · ${message.pieces.join(', ')} · ${state.scene.materials.length} materials · proportion editor`;
  const tabButton = document.querySelector('[data-tab="proportions"]');
  tabButton.hidden = false;
  if (!message.keepTab) tabButton.click();
  renderProportions();
  applyProportions();
  post({ type: 'proportionsShown', meshes: proportions.targets.length });
}

// Normals and tangents turn with the reshaped surface, the same way Arkive does when it saves the mod, so the
// preview's lighting matches the game's. Split vertices share one surface direction per position.
function shadingFor(attribute, sections) {
  const geometry = sections[0].geometry;
  const normal = geometry.attributes.normal;
  if (!normal) return null;
  const tangent = geometry.attributes.tangent ?? null;
  const original = originalPositions.get(attribute);
  const groups = new Int32Array(attribute.count);
  const keys = new Map();
  for (let i = 0; i < attribute.count; i++) {
    const key = `${Math.round(original[i * 3] * 1e5)},${Math.round(original[i * 3 + 1] * 1e5)},${Math.round(original[i * 3 + 2] * 1e5)}`;
    let group = keys.get(key);
    if (group === undefined) { group = keys.size; keys.set(key, group); }
    groups[i] = group;
  }
  const triangles = [];
  for (const section of sections) {
    const index = section.geometry.index;
    if (!index) continue;
    for (let i = 0; i + 2 < index.count; i += 3) triangles.push(index.getX(i), index.getX(i + 1), index.getX(i + 2));
  }
  const copy = (source, size) => {
    const values = new Float32Array(source.count * size);
    for (let i = 0; i < source.count; i++) {
      values[i * size] = source.getX(i); values[i * size + 1] = source.getY(i); values[i * size + 2] = source.getZ(i);
      if (size === 4) values[i * size + 3] = source.getW(i);
    }
    return values;
  };
  const shading = { normal, tangent, groups, groupCount: keys.size, triangles: Uint32Array.from(triangles),
    normals: copy(normal, 3), tangents: tangent ? copy(tangent, 4) : null };
  shading.oldSurface = surfaceDirections(shading, original);
  return shading;
}

function surfaceDirections(shading, positions) {
  const sums = new Float32Array(shading.groupCount * 3);
  const { triangles, groups } = shading;
  for (let t = 0; t < triangles.length; t += 3) {
    const a = triangles[t] * 3, b = triangles[t + 1] * 3, c = triangles[t + 2] * 3;
    const ux = positions[b] - positions[a], uy = positions[b + 1] - positions[a + 1], uz = positions[b + 2] - positions[a + 2];
    const vx = positions[c] - positions[a], vy = positions[c + 1] - positions[a + 1], vz = positions[c + 2] - positions[a + 2];
    const nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
    for (const corner of [triangles[t], triangles[t + 1], triangles[t + 2]]) {
      const g = groups[corner] * 3;
      sums[g] += nx; sums[g + 1] += ny; sums[g + 2] += nz;
    }
  }
  return sums;
}

const turnFrom = new THREE.Vector3(), turnTo = new THREE.Vector3(), turnVector = new THREE.Vector3();
const turnQuaternion = new THREE.Quaternion(), identity = new THREE.Quaternion();

function turnNormals(shading, positions) {
  const newSurface = surfaceDirections(shading, positions);
  const { oldSurface, groups, normal, tangent, normals, tangents } = shading;
  const turns = new Array(shading.groupCount);
  for (let i = 0; i < normal.count; i++) {
    const g = groups[i];
    let turn = turns[g];
    if (turn === undefined) {
      turnFrom.set(oldSurface[g * 3], oldSurface[g * 3 + 1], oldSurface[g * 3 + 2]);
      turnTo.set(newSurface[g * 3], newSurface[g * 3 + 1], newSurface[g * 3 + 2]);
      turn = null;
      if (turnFrom.lengthSq() > 1e-20 && turnTo.lengthSq() > 1e-20) {
        turnFrom.normalize(); turnTo.normalize();
        const dot = turnFrom.dot(turnTo);
        // As when saving: folded faces stay as they were and no turn exceeds 45 degrees.
        if (dot >= 0 && dot < 0.999999) {
          turn = new THREE.Quaternion().setFromUnitVectors(turnFrom, turnTo);
          const angle = Math.acos(Math.min(1, dot));
          if (angle > Math.PI / 4) turn.slerpQuaternions(identity, turn.clone(), (Math.PI / 4) / angle);
        }
      }
      turns[g] = turn;
    }
    if (turn) turnVector.set(normals[i * 3], normals[i * 3 + 1], normals[i * 3 + 2]).applyQuaternion(turn).normalize();
    else turnVector.set(normals[i * 3], normals[i * 3 + 1], normals[i * 3 + 2]);
    normal.setXYZ(i, turnVector.x, turnVector.y, turnVector.z);
    if (tangent) {
      turnVector.set(tangents[i * 4], tangents[i * 4 + 1], tangents[i * 4 + 2]);
      if (turn) turnVector.applyQuaternion(turn).normalize();
      tangent.setXYZW(i, turnVector.x, turnVector.y, turnVector.z, tangents[i * 4 + 3]);
    }
  }
  for (const attribute of [normal, tangent]) {
    if (!attribute) continue;
    if (attribute.isInterleavedBufferAttribute) attribute.data.needsUpdate = true;
    else attribute.needsUpdate = true;
  }
}

function applyProportions() {
  state.geometryRevision = (state.geometryRevision ?? 0) + 1;
  const bases = proportions.bases;
  for (const { attribute, entry, shading } of proportions.targets) {
    const moved = originalPositions.get(attribute).slice();
    for (const [zone, offset] of Object.entries(entry.zones)) {
      const scale = (proportions.values[zone] ?? 0) / 100;
      if (!scale) continue;
      for (let i = 0; i < moved.length; i++) moved[i] += scale * bases[offset + i];
    }
    for (let i = 0; i < attribute.count; i++) attribute.setXYZ(i, moved[i * 3], moved[i * 3 + 1], moved[i * 3 + 2]);
    if (attribute.isInterleavedBufferAttribute) attribute.data.needsUpdate = true;
    else attribute.needsUpdate = true;
    if (shading) turnNormals(shading, moved);
  }
  requestRender();
  for (const zone of proportions.zones) {
    document.querySelector(`.zone[data-zone="${zone.id}"]`)?.classList.toggle('changed', !!proportions.values[zone.id]);
  }
}

function setZone(id, value, source) {
  const zone = proportions.zones.find((z) => z.id === id);
  if (!zone || Number.isNaN(value)) return;
  value = Math.max(zone.minimum, Math.min(zone.maximum, Math.round(value)));
  proportions.values[id] = value;
  const row = document.querySelector(`.zone[data-zone="${id}"]`);
  if (row && source !== 'range') row.querySelector('input[type=range]').value = value;
  if (row && source !== 'number') row.querySelector('input[type=number]').value = value;
  applyProportions();
  clearTimeout(proportions.timer);
  proportions.timer = setTimeout(sendSliders, 150);
}

let springs = null;
const motionDefaults = { chest: 100, hips: 100, chestStiffness: 100, hipsStiffness: 100, hipsDamping: 100, belly: 0, thighs: 0 };
const response = { ...motionDefaults };
function configureSprings(bindings, values) {
  springs?.reset();
  for (const key of Object.keys(motionDefaults)) response[key] = values?.[key] ?? motionDefaults[key];
  springs = bindings?.length && state.model ? bodyMotion(state.model, bindings, response) : null;
  if (!springs?.channels.size) springs = null;
  $('bodyMotionGroup').hidden = !springs;
  $('bodyPulse').hidden = !springs;
  state.poseRevision = (state.poseRevision ?? 0) + 1;
  requestRender();
}
function pulseBody() {
  $('bodyMotion').checked = true;
  springs?.pulse();
}
$('bodyMotion').addEventListener('change', () => {
  springs?.reset();
  state.poseRevision = (state.poseRevision ?? 0) + 1;
  requestRender();
});
$('bodyPulse').addEventListener('click', pulseBody);

function sendSliders() {
  clearTimeout(proportions.timer);
  post({ type: 'proportionValues', values: proportions.values, response });
}

function springPanel() {
  if (!springs) return '<div class="muted">No supported body springs on these pieces.</div>';
  const rows = [['belly', 'Belly motion'], ['thighs', 'Thigh motion'],
    ['chest', 'Breast response'], ['chestStiffness', 'Breast stiffness'],
    ['hips', 'Hip response'], ['hipsStiffness', 'Hip stiffness'], ['hipsDamping', 'Hip damping']]
    .filter(([key]) => springs.channels.has(key.replace(/Stiffness|Damping/, '')))
    .map(([key, title]) => `<div class="zone ${response[key] !== motionDefaults[key] ? 'changed' : ''}" data-response="${key}">
      <label for="response-${key}">${title} (%)</label>
      <input type="number" min="${motionDefaults[key] / 2}" max="200" value="${response[key]}" aria-label="${title} percent">
      <input type="range" id="response-${key}" min="${motionDefaults[key] / 2}" max="200" value="${response[key]}">
    </div>`);
  return `<details class="zoneGroup" data-group="Body motion" ${proportions.openGroups?.has('Body motion') === false ? '' : 'open'}>
    <summary>Body motion</summary>
    ${springs.channels.has('belly') ? '<div class="muted">Belly and thigh motion add joints to compatible pieces. 0% turns a region off. 100% uses the reference motion.</div>' : ''}
    <div class="muted">Shared across compatible outfits and classes. Higher response increases travel and softens the spring. Stiffness adjusts its return speed. Damping reduces bounce.</div>
    ${rows.join('')}
    <div class="proportionActions"><button id="pulse">Test motion</button><span class="muted">Approximate spring preview</span></div>
  </details>`;
}

function renderProportions() {
  const message = proportions.message;
  const used = new Set(proportions.layout.flatMap((e) => Object.keys(e.zones)));
  let html = `<h3>${escapeHtml(message.bodyName)}</h3>
    <div class="muted">${escapeHtml(message.pieces.join(', '))}</div>
    <div class="row muted" style="cursor:default">Percent change from the game's shape. Double-click a name to reset it.
      Heights and limb lengths stay as they are: the game's skeleton sets them.</div>
    <label class="row" title="Skirts, capes, coat tails, sashes and drapes hang from bones of their own. When ticked they move with the body surface nearest to them. Tight clothing always follows the body.">
      <input type="checkbox" id="looseClothing" ${message.loose ? 'checked' : ''}> Loose clothing follows the body
      <span class="muted">${message.looseVertices ? `(${message.looseVertices.toLocaleString()} loose vertices)` : '(none in this outfit)'}</span></label>
    <label class="row" title="Hair hangs from bones of its own. When ticked it moves with the body surface nearest to it, so the body does not grow through it.">
      <input type="checkbox" id="hairFollows" ${message.hair ? 'checked' : ''}> Hair follows the body
      <span class="muted">${message.hairVertices ? `(${message.hairVertices.toLocaleString()} hair vertices)` : '(no hair in these pieces)'}</span></label>
    <div class="proportionActions"><button id="proportionReset">Reset all</button></div>
    ${springPanel()}`;
  // Sliders come in groups (arms, breasts or chest, waist, hips, legs); each group folds away.
  let group = null;
  for (const zone of proportions.zones) {
    if (zone.group !== group) {
      if (group !== null) html += '</details>';
      group = zone.group;
      const open = proportions.openGroups?.has(group) ?? true;
      html += `<details class="zoneGroup" data-group="${escapeHtml(group)}" ${open ? 'open' : ''}><summary>${escapeHtml(group)}</summary>`;
    }
    const value = proportions.values[zone.id] ?? 0;
    const unused = !used.has(zone.id);
    html += `<div class="zone ${unused ? 'unused' : ''}" data-zone="${zone.id}" title="${escapeHtml(zone.description)}">
      <label for="zone-${zone.id}">${escapeHtml(zone.label)}</label>
      <input type="number" min="${zone.minimum}" max="${zone.maximum}" step="1" value="${value}" aria-label="${escapeHtml(zone.label)} percent">
      <input type="range" id="zone-${zone.id}" min="${zone.minimum}" max="${zone.maximum}" step="1" value="${value}">
      ${unused ? '<span class="muted">Not part of these pieces</span>' : ''}
    </div>`;
  }
  if (group !== null) html += '</details>';
  const tab = $('tab-proportions');
  tab.innerHTML = html;
  $('pulse')?.addEventListener('click', pulseBody);
  tab.querySelectorAll('[data-response]').forEach(row => {
    const key = row.dataset.response;
    function update(value) {
      const next = Math.max(motionDefaults[key] / 2, Math.min(200, Math.round(value)));
      if (Number.isFinite(next)) response[key] = next;
      row.querySelectorAll('input').forEach(input => { input.value = response[key]; });
      row.classList.toggle('changed', response[key] !== motionDefaults[key]);
      sendSliders();
    }
    row.querySelector('input[type=range]').addEventListener('input', e => update(e.target.valueAsNumber));
    row.querySelector('input[type=number]').addEventListener('change', e => update(e.target.valueAsNumber));
    row.querySelector('label').addEventListener('dblclick', () => update(motionDefaults[key]));
  });
  tab.querySelectorAll('.zone[data-zone]').forEach((row) => {
    const id = row.dataset.zone;
    row.querySelector('input[type=range]').addEventListener('input', (e) => setZone(id, Number(e.target.value), 'range'));
    row.querySelector('input[type=number]').addEventListener('change', (e) => setZone(id, Number(e.target.value), 'number'));
    row.querySelector('label').addEventListener('dblclick', () => setZone(id, 0));
  });
  tab.querySelectorAll('.zoneGroup').forEach((details) => details.addEventListener('toggle', () => {
    proportions.openGroups ??= new Set(['Body motion', ...proportions.zones.map((z) => z.group)]);
    if (details.open) proportions.openGroups.add(details.dataset.group);
    else proportions.openGroups.delete(details.dataset.group);
  }));
  $('looseClothing').addEventListener('change', (e) => post({ type: 'proportionLoose', value: e.target.checked }));
  $('hairFollows').addEventListener('change', (e) => post({ type: 'proportionHair', value: e.target.checked }));
  $('proportionReset').addEventListener('click', () => {
    Object.assign(response, motionDefaults);
    springs?.reset();
    state.poseRevision = (state.poseRevision ?? 0) + 1;
    for (const zone of proportions.zones) proportions.values[zone.id] = 0;
    renderProportions();
    applyProportions();
    sendSliders();
  });
}

host?.addEventListener('message', (event) => {
  if (event.data?.type === 'setProportionValues' && proportions.message) {
    clearTimeout(proportions.timer);
    for (const key of Object.keys(motionDefaults)) response[key] = event.data.response?.[key] ?? motionDefaults[key];
    springs?.reset();
    state.poseRevision = (state.poseRevision ?? 0) + 1;
    proportions.values = { ...event.data.values };
    proportions.message.values = proportions.values;
    renderProportions();
    applyProportions();
    return;
  }
  if (event.data?.type === 'proportions') {
    setProportions(event.data).catch((error) => { $('statusbar').textContent = `Could not prepare the sliders: ${error.message}`; });
  }
});
window.arkiveProportions = { proportions, setZone };

// Animation preview: plays the character's own game animations (prepared by Arkive from its AnimSet) on every
// skeleton in the view, so clipping shows in motion. Rest pose puts every bone back where the mesh binds it.
// UModel may export a bone with a different resting frame from the one the mesh binds, so each
// bone carries a fixed correction C = inverse(UModel rest world) * mesh rest world, and a key's local transform L
// becomes inverse(C of parent) * L * C. At rest that gives the mesh's own pose; in motion the bone turns as in game.
const animation = { base: '', list: [], clip: null, playing: true, time: 0, speed: 1, rest: null, last: 0, restPose: null, restUrl: '' };

// The character's bones by name. A weapon the skill preview put in the character's hand has its own skeleton (its
// bone names can repeat the body's), so it is left out unless asked for.
function animationBones(includeAttached = false) {
  const byName = new Map();
  const visit = (object, inAttached) => {
    const here = inAttached || !!object.userData.attached;
    if (object.isBone && (!here || includeAttached)) {
      const name = object.name.replace(/__ARKIVE_\d+$/, '').toLowerCase();
      if (!byName.has(name)) byName.set(name, []);
      byName.get(name).push(object);
    }
    for (const child of object.children) visit(child, here);
  };
  if (state.model) visit(state.model, false);
  return byName;
}

function rememberRestPose() {
  if (animation.rest) return;
  animation.rest = [];
  state.model?.traverse((object) => {
    if (object.isBone) animation.rest.push([object, object.quaternion.clone(), object.position.clone(), object.scale.clone()]);
  });
  animation.restPlace = new Map(animation.rest.map(([bone, , position]) => [bone, position]));
  // Corrections per bone object, from the mesh's rest locals and UModel's rest locals (by bone name).
  const local = new Map(), umodel = new Map();
  for (const [bone, quaternion, position, scale] of animation.rest) {
    local.set(bone, new THREE.Matrix4().compose(position, quaternion, scale));
    // A part with animations of its own (a boss's coffin) is keyed from its own mesh's rest, not the body's.
    const key = bone.userData.ownRest ? null : animation.restPose?.[bone.name.replace(/__ARKIVE_\d+$/, '')];
    umodel.set(bone, key
      ? new THREE.Matrix4().compose(new THREE.Vector3(key[4], key[5], key[6]), new THREE.Quaternion(key[0], key[1], key[2], key[3]).normalize(), new THREE.Vector3(1, 1, 1))
      : local.get(bone));
  }
  const meshWorld = new Map(), umodelWorld = new Map();
  const worldOf = (bone, locals, cache) => {
    if (cache.has(bone)) return cache.get(bone);
    const parent = bone.parent?.isBone && locals.has(bone.parent) ? worldOf(bone.parent, locals, cache) : null;
    const world = parent ? parent.clone().multiply(locals.get(bone)) : locals.get(bone).clone();
    cache.set(bone, world);
    return world;
  };
  animation.correction = new Map();
  animation.correctionInverse = new Map();
  for (const [bone] of animation.rest) {
    const correction = worldOf(bone, umodel, umodelWorld).clone().invert().multiply(worldOf(bone, local, meshWorld));
    animation.correction.set(bone, correction);
    animation.correctionInverse.set(bone, correction.clone().invert());
  }
}

let motion = null;
function resetMotion() {
  springs?.reset();
  motion?.solver.restore();
  motion = null;
}

function restorePose() {
  resetMotion();
  state.poseRevision = (state.poseRevision ?? 0) + 1;
  for (const [bone, quaternion, position, scale] of animation.rest ?? []) { bone.quaternion.copy(quaternion); bone.position.copy(position); bone.scale.copy(scale); }
  requestRender();
}

function parseClip(buffer, info) {
  const view = new DataView(buffer);
  const frames = view.getInt32(0, true), count = view.getInt32(4, true);
  let offset = 8;
  const tracks = [];
  for (let b = 0; b < count; b++) {
    const flags = view.getUint8(offset); offset += 1;
    const rotations = flags & 1 ? frames : 1;
    const rotation = new Float32Array(rotations * 4);
    for (let i = 0; i < rotations * 4; i++) { rotation[i] = view.getInt16(offset, true) / 32767; offset += 2; }
    const positions = flags & 2 ? frames : 1;
    const position = new Float32Array(positions * 3);
    for (let i = 0; i < positions * 3; i++) { position[i] = view.getFloat32(offset, true); offset += 4; }
    tracks.push({ rotation, position, rotations, positions });
  }
  return { name: info.name, frames, rate: info.rate || 30, tracks };
}

const poseA = new THREE.Quaternion(), poseB = new THREE.Quaternion();
const poseKey = new THREE.Matrix4(), poseLocal = new THREE.Matrix4(), poseOne = new THREE.Vector3(1, 1, 1), posePosition = new THREE.Vector3();
const identityMatrix = new THREE.Matrix4();

function poseAt(time, playback = false, elapsed = 0) {
  springs?.restore();
  // Hair/cloth is optional. Its solver being absent must not reset the body springs every frame.
  if (!playback || (motion && (motion.clip !== animation.clip || motion.root !== state.model))) resetMotion();
  else motion?.solver.restore();
  if (!window.arkiveSkills?.player.playing || animation.inspector) state.poseRevision = (state.poseRevision ?? 0) + 1;
  poseClip(animation.clip, time);
  if (playback && state.model && animation.clip && $('secondaryMotion').checked) {
    motion ??= { clip: animation.clip, root: state.model, solver: secondaryMotion(state.model, animation.clip) };
    motion.solver.step(time);
  }
  if (springs && playback && elapsed > 0 && $('bodyMotion').checked) springs.step(elapsed);
}

function poseClip(clip, time, historical = false) {
  if (!clip) return;
  const manual = !historical && clip === animation.clip && !skillAnimation.saved;
  const position = manual && !animation.playing && animation.scrub != null
    ? animation.scrub : (time * clip.rate) % Math.max(1, clip.frames - 1);
  const frame = Math.floor(position), next = Math.min(frame + 1, clip.frames - 1), blend = position - frame;
  if (manual && (animation.inspector || !animation.playing) && animation.lastFrame !== frame) {
    animation.lastFrame = frame;
    $('motionFrame').value = frame;
    $('motionFrameLabel').textContent = `${frame + 1} / ${clip.frames}`;
  }
  for (const [index, track] of clip.tracks.entries()) {
    const bones = clip.bones[index];
    if (!bones) continue;
    const r = track.rotation, p = track.position;
    const a = track.rotations > 1 ? frame : 0, b = track.rotations > 1 ? next : 0;
    poseA.set(r[a * 4], r[a * 4 + 1], r[a * 4 + 2], r[a * 4 + 3]).normalize();
    poseB.set(r[b * 4], r[b * 4 + 1], r[b * 4 + 2], r[b * 4 + 3]).normalize();
    poseA.slerp(poseB, blend);
    const pa = track.positions > 1 ? frame : 0, pb = track.positions > 1 ? next : 0;
    const x = p[pa * 3] + (p[pb * 3] - p[pa * 3]) * blend;
    const y = p[pa * 3 + 1] + (p[pb * 3 + 1] - p[pa * 3 + 1]) * blend;
    const z = p[pa * 3 + 2] + (p[pb * 3 + 2] - p[pa * 3 + 2]) * blend;
    poseKey.compose(posePosition.set(x, y, z), poseA, poseOne);
    for (const bone of bones) {
      const parent = bone.parent?.isBone ? animation.correctionInverse.get(bone.parent) ?? identityMatrix : identityMatrix;
      poseLocal.copy(parent).multiply(poseKey).multiply(animation.correction.get(bone) ?? identityMatrix);
      poseLocal.decompose(bone.position, bone.quaternion, bone.scale);
    }
  }
  requestRender();
}

function animationTick(now) {
  const dt = animation.last ? (now - animation.last) / 1000 : 0;
  if (animation.clip && animation.playing) {
    const delta = animation.last ? Math.min(0.1, (now - animation.last) / 1000) : 0;
    animation.time += delta * animation.speed;
    if (!window.arkiveSkills?.player.data?.fullAction || !window.arkiveSkills.player.playing)
      poseAt(animation.time, true, delta * animation.speed);
  } else if (springs?.pulsing && !window.arkiveSkills?.player.playing) {
    springs.restore();
    springs.step(dt);
    if (!springs.pulsing) springs.reset();
    state.poseRevision = (state.poseRevision ?? 0) + 1;
    requestRender();
  }
  animation.last = now;
  requestAnimationFrame(animationTick);
}
requestAnimationFrame(animationTick);

async function playAnimation(file) {
  const request = animation.pending = (animation.pending ?? 0) + 1;
  const info = animation.list.find((item) => item.file === file);
  $('motionFrame').hidden = !(info && animation.inspector);
  $('motionFrameLabel').hidden = !info || (!animation.inspector && animation.playing);
  if (!info) {
    animation.clip = null;
    restorePose();
    $('animationStatus').textContent = '';
    return;
  }
  $('animationStatus').textContent = `Loading ${info.name}…`;
  if (!animation.restPose && animation.restUrl) {
    const rest = await (await fetch(animation.restUrl)).json();
    if (animation.pending !== request) return;
    animation.restPose = rest;
    animation.rest = null;
  }
  resetMotion();
  const clip = parseClip(await (await fetch(animation.base + file)).arrayBuffer(), info);
  if (animation.pending !== request) return;
  rememberRestPose();
  const byName = animationBones();
  clip.bones = (animation.bones ?? []).map((name) => byName.get(name.toLowerCase()) ?? null);
  animation.clip = clip;
  animation.lastFrame = -1;
  if (!animation.inspector) {
    animation.time = 0;
    animation.scrub = null;
  } else {
    $('motionFrame').max = clip.frames - 1;
    // Keep the paused comparison on the same key, even on a shorter replacement.
    if (animation.scrub != null) {
      animation.scrub = Math.min(animation.scrub, clip.frames - 1);
      animation.time = animation.scrub / clip.rate;
    }
  }
  $('animationStatus').textContent = `${animation.inspector ? info.group + ' · ' : ''}${info.frames} frames · ${((info.frames - 1) / (info.rate || 30)).toFixed(2)} s`;
  poseAt(animation.time);
}

function resetAnimation() {
  animation.pending = (animation.pending ?? 0) + 1;
  animation.inspector = false;
  animation.scrub = null;
  $('compareMotion').hidden = $('motionFrame').hidden = $('motionFrameLabel').hidden = true;
  resetMotion();
  animation.clip = null;
  animation.rest = null;
  animation.time = 0;
}

function showAnimations(message) {
  animation.inspector = !!message.initialFile;
  $('compareMotion').hidden = !animation.inspector || message.animations.length !== 2;
  animation.base = message.baseUrl;
  animation.list = message.animations;
  animation.bones = message.bones;
  if (animation.restUrl !== (message.restPose ?? '')) { animation.restPose = null; animation.rest = null; }
  animation.restUrl = message.restPose ?? '';
  const select = $('animationSelect');
  const groups = new Map();
  for (const item of message.animations) {
    if (!groups.has(item.group)) groups.set(item.group, []);
    groups.get(item.group).push(item);
  }
  select.innerHTML = '<option value="">Rest pose</option>' + [...groups].map(([group, items]) =>
    `<optgroup label="${escapeHtml(group)}">${items.map((item) =>
      `<option value="${escapeHtml(item.file)}">${escapeHtml(item.name)}</option>`).join('')}</optgroup>`).join('');
  $('animationGroup').hidden = false;
  $('animationStatus').textContent = `${message.animations.length} animations`;
  const remembered = message.initialFile
    ? message.animations.find((item) => item.file === message.initialFile)
    : preferences.remember && preferences.saved.animation
    ? message.animations.find((item) => item.name === preferences.saved.animation) : null;
  if (remembered) {
    select.value = remembered.file;
    playAnimation(remembered.file).catch((error) => { $('animationStatus').textContent = `Could not play it: ${error.message}`; });
  }
}

$('compareMotion').addEventListener('click', () => {
  const select = $('animationSelect');
  select.value = animation.list.find(item => item.file !== select.value).file;
  select.dispatchEvent(new Event('change'));
});
function seekFrame(frame) {
  animation.playing = false;
  $('animationPlay').textContent = 'Play';
  $('motionFrameLabel').hidden = false;
  animation.scrub = Math.max(0, Math.min(frame, animation.clip.frames - 1));
  animation.time = animation.scrub / animation.clip.rate;
  poseAt(animation.time);
}

function stepAnimation(direction) {
  if (skillAnimation.saved) return skillPreview.step(direction);
  const clip = animation.clip;
  if (!clip || animation.playing) return false;
  const position = animation.scrub ?? (animation.time * clip.rate) % Math.max(1, clip.frames - 1);
  seekFrame(adjacentFrame(position, direction));
  return true;
}

$('motionFrame').addEventListener('input', () => {
  if (animation.inspector && animation.clip && !skillAnimation.saved) seekFrame(Number($('motionFrame').value));
});
$('animationSelect').addEventListener('change', (e) => {
  savePreferences({ animation: animation.list.find((item) => item.file === e.target.value)?.name ?? '' });
  playAnimation(e.target.value).catch((error) => {
    $('animationStatus').textContent = `Could not play it: ${error.message}`;
  });
});
$('animationPlay').addEventListener('click', () => {
  if (skillAnimation.saved) { skillPreview.togglePause(); return; }
  animation.scrub = null;
  animation.playing = !animation.playing;
  $('motionFrameLabel').hidden = !animation.inspector && animation.playing;
  if (!animation.playing && animation.clip) {
    const clip = animation.clip;
    const frame = Math.floor((animation.time * clip.rate) % Math.max(1, clip.frames - 1));
    $('motionFrameLabel').textContent = `${frame + 1} / ${clip.frames}`;
    animation.lastFrame = frame;
  }
  $('animationPlay').textContent = animation.playing ? 'Pause' : 'Play';
});
$('secondaryMotion').addEventListener('change', () => {
  resetMotion();
  state.poseRevision = (state.poseRevision ?? 0) + 1;
  requestRender();
});
$('animationSpeed').addEventListener('change', (e) => {
  animation.speed = Number(e.target.value);
  savePreferences({ animationSpeed: animation.speed });
});

host?.addEventListener('message', (event) => {
  const message = event.data;
  if (message?.type === 'animations') showAnimations(message);
  if (message?.type === 'animationsStatus') {
    $('animationGroup').hidden = !message.text && !animation.list.length;
    if (!animation.list.length) $('animationStatus').textContent = message.text;
  }
});
window.arkiveAnimation = { animation, playAnimation, poseAt };

// The skill preview plays clips from the class's skill animations instead of the chosen animation, which comes back
// when the skill stops.
async function loadSkillClip(baseUrl, bones, info) {
  if (!animation.restPose && animation.restUrl) {
    animation.restPose = await (await fetch(animation.restUrl)).json();
    animation.rest = null;
  }
  const clip = parseClip(await (await fetch(baseUrl + info.file)).arrayBuffer(), info);
  rememberRestPose();
  const byName = animationBones();
  clip.bones = bones.map((name) => byName.get(name.toLowerCase()) ?? null);
  const bound = clip.bones.filter(Boolean).length;
  if (!bound || (bound === 1 && byName.size > 1 && bones.length > 1)) return null;
  return clip;
}

// A clip for a part the skill preview attached to the character and that has animations of its own: its tracks
// drive the part's own bones.
async function loadPartClip(baseUrl, bones, info, part) {
  const clip = parseClip(await (await fetch(baseUrl + info.file)).arrayBuffer(), info);
  const byName = new Map();
  let marked = false;
  part.traverse((object) => {
    if (!object.isBone) return;
    marked ||= !object.userData.ownRest;
    object.userData.ownRest = true;
    const name = object.name.replace(/__ARKIVE_\d+$/, '').toLowerCase();
    if (!byName.has(name)) byName.set(name, []);
    byName.get(name).push(object);
  });
  // The corrections are worked out again so the part's bones get their own.
  if (marked) {
    restorePose();
    animation.rest = null;
  }
  rememberRestPose();
  clip.bones = bones.map((name) => byName.get(name.toLowerCase()) ?? null);
  return clip;
}

const skillAnimation = { saved: null };
const modelPreview = { warm: true, effects: [], get time() { return animation.time; } };
const effectPreview = embeddedHost ? null : createEffectPreview($('skillNative'), host, () => window);
const skillCue = new THREE.Vector4(0, 0, 0, 0);
const skillPreview = createSkillPreview({
  flash: skillCue,
  world, $, post, requestRender, socketOffset, renderer, camera,
  awaitingNative: () => embeddedHost?.awaitingNative ?? effectPreview?.awaiting,
  poseUpdated: embeddedHost?.poseUpdated,
  ground: () => grid.position.y,
  surface: () => window.arkiveViewer?.arenaSurface,
  model: () => state.model,
  scene: () => state.scene,
  animation: {
    actionTime() {
      const clip = animation.clip;
      if (!animation.inspector || !clip) return null;
      return animation.scrub != null && !animation.playing ? animation.scrub / clip.rate :
        animation.time % (Math.max(1, clip.frames - 1) / clip.rate);
    },
    actionPose(time, final) {
      if (!animation.clip) return;
      if (final) {
        const elapsed = time - (skillAnimation.lastTime ?? time);
        if (elapsed < 0) resetMotion();
        poseAt(time, animation.playing, elapsed);
        skillAnimation.lastTime = time;
      } else poseClip(animation.clip, time, true);
    },
    load: loadSkillClip,
    loadPart: loadPartClip,
    posePart: poseClip,
    // True while an animation keeps a bone at its parent's very middle though the mesh binds it elsewhere: how the
    // game's animations put away a part an attack does not use (a boss's coffin).
    parked: (bone) => bone.position.lengthSq() < 1e-6 && (animation.restPlace?.get(bone)?.lengthSq() ?? 0) > 1e-4,
    begin() {
      skillAnimation.saved = { clip: animation.clip, playing: animation.playing, time: animation.time, scrub: animation.scrub };
      animation.scrub = null;
      $('motionFrameLabel').hidden = true;
      resetMotion();
      animation.playing = false;
    },
    pose(clip, time, dt) {
      animation.clip = clip;
      if (!springs) { poseAt(time); return; }
      // Skills supply their own clock, including intermediate VFX samples.
      // Restore the keyed pose without discarding the preceding spring state.
      springs.restore();
      poseClip(clip, time);
      if (dt > 0 && $('bodyMotion').checked) springs.step(dt);
    },
    resetSprings() { springs?.reset(); skillAnimation.lastTime = null; },
    end() {
      const saved = skillAnimation.saved;
      skillAnimation.saved = null;
      animation.clip = saved?.clip ?? null;
      animation.playing = saved?.playing ?? true;
      animation.time = saved?.time ?? 0;
      animation.scrub = saved?.scrub ?? null;
      animation.lastFrame = -1;
      $('animationPlay').textContent = animation.playing ? 'Pause' : 'Play';
      $('motionFrameLabel').hidden = !animation.clip || (!animation.inspector && animation.playing);
      if (animation.clip) poseAt(animation.time); else restorePose();
    },
  },
});
host?.addEventListener('message', (event) => skillPreview.handle(event.data));

// Game environment lighting: one of the game's own environment cubemaps (the reflections and sky light it uses for
// characters) lights the model and can be shown as the background, with a sun that can be moved, recoloured and
// dimmed. Shift-drag in the view moves the sun. One of the game's skies (lv_dynamicsky: each texture wraps once around
// the horizon, zenith at the top) can be shown behind the model and, optionally, light it.
const lighting = {
  exposure: 0, saturation: 1, bloom: 1,
  environments: [], base: '', name: '', background: false, blur: 0.35, rotation: 0, brightness: 1,
  sunAzimuth: 45, sunElevation: 40, sunIntensity: 1.7, sunColour: '#fff4e6', texture: null, cubes: new Map(), pending: 0,
  skies: [], skyBase: '', sky: '', skyLight: false, skyHorizon: -8, skyTextures: new Map(), skyReady: false,
  // skyAuto: the sky was picked to suit the environment (it follows the environment until one is chosen by hand).
  skyAuto: false, cubeColours: new Map(), target: null, skyMap: null, available: null,
};
// The lighting settings remembered between sessions.
const rememberedLighting = ['name', 'background', 'blur', 'rotation', 'brightness', 'sunAzimuth', 'sunElevation', 'sunIntensity',
  'sunColour', 'sky', 'skyLight', 'skyHorizon', 'skyAuto', 'exposure', 'saturation', 'bloom'];
let pmrem;
const environmentScene = new THREE.Scene();
const environmentMaterial = new THREE.ShaderMaterial({
  side: THREE.BackSide,
  depthWrite: false,
  uniforms: { map: { value: null }, rotation: { value: 0 }, brightness: { value: 1 } },
  vertexShader: 'varying vec3 vDirection; void main() { vDirection = position; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
  fragmentShader: `uniform samplerCube map; uniform float rotation; uniform float brightness; varying vec3 vDirection;
    void main() {
      vec3 d = normalize(vDirection);
      float c = cos(rotation), s = sin(rotation);
      d = vec3(c * d.x - s * d.z, d.y, s * d.x + c * d.z);
      vec4 encoded = textureCube(map, d);
      gl_FragColor = vec4(encoded.rgb * (6.0 * encoded.a * brightness), 1.0);
    }`,
});
environmentScene.add(new THREE.Mesh(new THREE.SphereGeometry(10, 64, 32), environmentMaterial));

const skyScene = new THREE.Scene();
const skyMaterial = new THREE.ShaderMaterial({
  side: THREE.BackSide,
  depthWrite: false,
  uniforms: { map: { value: null }, rotation: { value: 0 }, brightness: { value: 1 }, horizon: { value: 0 }, ground: { value: new THREE.Color(0.3, 0.3, 0.3) } },
  vertexShader: 'varying vec3 vDirection; void main() { vDirection = position; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
  fragmentShader: `uniform sampler2D map; uniform float rotation; uniform float brightness; uniform float horizon; uniform vec3 ground; varying vec3 vDirection;
    void main() {
      vec3 d = normalize(vDirection);
      float c = cos(rotation), s = sin(rotation);
      d = vec3(c * d.x - s * d.z, d.y, s * d.x + c * d.z);
      float elevation = asin(clamp(d.y, -1.0, 1.0));
      float v = clamp((elevation - horizon) / (1.5707963 - horizon), 0.0, 1.0);
      vec3 colour = texture2D(map, vec2(atan(d.z, d.x) / 6.2831853 + 0.5, v)).rgb;
      // Below the sky's horizon (the sky textures stop there): the sky's horizon colour, darkening towards the ground,
      // blended in over a narrow band so the texture's edge does not show.
      vec3 below = ground * mix(0.35, 1.0, clamp(1.0 + (elevation - horizon) * 3.0, 0.0, 1.0));
      colour = mix(below, colour, smoothstep(horizon - 0.01, horizon + 0.08, elevation));
      gl_FragColor = vec4(colour * brightness, 1.0);
    }`,
});
skyScene.add(new THREE.Mesh(new THREE.SphereGeometry(10, 64, 32), skyMaterial));
const skyTarget = new THREE.WebGLCubeRenderTarget(1024);
const skyCamera = new THREE.CubeCamera(0.1, 100, skyTarget);

const lightingPresets = {
  daylight: { label: 'Daylight', name: 'pbr_cubemap_env_00', sunAzimuth: 45, sunElevation: 45, sunIntensity: 1.7, sunColour: '#fff4e6', brightness: 1 },
  overcast: { label: 'Overcast', name: 'pbr_cubemap_env_01', sunAzimuth: 30, sunElevation: 60, sunIntensity: 0.7, sunColour: '#e8eef5', brightness: 1.2 },
  evening: { label: 'Evening', name: 'pbr_cubemap_env_02', sunAzimuth: 110, sunElevation: 12, sunIntensity: 1.4, sunColour: '#ffc58a', brightness: 0.8 },
  interior: { label: 'Interior', name: 'pbr_incubemap_00', sunAzimuth: 20, sunElevation: 55, sunIntensity: 0.9, sunColour: '#ffe9cc', brightness: 1.1 },
};

function cubeFor(name) {
  if (lighting.cubes.has(name)) return Promise.resolve(lighting.cubes.get(name));
  const entry = lighting.environments.find((item) => item.name === name);
  if (!entry) return Promise.resolve(null);
  return new THREE.CubeTextureLoader().setCrossOrigin('anonymous').loadAsync(entry.faces.map(face => lighting.base + face))
    .then(async texture => {
      texture.colorSpace = THREE.SRGBColorSpace;
      await prepareCubePixels(texture, entry.probe && lighting.base + entry.probe);
      lighting.cubes.set(name, texture);
      const colour = cubeColour(texture);
      if (colour) lighting.cubeColours.set(name, colour);
      return texture;
    });
}

// The average colour of a cube map (its faces' pixels), for picking a sky that suits it.
function cubeColour(texture) {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = 8;
  const context = canvas.getContext('2d', { willReadFrequently: true });
  const sum = [0, 0, 0];
  let count = 0;
  for (const image of texture.image ?? []) {
    try {
      context.drawImage(image, 0, 0, 8, 8);
      const data = context.getImageData(0, 0, 8, 8).data;
      for (let i = 0; i < data.length; i += 4) { sum[0] += data[i]; sum[1] += data[i + 1]; sum[2] += data[i + 2]; count++; }
    } catch { /* unreadable face */ }
  }
  return count ? sum.map((value) => value / count / 255) : null;
}

// The game's environment maps and skies are not linked in its files, so a sky is matched to an environment by colour:
// the sky whose horizon is closest in colour to the environment's average.
function skySuiting(name) {
  const colour = lighting.cubeColours.get(name);
  const candidates = lighting.skies.filter((item) => item.colour);
  if (!colour || !candidates.length) return null;
  const distance = (a) => (a[0] - colour[0]) ** 2 + (a[1] - colour[1]) ** 2 + (a[2] - colour[2]) ** 2;
  return candidates.reduce((best, item) => (distance(item.colour) < distance(best.colour) ? item : best)).name;
}

function skyFor(name) {
  if (lighting.skyTextures.has(name)) return Promise.resolve(lighting.skyTextures.get(name));
  const entry = lighting.skies.find((item) => item.name === name);
  if (!entry) return Promise.resolve(null);
  return new Promise((resolve, reject) => {
    const texture = new THREE.TextureLoader().load(lighting.skyBase + entry.file, () => {
      lighting.skyTextures.set(name, texture);
      resolve(texture);
    }, undefined, reject);
    texture.colorSpace = THREE.SRGBColorSpace;
    texture.wrapS = THREE.RepeatWrapping;
    // No mipmaps: the wrap seam would otherwise show as a line.
    texture.generateMipmaps = false;
    texture.minFilter = THREE.LinearFilter;
  });
}

async function rebuildEnvironment() {
  const ticket = ++lighting.pending;
  const status = $('tab-lighting').querySelector('[role="status"]');
  status.textContent = 'Loading environment…';
  try {
    await prepareEnvironment(ticket);
    if (ticket === lighting.pending) status.textContent = '';
  } catch {
    if (ticket !== lighting.pending) return;
    status.textContent = 'Could not load this environment. Select another map or switch to Studio.';
    applyLighting();
    requestRender();
  }
}

async function prepareEnvironment(ticket) {
  const cube = lighting.name ? await cubeFor(lighting.name) : null;
  if (ticket !== lighting.pending) return;
  // A sky picked to suit the environment follows it.
  if (cube && lighting.background && lighting.skyAuto) {
    const suited = skySuiting(lighting.name);
    if (suited && suited !== lighting.sky) {
      lighting.sky = suited;
      renderLighting('input');
    }
  }
  const sky = lighting.sky ? await skyFor(lighting.sky) : null;
  if (ticket !== lighting.pending) return;
  lighting.target?.dispose();
  lighting.skyMap?.dispose();
  lighting.skyMap = lighting.target = null;
  lighting.texture = null;
  lighting.skyReady = false;
  const rotation = THREE.MathUtils.degToRad(lighting.rotation);
  if (sky) {
    const measured = lighting.skies.find((item) => item.name === lighting.sky)?.colour;
    if (measured) skyMaterial.uniforms.ground.value.setRGB(...measured, THREE.SRGBColorSpace);
    skyMaterial.uniforms.map.value = sky;
    skyMaterial.uniforms.rotation.value = rotation;
    skyMaterial.uniforms.brightness.value = lighting.brightness;
    skyMaterial.uniforms.horizon.value = THREE.MathUtils.degToRad(lighting.skyHorizon);
    if (pmrem) skyCamera.update(renderer, skyScene);
    lighting.skyReady = true;
  }
  if (sky && lighting.skyLight) {
    lighting.target = pmrem?.fromScene(skyScene, 0, 0.1, 100);
  } else if (cube) {
    environmentMaterial.uniforms.map.value = cube;
    environmentMaterial.uniforms.rotation.value = rotation;
    environmentMaterial.uniforms.brightness.value = lighting.brightness;
    lighting.target = pmrem?.fromScene(environmentScene, 0, 0.1, 100);
  }
  lighting.skyProbe = sky && environmentProbe(sky, rotation, lighting.brightness,
    skyMaterial.uniforms.horizon.value, skyMaterial.uniforms.ground.value.toArray());
  lighting.probe = sky && lighting.skyLight ? lighting.skyProbe : cube && environmentProbe(cube, rotation, lighting.brightness);
  lighting.texture = lighting.target?.texture ?? null;
  applyLighting();
  requestRender();
}

function sunDirection() {
  const azimuth = THREE.MathUtils.degToRad(lighting.sunAzimuth), elevation = THREE.MathUtils.degToRad(lighting.sunElevation);
  return new THREE.Vector3(Math.cos(elevation) * Math.cos(azimuth), Math.sin(elevation), Math.cos(elevation) * Math.sin(azimuth)).multiplyScalar(5);
}

function applyGameLighting() {
  lights.hemi.visible = lights.fill.visible = lights.rim.visible = lights.head.visible = lights.ambient.visible = false;
  lights.key.visible = lighting.sunIntensity > 0;
  lights.key.intensity = lighting.sunIntensity;
  lights.key.color.set(lighting.sunColour);
  lights.key.position.copy(sunDirection());
  world.environment = lighting.texture ?? environment;
  world.background = lighting.skyReady ? skyTarget.texture : lighting.background && lighting.texture ? lighting.texture : null;
  world.backgroundBlurriness = lighting.blur;
}

function restoreStudioKey() {
  lights.key.intensity = 2.2;
  lights.key.color.set(0xffffff);
  lights.key.position.set(2, 3, 4);
  world.background = null;
}

function saveLightingChoice(other = {}) {
  savePreferences({ ...other, [state.creatorLighting ? 'playerLight' : 'light']: state.light });
}

// Player previews have their own preference. Entering or leaving one must not
// silently change lighting for the next NPC, prop or background.
function configureCreatorLighting(available) {
  if (!!state.creatorLighting === available) return;
  state.creatorLighting = available;
  const menu = $('lightSelect');
  if (available) menu.add(new Option('Creator', 'creator'), 0);
  else menu.querySelector('option[value="creator"]')?.remove();
  const saved = preferences.remember && (available ? preferences.saved.playerLight : preferences.saved.light);
  state.light = [...menu.options].some(option => option.value === saved) ? saved : available ? 'creator' : 'studio';
  menu.value = state.light;
  renderLighting();
  if (state.light === 'game' && (lighting.name || lighting.sky)) rebuildEnvironment();
}

function setLighting(changes, source) {
  Object.assign(lighting, changes);
  if (state.light !== 'game' && Object.keys(changes).some(key => !['exposure', 'saturation', 'bloom'].includes(key))) {
    state.light = 'game';
    $('lightSelect').value = 'game';
  }
  saveLightingChoice({ lighting: Object.fromEntries(rememberedLighting.map((key) => [key, lighting[key]])) });
  renderLighting(source);
  if (['name', 'rotation', 'brightness', 'sky', 'skyLight', 'skyHorizon'].some((key) => key in changes)) rebuildEnvironment();
  else { applyLighting(); requestRender(); }
}

function markLightingPreset() {
  for (const button of $('tab-lighting').querySelectorAll('[data-preset]')) {
    const id = button.dataset.preset;
    const active = state.light === 'game' ? !!lightingPresets[id] &&
      Object.entries(lightingPresets[id]).every(([key, value]) => key === 'label' || lighting[key] === value) : state.light === id;
    button.setAttribute('aria-pressed', String(active));
  }
}

function renderLighting(source) {
  const tab = $('tab-lighting');
  if (source === 'input' && tab.innerHTML) {
    for (const [key, value] of Object.entries(lighting)) {
      for (const input of tab.querySelectorAll(`[data-light="${key}"]`))
        if (document.activeElement !== input) input.type === 'checkbox' ? (input.checked = value) : (input.value = value);
    }
    return;
  }
  const options = ['<option value="">Studio (Arkive)</option>'].concat(lighting.environments.map((item) =>
    `<option value="${escapeHtml(item.name)}" ${item.name === lighting.name ? 'selected' : ''}>${escapeHtml(item.label)}</option>`)).join('');
  const slider = (key, label, min, max, step, unit) => `<div class="zone"><label>${label}</label>
      <input type="number" data-light="${key}" min="${min}" max="${max}" step="${step}" value="${lighting[key]}" aria-label="${label}${unit ? ` (${unit})` : ''}">
      <input type="range" data-light="${key}" min="${min}" max="${max}" step="${step}" value="${lighting[key]}"></div>`;
  tab.innerHTML = `<h3>Lighting</h3>
    <div class="muted">${lighting.environments.length ? 'Game reflection maps with adjustable sun presets, not a specific raid’s lighting.' : lighting.available === false ? 'Game maps unavailable. Check the package index. Studio and sun controls still work.' : 'Preparing the game’s environment maps…'}</div>
    <div class="proportionActions">${Object.entries(lightingPresets).map(([id, preset]) => `<button data-preset="${id}">${preset.label}</button>`).join('')}
      ${state.creatorLighting ? '<button data-preset="creator">Creator</button>' : ''}
      <button data-preset="studio">Studio</button>${embeddedHost ? '<button data-preset="headlight">Headlight</button><button data-preset="flat">Unlit</button>' : ''}</div>
    ${state.creatorLighting ? '<div class="muted">Creator uses the class’s character creation lights with D3D11. WebGL and previous shading use Studio.</div>' : ''}
    <div role="status" class="muted"></div>
    <label class="row"><input type="checkbox" data-legacy-materials ${state.legacyMaterials ? 'checked' : ''}> Compare previous D3D11 shading</label>
    <label class="row">Environment <select data-light="name">${options}</select></label>
    <label class="row"><input type="checkbox" data-light="background" ${lighting.background ? 'checked' : ''}> Show a background</label>
    <div class="muted">The environment maps are small reflection captures; the background is one of the backdrops below.</div>
    <h3>Backdrop</h3>
    <div class="muted">${lighting.skies.length ? 'Panoramic sky textures from the game’s LV_DYNAMICSKY package. They are generic backdrops, not the sky of any particular zone, and not every one wraps cleanly.' : 'The game’s backdrop textures were not found.'}</div>
    <label class="row">Backdrop <select data-light="sky"><option value="">None</option>${lighting.skies.map((item) =>
      `<option value="${escapeHtml(item.name)}" ${item.name === lighting.sky ? 'selected' : ''}>${escapeHtml(item.label)}</option>`).join('')}</select></label>
    <label class="row"><input type="checkbox" data-light="skyLight" ${lighting.skyLight ? 'checked' : ''}> Light the model from the backdrop</label>
    ${slider('skyHorizon', 'Sky horizon', -30, 20, 1, 'degrees')}
    ${slider('blur', 'Background blur', 0, 1, 0.05)}
    ${slider('rotation', 'Rotate environment', 0, 360, 1, 'degrees')}
    ${slider('brightness', 'Environment brightness', 0, 3, 0.05)}
    <h3>Sun</h3>
    <div class="muted">Shift-drag in the view to move the sun.</div>
    ${slider('sunAzimuth', 'Direction', 0, 360, 1, 'degrees')}
    ${slider('sunElevation', 'Height', -10, 90, 1, 'degrees')}
    ${slider('sunIntensity', 'Brightness', 0, 6, 0.05)}
    <label class="row">Colour <input type="color" data-light="sunColour" value="${lighting.sunColour}"></label>
    <h3>D3D11 image adjustments</h3>
    ${slider('exposure', 'Exposure', -3, 3, 0.1, 'EV')}
    ${slider('saturation', 'Saturation', 0, 2, 0.05)}
    ${slider('bloom', 'Bloom', 0, 3, 0.05)}`;
  tab.querySelector('[data-legacy-materials]').addEventListener('change', (event) => {
    state.legacyMaterials = event.target.checked;
    state.lightingRevision = (state.lightingRevision ?? 0) + 1;
    requestRender();
  });
  tab.querySelectorAll('[data-light]').forEach((input) => {
    const key = input.dataset.light;
    const read = () => input.type === 'checkbox' ? input.checked : input.type === 'range' || input.type === 'number' ? Number(input.value) : input.value;
    input.addEventListener(input.type === 'range' || input.type === 'color' ? 'input' : 'change', () => {
      const changes = { [key]: read() };
      // A backdrop reads best sharp; the blur suits the soft environment maps.
      if (key === 'sky' && changes.sky && !lighting.sky) changes.blur = 0;
      // The environment maps are 128-pixel reflection captures: a background shows one of the game's skies instead.
      if (key === 'background' && changes.background && !lighting.sky && lighting.skies.length) {
        changes.sky = (lighting.skies.find((item) => /dynamicskypack01_0[1-3]/.test(item.name)) ?? lighting.skies[0]).name;
        changes.blur = 0;
      }
      if (key === 'background' && !changes.background) changes.sky = '';
      if (key === 'background') changes.skyAuto = !!changes.background;
      if (key === 'sky') {
        changes.skyAuto = false;
        changes.background = !!changes.sky;
      }
      setLighting(changes, 'input');
    });
  });
  markLightingPreset();
  tab.querySelectorAll('[data-preset]').forEach((button) => button.addEventListener('click', () => {
    const id = button.dataset.preset;
    if (['studio', 'creator', 'headlight', 'flat'].includes(id)) {
      state.light = id;
      $('lightSelect').value = id;
      saveLightingChoice();
      restoreStudioKey();
      applyLighting();
      requestRender();
      return;
    }
    const preset = { ...lightingPresets[id] };
    delete preset.label;
    if (!lighting.environments.some((item) => item.name === preset.name)) preset.name = lighting.environments[0]?.name ?? '';
    setLighting(preset);
  }));
}

// Shift-drag moves the sun instead of the camera.
let sunDrag = null;
canvas.addEventListener('pointerdown', (e) => {
  if (!e.shiftKey) return;
  sunDrag = { x: e.clientX, y: e.clientY, azimuth: lighting.sunAzimuth, elevation: lighting.sunElevation };
  controls.enabled = false;
  canvas.setPointerCapture(e.pointerId);
  e.preventDefault();
}, true);
canvas.addEventListener('pointermove', (e) => {
  if (!sunDrag) return;
  setLighting({
    sunAzimuth: (sunDrag.azimuth + (e.clientX - sunDrag.x) * 0.5 + 360) % 360,
    sunElevation: Math.max(-10, Math.min(90, sunDrag.elevation - (e.clientY - sunDrag.y) * 0.3)),
  }, 'input');
});
canvas.addEventListener('pointerup', () => { if (sunDrag) { sunDrag = null; controls.enabled = true; } });

host?.addEventListener('message', (event) => {
  if (event.data?.type !== 'environments') return;
  lighting.environments = event.data.environments;
  lighting.available = lighting.environments.length > 0;
  lighting.base = event.data.baseUrl;
  lighting.skies = event.data.skies ?? [];
  lighting.skyBase = event.data.skyBaseUrl ?? '';
  // A remembered environment or sky that this game version no longer has falls back to none.
  if (lighting.name && !lighting.environments.some((item) => item.name === lighting.name)) lighting.name = '';
  if (lighting.sky && !lighting.skies.some((item) => item.name === lighting.sky)) lighting.sky = '';
  renderLighting();
  if (state.light === 'game' && (lighting.name || lighting.sky)) rebuildEnvironment();
});
renderLighting();
window.arkiveLighting = { lighting, setLighting, rebuildEnvironment };

let arenaTarget, arenaRevision = 0;
async function arenaLighting(name, angle) {
  const revision = ++arenaRevision;
  arenaTarget = null;
  if (!window.arkiveViewer.arena) return;
  const match = lighting.environments.find(item => item.name.toLowerCase() === name?.toLowerCase());
  const cube = await cubeFor(match?.name ?? 'pbr_cubemap_00').catch(() => null);
  if (!cube || revision !== arenaRevision) return;
  arenaTarget = environmentProbe(cube, THREE.MathUtils.degToRad(angle ?? 0));
  state.lightingRevision = (state.lightingRevision ?? 0) + 1;
  requestRender();
}

function nativeLighting() {
  if (window.arkiveViewer.arena) return { target: arenaTarget ?? studio, background: arenaTarget ? 1 : 0 };
  const game = state.light === 'game';
  const target = game && lighting.probe || studio;
  const sky = game && lighting.skyReady;
  return {
    target, sky: sky && !lighting.skyLight ? lighting.skyProbe : null,
    background: sky ? (lighting.skyLight ? 1 : 2) : game && lighting.background && lighting.probe ? 1 : 0,
    blur: lighting.blur,
    grade: [lighting.exposure, lighting.saturation, lighting.bloom],
    sun: lights.key.position.clone().normalize().toArray(),
    colour: lights.key.color.clone().multiplyScalar(lights.key.intensity).toArray(),
  };
}

// Applies the remembered choices once, when the first object loads (the host says by then whether to remember).
function restorePreferences() {
  preferences.restored = true;
  if (!preferences.remember) return;
  const saved = preferences.saved;
  // Set before the model loads, which builds materials and helpers from them.
  for (const [name, value] of Object.entries(saved.toggles ?? {})) {
    if (!(name in state.toggles) || typeof value !== 'boolean') continue;
    state.toggles[name] = value;
    document.querySelector(`[data-toggle="${name}"]`)?.setAttribute('aria-pressed', String(value));
  }
  if (saved.lighting && typeof saved.lighting === 'object')
    for (const key of rememberedLighting) if (typeof saved.lighting[key] === typeof lighting[key]) lighting[key] = saved.lighting[key];
  if ([...$('lightSelect').options].some((option) => option.value === saved.light)) {
    state.light = saved.light;
    $('lightSelect').value = saved.light;
  }
  if ([...$('animationSpeed').options].some((option) => Number(option.value) === saved.animationSpeed)) {
    animation.speed = saved.animationSpeed;
    $('animationSpeed').value = String(saved.animationSpeed);
  }
  renderLighting();
  if (state.light === 'game' && (lighting.name || lighting.sky)) rebuildEnvironment();
}

// Outside Arkive (for development): viewer.html?scene=<url of scene.json>
const sceneUrl = new URLSearchParams(location.search).get('scene');
if (sceneUrl) {
  fetch(sceneUrl).then((r) => r.json()).then((scene) => load({ scene, baseUrl: sceneUrl.replace(/scene\.json$/, '') }));
}
for (const name of Object.keys(state.toggles)) document.querySelector(`[data-toggle="${name}"]`)?.setAttribute('aria-pressed', String(state.toggles[name]));
post({ type: 'ready' });

// Baking: renders each material's colour in texture space (UV set 0) into PNGs for exports.
const coverageMaterial = new THREE.ShaderMaterial({
  uniforms: { ark_bakeTile: bakeTile },
  vertexShader: `#include <common>\n#include <skinning_pars_vertex>\nuniform vec2 ark_bakeTile;\nvoid main() { ${bakePosition} }`,
  fragmentShader: 'void main() { gl_FragColor = vec4(1.0); }',
  side: THREE.DoubleSide,
  depthTest: false,
  depthWrite: false,
});

function bakeSize(info) {
  const plan = state.shading === 'game' && info.gameShader && !info.gameShaderBroken ? info.gameShader : null;
  const urls = plan ? Object.values(plan.samplers) : Object.values(info.textureUrls);
  const sizes = urls.map((url) => state.scene.textures.find((t) => t.url === url)?.width ?? 0);
  const size = Math.max(256, ...sizes);
  return Math.min(2048, 2 ** Math.round(Math.log2(size)));
}

function renderBake(meshes, material, size, lit = false) {
  const target = new THREE.WebGLRenderTarget(size, size, { depthBuffer: false });
  // A lit bake draws in the viewer's own world (its lights and environment) with everything else hidden.
  const bakeScene = lit ? world : new THREE.Scene();
  const hidden = lit ? world.children.filter((child) => child.visible && !child.isLight && child !== camera) : [];
  for (const child of hidden) child.visible = false;
  const proxies = meshes.map((mesh) => {
    const proxy = mesh.isSkinnedMesh ? new THREE.SkinnedMesh(mesh.geometry, material) : new THREE.Mesh(mesh.geometry, material);
    if (mesh.isSkinnedMesh) proxy.bind(mesh.skeleton, mesh.bindMatrix);
    proxy.frustumCulled = false;
    bakeScene.add(proxy);
    return proxy;
  });
  const previousTarget = renderer.getRenderTarget();
  const previousClear = renderer.getClearColor(new THREE.Color());
  const previousAlpha = renderer.getClearAlpha();
  renderer.setRenderTarget(target);
  renderer.setClearColor(0x000000, 0);
  renderer.clear();
  const previousAutoClear = renderer.autoClear;
  renderer.autoClear = false;
  // One pass per UV tile around 0..1; triangles of the other tiles fall outside the target.
  for (const x of [0, -1, 1]) {
    for (const y of [0, -1, 1]) {
      bakeTile.value.set(x, y);
      renderer.render(bakeScene, camera);
    }
  }
  bakeTile.value.set(0, 0);
  renderer.autoClear = previousAutoClear;
  const pixels = new Uint8Array(size * size * 4);
  renderer.readRenderTargetPixels(target, 0, 0, size, size, pixels);
  renderer.setRenderTarget(previousTarget);
  renderer.setClearColor(previousClear, previousAlpha);
  target.dispose();
  for (const proxy of proxies) bakeScene.remove(proxy);
  for (const child of hidden) child.visible = true;
  return pixels;
}

// Pads UV islands outwards so mip-mapping and filtering never sample the empty background.
function dilate(pixels, coverage, size, passes) {
  let covered = new Uint8Array(size * size);
  const stride = coverage.length === covered.length ? 1 : 4;
  for (let i = 0; i < covered.length; i++) covered[i] = coverage[i * stride] > 0 ? 1 : 0;
  for (let pass = 0; pass < passes; pass++) {
    const next = covered.slice();
    for (let y = 0; y < size; y++) {
      for (let x = 0; x < size; x++) {
        const i = y * size + x;
        if (covered[i]) continue;
        let r = 0, g = 0, b = 0, n = 0;
        for (let dy = -1; dy <= 1; dy++) {
          const yy = y + dy;
          if (yy < 0 || yy >= size) continue;
          for (let dx = -1; dx <= 1; dx++) {
            const xx = x + dx;
            if (xx < 0 || xx >= size || !covered[yy * size + xx]) continue;
            const j = (yy * size + xx) * 4;
            r += pixels[j]; g += pixels[j + 1]; b += pixels[j + 2]; n++;
          }
        }
        if (!n) continue;
        const k = i * 4;
        pixels[k] = r / n; pixels[k + 1] = g / n; pixels[k + 2] = b / n;
        next[i] = 1;
      }
    }
    covered = next;
  }
}

function encodePng(pixels, size) {
  const canvas = document.createElement('canvas');
  canvas.width = canvas.height = size;
  const context = canvas.getContext('2d');
  const image = context.createImageData(size, size);
  // Render-target rows run bottom-up; images run top-down.
  for (let y = 0; y < size; y++) image.data.set(pixels.subarray((size - 1 - y) * size * 4, (size - y) * size * 4), y * size * 4);
  context.putImageData(image, 0, 0);
  return canvas.toDataURL('image/png');
}

/// The material's normal map as a PNG for Blender, whose normal maps are OpenGL-style (green up).
async function bakeNormal(info) {
  const parameter = info.recipe?.normalTextureParameter;
  const url = parameter && info.textureUrls[parameter];
  if (!url) return null;
  const image = new Image();
  image.crossOrigin = 'anonymous';
  image.src = state.base + url;
  await image.decode();
  const canvas = document.createElement('canvas');
  canvas.width = image.naturalWidth;
  canvas.height = image.naturalHeight;
  const context = canvas.getContext('2d');
  context.drawImage(image, 0, 0);
  if (info.recipe.flipNormalGreen) {
    const pixels = context.getImageData(0, 0, canvas.width, canvas.height);
    for (let i = 1; i < pixels.data.length; i += 4) pixels.data[i] = 255 - pixels.data[i];
    context.putImageData(pixels, 0, 0);
  }
  return canvas.toDataURL('image/png');
}

async function bakeTextures(requestId, kind = 'colour') {
  const lit = kind === 'lit';
  const lod = Math.min(...state.lods.keys());
  const bySlot = new Map();
  for (const mesh of state.lods.get(lod) ?? []) {
    const slot = slotOf(mesh);
    if (!bySlot.has(slot)) bySlot.set(slot, []);
    bySlot.get(slot).push(mesh);
  }
  let count = 0;
  for (const [slot, meshes] of bySlot) {
    const info = state.scene.materials[slot];
    if (!info || !meshes.some((mesh) => mesh.geometry.attributes.uv)) continue;
    const game = state.shading === 'game' && info.gameShader && !info.gameShaderBroken ? info.gameShader : null;
    const size = bakeSize(info);
    let colour, coverage;
    if (effectPreview && host) {
      try {
        const output = lit ? 4 : kind === 'surface' ? 3 : 2;
        ({ pixels: colour, coverage } = await effectPreview.capture(window.arkiveViewer, modelPreview, output, slot, size, lod));
        window.arkiveViewer.lastExport = 'D3D11 · ' + kind;
      } catch (error) { window.arkiveViewer.lastExport = 'WebGL · ' + error.message; }
    }
    if (!colour) {
      const material = recipeMaterial(info, info.recipe, game, kind === 'colour' ? true : kind);
      colour = renderBake(meshes, material, size, lit);
      coverage = renderBake(meshes, coverageMaterial, size);
      material.dispose();
    }
    dilate(colour, coverage, size, 8);
    const normalDataUrl = await bakeNormal(info).catch(() => null);
    post({ type: 'baked', requestId, slot, material: info.reference ?? info.name, name: info.name, source: game ? 'game shader' : info.recipe.familyId,
      size, dataUrl: encodePng(colour, size), normalDataUrl });
    count++;
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
  post({ type: 'bakeDone', requestId, count });
}

host?.addEventListener('message', (event) => {
  if (event.data?.type === 'bake') bakeTextures(event.data.requestId, event.data.kind ?? 'colour').catch((error) => post({ type: 'bakeDone', requestId: event.data.requestId, count: 0, error: String(error) }));
});

// Diagnostics handle for Arkive's host and tests.
window.arkiveViewer = {
  state,
  grid,
  nativeLighting,
  arenaLighting,
  backdrop: effectsPass.backdrop,
  renderer,
  camera,
  readEffectInputs: (width, height, colour, live) => effectsPass.readInputs(world, camera, width, height, colour, live),
  controls,
  requestRender,
  // Automated check: renders each material alone from the front and reports its pixel statistics
  // (share of near-white and near-black pixels, mean colour) and shader compile errors.
  materialStats: () => {
    focus();
    const gl = renderer.getContext();
    const width = gl.drawingBufferWidth, height = gl.drawingBufferHeight;
    const pixels = new Uint8Array(width * height * 4);
    const previousClear = renderer.getClearColor(new THREE.Color());
    const previousAlpha = renderer.getClearAlpha();
    const gridVisible = grid.visible;
    grid.visible = false;
    renderer.setClearColor(0x000000, 0);
    const meshes = [...(state.lods.get(state.lod) ?? [])];
    const results = [];
    for (let slot = 0; slot < state.scene.materials.length; slot++) {
      const own = meshes.filter((mesh) => slotOf(mesh) === slot);
      if (own.length === 0) continue;
      for (const mesh of meshes) mesh.visible = own.includes(mesh);
      const box = new THREE.Box3();
      const point = new THREE.Vector3();
      for (const mesh of own) {
        const position = mesh.geometry.attributes.position;
        for (let i = 0; i < position.count; i += 7) box.expandByPoint(point.fromBufferAttribute(position, i).applyMatrix4(mesh.matrixWorld));
      }
      const saved = [camera.position.clone(), controls.target.clone()];
      const radius = Math.max(1e-3, box.getSize(new THREE.Vector3()).length() / 2);
      controls.target.copy(box.getCenter(new THREE.Vector3()));
      // The same viewing direction as Focus.
      camera.position.copy(controls.target).add(new THREE.Vector3(1, 0.15, 0.35).normalize()
        .multiplyScalar(radius / Math.sin(THREE.MathUtils.degToRad(camera.fov / 2))));
      camera.lookAt(controls.target);
      camera.updateMatrixWorld();
      renderer.clear();
      renderer.render(world, camera);
      gl.readPixels(0, 0, width, height, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
      camera.position.copy(saved[0]);
      controls.target.copy(saved[1]);
      controls.update();
      let covered = 0, white = 0, black = 0, r = 0, g = 0, b = 0;
      for (let i = 0; i < pixels.length; i += 16) {
        const alpha = pixels[i + 3];
        if (alpha < 128) continue;
        covered++;
        // The canvas holds premultiplied colour.
        const pr = pixels[i] * 255 / alpha, pg = pixels[i + 1] * 255 / alpha, pb = pixels[i + 2] * 255 / alpha;
        r += pr; g += pg; b += pb;
        if (pr > 240 && pg > 240 && pb > 240) white++;
        if (pr < 8 && pg < 8 && pb < 8) black++;
      }
      const info = state.scene.materials[slot];
      results.push({
        slot, name: info.name, master: info.rootMaterial, blend: info.blendMode,
        game: !!(info.gameShader && !info.gameShaderBroken), failure: info.gameShaderFailure ?? null,
        covered, white: covered ? +(white / covered).toFixed(3) : 0, black: covered ? +(black / covered).toFixed(3) : 0,
        mean: covered ? [r / covered, g / covered, b / covered].map((v) => Math.round(v)) : null,
      });
    }
    for (const mesh of meshes) mesh.visible = true;
    grid.visible = gridVisible;
    renderer.setClearColor(previousClear, previousAlpha);

    applyMaterials();
    return { errors: (window.arkiveViewer.programErrors?.() ?? []).length, materials: results };
  },
  showOutput: (output) => {
    state.debugOutput = output || null;
    for (const m of state.materialCache.values()) m.dispose();
    state.materialCache = new Map();
    applyMaterials();
    requestRender();
    return 'ok';
  },
  // Orbits the camera around the model (degrees) at a distance factor, for checks from several sides.
  orbit: (yaw, pitch = 10, distance = 1) => {
    focus();
    const offset = camera.position.clone().sub(controls.target);
    const spherical = new THREE.Spherical().setFromVector3(offset);
    spherical.theta = THREE.MathUtils.degToRad(yaw);
    spherical.phi = THREE.MathUtils.degToRad(90 - pitch);
    spherical.radius *= distance;
    camera.position.copy(controls.target).add(new THREE.Vector3().setFromSpherical(spherical));
    controls.update();
    requestRender();
  },
  // Frames a bone (by name fragment) at the given radius, for close-ups of hands, heads and so on.
  frameBone: (name, radius = 0.25, yaw = 0) => {
    focus();
    let bone = null;
    state.model.traverse((o) => { if (!bone && o.isBone && o.name.toLowerCase().includes(name.toLowerCase())) bone = o; });
    if (!bone) return 'no bone';
    const direction = camera.position.clone().sub(controls.target).normalize()
      .applyAxisAngle(new THREE.Vector3(0, 1, 0), THREE.MathUtils.degToRad(yaw));
    bone.getWorldPosition(controls.target);
    camera.position.copy(controls.target).addScaledVector(direction, radius / Math.sin(THREE.MathUtils.degToRad(camera.fov / 2)));
    controls.update();
    requestRender();
    return bone.name;
  },
  // Frames the given material slot's meshes from the default viewing direction, for close-ups.
  frameSlot: (slot, distance = 1, yaw = 0) => {
    focus();
    const box = new THREE.Box3();
    // Sections share one vertex buffer, so bound the vertices each section's indices use.
    const point = new THREE.Vector3();
    for (const mesh of state.lods.get(state.lod) ?? []) {
      if (slotOf(mesh) !== slot) continue;
      const position = mesh.geometry.attributes.position;
      const index = mesh.geometry.index;
      for (let i = 0, n = index ? index.count : position.count; i < n; i++) {
        point.fromBufferAttribute(position, index ? index.getX(i) : i).applyMatrix4(mesh.matrixWorld);
        box.expandByPoint(point);
      }
    }
    if (box.isEmpty()) return 'empty';
    const direction = camera.position.clone().sub(controls.target).normalize()
      .applyAxisAngle(new THREE.Vector3(0, 1, 0), THREE.MathUtils.degToRad(yaw));
    const radius = box.getSize(new THREE.Vector3()).length() / 2;
    controls.target.copy(box.getCenter(new THREE.Vector3()));
    camera.position.copy(controls.target).addScaledVector(direction, distance * radius / Math.sin(THREE.MathUtils.degToRad(camera.fov / 2)));
    controls.update();
    requestRender();
    return 'ok';
  },
  bake: (kind = 'colour') => bakeTextures('debug', kind),
  bakeStats: (slot, size = 256) => {
    const info = state.scene.materials[slot];
    const meshes = [...state.lods.get(Math.min(...state.lods.keys()))].filter((mesh) => slotOf(mesh) === slot);
    const material = recipeMaterial(info, info.recipe, info.gameShader, true);
    const pixels = renderBake(meshes, material, size);
    let lit = 0, alpha = 0, sum = 0;
    for (let i = 0; i < pixels.length; i += 4) { if (pixels[i] + pixels[i + 1] + pixels[i + 2]) lit++; if (pixels[i + 3]) alpha++; sum += pixels[i]; }
    const program = renderer.properties.get(material).currentProgram;
    return { meshes: meshes.length, lit, alpha, mean: sum / (size * size), runnable: program?.diagnostics?.runnable ?? 'n/a',
      log: program?.diagnostics?.fragmentShader?.log?.slice(0, 300) };
  },
  coverage: (size = 256) => {
    const pixels = renderBake([...state.lods.get(Math.min(...state.lods.keys()))], coverageMaterial, size);
    let covered = 0;
    for (let i = 0; i < pixels.length; i += 4) if (pixels[i]) covered++;
    return { covered, error: renderer.getContext().getError(), programs: renderer.info.programs.length };
  },
  programErrors: () => !renderer.usingWebGL ? [] : renderer.info.programs
    .filter((program) => program.diagnostics && !program.diagnostics.runnable)
    .map((program) => `${program.name}: ${program.diagnostics.fragmentShader.log || program.diagnostics.programLog}`.slice(0, 600)),
};
