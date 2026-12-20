// Draws particle effects the way the game composites them: in high dynamic range, on their own layer, over the
// already-drawn scene. Effects add light and translucency into a half-float buffer (so a glow five times brighter
// than white stays five times brighter while effects pile up), test against the scene's depth, and bloom where they
// are brighter than white. The result is brought into range by a smooth tone curve and laid over the scene.
import * as THREE from 'three';

// Particles live on this layer; the scene's own camera does not draw it.
export const EFFECTS_LAYER = 1;

// The scene's depth (the character and the ground), which the game's soft-particle shaders read to fade effects where
// they meet the scene. Shared by every effect material that samples it.
export const SCENE_DEPTH = { value: null };
export const SCENE_COLOUR = { value: null };

const FULLSCREEN_VERTEX = `
  varying vec2 vUv;
  void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }`;

// The part of the effects brighter than white, which glows; a soft knee eases light in around the threshold so glows
// do not switch on abruptly.
const BRIGHT = `
  uniform sampler2D source; uniform vec2 texel;
  varying vec2 vUv;
  vec3 extractGlow(vec2 at) {
    vec3 c = clamp(texture2D(source, at).rgb, 0.0, 65504.0);
    float m = max(c.r, max(c.g, c.b));
    float soft = clamp(m - 0.5, 0.0, 1.0);
    float excess = max(soft * soft * 0.5, m - 1.0);
    return c * (min(excess, 64.0) / max(m, 1e-4));
  }
  void main() {
    vec2 p = (floor(gl_FragCoord.xy) * 2.0 + 0.5) * texel;
    gl_FragColor = vec4((extractGlow(p) + extractGlow(p + texel)
                       + extractGlow(p + vec2(texel.x, 0.0)) + extractGlow(p + vec2(0.0, texel.y))) * 0.25, 1.0);
  }`;

const BLUR = `
  uniform sampler2D source; uniform vec2 step;
  varying vec2 vUv;
  void main() {
    vec3 sum = texture2D(source, vUv).rgb * 0.227027;
    sum += (texture2D(source, vUv + step * 1.3846).rgb + texture2D(source, vUv - step * 1.3846).rgb) * 0.316216;
    sum += (texture2D(source, vUv + step * 3.2308).rgb + texture2D(source, vUv - step * 3.2308).rgb) * 0.070270;
    gl_FragColor = vec4(sum, 1.0);
  }`;

// Effects are premultiplied (colour already scaled by coverage). The composite tone-maps them: up to a knee colour is
// unchanged (the scene underneath is not tone-mapped, so effects at normal brightness must match it); above it the
// brightest channel rolls off smoothly towards white, keeping the hue, and very bright light desaturates gradually
// as it does on film. The curve is monotonic: brighter in is never darker out.
// The scene is already on the screen, sRGB-encoded; it is read back and decoded so the effects are laid over it in
// linear light (blending encoded values made faint glows far too bright), then the result is encoded once.
const COMPOSITE = `
  uniform sampler2D effects; uniform sampler2D bloomNear; uniform sampler2D bloomFar; uniform sampler2D bloomWide; uniform sampler2D scene;
  varying vec2 vUv;
  vec3 encode(vec3 c) { c = clamp(c, 0.0, 1.0); return mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c)); }
  vec3 decode(vec3 c) { return mix(c / 12.92, pow((c + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c)); }
  void main() {
    vec4 fx = texture2D(effects, vUv);
    vec3 glow = texture2D(bloomNear, vUv).rgb * 0.16 + texture2D(bloomFar, vUv).rgb * 0.14
              + texture2D(bloomWide, vUv).rgb * 0.10;
    vec3 c = min(vec3(65504.0), max(fx.rgb, vec3(0.0)) + glow);
    float m = max(c.r, max(c.g, c.b));
    float mapped = m <= 0.55 ? m : 1.0 - 0.2025 / (m - 0.1);
    vec3 ranged = c * (mapped / max(m, 1e-4));
    float over = max(m - 1.0, 0.0);
    ranged = mix(ranged, vec3(mapped), 0.2 * over / (over + 8.0));
    float coverage = clamp(fx.a, 0.0, 1.0);
    // Match the native preview's channel roll-off for bright translucent cores.
    vec3 channel = min(c, 1.0 - 0.2025 / (max(vec3(0.55), c) - 0.1));
    ranged = mix(ranged, channel, coverage * smoothstep(0.55, 1.25, dot(c, vec3(0.2126, 0.7152, 0.0722))));
    vec3 base = decode(texture2D(scene, vUv).rgb);
    gl_FragColor = vec4(encode(base * (1.0 - coverage) + ranged), coverage);
  }`;

// ground: the world height of the ground effects sit on (null for none). The game always draws effects over its
// terrain: what goes below it is hidden and what meets it fades.
export function createEffectsPass(renderer, { ground = () => null } = {}) {
  const size = new THREE.Vector2();
  const depth = new THREE.WebGLRenderTarget(1, 1, { depthBuffer: true, stencilBuffer: false });
  depth.depthTexture = new THREE.DepthTexture(1, 1, THREE.UnsignedIntType);
  SCENE_DEPTH.value = depth.depthTexture;
  const floor = new THREE.Mesh(new THREE.PlaneGeometry(2000, 2000).rotateX(-Math.PI / 2), new THREE.MeshBasicMaterial({ colorWrite: false }));
  floor.frustumCulled = false;
  const options = { type: THREE.HalfFloatType, depthBuffer: false, stencilBuffer: false };
  const effects = new THREE.WebGLRenderTarget(1, 1, { type: THREE.HalfFloatType, depthBuffer: true, stencilBuffer: false });
  const bloom = Array.from({ length: 6 }, () => new THREE.WebGLRenderTarget(1, 1, options));
  const depthOnly = new THREE.MeshBasicMaterial({ colorWrite: false });
  const quad = new THREE.Mesh(new THREE.PlaneGeometry(2, 2));
  quad.frustumCulled = false;
  const screen = new THREE.Scene();
  screen.add(quad);
  const flat = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, 1);
  const unrealToViewer = new THREE.Matrix4().set(0.01, 0, 0, 0, 0, 0, 0.01, 0, 0, 0.01, 0, 0, 0, 0, 0, 1);
  const worldToClip = new THREE.Matrix4();
  const shader = (fragmentShader, uniforms, extra = {}) => new THREE.ShaderMaterial({
    vertexShader: FULLSCREEN_VERTEX, fragmentShader, uniforms, depthTest: false, depthWrite: false, ...extra,
  });
  const bright = shader(BRIGHT, { source: { value: null }, texel: { value: new THREE.Vector2() } });
  const blur = shader(BLUR, { source: { value: null }, step: { value: new THREE.Vector2() } });
  // A copy of the drawn scene for the composite to read (see COMPOSITE).
  let sceneCopy = new THREE.FramebufferTexture(1, 1, THREE.RGBAFormat);
  const origin = new THREE.Vector2();
  const composite = shader(COMPOSITE, {
    effects: { value: effects.texture }, bloomNear: { value: bloom[0].texture }, bloomFar: { value: bloom[3].texture },
    bloomWide: { value: bloom[5].texture }, scene: { value: sceneCopy },
  }, {
    // The colour already holds the scene; only the coverage blends.
    transparent: true, blending: THREE.CustomBlending, blendEquation: THREE.AddEquation,
    blendSrc: THREE.OneFactor, blendDst: THREE.ZeroFactor,
    blendSrcAlpha: THREE.OneFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
  });

  function draw(material, target) {
    quad.material = material;
    renderer.setRenderTarget(target);
    renderer.render(screen, flat);
  }

  function resize() {
    renderer.getDrawingBufferSize(size);
    const width = Math.max(1, size.x), height = Math.max(1, size.y);
    if (effects.width !== width || effects.height !== height) {
      effects.setSize(width, height);
      depth.setSize(width, height);
      sceneCopy.dispose();
      sceneCopy = new THREE.FramebufferTexture(width, height, THREE.RGBAFormat);
      composite.uniforms.scene.value = sceneCopy;
    }
    bloom.forEach((target, i) => {
      const divisor = 2 << (i >> 1);
      target.setSize(Math.ceil(width / divisor), Math.ceil(height / divisor));
    });
  }

  function hasEffects(world) {
    let found = false;
    world.traverseVisible((object) => { if (!found && object.isMesh && object.layers.isEnabled(EFFECTS_LAYER) && object.geometry?.instanceCount !== 0) found = true; });
    return found;
  }

  function renderDepth(world, camera, targets) {
    const { background, overrideMaterial } = world;
    const mask = camera.layers.mask;
    const excluded = [];
    world.traverseVisible((object) => {
      if (object.isLine || object.isPoints || object.isSprite || object.material?.depthWrite === false) excluded.push(object);
    });
    const height = ground();
    try {
      world.background = null;
      world.overrideMaterial = depthOnly;
      camera.layers.set(0);
      excluded.forEach((object) => { object.visible = false; });
      if (height != null) {
        floor.position.y = height - 0.005;
        world.add(floor);
      }
      for (const target of targets) {
        renderer.setRenderTarget(target);
        renderer.clear(true, true, false);
        renderer.render(world, camera);
      }
    } finally {
      floor.removeFromParent();
      excluded.forEach((object) => { object.visible = true; });
      world.background = background;
      world.overrideMaterial = overrideMaterial;
      camera.layers.mask = mask;
    }
  }

  const exact = new THREE.WebGLRenderTarget(1, 1, { depthTexture: new THREE.DepthTexture(1, 1) });
  const target = new THREE.WebGLRenderTarget(1, 1, { depthBuffer: false });
  const background = new THREE.Color();
  let lastBackdrop;
  function updateBackdrop() {
    const css = getComputedStyle(renderer.domElement.parentElement).backgroundColor;
    if (css === lastBackdrop) return;
    // Chromium returns color(srgb ...) for mixed theme colours. Let the browser resolve it to sRGB bytes.
    const pixel = document.createElement('canvas');
    pixel.width = pixel.height = 1;
    const ctx = pixel.getContext('2d');
    ctx.fillStyle = css;
    ctx.fillRect(0, 0, 1, 1);
    const [r, g, b] = ctx.getImageData(0, 0, 1, 1).data;
    background.setRGB(r / 255, g / 255, b / 255);
    lastBackdrop = css;
  }
  // Pack both planes into a single readback. Preserve the depth float exactly; Direct3D starts at the top row.
  const pack = shader(`
    uniform sampler2D source;
    uniform sampler2D depth;
    uniform vec3 backdrop;
    uniform float planes;
    varying vec2 vUv;
    void main() {
      float row = vUv.y * planes;
      vec2 uv = vec2(vUv.x, 1.0 - fract(row));
      if (row < 1.0) {
        uint bits = floatBitsToUint(texture2D(depth, uv).r);
        gl_FragColor = vec4(uvec4(bits, bits >> 8u, bits >> 16u, bits >> 24u) & 255u) / 255.0;
      } else {
        vec4 c = texture2D(source, uv);
        gl_FragColor = vec4(c.rgb + backdrop * (1.0 - c.a), 1.0);
      }
    }`, { source: { value: sceneCopy }, depth: { value: exact.depthTexture }, backdrop: { value: background }, planes: { value: 1 } });
  let bytes;
  return {
    backdrop() { updateBackdrop(); return background.clone().convertSRGBToLinear().toArray(); },
    readInputs(world, camera, width, height, colour, live) {
      const previous = renderer.getRenderTarget();
      if (live) {
        resize();
        renderer.copyFramebufferToTexture(origin, sceneCopy);
      }
      const planes = colour ? 2 : 1;
      pack.uniforms.source.value = sceneCopy;
      pack.uniforms.planes.value = planes;
      if (colour) updateBackdrop();
      exact.setSize(width, height);
      target.setSize(width, height * planes);
      try {
        renderDepth(world, camera, [exact]);
        draw(pack, target);
        const size = width * height * 4;
        if (bytes?.length !== size * planes) bytes = new Uint8Array(size * planes);
        renderer.readRenderTargetPixels(target, 0, 0, width, height * planes, bytes);
        return { depth: bytes.subarray(0, size), colour: colour ? bytes.subarray(size) : null };
      } finally {
        renderer.setRenderTarget(previous);
      }
    },
    // Call after the scene itself has been drawn to the screen (or `target`).
    render(world, camera, target = null) {
      if (!hasEffects(world)) return;
      resize();
      const state = {
        autoClear: renderer.autoClear, background: world.background, override: world.overrideMaterial,
        mask: camera.layers.mask, clearAlpha: renderer.getClearAlpha(), clearColor: renderer.getClearColor(new THREE.Color()),
        target: renderer.getRenderTarget(),
      };
      renderer.setRenderTarget(state.target ?? target);
      renderer.copyFramebufferToTexture(origin, sceneCopy);
      SCENE_COLOUR.value = sceneCopy;
      SCENE_DEPTH.value = depth.depthTexture;
      // The scene's depth (and the ground's), so effects pass behind the character and under the floor: once into a
      // texture the soft-particle shaders read, once into the effects buffer for depth testing.
      renderer.setClearColor(0x000000, 0);
      renderer.autoClear = false;
      renderDepth(world, camera, [depth, effects]);
      world.background = null;
      // Device depth to distance in centimetres, as the game's shaders convert it: 1 / (depth * z - w).
      const near = camera.near, far = camera.far;
      const z = -(far - near) / (100 * near * far), w = -1 / (100 * near);
      worldToClip.multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse).multiply(unrealToViewer);
      world.traverseVisible((object) => {
        object.userData.prepareParticles?.(camera);
        const uniforms = object.layers.isEnabled(EFFECTS_LAYER) ? object.material?.uniforms : null;
        if (!uniforms?.ark_cb2 || !object.material.userData.sceneTexture) return;
        if (object.material.defines?.ARK_WORLD_POSITION)
          uniforms.ark_cb1.value.forEach((row, i) => row.fromArray(worldToClip.elements, i * 4));
        const cb2 = uniforms.ark_cb2.value;
        cb2[0]?.set(0.5, 0.5, 0.5, 0.5);
        cb2[1]?.set(0, 0, z, w);
      });
      // The effects, adding up in high dynamic range.
      world.overrideMaterial = null;
      camera.layers.set(EFFECTS_LAYER);
      renderer.render(world, camera);
      camera.layers.mask = state.mask;
      world.background = state.background;
      world.overrideMaterial = state.override;
      // Extract before averaging, then spread the same light across three radii.
      bright.uniforms.source.value = effects.texture;
      bright.uniforms.texel.value.set(1 / effects.width, 1 / effects.height);
      draw(bright, bloom[0]);
      const pass = (from, to, x, y) => {
        blur.uniforms.source.value = from.texture;
        blur.uniforms.step.value.set(x / from.width, y / from.height);
        draw(blur, to);
      };
      pass(bloom[0], bloom[1], 1, 0);
      pass(bloom[1], bloom[0], 0, 1);
      pass(bloom[0], bloom[2], 1, 0);
      pass(bloom[2], bloom[3], 0, 1);
      pass(bloom[3], bloom[4], 1, 0);
      pass(bloom[4], bloom[5], 0, 1);
      // Composite over the same snapshot the particles sampled.
      renderer.setClearColor(state.clearColor, state.clearAlpha);
      draw(composite, state.target ?? target);
      renderer.autoClear = state.autoClear;
      renderer.setRenderTarget(state.target);
    },
  };
}
