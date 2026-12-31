import { registerHooks } from 'node:module';
import assert from 'node:assert/strict';

const viewer = new URL('../src/Arkive.App/Viewer/', import.meta.url);
const three = new URL('vendor/three/', viewer);
registerHooks({
  resolve(name, context, next) {
    if (name === 'three') return next(new URL('three.module.min.js', three).href, context);
    if (name.startsWith('three/addons/')) return next(new URL(name.slice(6), three).href, context);
    return next(name, context);
  },
});

const THREE = await import('three');
const { trackRaidCamera } = await import(new URL('playback-tools.js', viewer));
{
  function track(fps) {
    const pos = { x: 0, z: 0 };
    const target = { x: 12, z: -5 };
    const camera = new THREE.PerspectiveCamera();
    camera.position.set(3, 10, -5);
    const controls = { target: new THREE.Vector3(2, 1, 0), update() {} };
    const viewer = { camera, controls, requestRender() {} };
    for (let i = 0; i < fps; i++) {
      const before = { ...pos };
      trackRaidCamera(viewer, pos, target, 1 / fps);
      assert.ok(Math.hypot(pos.x - before.x, pos.z - before.z) <= 44 / fps + 1e-8);
      assert.ok(camera.position.clone().sub(controls.target).distanceTo(new THREE.Vector3(1, 9, -5)) < 1e-8);
      if (i === fps / 5 - 1) assert.ok(pos.x > 6 && pos.x < target.x);
    }
    assert.ok(!trackRaidCamera(viewer, pos, target, 1 / fps));
    assert.deepEqual(pos, target);
    assert.ok(trackRaidCamera(viewer, pos, { x: 0, z: 0 }, 5) && pos.x > 10);
  }
  for (const fps of [30, 60, 120]) track(fps);
}
const { bodyMotion } = await import(new URL('body-motion.js', viewer));
{
  const root = new THREE.Group();
  const [drive, firm, soft, passive] = [901, 902, 903, 904].map(n => {
    const bone = new THREE.Bone();
    bone.name = 'bip001-spine_' + n;
    return bone;
  });
  root.add(drive, passive);
  drive.add(firm, soft);
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute('skinIndex', new THREE.Uint16BufferAttribute([0,1,2,3], 4));
  geometry.setAttribute('skinWeight', new THREE.Float32BufferAttribute([.25,.25,.25,.25], 4));
  const mesh = new THREE.SkinnedMesh(geometry);
  mesh.bind(new THREE.Skeleton([drive, firm, soft, passive]));
  root.add(mesh);
  const spec = { translateX: true, translateY: true, translateZ: true, travelCm: 10, resetCm: 256 };
  const solver = bodyMotion(root, [{ part: 0, drivers: [{ bone: drive.name, axis: 2, strokeCm: 8, periodSeconds: .65 }],
    springs: [{ ...spec, bone: firm.name, stiffness: 95, damping: 10 },
              { ...spec, bone: soft.name, stiffness: 20, damping: 1.5 }] }], {});
  for (let repeat = 0; repeat < 2; repeat++) {
    let difference = 0, firmPeak = 0, softPeak = 0;
    for (let tick = 1; tick <= 624; tick++) {
      solver.restore();
      solver.step(1/240);
      if (tick % 156 === 39) assert(Math.abs(drive.position.y - .08) < 1e-6);
      if (tick % 156 === 117) assert(Math.abs(drive.position.y + .08) < 1e-6);
      assert.equal(passive.position.length(), 0);
      for (const bone of [firm, soft]) assert(bone.position.length() <= .100001);
      difference = Math.max(difference, firm.position.distanceTo(soft.position));
      if (tick > 312) {
        firmPeak = Math.max(firmPeak, Math.abs(drive.position.y + firm.position.y));
        softPeak = Math.max(softPeak, Math.abs(drive.position.y + soft.position.y));
      }
    }
    assert(difference > .02);
    assert(firmPeak > .08 && softPeak < .05, 'expected firm overshoot and a smaller soft response');
    solver.reset();
    for (const bone of [drive, firm, soft]) assert.equal(bone.position.length(), 0);
  }
}
{
  const root = new THREE.Group(), base = new THREE.Bone(), chest = new THREE.Bone(), hip = new THREE.Bone(), tip = new THREE.Bone();
  root.add(base); base.add(chest, hip); hip.add(tip);
  tip.position.x = .067;
  chest.name = 'B_L_Bust_01__ARKIVE_123';
  hip.name = 'b_hipmorphing_l_00';
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute('skinIndex', new THREE.Uint16BufferAttribute([1, 3, 0, 0], 4));
  geometry.setAttribute('skinWeight', new THREE.Float32BufferAttribute([.5, .5, 0, 0], 4));
  const mesh = new THREE.SkinnedMesh(geometry);
  mesh.bind(new THREE.Skeleton([base, chest, hip, tip]));
  root.add(mesh);
  const common = { resetCm: 256, translateY: true, translateX: false };
  const bindings = [
    { part: 0, chest: true, springs: [{ ...common, bone: 'b_l_bust_01', stiffness: 30, damping: 4, travelCm: 1.5 }] },
    { part: 0, chest: false, springs: [{ ...common, bone: hip.name, stiffness: 60, damping: 3, travelCm: 4, translateZ: true, rotateX: true, rotateY: true, rotateZ: true }] }
  ];
  assert.equal(bodyMotion(root, bindings.map(x => ({ ...x, part: 1 })), {}).channels.size, 0);
  function scaledPulse(scale) {
    root.scale.setScalar(scale);
    const solver = bodyMotion(root, bindings, { chest: 100, hips: 100 });
    solver.pulse();
    for (let i = 0; i < 7; i++) { solver.restore(); solver.step(1 / 60); }
    const distance = chest.getWorldPosition(new THREE.Vector3()).length();
    solver.reset();
    root.scale.setScalar(1);
    return distance;
  }
  assert(Math.abs(scaledPulse(.01) - scaledPulse(1)) < 1e-8);
  function measure(fps, response) {
    const solver = bodyMotion(root, bindings, response);
    assert.deepEqual(solver.channels, new Set(['hips', 'chest']));
    solver.step(0);
    solver.pulse();
    let upper = 0, lower = 0, rotation = 0, upperEnergy = 0, lowerEnergy = 0;
    for (let i = 0; i < 3 * fps; i++) {
      solver.restore();
      solver.step(1 / fps);
      assert.equal(Math.abs(chest.position.y), 0);
      upper = Math.max(upper, chest.position.length());
      lower = Math.max(lower, hip.position.length());
      upperEnergy += chest.position.lengthSq();
      lowerEnergy += hip.position.lengthSq();
      rotation = Math.max(rotation, hip.quaternion.angleTo(base.quaternion));
    }
    assert(!solver.pulsing && rotation > .05);
    solver.reset();
    assert.equal(chest.position.length() + hip.position.length(), 0);
    assert.equal(hip.quaternion.angleTo(base.quaternion), 0);
    solver.step(0);
    solver.restore();
    base.position.z += .01;
    solver.step(1 / fps);
    assert(chest.position.z < 0 && hip.position.z < 0);
    solver.restore();
    base.position.z += 10;
    solver.step(1 / fps);
    assert.equal(hip.position.length(), 0);
    solver.reset();
    base.position.z = 0;
    return [upper, lower, upperEnergy, lowerEnergy];
  }
  for (const fps of [30, 60, 120]) {
    const [chestBase, hipBase] = measure(fps, { chest: 100, hips: 100 });
    const [chestMore, hipSame] = measure(fps, { chest: 175, hips: 100 });
    const [chestSame, hipLess] = measure(fps, { chest: 100, hips: 50 });
    assert(chestMore > chestBase && hipBase > hipLess && hipSame === hipBase && chestSame === chestBase);
    assert(hipBase <= .040001 && chestBase <= .015001);
    const neutral = { chest: 100, hips: 100 };
    const [, , u, l] = measure(fps, neutral);
    const [, , u1, l1] = measure(fps, { ...neutral, hipsDamping: 185 });
    const [, , u2, l2] = measure(fps, { ...neutral, chestStiffness: 130 });
    const [, , u3, l3] = measure(fps, { ...neutral, hipsStiffness: 120 });
    assert(u1 === u && l1 < l && u2 !== u && l2 === l && u3 === u && l3 !== l,
      'tuning must affect only the intended channel');
    // The rig's free local axis points vertically. Moving forward on a
    // locked axis must not consume the travel of a simultaneous bounce.
    chest.rotation.x = -Math.PI / 2;
    function bounce(forward) {
      const solver = bodyMotion(root, bindings, { chest: 100, hips: 100 });
      solver.step(0);
      solver.restore();
      base.position.set(0, .012, forward);
      solver.step(1 / fps);
      const offset = chest.position.clone();
      solver.reset();
      base.position.setScalar(0);
      return offset;
    }
    const vertical = bounce(0);
    assert(vertical.y < -.01 && vertical.distanceTo(bounce(.75)) < 1e-8);
    chest.rotation.x = 0;
    for (const sign of [-1, 1]) {
      const joint = { bone: 'b_l_bust_01', offset: [-10,0,0], extents: [8,10,10],
        minimum: [-5,-15,-10], maximum: [5,15,40], gravity: 0, angularSpring: 100000, damping: 1 };
      const solver = bodyMotion(root, [{ ...bindings[0], springs: [], joints: [joint] }, bindings[1]],
        { chest: 100, hips: 100 });
      solver.step(0);
      solver.restore();
      base.position.y = sign;
      solver.step(1 / fps);
      const angle = new THREE.Euler().setFromQuaternion(chest.quaternion).z;
      assert(Math.abs(angle + sign * Math.PI / 12) < 1e-6);
      solver.reset();
      assert.equal(chest.quaternion.angleTo(base.quaternion), 0);
      base.position.y = 0;
    }
  }
}
const { secondaryMotion } = await import(new URL('secondary-motion.js', viewer));
{
  const root = new THREE.Group(), parent = new THREE.Bone(), hair = new THREE.Bone(), tip = new THREE.Bone();
  hair.name = 'b_hair01_b_01__ARKIVE_0001';
  tip.name = 'b_hair01_b_02__ARKIVE_0002';
  root.add(parent); parent.add(hair); hair.add(tip);
  tip.position.set(0, -0.2, 0);
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute('skinIndex', new THREE.Uint16BufferAttribute([2, 0, 0, 0], 4));
  geometry.setAttribute('skinWeight', new THREE.Float32BufferAttribute([1, 0, 0, 0], 4));
  const mesh = new THREE.SkinnedMesh(geometry);
  mesh.bind(new THREE.Skeleton([parent, hair, tip]));
  root.add(mesh);
  const clip = { tracks: [], bones: [], frames: 31, rate: 30 };
  const identity = hair.quaternion.clone();
  function swing(fps) {
    const solver = secondaryMotion(root, clip);
    assert.equal(solver.count, 1);
    for (let i = 0; i <= fps / 2; i++) {
      solver.restore();
      assert.ok(identity.equals(hair.quaternion));
      parent.position.x = .5 * i / fps;
      solver.step(i / fps);
    }
    tip.updateWorldMatrix(true, false);
    assert.ok(tip.matrixWorld.elements[12] < parent.position.x, 'tip should lag moving root');
    assert.ok(Math.abs(tip.position.length() - .2) < 1e-8);
    const angle = identity.angleTo(hair.quaternion);
    assert.ok(angle > .01 && angle < .361);
    solver.restore(); solver.step(.1);
    assert.ok(identity.equals(hair.quaternion), 'scrub should clear history');
    return angle;
  }
  assert.ok(Math.abs(swing(30) - swing(120)) < 1e-6);
  const keyed = { ...clip, tracks: [{ rotations: 2, positions: 1 }], bones: [[hair]] };
  assert.equal(secondaryMotion(root, keyed).count, 0, 'preserve keyed motion');
  hair.name = 'b_necktwist_01';
  assert.equal(secondaryMotion(root, clip).count, 0);
  hair.name = 'b_skirt_front_01'; tip.name = 'b_skirt_front_02';
  assert.equal(secondaryMotion(root, clip).count, 1);
  geometry.attributes.skinWeight.array.fill(0);
  assert.equal(secondaryMotion(root, clip).count, 0, 'unused skeleton chains must stay still');
}
const { planCue, cueVoices, switchKey, timeline } = await import(new URL('boss-audio-plan.js', viewer));
{
  const timing = { probability: 100, delayMs: 120, fadeMs: 25 };
  const pick = { mode: 'random', randomMode: 'normal', avoidRepeatCount: 1, usesWeights: true,
    playlist: [{ nodeId: 3, weight: 3 }, { nodeId: 4, weight: 1 }] };
  const sw = { groupType: 'switch', groupId: 700, defaultSwitchId: 10,
    cases: [{ switchId: 10, nodeIds: [2] }, { switchId: 20, nodeIds: [3, 4] }] };
  const rules = { actions: [{ isPlay: true, targetId: 1, timing },
    { isPlay: false, typeCode: 0x0103, targetId: 18, timing: { ...timing, delayMs: 0 } }],
    nodes: { 1: { switch: sw, parent: 5, delay: .05 }, 2: { pick, delay: 0 },
      3: { source: 31, delay: 0 }, 4: { source: 42, delay: 0, properties: { volumeDb: -2 } },
      5: { delay: 0, properties: { volumeDb: -1, pitchCents: 100 } } } };
  const cue = { rules, actor: 'a', time: 3, sources: [31, 42] }, history = new Map(), switches = new Map();
  const choose = (x, actor = 'a') => planCue({ ...cue, actor }, history, switches, () => x);
  assert.equal(choose(.7).voices[0].id, 31);
  const second = choose(.1).voices[0];
  assert.deepEqual([second.id, second.db, second.cents, second.fadeMs], [42, -3, 100, 25]);
  assert.equal(choose(.8, 'b').voices[0].id, 42);
  switches.set(switchKey(sw, 'a'), 20);
  const plan = choose(0);
  assert.deepEqual(plan.voices.map(v => v.id), [31, 42]);
  const events = timeline([{ ...cue, plan }]);
  assert.deepEqual(events.map(v => v.time), [3, 3.17, 3.17]);
  assert.equal(events[0].local, true);
  assert.deepEqual(cueVoices({ ...cue, plan, chosen: 42 }).map(v => v.id), [42]);
  timing.probability = 10;
  assert.equal(choose(.2).voices.length, 0);
  timing.probability = 100;
  switches.clear();
  history.clear();
  pick.randomMode = 'shuffle';
  pick.avoidRepeatCount = 0;
  assert.deepEqual([0, 0, 0].map(x => choose(x).voices[0].id), [31, 42, 31]);
  pick.mode = 'sequence';
  history.clear();
  assert.deepEqual([.8, 0, .8].map(x => choose(x).voices[0].id), [31, 42, 31]);
}
const { crossingCues, syncSource } = await import(new URL('boss-audio.js', viewer));
{
  const events = [
    { time: 0, sources: [1] }, { time: .001, sources: [2] },
    { time: .01, sources: [] }, { time: .02, sources: [3, 4] },
    { time: 4.101, sources: [400362066] },
    { time: 8.23, actor: 485802, sources: [50489523] }, { time: 8.23, actor: 485803, sources: [50489523] },
  ];
  assert.deepEqual(crossingCues(events, -1, .05), events.slice(0, 2));
  assert.deepEqual(crossingCues(events, .05, .05), []);
  assert.deepEqual(crossingCues(events, 4, 4.101), [events[4]]);
  assert.deepEqual(crossingCues(events, 4.101, 8.24), events.slice(-2));
  assert.deepEqual(crossingCues(events, null, 8.24), []);
  assert.deepEqual(crossingCues(events, 9, 0), [events[0]]);
  const cast = { time: .001, event: 'cast', sources: [11, 12], chosen: 12 };
  const next = { ...cast, time: 2.83, chosen: null };
  assert.equal(syncSource(cast), 12);
  assert.equal(syncSource({ ...cast, chosen: 99 }), null);
  assert.equal(syncSource({ ...cast, sources: [12], missing: 1 }), 12);
  assert.deepEqual(crossingCues([cast, next], 0, 3), [cast]);
  assert.equal(syncSource(next), null);
  assert.deepEqual(crossingCues([{ time: 1, sources: [1], missing: 1 }], 0, 1), []);
}
const { animateUniforms, applyPreviewLighting } = await import(new URL('uniform-animation.js', viewer));
{
  const values = [5, 5, 1.6, 0, .5];
  applyPreviewLighting(values, {});
  assert.deepEqual(values, [5, 5, 1.6, 0, .5]);
  applyPreviewLighting(values, { rimIntensitySlot: 0, emissiveIntensitySlot: 2 });
  assert.ok(values[0] > 1 && values[0] < 1.6 && values[2] > 1.6);
  applyPreviewLighting(values, { rimIntensitySlot: 4, emissiveIntensitySlot: 3 });
  assert.deepEqual([values[1], values[3], values[4]], [5, 0, .5]);
}
const register = new THREE.Vector4(1, 2, 3, 4);
const animate = animateUniforms([{ slot: 2, width: 1, nodes: [
  { op: 'time' }, { op: 'constant', value: [0.5, 0, 0, 0] }, { op: 'math', args: [0, 1], count: 12 },
] }], [register]);
for (const t of [0, 0.25, 1, -1.25, 0.125]) {
  animate(t);
  assert.deepEqual(register.toArray(), [1, 2, t % 0.5, 4]);
}
const { ParticleEffect, EffectAssets, particleSection, attachedTurn, ueRotator, sample: sampleTable, surfaceHeight } = await import(new URL('particle-sim.js', viewer));
{
  // Giant Akkan's FX_02 socket and the common +30 yaw of the sweep and dust.
  const socket = [0, -20250, 16384], yaw = 5461 * 360 / 65536;
  const q = attachedTurn(socket, [0, yaw, 0]);
  const local = new THREE.Vector3(1, 0, 0).applyQuaternion(q).applyQuaternion(ueRotator(socket, 65536).invert());
  assert.ok(local.distanceTo(new THREE.Vector3(Math.cos(yaw * Math.PI / 180), -Math.sin(yaw * Math.PI / 180), 0)) < 1e-6);
  assert.ok(attachedTurn([0, 16384, 0], [0, -90, 0]).angleTo(new THREE.Quaternion()) < 1e-6);
  assert.deepEqual(socket, [0, -20250, 16384]);
}

const table = (...values) => ({ values: [0, 0, ...values], dimensions: values.length, chunkSize: values.length, timeScale: 0, startTime: 0 });
const moduleOf = (type, values) => ({ class: 'particlemodule' + type, values });
const emitter = (name, index, ...modules) => ({
  index, name, enabled: true, material: index === 0 ? 'defaultparticle' : 'spark',
  modules: [
    moduleOf('required', { buselocalspace: index !== 2, boffsetcenter: true, offsetcentery: 1, screenalignment: 'psa_rectangle' }),
    moduleOf('spawn', { rate: table(0), burstlist: [{ count: 1 }] }),
    ...modules,
  ],
});
const model = { emitters: [
  emitter('attached', 1, moduleOf('locationemitterdirect', { emittername: 'AA', offsetpos: [-10, 0, 0] })),
  emitter('detached', 2, moduleOf('locationemitter', { emittername: 'aa' })),
  emitter('aa', 0, moduleOf('velocity', { startvelocity: table(60, 0, 0) })),
  emitter('random', 3, moduleOf('locationprimitivesphere', { startradius: table(10) })),
] };
const root = new THREE.Group(), parent = new THREE.Group();
parent.position.x = 4;
parent.scale.setScalar(0.01);
root.add(parent);
const assets = new EffectAssets();
assets.textureLoader.load = () => new THREE.Texture();
const normal = assets.gameTexture('mask');
const clamped = assets.gameTexture('mask', { addressY: 'TA_Clamp' });
assert.notEqual(normal, clamped);
assert.equal(clamped.wrapT, THREE.ClampToEdgeWrapping);
assert.equal(clamped.wrapS, THREE.RepeatWrapping);
const shader = { constantBuffers: { ark_cb1: Array(16).fill(0) }, declarations: '', function: '', inputs: [], samplers: { ark_gt1: 'scene:colour' } };
assets.textures.spark = { shader: { factories: { fparticlevertexfactory: 'normal', fparticleoffsetcentervertexfactory: 'shifted' },
  shaders: { normal: shader, shifted: shader } } };
const fx = new ParticleEffect({ model, root, parent, assets });
{
  const item = fx.emitters[0];
  const write = item.write;
  let shown;
  item.write = value => { shown = value; };
  fx.systemKey = 'FX.GroupA.spark';
  fx.write({ system: 'FX.GroupB.spark', index: item.model.index });
  assert.equal(shown, false);
  fx.write({ system: fx.systemKey, index: item.model.index });
  assert.equal(shown, true);
  delete fx.systemKey;
  item.write = write;
}
{
  const offset = fx.emitters[0];
  const previous = offset.hasDynamic;
  offset.hasDynamic = true;
  assert.equal(offset.pickShader().factory, 'fparticleoffsetcentervertexfactory');
  offset.hasDynamic = previous;
  const atlas = emitter('fire', 1, moduleOf('subuv', { subimageindex: table(1.25) }));
  Object.assign(atlas.modules[0].values, { boffsetcenter: false, interpolationmethod: 'psuvim_linear_blend',
    subimages_horizontal: 6, subimages_vertical: 6 });
  const fire = new EffectAssets();
  fire.textures.spark = { shader: { factories: { fparticledynamicparametervertexfactory: 'plain',
    fparticlesubuvdynamicparametervertexfactory: 'atlas' }, shaders: { plain: shader, atlas: shader } } };
  const burst = new ParticleEffect({ root, parent, assets: fire, model: { emitters: [atlas] } });
  assert.equal(burst.emitters[0].pickShader().id, 'atlas');
  assert.equal(burst.emitters[0].material.defines.ARK_COPY_SPRITE, 1);
  burst.dispose();
  const pivot = new EffectAssets();
  pivot.textures.spark = { shader: { factories: { fparticledynamicparametervertexfactory: 'plain',
    fparticleoffsetcenterdynamicparametervertexfactory: 'end', fparticlesubuvoffsetcenterdynamicparametervertexfactory: 'animated' },
    shaders: { plain: shader, end: shader, animated: shader } } };
  const anchored = new ParticleEffect({ root, parent, assets: pivot, model: { emitters: [emitter('fixed', 1)] } });
  const card = anchored.emitters[0];
  assert.equal(card.pickShader().id, 'end');
  card.interpolation = 'psuvim_linear_blend';
  assert.equal(card.pickShader().id, 'animated');
  anchored.dispose();
}
{
  const same = new ParticleEffect({ root, parent, assets, model: { emitters: [
    model.emitters[2], { ...model.emitters[0], name: 'AA' },
  ] } });
  assert.equal(same.emitters[1].source, same.emitters[0]);
  same.dispose();
}
{
  const linked = new ParticleEffect({ root, parent, assets, model: { emitters: [
    model.emitters[0], { ...model.emitters[2], material: 'defaultparticle' },
  ] } });
  linked.useSimulation({ 0: { id: 7, tail: 1 }, 1: { id: 8, source: 0, tail: 1 } }, false);
  assert.equal(linked.nativeOnly, true);
  linked.update(.25);
  linked.write();
  assert.equal(linked.steps, 15);
  assert.deepEqual(linked.emitters.map(e => e.nativeVisible), [true, false]);
  assert.deepEqual(linked.emitters.map(e => e.particles.length), [0, 0]);
  linked.useSimulation(null, false);
  linked.reset();
  linked.update(.25);
  linked.write();
  assert.deepEqual(linked.emitters.map(e => e.particles.length), [1, 1]);
  assert.ok(linked.emitters.every(e => !e.nativeVisible && !e.nativePlan));
  linked.dispose();
}
const ef = (name, values) => ({ class: 'efparticlemodule' + name, values });
const orbiting = new ParticleEffect({ root, parent, model: { emitters: [
  emitter('turn', 1, moduleOf('location', { startlocation: table(10, 0, 0) }),
    ef('vortex', { power: 60, poweracceleration: table(60) })),
  emitter('range', 2, moduleOf('velocity', { startvelocity: table(10, 0, 0) }),
    ef('killlength', { length: table(6) })),
  emitter('speed', 2, moduleOf('velocity', { startvelocity: table(0, 0, 20) }),
    moduleOf('parameterdynamic', { dynamicparams: [false, true].map(bscalevelocitybyparamvalue =>
      ({ valuemethod: 'edpv_velocityz', paramvalue: table(50), bscalevelocitybyparamvalue })) })),
] } });
orbiting.update(.5);
orbiting.write();
const [turn, range, speed] = orbiting.emitters;
assert.equal(range.particles.length, 1);
assert.deepEqual(speed.particles[0].dyn.slice(0, 2), [20, 1000]);
orbiting.update(.5);
assert.equal(range.particles.length, 0);
assert.ok(turn.particles[0].pos.distanceTo(new THREE.Vector3(0, 0, 10)) < 1e-5);
orbiting.dispose();
const film = emitter('movie', 1, moduleOf('subuvmovie', { startingframe: 1, framerate: table(7) }));
Object.assign(film.modules[0].values, { subimages_horizontal: 4, interpolationmethod: 'psuvim_linear_blend' });
const movie = new ParticleEffect({ root, model: { emitters: [film] } });
movie.update(.5);
movie.write();
assert.equal(movie.emitters[0].sizes[2], 3.5);
assert.equal(movie.emitters[0].nextFrames[0], 0);
movie.dispose();
{
  const film = emitter('atlas', 1, moduleOf('subuv', { subimageindex: table(55) }));
  Object.assign(film.modules[0].values, { subimages_horizontal: 8, interpolationmethod: 'psuvim_random_blend',
    randomimagetime: 1 });
  const fx = new ParticleEffect({ root, model: { emitters: [film] } });
  fx.update(.1);
  fx.write();
  const tile = fx.emitters[0].sizes[2];
  assert.ok(tile >= 0 && tile < 8);
  fx.update(.1);
  fx.write();
  assert.equal(fx.emitters[0].sizes[2], tile);
  assert.equal(fx.emitters[0].nextFrames[0], tile);
  fx.dispose();
}
fx.update(0.25);
fx.write();
const [attached, detached, source, random] = fx.emitters;
assert.equal(attached.shaderId, 'shifted');
assert.equal(attached.material.uniforms.pivotOffset.value.y, 0.5);
assert.equal(attached.material.userData.sceneTexture, true);
assert.deepEqual(attached.material.uniforms.ark_cb1.value.flatMap(row => row.toArray()), new THREE.Matrix4().toArray());
const groundFx = new ParticleEffect({ root, parent, assets, model: { emitters: [
  emitter('surface', 1, moduleOf('orientationaxislock', { lockaxisflags: 'epal_z' }))
] } });
assert.equal(groundFx.emitters[0].material.defines.ARK_WORLD_POSITION, 1);
assert.equal(groundFx.emitters[0].alignMode, 2);
groundFx.dispose();
const lockedStrip = emitter('strip', 1, moduleOf('orientationaxislock', { lockaxisflags: 'epal_z' }),
  moduleOf('velocity', { startvelocity: table(20, 0, 0) }));
lockedStrip.modules.find(m => m.class === 'particlemodulerequired').values.screenalignment = 'psa_velocity';
const stripFx = new ParticleEffect({ root, parent, assets, model: { emitters: [lockedStrip] } });
assert.equal(stripFx.emitters[0].alignMode, 4);
assert.equal(stripFx.emitters[0].planar, true);
assert.equal(stripFx.emitters[0].material.defines.ARK_WORLD_POSITION, 1);
stripFx.dispose();
// Crossed beam layers should both extend along the travel axis. Keep
// stationary, diagonal, world-space and ground-facing cards unchanged.
for (const [lock, x, y, local, u] of [
  ['epal_x', 10, 0, true, [1, 0, 0]], ['epal_negative_y', 0, 8, true, [0, 0, -1]],
  ['epal_x', 0, 0, true, [0, 0, 1]], ['epal_x', 10, 1, true, [0, 0, 1]],
  ['epal_x', 10, 0, false, [0, 0, 1]], ['epal_z', 10, 0, true, [1, 0, 0]],
]) {
  const strip = emitter('beam', 1, moduleOf('orientationaxislock', { lockaxisflags: lock }),
    moduleOf('velocity', { startvelocity: { ...table(x, y, 0), values: [0, 10, x, y, 0, x, y, 0] } }));
  Object.assign(strip.modules[0].values, { screenalignment: 'psa_velocity', buselocalspace: local });
  const effect = new ParticleEffect({ root, parent, assets, model: { emitters: [strip] } });
  assert.deepEqual(effect.emitters[0].lockU, u);
  assert.deepEqual(effect.emitters[0].lockV, lock === 'epal_z' ? [0, 0, 1] : [0, 1, 0]);
  effect.dispose();
}
// Dark beam core with a negative 7 m long axis and a pivot 15% from the end.
for (const [length, flip, expected] of [[-700, false, .35], [-700, true, -.35], [700, false, -.35]]) {
  const beam = emitter('signed strip', 1, moduleOf('size', { startsize: {
    ...table(30, length, 0), values: [Math.min(0, length), Math.max(30, length), 30, length, 0, 30, length, 0],
  }}), moduleOf('velocity', { startvelocity: table(10, 0, 0) }));
  Object.assign(beam.modules[0].values, { screenalignment: 'psa_velocity', offsetcentery: .15, ballowimageflipping: flip });
  const fx = new ParticleEffect({ root, parent, assets, model: { emitters: [beam] } });
  assert.equal(fx.emitters[0].pivotOffset.y, expected);
  fx.dispose();
}
assert.equal(source.visible, false);
assert.equal(source.positions[0], 0);
assert.equal(attached.positions[0], 5);
const { captureFrame, writeFrame } = await import(new URL('native-frame.js', viewer));
const nativeCamera = new THREE.PerspectiveCamera(60, 2, 0.1, 100);
nativeCamera.position.z = 7;
const snapshot = captureFrame({ camera: nativeCamera, readEffectInputs: (width, height, colour) => ({
  depth: new Uint8Array([0, 0, 128, 63]), colour: colour && new Uint8Array([1, 2, 3, 4]),
}) },
  { time: 0.25, effects: [{ effect: fx }] });
assert.deepEqual([snapshot.width, snapshot.height, snapshot.view[14]], [1280, 640, -7]);
for (const [width, expected] of [[1800, 1800], [3440, 2560]]) {
  const scene = captureFrame({ camera: nativeCamera, renderer: { domElement: { width } } }, { effects: [] }, true);
  assert.deepEqual([scene.width, scene.height], [expected, expected / 2]);
}
assert.equal(snapshot.depth, 'AACAPw==');
assert.equal(snapshot.colour, 'AQIDBA==');
assert.equal(snapshot.groups.length, 3);
assert.equal(snapshot.groups[0].factory, 'fparticleoffsetcentervertexfactory');
assert.equal(snapshot.groups[0].instances.length, 20);
assert.equal(snapshot.groups[0].instances[0], 5);
assert.equal(snapshot.groups[0].matrix[12], 4);
assert.equal(snapshot.groups[0].pivot[1], 0.5);
const overlap = new ParticleEffect({ model: { emitters: [emitter('near', 1), emitter('far', 3)] }, root, parent, assets });
overlap.update(0.1);
overlap.emitters[0].particles[0].pos.z = 10;
overlap.emitters[1].particles[0].pos.z = -10;
overlap.write();
for (const direction of [1, -1]) {
  nativeCamera.position.z = 7 * direction;
  nativeCamera.lookAt(0, 0, 0);
  const groups = captureFrame({ camera: nativeCamera }, { time: 0.1, effects: [{ effect: overlap }] }).groups;
  assert.deepEqual(groups.map(g => g.instances[2]), [-10 * direction, 10 * direction]);
}
nativeCamera.position.z = 7;
nativeCamera.lookAt(0, 0, 0);
overlap.dispose();
{
  const effect = new ParticleEffect({ root, parent, assets, seed: 99, parameters: [{ name: 'Lifetime', value: 0 }], model: { emitters: [
    emitter('attached', 1), emitter('world', 2, moduleOf('lifetime', { lifetime: table(2) })),
  ] } });
  effect.useSimulation({ 1: { id: 4, tail: 2, parameters: ['origin'] }, 2: { id: 5, tail: 2, parameters: ['lifetime'] } }, true, 7);
  effect.update(.25);
  effect.deactivate();
  effect.update(.25);
  effect.write();
  assert.deepEqual(effect.emitters.map(e => e.particles.length), [0, 1]);
  const frame = captureFrame({ camera: nativeCamera, renderer: { domElement: { width: 4 } },
    readEffectInputs: () => ({ depth: new Uint8Array(32), colour: new Uint8Array(32) }) },
    { time: .5, effects: [{ effect }] }, true);
  const native = frame.groups.find(g => g.simulation);
  assert.equal(native.instances.length, 0);
  assert.deepEqual(native.simulation, { id: 4, seed: 99, tick: 30, stop: 15, ground: 0, anchor: parent.matrixWorld.elements,
    generation: 7, history: effect.history });
  assert.equal(effect.history[30 * 16 + 12], parent.matrixWorld.elements[12]);
  assert.equal(frame.groups.find(g => !g.simulation).instances.length, 20);
  const wire = new ArrayBuffer(4096);
  writeFrame(wire, frame);
  assert.equal(new Int32Array(wire)[0], 13);
  const originalX = parent.position.x;
  for (let i = 0; i <= 7203; i++) {
    parent.position.x = i;
    effect.recordPose(i);
  }
  parent.position.x = originalX;
  parent.updateMatrixWorld();
  assert.equal(effect.history.length, 7201 * 16);
  native.simulation.history = effect.history;
  native.simulation.tick = 7203;
  const longFrame = new ArrayBuffer(500000);
  writeFrame(longFrame, frame);
  const poses = new Float32Array(longFrame);
  assert.equal(new Int32Array(longFrame)[39], 7201);
  assert.equal(poses[40 + 12], 3);
  assert.equal(poses[40 + 7200 * 16 + 12], 7203);
  effect.write({ system: effect.model.system, index: 2 });
  assert.equal(effect.emitters[0].nativeVisible, false);
  effect.dispose();
}
{
  const programs = { 1: { id: 1, tail: 1, parameters: ['spawn'] }, variants: [
    { values: { spawn: [0], color: [1, 0, .5] }, programs: { 1: { id: 2, tail: 1 } } },
  ] };
  for (const value of [0, 1]) {
    const effect = new ParticleEffect({ root, assets, model: { emitters: [emitter('notify', 1)] },
      parameters: [{ name: 'Color', isVector: true, x: 1, y: 0, z: .5 }, { name: 'Spawn', value }] });
    effect.useSimulation(programs, false);
    assert.equal(effect.emitters[0].nativePlan?.id, value === 0 ? 2 : undefined);
    effect.dispose();
  }
}
{
  const meshes = new EffectAssets();
  meshes.meshes.split = 'two-parts';
  let loaded;
  meshes.gltfLoader.load = (_, done) => { loaded = done; };
  const scene = new THREE.Group();
  const right = new THREE.Mesh(new THREE.PlaneGeometry());
  right.position.x = 2;
  scene.add(new THREE.Mesh(new THREE.PlaneGeometry()), right);
  const split = (i, override, ...modules) => ({
    ...emitter('split', i, moduleOf('typedatamesh', { boverridematerial: override }), ...modules), mesh: 'split',
  });
  const fx = new ParticleEffect({ root, parent, assets: meshes, model: { emitters: [
    split(1, true), split(2, false), split(3, true, moduleOf('meshmaterial', {})),
  ] } });
  assert.ok(fx.emitters.every(e => e.meshPending));
  loaded({ scene });
  assert.ok(fx.emitters.every(e => !e.meshPending));
  const fail = new EffectAssets();
  fail.meshes.split = 'unavailable';
  let failed, refreshed = 0;
  fail.gltfLoader.load = (_, done, progress, error) => { failed = error; };
  fail.onGeometry = () => refreshed++;
  const failedFx = new ParticleEffect({ root, parent, assets: fail, model: { emitters: [split(1, true)] } });
  failed();
  assert.equal(refreshed, 1);
  assert.equal(failedFx.emitters[0].meshPending, false);
  fail.mesh('split', geometry => assert.equal(geometry, null));
  failedFx.dispose();
  const [both, single, slots] = fx.emitters.map(e => e.geometry);
  assert.equal(both.attributes.position.count, 8);
  assert.equal(both.attributes.position.getX(4), 150);
  assert.equal(both.index.count, 12);
  assert.equal(single.index.count, 6);
  assert.equal(slots.index.count, 6);
  meshes.mesh('split', g => assert.equal(g.attributes.position, both.attributes.position), true);
  fx.dispose();
  meshes.textures.spark = meshes.textures.ring = { shader: { factories: { flocalvertexfactory: 'mesh' }, shaders: { mesh: shader } } };
  const paired = new ParticleEffect({ root, parent, assets: meshes, model: { emitters: [
    { ...split(1, true, moduleOf('meshmaterial', {})), meshMaterials: [{ name: 'spark' }, { name: 'ring' }] },
  ] } });
  paired.update(.1);
  paired.write();
  const view = { camera: nativeCamera, renderer: { domElement: { width: 4 } } };
  const capture = () => captureFrame(view, { time: .1, effects: [{ effect: paired }] }, true, {});
  assert.equal(paired.particleCount, 1);
  const pair = capture().groups;
  assert.deepEqual(pair.map(g => g.material), ['spark', 'ring']);
  assert.deepEqual(pair[0].instances, pair[1].instances);
  assert.notEqual(pair[0].meshIndex, pair[1].meshIndex);
  const [a, b] = paired.drawEmitters;
  b.meshGeometry.setAttribute('position', a.meshGeometry.attributes.position);
  b.geometry.setAttribute('position', a.geometry.attributes.position);
  const shared = capture();
  assert.notEqual(shared.groups[0].meshIndex, shared.groups[1].meshIndex);
  paired.useSimulation({ 1: { id: 1, tail: 2 } }, false);
  paired.write();
  assert.deepEqual(capture().groups.map(g => g.simulation.id), [1, 1]);
  paired.write({ system: 'another', index: 1 });
  assert.equal(capture().groups.length, 0);
  paired.dispose();
  assert.ok(paired.drawEmitters.every(e => e.disposed));
}
// Distinct imported materials with the same name retain their bindings in the native frame.
{
  const shared = new EffectAssets();
  const entry = { shader: { factories: { fparticlevertexfactory: 'p' }, shaders: { p: shader } } };
  shared.textures = { 'spark@a': entry, 'spark@b': entry };
  const dup = new ParticleEffect({ root, parent, assets: shared, model: { emitters: [
    { ...emitter('left', 1), materialPackage: 'A' }, { ...emitter('right', 2), materialPackage: 'b' },
  ] } });
  dup.update(.1); dup.write();
  const frame = captureFrame({ camera: nativeCamera, renderer: { domElement: { width: 4 } } },
    { time: .1, effects: [{ effect: dup }] }, true, {});
  assert.deepEqual(frame.groups.map(g => g.material).sort(), ['spark@a', 'spark@b']);
  dup.dispose();
  // Switching from a skill with two imports to a short key must retire both
  // qualified aliases, even if the next skill reuses one package.
  shared.add({ meshes: { 'ring@a': 'a.glb', 'ring@b': 'b.glb' } });
  shared.replace({ textures: { spark: entry }, meshes: { ring: 'a.glb' } });
  assert.equal(shared.key(shared.textures, 'spark', 'A'), 'spark');
  assert.equal(shared.key(shared.meshes, 'ring', 'A'), 'ring');
  assert.equal(shared.textures['spark@b'], undefined);
  shared.replace({});
  assert.equal(shared.textures.spark, undefined);
  assert.equal(shared.meshes.ring, undefined);
}
// A material section indexes its own range inside a shared glTF buffer.
{
  const original = new THREE.PlaneGeometry(3, 1, 3, 1);
  original.setAttribute('uv2', original.attributes.uv.clone());
  original.setAttribute('color', new THREE.Uint8BufferAttribute(new Uint8Array(8 * 4).fill(174), 4, true));
  original.setIndex([5, 4, 7, 5, 7, 6]);
  const section = particleSection(original);
  assert.equal(section.attributes.position.count, 4);
  assert.deepEqual([...section.index.array], [1, 0, 3, 1, 3, 2]);
  assert.deepEqual([...section.attributes.uv2.array], [...original.attributes.uv2.array.slice(8)]);
  assert.equal(section.attributes.color.normalized, true);
  assert.equal(section.attributes.color.array[0], 174);
  assert.equal(original.attributes.position.count, 8);
}
// Repeated rotated meshes must fit the native frame budget without combining their particles.
{
  const meshes = new EffectAssets();
  const base = new THREE.PlaneGeometry(2, 1, 64, 64);
  const original = base.attributes.position.array.slice();
  meshes.meshes = { slab: 'a', other: 'b' };
  meshes.loadedMeshes.set('a', { geometry: base });
  meshes.loadedMeshes.set('b', { geometry: base.clone() });
  meshes.textures.spark = { shader: { factories: { flocalvertexfactory: 'mesh' }, shaders: { mesh: shader } } };
  const slab = (i, yaw, mesh = 'slab') => ({
    ...emitter('slab' + i, i, moduleOf('typedatamesh', { yaw, roll: yaw ? 90 : 0 })), mesh,
  });
  const dart = slab(12, 0);
  dart.modules[0].values.screenalignment = 'psa_velocity';
  const moving = new ParticleEffect({ root, parent, assets: meshes, model: { emitters: [dart] } });
  moving.update(.1);
  const flight = moving.emitters[0];
  for (const [x, y, z] of [[0, 0, .00001], [-2, 1, 3], [0, -1, 0], [0, 0, 0]]) {
    const v = flight.particles[0].vel.set(x, y, z);
    moving.write();
    const aim = new THREE.Vector3(1, 0, 0).applyQuaternion(new THREE.Quaternion().fromArray(flight.quats));
    assert(aim.distanceTo(v.lengthSq() ? v.clone().normalize() : new THREE.Vector3(1, 0, 0)) < .0001);
  }
  moving.dispose();
  for (const [option, eye, x, y] of [
    ['', [0, 3, 0], [0, 1, 0]],
    ['xaxisfacing_negativezup', [0, 0, 2], [0, 0, 1], [0, -1, 0]],
    ['velocityaligned_yaxisfacing', [0, -3, 0], [0, 0, 1], [-1, 0, 0]],
    ['lockedaxis_negativezaxisfacing', [1, 0, 0], [0, 1, 0], [-1, 0, 0]],
  ]) {
    const spec = slab(12, 0);
    Object.assign(spec.modules[0].values, { screenalignment: 'psa_typespecific', sortmode: option ? 'psortmode_viewprojdepth' : 'psortmode_none' });
    if (option) Object.assign(spec.modules.at(-1).values, { bcamerafacing: true, camerafacingoption: option, axislockoption: 'epal_z' });
    const facing = new ParticleEffect({ root, parent, assets: meshes, model: { emitters: [spec] } });
    facing.update(.1);
    const draw = facing.emitters[0], cam = new THREE.PerspectiveCamera();
    draw.particles[0].pos.set(0, 0, 0);
    draw.particles[0].vel.set(0, 0, .001);
    facing.write();
    draw.object.updateWorldMatrix(true, false);
    cam.position.fromArray(eye).applyMatrix4(draw.object.matrixWorld);
    cam.updateMatrixWorld();
    draw.object.userData.prepareParticles(cam);
    const q = new THREE.Quaternion().fromArray(draw.quats);
    assert(new THREE.Vector3(1, 0, 0).applyQuaternion(q).distanceTo(new THREE.Vector3(...x)) < .0001, option);
    if (y) assert(new THREE.Vector3(0, 1, 0).applyQuaternion(q).distanceTo(new THREE.Vector3(...y)) < .0001, option);
    assert.deepEqual(draw.particles[0].pos.toArray(), [0, 0, 0]);
    facing.dispose();
  }
  const repeat = new ParticleEffect({ root, parent, assets: meshes, model: { emitters: [
    ...Array.from({ length: 8 }, (_, i) => slab(i + 1, 90)), slab(9, -90), slab(10, 0), slab(11, 90, 'other'),
  ] } });
  repeat.update(0.1);
  repeat.emitters[0].particles[0].pos.x = 10;
  repeat.write();
  const frame = captureFrame({ camera: nativeCamera, renderer: { domElement: { width: 4 } } },
    { time: 0.1, effects: [{ effect: repeat }] }, true, {});
  assert.equal(frame.omitted, 0);
  assert.equal(frame.meshes.length, 2);
  assert.equal(frame.groups.length, 11);
  assert.equal(frame.groups.filter(g => g.meshIndex === 0).length, 10);
  assert.equal(frame.groups.filter(g => g.meshTurn).length, 10);
  assert.equal(frame.groups.filter(g => g.meshIndex === 0 && g.meshTurn).length, 9);
  assert.equal(new Set(frame.groups.map(g => JSON.stringify(g.meshTurn))).size, 3);
  assert.equal(frame.groups.filter(g => g.instances[0] === 10).length, 1);
  assert.deepEqual(base.attributes.position.array, original);
  assert.deepEqual(frame.meshes[0].vertices, frame.meshes[1].vertices);
  const rotated = repeat.emitters[0];
  const expected = new THREE.Vector3().fromBufferAttribute(rotated.geometry.attributes.position, 0);
  const authored = new THREE.Vector3().fromArray(frame.meshes[0].vertices).applyQuaternion(new THREE.Quaternion().fromArray(rotated.meshTurn));
  assert.ok(authored.distanceTo(expected) < 1e-6);
  const wire = new ArrayBuffer(4 * 1024 * 1024);
  const packet = { ...frame, scene: null, depth: new Uint8Array(32), colour: new Uint8Array(32) };
  const initial = writeFrame(wire, packet);
  const prior = new Map(packet.meshes.map((mesh, i) => [mesh, i]));
  const next = writeFrame(wire, packet, prior);
  assert.ok(next < initial / 10);
  assert.equal(new Int32Array(wire)[0], 17 | 2048);
  assert.deepEqual([...new Int32Array(wire, 38 * 4, 2)], [1, 2]);
  const swapped = { ...packet, meshes: [packet.meshes[1], { ...packet.meshes[0] }] };
  writeFrame(wire, swapped, prior);
  assert.deepEqual([...new Int32Array(wire, 38 * 4, 2)], [2, 0]);
  assert.equal(writeFrame(wire, packet, new Map()), initial);
  const extended = new THREE.PlaneGeometry(1, 1);
  const mirror = new THREE.PlaneGeometry(1, 1, 220, 220);
  mirror.setIndex([0, 1, 2]);
  meshes.loadedMeshes.set('b', { geometry: mirror });
  const detailed = new ParticleEffect({ root, parent, assets: meshes, model: { emitters: [slab(12, 0, 'other')] } });
  detailed.update(.1);
  detailed.write();
  const captureMirror = () => captureFrame({ camera: nativeCamera, renderer: { domElement: { width: 4 } } },
    { time: .1, effects: [{ effect: detailed }] }, true, {});
  const large = captureMirror();
  assert.equal(large.omitted, 0);
  detailed.systemKey = 'test.mirror';
  detailed.emitters[0].geometry.setIndex(new THREE.BufferAttribute(new Uint32Array(120003), 1));
  const overflow = captureMirror();
  assert.equal(overflow.omitted, 1);
  assert.equal(overflow.omission, 'Mesh limit · test.mirror · slab12');
  assert.ok(large.meshes[0].vertices.length > 600000);
  assert.ok(writeFrame(new ArrayBuffer(5 * 1024 * 1024), { ...packet, meshes: large.meshes, groups: large.groups }) > 2400000);
  detailed.dispose();
  mirror.dispose();
  extended.setAttribute('uv3', extended.attributes.uv.clone());
  meshes.meshes.extra = 'c';
  meshes.loadedMeshes.set('c', { geometry: extended });
  const extra = new ParticleEffect({ root, parent, assets: meshes, model: { emitters: [slab(12, 0, 'extra')] } });
  extra.update(.1);
  extra.write();
  const wide = captureFrame({ camera: nativeCamera, renderer: { domElement: { width: 4 } } },
    { time: .1, effects: [{ effect: extra }] }, true, {}).meshes[0];
  assert.equal(wide.stride, 24);
  assert.deepEqual(wide.vertices.slice(20, 24), [0, 0, 0, 1]);
  writeFrame(wire, { ...packet, meshes: [packet.meshes[0], wide] }, prior);
  assert.equal(new Int32Array(wire)[0], 145 | 2048);
  assert.deepEqual([...new Int32Array(wire, 38 * 4, 4)], [1, 0, 24, 96]);
  extra.dispose();
  repeat.dispose();
}
const live = captureFrame({ camera: nativeCamera, renderer: { domElement: { width: 4 } },
  readEffectInputs: (w, h, colour, refresh) => {
    assert.deepEqual([w, h, colour, refresh], [4, 2, true, true]);
    return { depth: new Uint8Array(32).fill(11), colour: new Uint8Array(32).fill(22) };
  }
}, { time: 0.25, effects: [{ effect: fx }] }, true);
const exchange = new ArrayBuffer(4096);
const size = writeFrame(exchange, live);
assert.deepEqual([...new Int32Array(exchange, 0, 3)], [1, 4, 2]);
assert.equal(new Float32Array(exchange)[4], 0.25);
assert.ok(new Uint8Array(exchange, size - 64, 32).every(n => n === 11));
assert.ok(new Uint8Array(exchange, size - 32, 32).every(n => n === 22));
assert.throws(() => writeFrame(new ArrayBuffer(32), live), RangeError);
const { captureScene, sceneLights, writeScene } = await import(new URL('native-scene.js', viewer));
const stage = new THREE.Group();
const box = new THREE.Mesh(new THREE.BoxGeometry());
box.material.userData = { gameSlot: 0, nativeConstants: () => [1, 2, 3, 4] };
const copy = box.clone();
stage.add(box, copy);
const sceneViewer = {
  camera: nativeCamera, renderer: { domElement: { width: 4 } }, grid: new THREE.GridHelper(4, 2),
  state: { model: stage, lods: new Map([[0, [box, copy]], [1, [box]]]), lod: 0, shading: 'game', light: 'studio', toggles: {} },
  backdrop: () => [0.2, 0.3, 0.4],
};
assets.textures.distortion = { shader: { factories: {}, distortionFactories: { fparticlevertexfactory: 'shift' },
  shaders: { shift: { ...shader, constantBuffers: { ark_cb0: [1, 2, 3, 4] } } } } };
const special = new ParticleEffect({ root, parent, assets, model: { emitters: [
  { ...emitter('distortion', 1), material: 'distortion' },
  emitter('light', 3, moduleOf('typedatalight', {}), moduleOf('size', { startsize: table(80, 80, 80) })),
] } });
special.update(0.1);
special.write();
const sample = { effects: [{ effect: special }], time: 0.1 };
const initial = captureScene(sceneViewer, sample);
{
  const geometry = new THREE.BoxGeometry();
  geometry.userData.arkiveNative = true;
  const n = geometry.attributes.position.count;
  geometry.setAttribute('tangent', new THREE.BufferAttribute(new Float32Array(n * 4).fill(1), 4));
  geometry.setAttribute('uv1', new THREE.BufferAttribute(new Float32Array(n * 2).fill(11), 2));
  geometry.setAttribute('uv2', new THREE.BufferAttribute(new Float32Array(n * 2).fill(42), 2));
  const mesh = new THREE.Mesh(geometry);
  mesh.userData.arkiveStableVertexIdUvSet = 2;
  const state = { ...sceneViewer.state, lods: new Map([[0, [mesh]]]), light: 'creator', creatorLighting: true };
  const capture = previous => captureScene({ ...sceneViewer, state }, sample, previous);
  function firstVertex(frame) {
    let vertex;
    const skip = () => {};
    writeScene(frame, skip, skip, values => {
      if (values.length === n * 30) vertex = [values[9], values[12], values[14], values[15]];
    }, skip, skip);
    return vertex;
  }
  const player = capture();
  assert.deepEqual(firstVertex(player), [-1, 11, 0, 0]);
  assert.equal(player.lighting.creator, true);
  assert.equal(capture(player.scene).upload, false);
  state.legacyMaterials = true;
  const legacy = capture(player.scene);
  assert.deepEqual(firstVertex(legacy), [1, 11, 42, 42]);
  state.legacyMaterials = false;
  state.light = 'studio';
  const restored = capture(legacy.scene);
  assert.deepEqual(firstVertex(restored), [-1, 11, 0, 0]);
  assert.equal(restored.lighting.creator, false);
  state.shading = 'recipe';
  assert.deepEqual(firstVertex(capture(restored.scene)), [1, 11, 42, 42]);
  geometry.userData.arkiveNative = false;
  state.shading = 'game';
  assert.deepEqual(firstVertex(capture()), [1, 11, 42, 42]);
  assert.equal(geometry.attributes.tangent.getW(0), 1);
  assert.equal(geometry.attributes.uv2.getX(0), 42);
  geometry.dispose();
}
{
  const geometry = new THREE.BoxGeometry();
  const positions = geometry.attributes.position;
  const target = positions.clone();
  target.setX(0, 4);
  geometry.morphAttributes.position = [target];
  const a = new THREE.Mesh(geometry), b = new THREE.Mesh(geometry);
  const state = { ...sceneViewer.state, lods: new Map([[0, [a, b]]]) };
  const capture = previous => captureScene({ ...sceneViewer, state }, sample, previous);
  const read = data => {
    const x = [], skip = () => {};
    writeScene(data, skip, skip, values => {
      if (values.length === positions.count * 30) x.push(values[0]);
    }, skip, skip);
    return x;
  };
  const base = positions.getX(0);
  a.morphTargetInfluences[0] = .5;
  const first = capture();
  assert.deepEqual(read(first), [(base + 4) * .5, base]);
  assert.equal(capture(first.scene).upload, false);
  geometry.morphTargetsRelative = true;
  b.morphTargetInfluences[0] = 1;
  assert.deepEqual(read(capture(first.scene)), [base + 2, base + 4]);
  assert.equal(positions.getX(0), base);
}
assert.equal(initial.overlays.length, 1);
sceneViewer.arena = true;
assert.equal(captureScene(sceneViewer, sample, initial.scene).overlays.length, 0);
assert.equal(sceneViewer.grid.visible, true);
{
  const group = new THREE.Group();
  const fill = new THREE.Mesh(new THREE.PlaneGeometry(), new THREE.MeshBasicMaterial({ color: 0xff0000, opacity: .25 }));
  const grow = fill.clone();
  grow.scale.x = .5;
  group.position.set(3, .02, -4);
  group.rotation.y = -Math.PI / 2;
  group.add(fill);
  const hit = { group, fill, grow, lines: [{ material: { opacity: 1 } }], shape: 'fan', range: 1200, width: 300, inner: 200 };
  const player = { ...sample, ground: { group, items: [hit] } };
  const capture = viewer => captureScene(viewer, player, initial.scene).overlays;
  const [fan] = capture(sceneViewer);
  assert.equal(fan.ground, true);
  assert.equal(fan.data.length, 16);
  assert.ok(Math.abs(fan.data[2]) < 1e-6 && Math.abs(fan.data[6] - 5 * Math.PI / 6) < 1e-6);
  assert.deepEqual([...fan.data.slice(0, 2)], [3, -4]);
  assert.deepEqual([...fan.data.slice(3, 6)], [1, 12, 2]);
  assert.deepEqual([...fan.data.slice(7)], [0, 1, 0, 0, 1, .25, .5, .25, 0]);
  hit.shape = 'rectangle';
  group.position.x = 8;
  assert.deepEqual([...capture(sceneViewer)[0].data.slice(0, 8)], [8, -4, fan.data[2], 1, 12, 2, 1.5, 1]);
  hit.shape = 'circle';
  grow.visible = false;
  const [ring] = capture(sceneViewer);
  assert.ok(Math.abs(ring.data[6] - Math.PI) < 1e-6);
  assert.equal(ring.data[14], 0);
  assert.deepEqual(capture({ ...sceneViewer, arenaFloor: false }), capture({ ...sceneViewer, arena: false, grid: null }));
  group.visible = false;
  assert.equal(capture(sceneViewer).length, 0);
}
sceneViewer.arena = false;
assert.equal(captureScene(sceneViewer, sample, initial.scene).overlays.length, 1);
assert.equal(initial.scene.streams.size, 1);
assert.equal(initial.parts.length, 2);
assert.equal(initial.lights.length, 8);
assert.equal(initial.lights[0], 4);
assert.ok(Math.abs(initial.lights[3] - 0.8) < 0.0001);
assert.equal(captureFrame(sceneViewer, sample).groups.length, 0);
const nativeInput = captureFrame(sceneViewer, sample, true, initial);
assert.equal(nativeInput.groups[0].distortion, true);
assert.deepEqual(nativeInput.groups[0].constants, [1, 2, 3, 4]);
const sceneBytes = new ArrayBuffer(16384);
const uploaded = writeFrame(sceneBytes, nativeInput);
assert.equal(new Int32Array(sceneBytes)[0], 3);
{
  const editor = { ...sceneViewer, centimetres: true, state: { light: 'studio', toggles: {} } };
  const standalone = captureScene(editor, sample);
  assert.equal(standalone.parts.length, 0);
  assert.ok(Math.abs(standalone.lights[3] - .008) < .00001);
  const frame = captureFrame(editor, sample, true, standalone);
  assert.ok(frame.shaders.some(([name]) => name === 'distortion'));
  assert.ok(writeFrame(sceneBytes, frame) > 0);
  assert.equal(new Int32Array(sceneBytes)[0], 35);
  assert.equal(writeFrame(sceneBytes, nativeInput), uploaded);
}
{
  const flash = new THREE.Vector4(.03, .35, 1, .6);
  const scene = captureScene(sceneViewer, { ...sample, flash });
  const cue = scene.overlays.at(-1);
  assert.equal(cue.flash, true);
  assert.deepEqual(cue.data, new Float32Array(flash.toArray()));
  assert.equal(writeFrame(sceneBytes, { ...nativeInput, scene }), uploaded + 8 + cue.data.byteLength);
  flash.w = 0;
  assert.equal(captureScene(sceneViewer, { ...sample, flash }).overlays.length, 1);
}
{
  const bones = new Float32Array(32);
  const skinned = { ...nativeInput, scene: { ...initial, parts: initial.parts.map(part => ({ ...part, bones })) } };
  assert.equal(writeFrame(sceneBytes, skinned), uploaded + bones.byteLength);
  skinned.scene.parts[1].bones = bones.slice();
  assert.equal(writeFrame(sceneBytes, skinned), uploaded + 2 * bones.byteLength);
}
{
  const emitter = { factory: 'fparticlevertexfactory', materialName: 'glow', model: { enabled: true } };
  const warm = { effects: [{ emitters: [emitter, emitter, { ...emitter, distortion: { factory: 'offset' } }] }] };
  const hinted = captureFrame(sceneViewer, { ...sample, warm }, true, initial);
  assert.deepEqual(hinted.shaders, [['glow', emitter.factory], ['glow', 'distort:offset']]);
  assert.ok(writeFrame(sceneBytes, hinted) > uploaded);
  assert.equal(new Int32Array(sceneBytes)[0], 35);
  assert.equal(captureFrame(sceneViewer, { ...sample, warm }, true, { upload: false }).shaders, null);
}
copy.visible = false;
const next = captureScene(sceneViewer, sample, initial.scene);
assert.equal(next.upload, false);
assert.equal(next.parts[1], null);
assert.ok(writeFrame(sceneBytes, captureFrame(sceneViewer, sample, true, next)) < uploaded - 2000);
{
  const target = { kind: 3, width: 8, height: 48, values: [0, 1, 0, 1, 0, 0], pixels: new Uint8Array(8 * 48 * 4).fill(21) };
  const sky = { ...target, kind: 4, pixels: new Uint8ClampedArray(target.pixels.length).fill(77) };
  sceneViewer.renderer.readRenderTargetPixels = () => assert.fail('native reflections must not read a WebGL target');
  sceneViewer.nativeLighting = () => ({ target, sky, blur: 0.25, background: 2 });
  sceneViewer.state.light = 'game';
  const lit = captureScene(sceneViewer, sample, next.scene);
  assert.equal(lit.lighting.mode, 3);
  const memory = new ArrayBuffer(16 * 1024 * 1024);
  const used = writeFrame(memory, captureFrame(sceneViewer, sample, true, lit));
  const length = target.pixels.length;
  assert.equal(new Uint8Array(memory, used - length)[0], 77);
  assert.equal(new Uint8Array(memory, used - length * 2 - 36)[0], 21);
  for (const mode of ['studio', 'headlight', 'flat', 'game']) {
    sceneViewer.state.light = mode;
    const again = captureScene(sceneViewer, sample, lit.scene);
    assert.deepEqual(again.lighting.pixels, [null, null]);
    assert.equal(writeFrame(sceneBytes, captureFrame(sceneViewer, sample, true, again)), used - (length + 32) * 2);
  }
  sceneViewer.state.legacyMaterials = true;
  sceneViewer.state.debugOutput = 'o5.w';
  const comparison = captureScene(sceneViewer, sample, lit.scene);
  assert.equal(comparison.lighting.channel, 16);
  assert.deepEqual(comparison.lighting.pixels, [target, sky]);
  delete sceneViewer.state.legacyMaterials;
  delete sceneViewer.state.debugOutput;
  assert.deepEqual(captureScene(sceneViewer, sample, comparison.scene).lighting.pixels, [target, sky]);
  const rgbm = { ...target, width: 128, height: 768, pixels: new Uint8Array(128 * 768 * 4),
    reflection: new Uint8Array(524268).fill(17) };
  sceneViewer.nativeLighting = () => ({ target: rgbm });
  const high = captureScene(sceneViewer, sample, lit.scene);
  assert.equal(high.lighting.pixels[0].kind, 5);
  assert.equal(high.lighting.pixels[0].pixels, rgbm.reflection);
  const bytesUsed = writeFrame(memory, captureFrame(sceneViewer, sample, true, high));
  assert.equal(new Uint8Array(memory)[bytesUsed - 5], 17);
  assert.equal(captureScene(sceneViewer, sample, high.scene).lighting.pixels[0], null);
  sceneViewer.state.legacyMaterials = true;
  assert.equal(captureScene(sceneViewer, sample, high.scene).lighting.pixels[0].kind, 3);
  delete sceneViewer.state.legacyMaterials;
  sceneViewer.nativeLighting = () => ({ target: { ...target, width: 300 } });
  assert.throws(() => captureScene(sceneViewer, sample, lit.scene), /environment map/);
  delete sceneViewer.nativeLighting;
  sceneViewer.state.light = 'studio';
}
sceneViewer.state.lod = 1;
assert.equal(captureScene(sceneViewer, sample, initial.scene).upload, true);
sceneViewer.state.toggles.wireframe = true;
assert.equal(captureScene(sceneViewer, sample, initial.scene).lighting.flags, 8);
sceneViewer.state.geometryRevision = 1;
assert.equal(captureScene(sceneViewer, sample, next.scene).upload, true);
{
  const state = { ...sceneViewer.state, toggles: { backfaces: true }, lod: next.scene.lod };
  const editor = { ...sceneViewer, state, nativeLighting: null };
  const modes = ['game', 'recipe', 'stored', 'materialIds', 'vertexColors', 'clay'];
  let prior;
  for (const [mode, shading] of modes.entries()) {
    state.shading = shading;
    const update = captureScene(editor, sample, prior);
    assert.equal(update.lighting.flags, 16 | mode);
    assert.equal(update.upload, !prior);
    prior = update.scene;
  }
  state.geometryRevision++;
  assert.ok(captureScene(editor, sample, prior).upload);
}
special.dispose();
const offsets = assets.textures.distortion.shader;
{
  const factory = 'fparticlebeamtrailvertexfactory';
  offsets.distortionFactories[factory] = 'shift';
  const effect = new ParticleEffect({ root, parent, assets, model: { emitters: [
    { ...emitter('distortion', 1, moduleOf('typedataribbon', {})), material: 'distortion' },
  ] } });
  effect.useSimulation({ 1: { id: 15, tail: 1, ribbon: true } }, false);
  effect.update(.25);
  effect.write();
  const frame = captureFrame(sceneViewer, { time: .25, effects: [{ effect }] }, true, initial);
  assert.equal(frame.omitted, 0);
  assert.equal(frame.groups[0].factory, factory);
  assert.equal(frame.groups[0].simulation.id, 15);
  assert.equal(frame.groups[0].distortion, true);
  effect.dispose();
  delete offsets.distortionFactories[factory];
}
{
  const screen = { factories: { fparticlevertexfactory: 'scene' }, shaders: { scene: shader }, materialMap: 'FX_N_Po_Basewater' };
  assets.textures.screen = { shader: screen };
  assets.textures.noScene = { shader: { ...screen, shaders: { scene: { ...shader, samplers: {} } } } };
  const effect = new ParticleEffect({ root, parent, assets, model: { emitters: [
    { ...emitter('water', 1), material: 'screen' },
    { ...emitter('unbound', 2), material: 'noScene' },
  ] } });
  effect.useSimulation({ 1: { id: 9, tail: 1 } }, false);
  effect.update(.25);
  effect.write();
  const groups = captureFrame(sceneViewer, { time: .25, effects: [{ effect }] }, true, initial).groups;
  assert.equal(groups.length, 1);
  assert.equal(groups[0].simulation.id, 9);
  assert.equal(groups[0].distortion, false);
  assert.equal(effect.emitters[1].visible, false);
  effect.dispose();
}
{
  offsets.shaders.shift.timeRates = [2, 0, -1, 0];
  const effect = new ParticleEffect({ root, parent, assets, model: { emitters: [
    { ...emitter('distortion', 1), material: 'distortion' },
  ] } });
  effect.useSimulation({ 1: { id: 12, tail: 1 } }, false);
  effect.update(.25);
  effect.write();
  const input = { time: .25, effects: [{ effect }] };
  const group = captureFrame(sceneViewer, input, true, initial).groups[0];
  assert.equal(group.simulation.id, 12);
  assert.equal(group.distortion, true);
  assert.equal(group.instances.length, 0);
  assert.ok(Math.abs(group.constants[0] - 1.5) < 1e-6);
  assert.ok(Math.abs(group.constants[2] - 2.75) < 1e-6);
  assert.equal(captureFrame(sceneViewer, input).groups.length, 0);
  effect.write({ system: 'other', index: 1 });
  assert.equal(captureFrame(sceneViewer, input, true, initial).groups.length, 0);
  effect.dispose();
  delete offsets.shaders.shift.timeRates;
}
offsets.factories.fparticlevertexfactory = 'base';
offsets.shaders.base = shader;
// Untagged heat shimmer (Infernas KZSD breath). The colour and offset
// passes bind the same texture, but only the second one actually reads it.
for (const [colour, zeroOffset, blendMode, shift] of [
  ['ark_o0.xyz = ark_in5.www;', false, 'BLEND_Additive', true],
  ['ark_o0 = texture(ark_gt1, uv);', false, 'BLEND_Additive', false],
  ['ark_o0.xyz = ark_in5.www;', true, 'BLEND_Additive', false],
  ['ark_o0.xyz = ark_in5.www;', false, 'BLEND_Translucent', false],
]) {
  assets.textures.heat = { shader: { ...offsets, blendMode, shaders: {
    base: { ...shader, function: colour }, shift: { ...offsets.shaders.shift, zeroOffset, function: 'ark_o0 = texture(ark_gt1, uv);' },
  } } };
  const effect = new ParticleEffect({ root, parent, assets, model: { emitters: [
    { ...emitter('heat', 1), material: 'heat' },
  ] } });
  effect.update(.1);
  effect.write();
  const frame = captureFrame(sceneViewer, { effects: [{ effect }], time: .1 }, true, initial);
  assert.equal(frame.groups.length, 1);
  assert.equal(frame.groups[0].distortion, shift);
  effect.dispose();
}
delete assets.textures.heat;
offsets.shaders.shift.zeroOffset = true;
const restored = new ParticleEffect({ root, parent, assets, model: { emitters: [
  { ...emitter('distortion', 1), material: 'distortion' },
] } });
restored.update(0.1);
restored.write();
assert.equal(restored.emitters[0].shaderId, 'base');
assert.equal(restored.emitters[0].geometry.instanceCount, 1);
assert.equal(restored.emitters[0].distortionCount, 0);
restored.dispose();
assert.ok(Math.abs(detached.positions[0] - 4.01) < 1e-5);
const before = [...random.positions];
fx.reset();
for (let i = 0; i < 30; i++) fx.update(1 / 120);
fx.write();
assert.deepEqual([...random.positions], before);
assert.equal(attached.positions[0], 5);

function simulate(spec, count, required = {}) {
  Object.assign(spec.modules[0].values, required);
  spec.modules[1].values.burstlist[0].count = count;
  const effect = new ParticleEffect({ root, parent, assets, model: { emitters: [spec] } });
  effect.update(0.1);
  effect.write();
  return effect;
}

{
  const range = { ...table(0, 0, 0), chunkSize: 6, values: [0, 0, 1, 2, 3, 5, 10, 15] };
  assert.deepEqual(sampleTable({ ...range, operation: 3 }, 0, [.75, 0, 0]), [5, 10, 15]);
  assert.deepEqual(sampleTable({ ...range, operation: 3 }, 0, [.25, 1, 1]), [1, 2, 3]);
  assert.deepEqual(sampleTable({ ...range, axisLock: 4 }, 0, [.25, 1, 1]), [2, 4, 6]);
  const curve = { ...table(0, 0, 0), values: [0, 0, 1, 2, 3, 9, 4, 3, 0, 0, 0], curve: [
    { time: 0, mode: 'cim_curveuser', leave: [2, 0, 0] },
    { time: 2, mode: 'cim_constant', arrive: [0, 0, 0] },
    { time: 3, mode: 'cim_linear' },
  ] };
  assert.deepEqual(sampleTable(curve, -1, []), [1, 2, 3]);
  assert.deepEqual(sampleTable(curve, 1, []), [5.5, 3, 3]);
  assert.deepEqual(sampleTable(curve, 2.5, []), [9, 4, 3]);
  assert.deepEqual(sampleTable(curve, 4, []), [0, 0, 0]);
  const scalar = { dimensions: 1, values: [0, 1, 0, 1, 0], curve: [
    { time: 0, mode: 'cim_curveuser', leave: [2] },
    { time: .5, mode: 'cim_constant', arrive: [0] }, { time: 1, mode: 'cim_linear' },
  ] };
  assert.equal(sampleTable(scalar, .25, []), .625);
  assert.equal(sampleTable(scalar, .75, []), 1);
  assert.equal(surfaceHeight([10, 30, 30, 50], 0, 0), .3);
  assert.equal(surfaceHeight([10, 30, 30, null], 0, 0), null);
  assert.equal(surfaceHeight([10, 30, 30, 500], 0, 0), 5);
  assert.equal(surfaceHeight([10, 30, 30, 50], 1, 0), null);

  const light = simulate(emitter('lamp', 1, ef('typedatalight', {
    light: { radius: 200, lightcolor: [1, 0, 1], brightness: 10, falloffexponent: 3 },
  })), 1);
  assert.deepEqual(sceneLights({ effects: [{ effect: light }] }).slice(3), [2, 10, 0, 10, 3]);
  light.dispose();
  const lamp = new ParticleEffect({ root, parent, assets, model: { emitters: [
    emitter('lamp', 1, ef('typedatalight', { light: { lightcolor: [1, 0, 1], brightness: 10, falloffexponent: 3 } })),
  ] } });
  lamp.useSimulation({ 1: { id: 4, tail: 2, light: true } }, false);
  lamp.update(.1);
  lamp.write();
  const lit = { time: .1, effects: [{ effect: lamp }] };
  const request = captureFrame(sceneViewer, lit, true, initial);
  assert.equal(request.groups[0].factory, 'light');
  assert.deepEqual(request.groups[0].constants, [10, 0, 10, 3]);
  assert.equal(sceneLights(lit).length, 0);
  assert.ok(writeFrame(sceneBytes, request) > 0);
  lamp.dispose();

  const colour = { name: 'Color', dimensions: 3, constant: [4, 2.5, 1], modes: Array(3).fill('dpm_direct') };
  const coloured = new ParticleEffect({ root, parent, assets, parameters: [{ name: 'Color', isVector: true, x: 1, y: 2, z: 5 }],
    model: { emitters: [emitter('lamp', 1, ef('typedatalight', { light: { radius: 200, lightcolor: [1, .5, .2], brightness: 10 } }),
      moduleOf('coloroverlife', { coloroverlife: colour }))] } });
  coloured.update(.1);
  coloured.write();
  assert.deepEqual(sceneLights({ effects: [{ effect: coloured }] }).slice(3), [2, 2, 4, 10, 2]);
  coloured.dispose();

  const multiplier = { name: 'Color', dimensions: 3, constant: [5, 4, 3], modes: Array(3).fill('dpm_normal'),
    minInput: [0, 0, 0], minOutput: [0, 0, 0], maxInput: [100, 100, 100], maxOutput: [100, 100, 100],
    multiply: true, base: table(2, 1, .5) };
  const hdr = simulate(emitter('hdr', 1, moduleOf('color', { startcolor: multiplier })), 1);
  assert.deepEqual(hdr.emitters[0].particles[0].color, [10, 4, 1.5]);
  hdr.dispose();
}

for (const index of [1, 2]) {
  const source = emitter('moving', index, moduleOf('velocity', { startvelocity: table(100, 0, 0) }),
    moduleOf('rotation', { startrotation: table(.5) }));
  const child = emitter('child', 3, ef('locationemitter', { emittername: 'moving', inheritsourcevelocity: true,
    inheritsourcevelocityscale: .5, binheritsourcerotation: true, inheritsourcerotationscale: .25 }));
  const linked = new ParticleEffect({ root, parent, assets, model: { emitters: [child, source] } });
  linked.update(.1);
  const particle = linked.emitters[0].particles[0];
  assert.ok(Math.abs(particle.vel.x - 50) < 1e-5);
  assert.equal(particle.rot, Math.PI / 4);
  linked.dispose();
}

for (const local of [true, false]) {
  const follow = simulate(emitter('curve', 1,
    moduleOf('location', { startlocation: table(800, 800, 800) }),
    moduleOf('lifetime', { lifetime: table(0.4) }),
    moduleOf('locationdirect', {
      location: { ...table(0, 0, 0), values: [0, 1000, 0, 0, 0, 1000, 20, 40], timeScale: 1 },
      locationoffset: table(10, 5, 0),
    })), 1, { buselocalspace: local });
  const particle = follow.emitters[0].particles[0];
  const expected = new THREE.Vector3(260, 10, 10);
  if (!local) parent.localToWorld(expected);
  assert.ok(particle.pos.distanceTo(expected) < 1e-5);
  assert.ok(Math.abs(particle.vel.x - (local ? 2500 : 25)) < 1e-4);
  follow.dispose();
}
assets.textures.spark.shader.factories.fparticlebeamtrailvertexfactory = 'normal';
const mover = new THREE.Group();
mover.scale.setScalar(0.01);
root.add(mover);
const flipbook = simulate(emitter('smoke', 1, moduleOf('subuv', { subimageindex: table(15.25) })), 1,
  { subimages_horizontal: 8, subimages_vertical: 4, interpolationmethod: 'psuvim_linear_blend' });
const flip = flipbook.emitters[0];
assert.deepEqual(flip.subImages, [8, 4]);
assert.equal(flip.material.uniforms.blendFrames.value, 1);
assert.equal(flip.sizes[2], 15.25);
assert.equal(flip.nextFrames[0], 16);
flipbook.dispose();
const stream = emitter('continuous', 1, moduleOf('velocity', { startvelocity: table(60, 0, 0) }));
Object.assign(stream.modules[1].values, { burstlist: [], rate: table(240) });
const fast = new ParticleEffect({ root, parent: mover, assets, model: { emitters: [stream] } });
fast.update(1 / 60);
assert.deepEqual(fast.emitters[0].particles.map(p => p.pos.x), [0.75, 0.5, 0.25, 0]);
fast.update(1 / 60);
assert.deepEqual(fast.emitters[0].particles.map(p => p.pos.x), [1.75, 1.5, 1.25, 1, 0.75, 0.5, 0.25, 0]);
fast.dispose();
const mount = new THREE.Group();
mount.scale.setScalar(.01);
mount.rotation.y = Math.PI / 2;
mount.position.y = 3;
root.add(mount);
for (const index of [1, 2]) {
  const bolt = emitter('bolt', index, moduleOf('velocity', { startvelocity: table(120, 0, 0), binworldspace: true }),
    moduleOf('acceleration', { acceldata: table(60, 0, 0), balwaysinworldspace: true }));
  const shot = new ParticleEffect({ root, parent: mount, assets, model: { emitters: [bolt] } });
  shot.update(1 / 60);
  const velocity = shot.emitters[0].particles[0].vel.clone();
  if (index === 1) velocity.applyMatrix3(new THREE.Matrix3().setFromMatrix4(mount.matrixWorld));
  assert.ok(velocity.distanceTo(new THREE.Vector3(1.21, 0, 0)) < 1e-5);
  shot.dispose();
  for (const world of [true, false]) {
    const absolute = emitter('absolute', index, ef('velocityoverlifetime', {
      absolute: true, binworldspace: world, veloverlife: table(120, 0, 0),
    }));
    const trail = new ParticleEffect({ root, parent: mount, assets, model: { emitters: [absolute] } });
    trail.update(1 / 60);
    const position = trail.emitters[0].particles[0].pos.clone();
    if (index === 1) mount.localToWorld(position);
    assert.ok(position.distanceTo(new THREE.Vector3(world ? .02 : 0, 3, world ? 0 : -.02)) < 1e-5);
    trail.dispose();
  }
  for (const skip of [0, 1]) {
    const ice = emitter('ice', index, moduleOf('locationonground', { foffsetheight: 10, skiplocation: table(skip) }));
    const patch = new ParticleEffect({ root, parent: mount, assets, model: { emitters: [ice] } });
    patch.update(1 / 60);
    const pos = patch.emitters[0].particles[0].pos.clone();
    if (index === 1) mount.localToWorld(pos);
    assert.ok(Math.abs(pos.y - (skip ? 3 : .1)) < 1e-5);
    patch.dispose();
  }
}
root.remove(mount);
const ring = emitter('radial', 1, moduleOf('locationprimitivecylinder', {
  heightaxis: 'pmlpc_heightaxis_x', startradius: table(10), startheight: table(20), surfaceonly: true,
  positive_x: false, negative_z: false, velocity: true, velocityscale: table(2),
}));
ring.modules[1].values.burstlist = [{ count: 32 }];
const spray = new ParticleEffect({ root, parent: mover, assets, model: { emitters: [ring] } });
spray.update(1 / 60);
assert.equal(spray.emitters[0].particles.length, 32);
for (const { pos, vel } of spray.emitters[0].particles) {
  assert.ok(pos.x <= 0 && pos.x >= -10 && pos.y >= 0);
  assert.ok(vel.x === 0 && Math.abs(vel.length() - 20) < 1e-5);
}
spray.dispose();
const generator = emitter('source', 0, moduleOf('eventgenerator', { events: [
  { type: 'epet_spawn', customname: 'Center', frequency: 2 },
  { type: 'epet_death', customname: 'center' },
] }), moduleOf('location', { startlocation: table(100, 0, 0) }));
generator.modules[1].values.burstlist = [{ count: 4 }];
const receiver = emitter('sparks', 2, moduleOf('eventreceiverspawn', {
  eventgeneratortype: 'epet_spawn', eventname: 'center', spawncount: table(3),
}), moduleOf('eventgenerator', { events: [{ type: 'epet_spawn', customname: 'center' }] }));
receiver.modules[1].values.burstlist = [];
const events = new ParticleEffect({ root, parent, assets, model: { emitters: [receiver, generator] } });
for (let pass = 0; pass < 2; pass++) {
  events.reset();
  events.update(2 / 60);
  assert.equal(events.emitters[0].particles.length, 6);
  assert.ok(events.emitters[0].particles.every(p => Math.abs(p.pos.x - (parent.position.x + parent.scale.x * 100)) < 1e-5));
}
events.dispose();
const debris = emitter('debris', 0, moduleOf('velocity', { startvelocity: table(0, 0, -120) }),
  moduleOf('location', { startlocation: table(0, 0, 1) }),
  moduleOf('collision', { dampingfactor: table(.1, .2, .5), maxcollisions: table(2), collisioncompletionoption: 'epcc_freezemovement' }),
  moduleOf('eventgenerator', { events: [{ type: 'epet_collision', customname: 'hit', bfirsttimeonly: true }] }));
const chips = emitter('chips', 2, moduleOf('eventreceiverspawn', {
  eventgeneratortype: 'epet_collision', eventname: 'hit', spawncount: table(2), binheritvelocity: true,
  inheritvelocityscale: table(1, 1, .5),
}));
chips.modules[1].values.burstlist = [];
const impact = new ParticleEffect({ root, parent, assets, model: { emitters: [debris, chips] } });
for (let pass = 0; pass < 2; pass++) {
  impact.reset();
  impact.update(1 / 60);
  const rock = impact.emitters[0].particles[0];
  assert.equal(rock.pos.y, 0);
  assert.equal(rock.vel.y, 60);
  assert.equal(rock.bounces, 1);
  const pieces = impact.emitters[1].particles;
  assert.equal(pieces.length, 2);
  assert.ok(Math.abs(pieces[0].vel.y - .3) < 1e-6);
  rock.vel.y = -60;
  impact.update(2 / 60);
  assert.ok(rock.resting);
  assert.equal(rock.vel.length(), 0);
  assert.equal(pieces.length, 2);
}
impact.dispose();
for (const local of [true, false]) {
  const falling = emitter('falling', 1, moduleOf('velocity', { startvelocity: table(0, 0, -60) }),
    moduleOf('killheight', { babsolute: true, bfloor: true }),
    moduleOf('eventgenerator', { events: [{ type: 'epet_death', customname: 'stop' }] }));
  falling.modules[0].values.buselocalspace = local;
  const end = emitter('end', 2, moduleOf('eventreceiverspawn', {
    eventgeneratortype: 'epet_death', eventname: 'stop', spawncount: table(1),
  }));
  end.modules[1].values.burstlist = [];
  const drops = new ParticleEffect({ root, parent, assets, ground: -.015, model: { emitters: [falling, end] } });
  drops.update(1 / 60);
  assert.equal(drops.emitters[0].particles.length, 1);
  drops.update(1 / 60);
  assert.equal(drops.emitters[0].particles.length, 0);
  assert.equal(drops.emitters[1].particles.length, 1);
  assert.ok(Math.abs(drops.emitters[1].particles[0].pos.y + .02) < 1e-6);
  drops.dispose();
}
for (const settings of [{}, { bclipsourcesegement: true }, { bclipsourcesegement: false }, { bclipsourcesegment: false }]) {
  const clip = settings.bclipsourcesegement ?? settings.bclipsourcesegment ?? true;
  const strip = emitter('hand', 2, moduleOf('typedataribbon', settings),
    moduleOf('lifetime', { lifetime: table(2) }));
  mover.position.x = 0;
  const hand = new ParticleEffect({ root, parent: mover, assets, model: { emitters: [strip] } });
  hand.update(1 / 60);
  mover.position.x = 2;
  hand.update(1 / 60);
  hand.write();
  assert.equal(hand.emitters[0].particles.length, 1);
  assert.equal(hand.emitters[0].geometry.instanceCount, clip ? 0 : 1);
  if (!clip) assert.equal(hand.emitters[0].ribbonFields.end[0], 2);
  hand.deactivate();
  hand.write();
  assert.equal(hand.emitters[0].geometry.instanceCount, 0);
  hand.dispose();
}
const path = emitter('distance', 2, moduleOf('spawnperunit', { unitscalar: 40, spawnperunit: table(1), maxframedistance: 150 }),
  moduleOf('size', { startsize: table(10, 10, 10) }),
  moduleOf('sizescalebytime', { sizescalebytime: table(2, 3, 4) }));
path.modules[1].values.burstlist = [];
const moving = new ParticleEffect({ root, parent: mover, assets, model: { emitters: [path] } });
for (let repeat = 0; repeat < 2; repeat++) {
  mover.position.x = 0;
  moving.reset();
  for (const x of [0, 0.2, 1.2, 1.2, 9]) {
    mover.position.x = x;
    moving.update(1 / 60);
  }
  moving.write();
  const particles = moving.emitters[0];
  assert.deepEqual(particles.particles.map(p => Math.round(p.pos.x * 100)), [40, 80, 120]);
  assert.deepEqual([...particles.sizes.slice(0, 2)].map(x => Math.round(x * 100)), [20, 30]);
}
moving.dispose();
root.remove(mover);
for (const angle of [30, 230]) {
  const arc = simulate(emitter('lightning', 1, moduleOf('locationprimitivecylinderspin', {
    startcylinderrot: table(angle), startradius: table(8), negative_x: false, negative_y: false, surfaceonly: true,
  })), 2);
  const a = angle * Math.PI / 180;
  const point = new THREE.Vector3(8 * Math.cos(a), 0, 8 * Math.sin(a));
  assert.ok(arc.emitters[0].particles.every(p => p.pos.distanceTo(point) < 1e-5));
  arc.dispose();
}
{
  const ring = simulate(emitter('ring', 1, ef('locationcirclesurface', {
    surfaceaxis: 'pmlcs_circle_axis_yz', startradius: table(20),
  })), 7);
  const points = ring.emitters[0].particles.map(p => p.pos);
  assert.equal(new Set(points.map(p => p.toArray().join(','))).size, 6);
  assert.ok(points.every(p => p.x === 0 && Math.abs(p.length() - 20) < 1e-6));
  assert.ok(points[0].equals(points[6]));
  ring.dispose();

  const stacked = simulate(emitter('ice', 1,
    moduleOf('locationprimitivesphere', { startradius: table(1), surfaceonly: true }),
    ef('locationcirclesurface', { startradius: table(20), splitcirclecount: 12 }),
    moduleOf('velocity', { startvelocity: table(10, 0, 0) }),
    moduleOf('velocity', { startvelocity: table(0, 0, 20) })), 12);
  stacked.emitters[0].particles.forEach((p, i) => {
    const angle = 2 * Math.PI * (i + .5) / 12;
    const center = new THREE.Vector3(20 * Math.cos(angle) + 1, 2, 20 * Math.sin(angle));
    assert.ok(Math.abs(p.pos.distanceTo(center) - 1) < 1e-5);
  });
  stacked.dispose();

  const spin = simulate(emitter('seeded', 1, ef('locationprimitivecylinderspin_seeded', {
    startradius: table(10), spinangle: table(-90), surfaceonly: true, randomseedinfo: { randomseeds: [74] },
  })), 10);
  const positions = () => spin.emitters[0].particles.map(p => p.pos.toArray());
  const first = positions();
  assert.equal(new Set(first.map(p => p[0])).size, 10);
  assert.ok(first.every(([x, y, z]) => x >= 0 && y === 0 && z <= 0));
  spin.reset();
  spin.update(.1);
  assert.deepEqual(positions(), first);
  spin.dispose();

  const orbit = simulate(emitter('tilted', 1, moduleOf('location', { startlocation: table(10, 12, 0) }),
    ef('vortex', { dirx: 1, dirz: 0, posy: 2, power: 90 })), 1);
  const point = orbit.emitters[0].particles[0].pos;
  assert.ok(point.y > 1 && Math.abs(point.distanceTo(new THREE.Vector3(10, 0, 2)) - 10) < 1e-5);
  orbit.dispose();
}
const ribbon = simulate(emitter('trail', 1, moduleOf('typedataribbon', { tilingdistance: 5, distancetessellationstepsize: 2 }),
  moduleOf('locationprimitivecylinderspin', { spinaxis: 'pmlpcs_axis_x', startcylinderrot: table(90),
    startradius: table(2), surfaceonly: true })), 3);
const trail = ribbon.emitters[0];
assert.ok(trail.particles[0].pos.distanceTo(new THREE.Vector3(0, 0, 2)) < 1e-5);
trail.particles.forEach((p, i) => p.pos.set(i * 5, 0, 0));
ribbon.write();
assert.equal(trail.geometry.instanceCount, 2);
assert.deepEqual([...trail.ribbonFields.uv.slice(0, 8)], [1, 0.5, 2, 1, 0.5, 0, 1, 0]);
assert.equal(trail.ribbonFields.before[3], 3);
assert.equal(trail.ribbonFields.end[0], 5);
assert.equal(trail.ribbonFields.after[0], 10);
trail.particles[2].pos.set(5, 5, 0);
ribbon.write();
assert.equal(trail.ribbonFields.before[3], 4);
trail.ribbon.maxtessellationbetweenparticles = 1;
ribbon.write();
assert.equal(trail.ribbonFields.before[3], 2);
delete trail.ribbon.maxtessellationbetweenparticles;
trail.particles[2].pos.set(10, 0, 0);
ribbon.write();
const strip = captureFrame({ camera: nativeCamera }, { time: 0.1, effects: [{ effect: ribbon }] }).groups[0];
assert.equal(strip.instances.length, 60);
assert.deepEqual(strip.instances.slice(16, 19), [1, 2, 3]);
assert.deepEqual(strip.instances.slice(56, 59), [0, 0, 0]);
trail.particles[1].pos.set(0, 0, 0);
trail.particles[1].alpha = 0.5;
ribbon.write();
assert.equal(trail.geometry.instanceCount, 1);
assert.equal(trail.colors[3], 0.5);
assert.equal(trail.ribbonFields.end[0], 10);
assert.deepEqual([...trail.ribbonFields.uv.slice(0, 4)], [1, 0, 2, 0]);
trail.particles[2].pos.set(0, 0, 0);
ribbon.write();
assert.equal(trail.geometry.instanceCount, 0);
trail.particles.length = 1;
ribbon.write();
assert.equal(trail.geometry.instanceCount, 0);
ribbon.dispose();

assets.textures.spark.shader.factories.flocaldecalvertexfactory = 'projection';
assets.textures.spark.shader.shaders.projection = {
  ...shader, firstParameter: 3, constantBuffers: { ark_cb0: Array(12).fill(1) },
};
const decal = simulate(emitter('mark', 1, moduleOf('typedatadecal', { nearplane: -80, farplane: 300 }),
  moduleOf('size', { startsize: table(40, 60, 0) })), 1, { screenalignment: 'psa_square' });
const mark = captureFrame({ camera: nativeCamera }, { time: 0.1, effects: [{ effect: decal }] }).groups[0];
assert.deepEqual(mark.instances.slice(12, 14), [40, 60]);
assert.deepEqual(mark.constants.slice(8, 10), [-80, 300]);
decal.dispose();

const sorted = simulate(emitter('sorted', 1), 3, { sortmode: 'psortmode_viewprojdepth', maxdrawcount: 2 });
const layer = sorted.emitters[0];
layer.particles.forEach((p, i) => p.pos.z = -i);
const camera = new THREE.PerspectiveCamera();
layer.object.updateWorldMatrix(true, false);
layer.object.userData.prepareParticles(camera);
assert.equal(layer.geometry.instanceCount, 2);
assert.equal(layer.positions[2], -2);
camera.rotation.y = Math.PI;
camera.updateMatrixWorld();
layer.object.userData.prepareParticles(camera);
assert.equal(Math.abs(layer.positions[2]), 0);
assert.equal(layer.particles[2].pos.z, -2);
sorted.dispose();

for (const firstOnly of [true, false]) {
  const timed = simulate(emitter('delay', 1, moduleOf('lifetime', { lifetime: table(2) })), 1,
    { emitterdelay: 0.1, emitterduration: 0.2, emitterloops: 2, bdelayfirstlooponly: firstOnly, bkillondeactivate: true });
  assert.equal(timed.particleCount, 0);
  timed.update(0.25);
  assert.equal(timed.particleCount, firstOnly ? 2 : 1);
  timed.deactivate();
  assert.equal(timed.particleCount, 0);
  timed.dispose();
}

{
  const spec = emitter('disabled rate', 1);
  spec.modules[1].values.benabled = false;
  const silent = simulate(spec, 3, { benabled: false, spawnrate: table(60), burstlist: [{ count: 1 }] });
  assert.equal(silent.particleCount, 0);
  assert.equal(silent.emitters[0].localSpace, true);
  silent.dispose();
}

const burst = new ParticleEffect({ root, parent, assets, model: { emitters: [
  emitter('line', 1, moduleOf('color', {}), moduleOf('size', { startsize: table(8, 60, 1) }),
    moduleOf('sizemultiplylife', { benabled: false, lifemultiplier: table(1, 4, 1) }),
    moduleOf('rotation', { startrotation: table(0.1) }), moduleOf('rotation', { startrotation: table(0.15) })),
] } });
burst.update(0.1);
burst.write();
const line = burst.emitters[0];
assert.deepEqual([...line.colors.slice(0, 4)], [0, 0, 0, 1]);
assert.equal(line.sizes[1], 60);
assert.ok(Math.abs(line.positions[3] - Math.PI / 2) < 1e-5);
assets.textures.spark.shader.factories.flocalvertexfactory = 'shifted';
Object.assign(shader, { firstParameter: 2, meshDynamicRegister: 3,
  function: 'floatBitsToUint(ark_cb0[1]); floatBitsToUint(ark_cb0[3]); floatBitsToUint(ark_cb0[4]);' });
line.buildRenderer(new THREE.PlaneGeometry());
assert.match(line.material.fragmentShader, /floatBitsToUint\(vColor\); floatBitsToUint\(vDyn\); floatBitsToUint\(ark_cb0\[4\]\)/);
burst.dispose();

let tick;
globalThis.requestAnimationFrame = callback => { tick = callback; };
globalThis.window = {};
globalThis.document = { querySelector: () => null, documentElement: { classList: { contains: () => true } } };
const { createSkillPreview, distributeSockets, resolvePartVisibility } = await import(new URL('skill-preview.js', viewer));
{
  const weapons = ['right', 'right', 'left'].map((parent, partIndex) => ({ partIndex, root: { parent } }));
  const pose = (a, b) => ({ bones: [['right'], ['left']], tracks: [a, b].map(x => ({ position: [x, 0, 0] })) });
  const clips = new Map([['idle_battle_1', pose(0, 0)], ['dual', pose(.6, .7)], ['swing', pose(.6, .7)]]);
  const stances = [{ anim: 'idle_battle_1', hidden: [0, 1, 2] }, { anim: 'dual', hidden: [0] }];
  const stages = [
    { duration: 5 },
    { duration: 2, anim: 'swing', visibility: [{ start: 0, duration: 1.99, hide: false, parts: [0] }] },
    { duration: 1, anim: 'transition' },
    { duration: 2, anim: 'dual', visibility: [
      { start: 0, duration: 2, hide: true, parts: [0] }, { start: 1, duration: 1, hide: true, parts: [2] },
    ] },
    { duration: 1, anim: 'catch' },
    { duration: 1, anim: 'idle_battle_1' },
  ];
  resolvePartVisibility(stages, weapons, clips, stances);
  assert.deepEqual(stages[0].initialHidden, [0]);
  assert.equal(stages[1].visibility[0].hide, true);
  const switches = ['Att_Battle_2_01', 'att_status1_3_01', 'Att_Status2_3_01', 'Idle_Status1_Start_1']
    .map(anim => ({ anim, duration: 1, visibility: [] }));
  switches[3].visibility.push({ start: .5, duration: .1, hide: true, parts: [1] });
  resolvePartVisibility(switches, weapons, new Map(), [], { battle: [1], status1: [0] });
  assert.deepEqual(switches.map(stage => stage.initialHidden), [[1], [0], null, null]);
  assert.deepEqual(stages[2].initialHidden, [0]);
  assert.deepEqual(stages[4].initialHidden, [0, 2]);
  assert.deepEqual(stages[5].initialHidden, [0, 1, 2]);
}
{
  const prop = { partIndex: 3, root: { parent: 'mount' }, propIdle: 'idle_battle_1', clips: new Map([['Att_Open', {}]]) };
  const fixed = (x, positions = 1, rotations = 1) => ({
    bones: [['mount']], tracks: [{ position: [x, 0, 0], positions, rotations }]
  });
  const clips = new Map([
    ['Idle_Battle_1', fixed(-1, 8)], ['Att_Zero', fixed(.01)], ['Att_Parked', fixed(-1)],
    ['Att_Hold', fixed(-.6)], ['Att_Move', fixed(-1, 8)], ['Att_Turn', fixed(-1, 1, 8)], ['Att_Open', fixed(-1)]
  ]);
  const stages = [null, 'Att_Zero', 'Att_Parked', 'Att_Hold', 'Att_Move', 'Att_Turn', 'Att_Open', 'Att_Unknown', 'Idle_Battle_1']
    .map(anim => ({ anim, duration: 1 }));
  resolvePartVisibility(stages, [prop, { partIndex: 0, root: { parent: 'hand' } }], clips, []);
  assert.deepEqual(stages[0].initialHidden, [3]);
  assert.deepEqual(stages.filter(s => s.parkedParts?.includes(3)).map(s => s.anim), ['Att_Zero', 'Att_Parked']);
}
{
  // A moving pelvis can be counter-animated to keep a prop stationary at
  // idle height. Preserve the active stages and independently animated part.
  const root = new THREE.Bone(), parent = new THREE.Bone(), mount = new THREE.Bone();
  root.add(parent); parent.add(mount);
  const prop = { partIndex: 3, root: { parent: mount }, propIdle: 'idle_battle_1', clips: new Map([['Att_Open', {}]]) };
  const track = (...position) => ({ position, positions: position.length / 3, rotations: 1, rotation: [0, 0, 0, 1] });
  const clip = (x = 0, end = x, y = -1) => ({
    frames: 3, bones: [[root], [parent], [mount]],
    tracks: [track(0, 0, 0, 1, 0, 0, 0, 0, 0), track(0, 2, 0), track(x, y, 0, end - 1, y, 0, x, y, 0)]
  });
  const clips = new Map([['Idle_Battle_1', clip()], ['Att_Slash', clip(-.14)], ['Turn_L', clip()],
    ['Att_Lift', clip(0, 1)], ['Att_Open', clip()], ['Att_High', clip(0, 0, 1)], ['Att_Aside', clip(1)]]);
  const stages = [...clips.keys()].map(anim => ({ anim, duration: 1 }));
  resolvePartVisibility(stages, [prop], clips, []);
  assert.deepEqual(stages.filter(s => s.parkedParts?.includes(3)).map(s => s.anim), ['Att_Slash', 'Turn_L']);
}
const { alignFixedWarnings, groundFan, exampleTurn, sampleProjectile, tracePath, projectileFrame } = await import(new URL('boss-projectiles.js', viewer));
{
  const step = {}, hit = { id: 430630203, area: { origin: 0, shape: 'fan', angle: 300 } };
  const warn = { step, hit, kind: 'warn', time: 2.243, duration: 2, frame: { x: 300 } };
  const fixed = { step, hit, kind: 'other', time: 4.193, anchor: 2.543, frame: { x: 150 },
    parent: { id: 430630204, kind: 'FixArea', certain: true }, event: { launch: { x: -150 }, hit } };
  for (const other of [[fixed, fixed], [{ ...fixed, step: {} }], [{ ...fixed, time: 6 }],
    [{ ...fixed, parent: { kind: 'Missile', certain: true } }], [{ ...fixed, event: {} }]]) {
    alignFixedWarnings([warn, ...other]);
    assert.equal(warn.anchor, undefined);
  }
  for (const other of [{ shape: 'circle' }, { angle: 360 }, { angle: 90 }, { origin: 1 }, { inner: 5 }]) {
    const different = { ...warn, hit: { ...hit, area: { ...hit.area, ...other } } };
    alignFixedWarnings([different, fixed]);
    assert.equal(different.anchor, undefined);
  }
  alignFixedWarnings([warn, fixed]);
  assert.equal(warn.anchor, fixed.anchor);
  assert.equal(warn.frame, fixed.frame);
  const area = { item: fixed, time: fixed.anchor, shape: 'fan', width: 300,
    group: { position: { x: -3.09, z: 1 }, rotation: { y: -Math.PI / 2 } } };
  const projectile = { fixedId: fixed.parent.id };
  assert.deepEqual(groundFan([area], projectile, 2.5433), [-3.09, 1, Math.PI / 2, 300 * Math.PI / 360]);
  assert.equal(groundFan([area, area], projectile, fixed.anchor), null);
  assert.equal(groundFan([area], projectile, 3), null);
  assert.equal(groundFan([area], { fixedId: 1 }, fixed.anchor), null);
  assert.equal(groundFan([{ ...area, width: 360 }], projectile, fixed.anchor), null);
}
{
  const origin = { x: 0, y: 0, angle: 0 };
  const flight = { lifetime: 4, speed: 600, angle: 0 };
  assert.equal(tracePath(origin, 600, 4, 0), null);
  assert.deepEqual(projectileFrame(origin, flight, 5), { x: 2400, y: 0, angle: 0 });
  for (const target of [1, 2, 3]) {
    const path = tracePath(origin, 600, 4, target);
    const at = age => projectileFrame(origin, { ...flight, path }, age);
    assert.deepEqual(at(0), origin);
    assert.ok(path.duration < 4 && path.duration > 1.6);
    assert.ok(Math.abs(at(4).y - [0, 0, -700, 700][target]) < 1e-6);
    assert.deepEqual(at(.65), projectileFrame(origin, { ...flight, path: tracePath(origin, 600, 4, target) }, .65));
    const side = projectileFrame({ ...origin, y: 100 }, { ...flight, path }, .5);
    assert.ok(Math.abs(Math.hypot(side.x - at(.5).x, side.y - at(.5).y) - 100) < 1e-6);
  }
  assert.ok(tracePath(origin, 1, 600, 2).points.length <= 1201);
}
{
  const launch = { seed: 218, x: 0, y: 500, angle: 90 };
  const effect = { launch, spread: 330, x: 0, y: 3500, angle: 90 };
  assert.equal(sampleProjectile(effect, 0), effect);
  assert.equal(exampleTurn(launch, 0, 1), 0);
  assert.equal(exampleTurn(launch, 361, 1), 0);
  const turn = exampleTurn(launch, 330, 1);
  assert.ok(Math.abs(turn) <= 165 && turn !== 0);
  assert.notEqual(turn, exampleTurn(launch, 330, 2));
  const impact = sampleProjectile(effect, 1);
  assert.equal(impact.angle, launch.angle + turn);
  assert.ok(Math.abs(impact.x - 3000 * Math.cos(impact.angle * Math.PI / 180)) < 1e-6);
  assert.ok(Math.abs(impact.y - 500 - 3000 * Math.sin(impact.angle * Math.PI / 180)) < 1e-6);
  assert.deepEqual(sampleProjectile(effect, 1), impact);
}

const { bossCueAt, bossCueRoutes, defaultBranch, unlinkedStages, fusionOutcomes, matchesDifficulty } = await import(new URL('boss-cues.js', viewer));
{
  assert.ok(matchesDifficulty({ mode: 'Extreme Hard', evidence: 'rule' }, 'Extreme', 'rule'));
  assert.ok(!matchesDifficulty({ mode: 'Hard', evidence: 'variant' }, 'Extreme', 'variant'));
  assert.ok(!matchesDifficulty({ mode: 'Extreme', evidence: 'candidate' }, 'Extreme', 'exclusive'));
  assert.ok(matchesDifficulty({ mode: 'Extreme Normal', evidence: 'variant' }, 'Extreme', ''));
  assert.ok(matchesDifficulty({ mode: 'Extreme', evidence: 'candidate' }, 'Extreme', 'additions'));
  assert.ok(matchesDifficulty({ mode: 'Extreme Hard', evidence: 'exclusive' }, 'Extreme', 'additions'));
  assert.ok(!matchesDifficulty({ mode: 'Extreme Hard', evidence: 'rule' }, 'Extreme', 'additions'));
  assert.ok(!matchesDifficulty({ mode: 'Extreme Hard', evidence: 'rule' }, 'Hard', ''));
  const labels = ['3곳 모두 저지 실패', '좌측만 저지 성공', '우측만 저지 성공', '후방만 저지 성공',
    '좌우측 저지 성공', '좌후측 저지 성공', '우후측 저지 성공', '저지 성공 시'];
  const split = stages => ({ events: [{ kind: 'move', condition: 'MultipleStatusEffect', stages }] });
  const attack = { id: 4300084, variantStarts: [0, 1], stages: [
    split([1]), split([2, 3, 4]), split([5, 6, 7]), split([8, 9, 10, 11]),
    ...labels.map(name => ({ name, events: [] }))] };
  const routes = fusionOutcomes(attack, 1);
  assert.equal(routes.length, 8);
  assert.deepEqual(routes[0], { index: 11, label: 'All three', choices: [1, 3] });
  assert.deepEqual(routes.at(-1), { index: 4, label: 'None', choices: [2] });
  assert.deepEqual(fusionOutcomes(attack, 0), []);
  attack.stages[2] = split([1, 6, 7]);
  assert.deepEqual(fusionOutcomes(attack, 1), []);
}
{
  const stages = [[1, 3, -1], [0], [], [], [], [], []].map((targets, index) => ({
    index, anim: index < 5 ? 'attack' : null, events: targets.length ? [{ kind: 'move', stages: targets }] : [],
    visualEnd: index === 5 ? 1 : 0
  }));
  assert.deepEqual(unlinkedStages({ stages, variantStarts: [0, 4] }).map(s => s.index), [2, 5]);
}
{
  assert.equal(defaultBranch([-2, 1]), 1);
  assert.equal(defaultBranch([-1, 1]), 0);
  assert.equal(defaultBranch([-2]), 0);
  const attack = { variantStarts: [0], stages: [{ duration: 2, events: [
    { kind: 'move', start: .5, stages: [-2, 1] }, { kind: 'counter', start: 1 }
  ] }, { duration: 1, events: [{ justGuard: true, start: .5 }] }] };
  assert.deepEqual(bossCueRoutes(attack, null).counter.get(0), [0]);
  assert.deepEqual(bossCueRoutes(attack, null).guard.get(0), [1]);
}
{
  const move = { kind: 'move', start: .5, stages: [1, 2] };
  const warning = { kind: 'warning', start: 1, justGuard: true, modes: [1] };
  const attack = { variantStarts: [0, 1], stages: [
    { duration: 1, events: [] },
    { duration: 2, events: [move] },
    { duration: 2, events: [{ ...move, stages: [1, -1] }, warning] }
  ] };
  assert.deepEqual([...bossCueRoutes(attack, null).guard], [[1, [1, 1]]]);
  assert.equal(bossCueRoutes(attack, 0).guard.size, 0);
  attack.stages[2].events[0].stages = [1];
  assert.equal(bossCueRoutes(attack, 1).guard.size, 0);
}
{
  const counter = { kind: 'counter', start: .7, duration: .4 };
  const attack = { variantStarts: [0, 1], stages: [
    { duration: 1, events: [{ kind: 'move', start: .3, stages: [0] }, counter] },
    { duration: 1, events: [{ kind: 'move', start: .5, stages: [2, 3] }] },
    { duration: 1, events: [{ kind: 'warning', justGuard: true, modes: [4], start: .1 }] },
    { duration: 1, events: [{ kind: 'move', start: .3, stages: [1, -1] }, counter] }
  ] };
  const routes = bossCueRoutes(attack, null);
  assert.deepEqual([...routes.counter], [[1, [1, 1]]]);
  assert.deepEqual([...routes.guard], [[1, [0]]]);
  assert.deepEqual([...bossCueRoutes(attack, 0).counter], [[1, [1, 1]]]);
  counter.start = 2;
  assert.equal(bossCueRoutes(attack, null).counter.size, 0);
  counter.start = .3;
  assert.deepEqual([...bossCueRoutes(attack, null).counter], [[0, []], [1, [1]]]);
}
{
  const guard = { kind: 'warn', guard: true, time: 1, duration: 2, event: { modes: [1] } };
  const counter = { kind: 'counter', time: 2, duration: .5 };
  const items = [{ kind: 'warn', time: 0, duration: 4 }, guard, counter];
  assert.equal(bossCueAt(items, .99, 1), undefined);
  assert.equal(bossCueAt(items, 1, 1), guard);
  assert.equal(bossCueAt(items, 1, 2), undefined);
  assert.equal(bossCueAt(items, 2, null), counter);
  assert.equal(bossCueAt(items, 2.5, 1), guard);
  assert.equal(bossCueAt(items, 3, null), undefined);
}
const cast = { time: 1, attach: true, socket: 'StartControl', system: 'cast' };
const paired = distributeSockets([cast, { ...cast }, { ...cast, time: 2 }, { ...cast, system: 'trail' }]);
assert.deepEqual(paired.map(n => n.socketOccurrence ?? 0), [0, 1, 0, 0]);
assert.equal(cast.socketOccurrence, undefined);
let renders = 0;
const poses = [];
createSkillPreview({ world: root, model: () => parent, $: () => null, requestRender() { renders++; },
  poseUpdated() { poses.push(player.time); } });
const { player, external } = window.arkiveSkills;
Object.assign(player, { playing: true, length: 2, data: { systems: { sparks: model } },
  stages: [{ begins: 0, notifies: [{ start: 0.1, system: 'sparks', duration: 1 }] }] });
function frame(time) {
  external.setTime(time);
  tick(time * 1000);
  return player.effects.map(item => item.effect.emitters.map(e => [...e.positions]));
}
assert.deepEqual(frame(0), []);
const first = frame(0.35);
assert.equal(first[0][0][0], 5);
const paused = renders;
assert.deepEqual(frame(0.35), first);
assert.equal(renders, paused);
assert.deepEqual(poses, [0, .35]);
external.solo = { system: 'other', index: 0 };
frame(.35);
assert.equal(renders, paused + 1);
external.solo = null;
assert.deepEqual(frame(.35), first);
assert.equal(renders, paused + 2);
player.revision++;
frame(.35);
assert.equal(renders, paused + 3);
frame(1.3);
assert.deepEqual(frame(0.35), first);
player.stages[0].notifies.push({ start: 0.5, duration: 1, system: 'sparks', scale: [2, 3, 4], offset: [100, 0, 5],
  projectile: { frame: { x: 100, y: 200, angle: 90 }, x: 100, y: 0, angle: 0, speed: 200 } });
frame(1);
const launch = player.effects[1].anchor;
assert.ok(launch.position.distanceTo(new THREE.Vector3(1, 0.05, 5)) < 1e-5);
assert.deepEqual(launch.scale.toArray(), [0.02, 0.04, 0.03]);
frame(0);
frame(1);
assert.ok(player.effects[1].anchor.position.distanceTo(launch.position) < 1e-5);

player.weapons = ['wp_1', 'WP_2', 'wp_3', 'wp_4'].map(socket => ({
  socket, root: new THREE.Group(), sockets: [{ name: 'StartControl1' }],
}));
player.data.unarmed = true;
external.setFlash('#3b9dff', 1);
frame(1);
assert.deepEqual(player.weapons.map(w => w.root.visible), [false, false, false, true]);
assert.equal(player.flash.w, 1);
assert.ok(player.flash.z > player.flash.x);
player.data.unarmed = false;
external.setFlash('#ffd60a', 1);
frame(1.25);
assert.ok(player.weapons.every(w => w.root.visible));
assert.ok(player.flash.x > player.flash.z && player.flash.w > .25 && player.flash.w < .5);
external.setFlash(null);
frame(1.25);
assert.equal(player.flash.w, 0);
player.weapons = [];

const previewControl = () => ({ addEventListener() {} });
const storm = createSkillPreview({ world: root, model: () => parent, $: previewControl, requestRender() {},
  animation: { begin() {}, end() {} } });
const frost = window.arkiveSkills;
const snow = emitter('snow', 1);
Object.assign(snow.modules[0].values, { emitterduration: 4, emitterloops: 1 });
const flares = Array.from({ length: 138 }, (_, i) => ({ start: .2 + .1 * (i % 3), system: 'flare', duration: 4,
  projectile: { anchor: .2, x: 100 + i, y: 0, angle: 30 * i, speed: 0 } }));
storm.handle({ type: 'skill', name: 'Wave', animations: { list: [] },
  systems: { flare: { emitters: [snow] } },
  stages: [{ timed: true, duration: .2, notifies: [] }, { timed: true, duration: 4, notifies: [], projectiles: flares }] });
const wave = time => {
  frost.external.setTime(time);
  tick(time * 1000);
  return frost.player.effects.map(item => item.effect.particleCount);
};
assert.deepEqual(wave(2.65), Array(138).fill(1));
assert.deepEqual(wave(0), []);
for (let i = 1; i <= 79; i++) wave(i / 30);
assert.deepEqual(wave(2.65), Array(138).fill(1));
assert.equal(frost.player.fired.size, 138);
assert.equal(frost.player.stages[1].notifies.length, 138);
assert.ok(frost.player.effects.every(item => Number.isFinite(item.anchor.position.x)));
wave(0);
// A replacement can also be an original effect on the same path. Toggle by the
// authored path so the live original survives, including a seek while paused.
storm.handle({ type: 'skill', name: 'Missing take', animations: { list: [] },
  systems: { 'FX.Group.Old': { system: 'new', emitters: [snow] }, 'FX.Group.New': { system: 'new', emitters: [snow] } },
  substitutions: { 'FX.Group.Old': { asset: 'FX.Group.New', skill: 83 } },
  stages: [{ timed: true, duration: 4, notifies: [
    { start: .1, duration: 2, system: 'fx.group.old' }, { start: .2, duration: 2, system: 'FX.Group.New' }
  ] }] });
assert.deepEqual(wave(1), [1, 1]);
frost.external.solo = { system: 'FX.Group.Old', index: 0 };
frost.external.setSubstitutions(false);
assert.equal(frost.external.solo, null);
assert.deepEqual(wave(1), [1]);
assert.equal(frost.player.effects[0].effect.systemKey, 'FX.Group.New');
assert.deepEqual(wave(.15), []);
frost.external.setSubstitutions(true);
assert.deepEqual(wave(.15), [1]);
assert.equal(frost.player.effects[0].effect.systemKey, 'FX.Group.Old');
assert.deepEqual(wave(1), [1, 1]);
wave(0);
const longLight = emitter('light', 1);
Object.assign(longLight.modules[0].values, { emitterduration: 10, emitterloops: 1 });
storm.handle({ type: 'skill', name: 'Sustained', animations: { list: [] },
  systems: { light: { emitters: [longLight] } },
  stages: [{ duration: 12, notifies: [{ start: .1, duration: 0, system: 'light' }] }] });
assert.deepEqual(wave(9), [1]);
assert.deepEqual(wave(7), [1]);
assert.deepEqual(wave(11), []);
wave(0);
storm.handle({ type: 'skill', name: 'Appearance', animations: { list: [] },
  systems: { light: { emitters: [longLight] } },
  stages: [{ duration: 2, notifies: [{ start: 0, duration: 0, system: 'light', attach: true, appearance: true },
    { start: 0, duration: 0, system: 'light', attach: true }] }] });
assert.deepEqual(wave(0), [1, 0]);
assert.deepEqual(wave(.25), [1, 1]);
assert.deepEqual(wave(0), [1, 0]);
assert.deepEqual(frost.player.effects.map(item => item.effect.steps), [30, 0]);
const afterglow = emitter('afterglow', 1, moduleOf('lifetime', { lifetime: table(8) }));
Object.assign(afterglow.modules[0].values, { emitterduration: .2, emitterloops: 1 });
storm.handle({ type: 'skill', name: 'Afterglow', animations: { list: [] },
  systems: { Glow: { emitters: [afterglow] } },
  stages: [{ timed: true, duration: 10, projectiles: [{ start: .2, duration: .4, system: 'GLOW',
    projectile: { anchor: 0, x: 10, y: 0, angle: 0, speed: 100 } }] }] });
assert.deepEqual(wave(7.62), [1]);
const arrival = frost.player.effects[0].anchor.position.clone();
assert.deepEqual(wave(9), []);
assert.deepEqual(wave(7.62), [1]);
assert.ok(frost.player.effects[0].anchor.position.distanceTo(arrival) < 1e-6);
wave(0);
{
  const boss = new THREE.Group(), wrist = new THREE.Bone(), prop = new THREE.Group();
  wrist.name = 'wrist';
  prop.userData.partName = 'prop';
  boss.add(wrist, prop);
  const calls = [], status = {};
  const test = createSkillPreview({ world: root, model: () => boss, scene: () => ({}),
    $: id => id === 'skillStatus' ? status : previewControl(), requestRender() {},
    animation: {
      begin() {}, end() {},
      async load(url, bones, info) {
        calls.push([url, bones[0], info.name]);
        return url === 'wrong' ? null : { frames: 5, rate: 10, bones: [] };
      },
      async loadPart(url, bones, info, part) {
        assert.equal(part, prop);
        calls.push([url, bones[0], info.name]);
        return { frames: 5, rate: 10, bones: [] };
      },
    } });
  const source = (baseUrl, bone, ...names) => ({ baseUrl, bones: [bone], list: names.map(name => ({ name })) });
  test.handle({ type: 'skill', name: 'multi-set', systems: {},
    animations: [source('wrong', 'handle', 'start'), source('body', 'hips', 'Start'), source('form', 'head', 'End')],
    weapons: [{ part: 'prop', socket: 'wrist', animations: source('part', 'handle', 'Start') }],
    stages: ['start', 'End', 'start', 'missing'].map(anim => ({ duration: .4, anim, notifies: [] })) });
  const { player: multi } = window.arkiveSkills;
  await multi.loading;
  assert.deepEqual(calls, [['wrong', 'handle', 'start'], ['body', 'hips', 'Start'], ['form', 'head', 'End'], ['part', 'handle', 'Start']]);
  assert.deepEqual([...multi.clips.keys()], ['start', 'End']);
  assert.notEqual(multi.weapons[0].clips.get('start'), multi.clips.get('start'));
  assert.match(status.textContent, /1 animation\(s\) not found/);
}
{
  const boss = new THREE.Group(), main = new THREE.Bone(), off = new THREE.Bone(), arm = new THREE.Bone();
  main.name = 'wp_1';
  off.name = 'wp_2';
  arm.name = 'bip001-l-forearm__ARKIVE_0010';
  boss.add(main, off, arm);
  const weapons = ['wp_1', 'wp_1', 'wp_2', 'wp_3'].map((socket, partIndex) => {
    const root = new THREE.Group(), part = 'mesh' + partIndex;
    root.userData.partName = part;
    boss.add(root);
    return { part, partIndex, socket };
  });
  weapons[3].animations = { list: [{ name: 'paired' }] };
  const wing = new THREE.Group();
  wing.userData.partName = 'Wing';
  boss.add(wing);
  const test = createSkillPreview({ world: root, model: () => boss,
    scene: () => ({ sockets: [{ name: 'wp_3', bone: 'bip001-l-forearm' }] }),
    socketOffset: () => new THREE.Vector3(), rotator: () => new THREE.Quaternion(),
    $: previewControl, requestRender() {},
    animation: {
      begin() {}, end() {}, pose() {}, posePart() {},
      async load() { return { frames: 2, rate: 1, bones: [[off]], tracks: [{ positions: 1, position: [.7, 0, 0] }] }; },
      async loadPart() { return { frames: 2, rate: 1, tracks: [{ positions: 2 }] }; },
    } });
  test.handle({ type: 'skill', name: 'switch', systems: {}, weapons, animations: { list: [{ name: 'paired' }] },
    bodyParts: [{ part: 'wing', partIndex: 5 }, { part: 'absent', partIndex: 4 }],
    stages: [{ timed: true, duration: .5, notifies: [] },
      { duration: 2, anim: 'single', notifies: [], visibility: [
        { start: 0, duration: 1, hide: true, parts: [-1] },
        { start: 1, duration: 1, hide: true, parts: [1, 2] },
        { start: 1, duration: 1, hide: false, parts: [0] },
        { start: 1.25, duration: .25, hide: true, parts: [5] },
      ] },
      { duration: 2, anim: 'paired', notifies: [], visibility: [{ start: 0, duration: 2, hide: true, parts: [0] }] },
    ] });
  const { player, external } = window.arkiveSkills;
  await player.loading;
  function visible(t) {
    external.setTime(t);
    tick(t * 1000);
    return player.weapons.filter(w => w.root.visible).map(w => w.partIndex);
  }
  assert.deepEqual(visible(.2), []);
  assert.deepEqual(visible(1.49), []);
  assert.equal(wing.visible, false);
  assert.deepEqual(visible(1.5), [0]);
  assert.equal(wing.visible, true);
  assert.deepEqual(visible(1.8), [0]);
  assert.equal(wing.visible, false);
  assert.equal(wing.parent, boss);
  assert.deepEqual(visible(3), [1, 2, 3]);
  assert.equal(wing.visible, true);
  assert.deepEqual(visible(4.8), [1, 2, 3]);
  assert.deepEqual(visible(.7), []);
  assert.equal(wing.visible, false);
}
{
  const boss = new THREE.Group(), hips = new THREE.Bone(), prop = new THREE.Group();
  hips.name = 'hips';
  prop.userData.partName = 'lantern';
  boss.add(hips, prop);
  let weaponTime;
  function pose(clip, time) {
    if (clip.weapon) weaponTime = time;
    else hips.position.x = 2 * time;
  }
  const test = createSkillPreview({ world: root, model: () => boss, scene: () => ({}),
    $: previewControl, requestRender() {},
    animation: {
      begin() {}, end() {}, pose, posePart: pose,
      async load() { return { frames: 3, rate: 2, bones: [[hips]] }; },
      async loadPart() { return { frames: 3, rate: 2, weapon: true }; },
    } });
  const animations = { list: [{ name: 'walk' }] };
  test.handle({ type: 'skill', name: 'looping pursuit', systems: {}, animations,
    weapons: [{ part: 'lantern', socket: 'hips', animations }],
    stages: [
      { anim: 'walk', duration: 1.25, rate: 2, loop: true, notifies: [],
        ground: [{ kind: 'hit', start: 1.125, duration: .1, shape: 'circle', range: 100, x: 0, y: 0, angle: 0 }] },
      { anim: 'walk', duration: 1.5, rate: 1, notifies: [] },
      { anim: 'walk', duration: .25, rate: .5, notifies: [] },
    ] });
  const { player, external } = window.arkiveSkills;
  await player.loading;
  external.setGround(player.stages[0].ground.map(item => ({ ...item, time: item.start })), () => null);
  assert.ok(Math.abs(player.ground.items[0].at.x - 450) < .0001);
  function position(time, expected, phase) {
    external.setTime(time);
    tick(time * 1000);
    assert.ok(Math.abs(hips.getWorldPosition(new THREE.Vector3()).x - expected) < 1e-5, 'ground travel at ' + time);
    assert.ok(Math.abs(weaponTime - phase) < 1e-5, 'held part at ' + time);
  }
  position(.5, 2, 0);
  position(1.125, 4.5, .25);
  position(1.25, 5, 0);
  position(2.5, 7, 1);
  position(3.5, 7.25, .125);
  position(.625, 2.5, .25);
}
let resolveClip;
const delayed = createSkillPreview({ world: root, model: () => parent, $: previewControl, requestRender() {},
  animation: { begin() {}, end() {}, load: () => new Promise(resolve => { resolveClip = resolve; }) } });
const delayedPlayer = window.arkiveSkills.player;
const attack = { type: 'skill', name: 'first', animations: { list: [{ name: 'first' }] }, systems: {},
  stages: [{ duration: .3, anim: 'first', notifies: [] }] };
delayed.handle(attack);
assert.equal(delayedPlayer.playing, false);
delayed.handle({ ...attack, name: 'second', stages: [{ duration: .3, timed: true, notifies: [] }] });
resolveClip({ frames: 10 });
await Promise.resolve();
assert.equal(delayedPlayer.playing, true);
assert.equal(delayedPlayer.data.name, 'second');
assert.equal(delayedPlayer.clips.has('first'), false);
window.arkiveSkills = { player, external };

const { createNativePlayback, createEffectPreview } = await import(new URL('native-playback.js', viewer));
{
  const { stepTime, adjacentFrame } = await import(new URL('playback-tools.js', viewer));
  const player = {
    stages: [{ begins: 0, anim: 'windup', rate: .5 }, { begins: 1.05, anim: 'hit', rate: 2 }],
    clips: new Map([['windup', { rate: 20 }], ['hit', { rate: 25 }]]),
  };
  assert.equal(adjacentFrame(3.1, -1), 3);
  assert.equal(adjacentFrame(3 - 1e-12, 1), 4);
  assert.equal(stepTime(0, -1, 2, player), 0);
  assert.equal(stepTime(0, 1, 2), 1 / 60);
  assert.equal(stepTime(1, 1, 2, player), 1.05);
  assert.equal(stepTime(1.05, -1, 2, player), 1);
  assert.equal(stepTime(1.05, 1, 2, player), 1.07);
  assert.equal(stepTime(1.07, -1, 2, player), 1.05);
  assert.equal(stepTime(1.99, 1, 2, player), 2);
}
const messages = [], released = [];
let receive, toggle, shown = 0;
window.addEventListener = () => {};
window.chrome = { webview: {
  addEventListener(type, fn) { assert.equal(type, 'sharedbufferreceived'); receive = fn; },
  releaseBuffer(shared) { released.push(shared); }
} };
let presented;
globalThis.ImageData = class {
  constructor(data, width, height) { Object.assign(this, { data, width, height }); }
};
const button = { addEventListener(type, fn) { toggle = fn; }, setAttribute() {}, toggleAttribute() {}, classList: { toggle() {} } };
const doc = {
  createElement: () => ({ remove() {}, getContext: () => ({ putImageData(image) { presented = image; shown++; } }) }),
  getElementById: () => ({ before() {} })
};
const playback = createNativePlayback(button, {}, m => messages.push(m), () => true, () => window);
const testViewer = {
  camera: nativeCamera, renderer: { domElement: { width: 4, height: 2, ownerDocument: doc } },
  state: { toggles: {} }, requestRender() {},
  readEffectInputs: () => ({ depth: new Uint8Array(32), colour: new Uint8Array(32) })
};
const activePlayer = { time: 0.25, warm: {}, effects: [{ effect: fx }] };
const render = () => playback.render(testViewer, activePlayer, () => {});
toggle();
assert.deepEqual(messages.shift(), { type: 'nativeStart', session: 1 });
assert.equal(playback.preparing, true);
const offers = { sparks: { 1: { id: 2, tail: 1, movable: false } } };
receive({ additionalData: { type: 'nativeLive', session: 1, programs: offers }, getBuffer: () => exchange });
assert.equal(playback.preparing, false);
assert.equal(external.programs, offers);
activePlayer.playing = false;
assert.equal(render(), false);
assert.equal(messages.length, 0);
activePlayer.playing = true;
assert.equal(render(), false);
assert.equal(render(), false);
assert.equal(messages.length, 1);
assert.equal(messages.shift().type, 'nativeDraw');
playback.clear();
playback.show({ session: 1, composed: true });
assert.equal(shown, 0);
render();
playback.show({ session: 1, composed: true });
assert.equal(render(), true);
assert.equal(shown, 1);
assert.equal(messages.length, 1);
activePlayer.revision = 1;
assert.equal(render(), false);
assert.equal(messages.pop().type, 'nativeDraw');
playback.show({ session: 1, composed: true });
assert.equal(shown, 2);
nativeCamera.position.z++;
render();
assert.equal(messages.length, 2);
playback.show({ session: 1, composed: false });
assert.equal(external.programs, null);
assert.equal(render(), false);
assert.equal(playback.enabled, false);
assert.deepEqual(released, [exchange]);
assert.deepEqual(messages.at(-1), { type: 'nativeStop', session: 1, switchingAttack: false });
playback.show({ session: 1, composed: true });
assert.equal(shown, 2);
toggle();
playback.switchAttack();
assert.deepEqual(messages.at(-1), { type: 'nativeStop', session: 2, switchingAttack: true });
playback.enable();
assert.deepEqual(messages.at(-1), { type: 'nativeStart', session: 3 });
playback.enable();
assert.deepEqual(messages.slice(-2), [{ type: 'nativeStop', session: 3, switchingAttack: false }, { type: 'nativeStart', session: 4 }]);
playback.stop();
{
  let requested = 0;
  const scene = { ...sceneViewer, state: { ...sceneViewer.state, lod: 0, toggles: {} },
    renderer: testViewer.renderer, requestRender() { requested++; } };
  playback.enable();
  const exportBuffer = new ArrayBuffer(65536);
  receive({ additionalData: { type: 'nativeLive', session: 5 }, getBuffer: () => exportBuffer });
  assert.equal(playback.render(scene, activePlayer, () => assert.fail()), false);
  assert.equal(new Int32Array(exportBuffer)[1], 8, 'supersample live models');
  assert.equal(playback.preparing, true);
  assert.equal(playback.render(scene, activePlayer, () => assert.fail()), true);
  playback.show({ session: 4, composed: true });
  assert.equal(playback.preparing, true);
  playback.show({ session: 5, composed: true });
  assert.equal(playback.preparing, false);
  activePlayer.time += .1;
  assert.equal(playback.render(scene, activePlayer, () => assert.fail()), true);
  assert.equal(playback.preparing, false);
  activePlayer.time += .1;
  playback.render(scene, activePlayer, () => assert.fail());
  playback.show({ session: 5, composed: true });
  assert.equal(requested, 1);
  const bake = playback.capture(scene, { ...activePlayer, effects: [] }, 3, 7, 8, 0);
  const header = new Int32Array(exportBuffer);
  assert.equal(header[0] & 64, 64);
  assert.deepEqual([...header.slice(1, 5)], [3, 7, 8, 8]);
  new Uint8Array(exportBuffer).fill(123);
  playback.show({ session: 5, composed: true });
  const result = await bake;
  new Uint8Array(exportBuffer).fill(0);
  assert.equal(result.pixels.length, 256);
  assert.equal(result.pixels[0], 123);
  assert.equal(result.coverage.length, 64);
  assert.equal(result.coverage[63], 123);
  const focus = playback.capture(scene, activePlayer, 6);
  playback.show({ session: 5, composed: true, focus: [1, 2, 3, 80] });
  assert.deepEqual((await focus).focus, [1, 2, 3, 80]);
  const cancelled = playback.capture(scene, activePlayer, 1);
  playback.stop();
  await assert.rejects(cancelled, /session ended/);
  assert.equal(playback.preparing, false);
}
{
  playback.enable();
  const shared = new ArrayBuffer(65536);
  receive({ additionalData: { type: 'nativeLive', session: 6, slotBytes: 32768 }, getBuffer: () => shared });
  const count = messages.length, before = shown;
  for (let i = 0; i < 3; i++) { activePlayer.time += .01; render(); }
  assert.equal(messages.length, count + 2);
  const words = new Int32Array(shared);
  assert.ok(words[0] && words[8192] === words[0]);
  playback.show({ session: 6, slot: 0, composed: true });
  assert.equal(shown, before + 1);
  const firstImage = presented;
  assert.equal(firstImage.data.byteOffset, 0);
  assert.equal(firstImage.data.buffer, shared);
  render();
  assert.equal(messages.length, count + 3);
  activePlayer.time -= .25;
  render();
  playback.show({ session: 6, slot: 1, composed: true });
  playback.show({ session: 6, slot: 0, composed: true });
  assert.equal(shown, before + 1);
  render();
  playback.show({ session: 6, slot: 1, composed: true });
  assert.equal(presented.data.byteOffset, 32768);
  assert.equal(presented.data.buffer, shared);
  activePlayer.time += .01;
  render();
  playback.show({ session: 6, slot: 0, composed: true });
  assert.equal(presented, firstImage);
  activePlayer.time += .01;
  render();
  playback.show({ session: 6, slot: 0, composed: true });
  assert.equal(shown, before + 3);
  assert.equal(released.at(-1), shared);
  assert.match(button.title, /Unexpected frame order/);
  assert.match(playback.diagnostics, /WebGL · Unexpected frame order/);
  assert.equal(playback.enabled, false);
  playback.switchAttack();
  assert.doesNotMatch(playback.diagnostics, /Unexpected frame order/);
  assert.equal(playback.enabled, true);
  playback.start();
  assert.equal(messages.at(-1).type, 'nativeStart');
  toggle();
  playback.switchAttack();
  assert.equal(playback.enabled, false);
  playback.stop();
}
{
  playback.enable();
  const session = messages.at(-1).session;
  receive({ additionalData: { type: 'nativeLive', session }, getBuffer: () => exchange });
  render();
  playback.show({ session, sceneError: 'Unsupported scene' });
  render();
  playback.show({ session, composed: true, text: 'Hardware · 2 emitter draws' });
  assert.match(playback.diagnostics, /Hybrid · WebGL scene \+ D3D11 effects · Hardware/);
  assert.match(playback.diagnostics, /Direct3D issue: Unsupported scene/);
  playback.stop();
}
{
  const effect = new ParticleEffect({ root, assets, model: { emitters: [emitter('editor', 1)] } });
  effect.useSimulation({ 1: { id: 1, tail: 2 } }, false);
  effect.update(.25);
  effect.write();
  const editor = { ...testViewer, centimetres: true };
  const camera = editor.camera;
  const frame = captureFrame(editor, { time: .25, effects: [{ effect }] }, true);
  assert.equal(frame.groups[0].simulation.anchor[0], .01);
  assert.equal(frame.view[14], camera.matrixWorldInverse.elements[14] * .01);
  assert.equal(frame.projection[14], camera.projectionMatrix.elements[14] * .01);
  effect.dispose();
  let dispatch;
  const host = { addEventListener(_, fn) { dispatch = data => fn({ data }); }, postMessage(m) { messages.push(m); } };
  const standalone = createEffectPreview(button, host, () => ({ arkiveViewer: testViewer, arkiveSkills: { external } }));
  dispatch({ type: 'nativeReady', available: true });
  assert.equal(button.hidden, false);
  receive({ additionalData: { type: 'nativeLive', session: 1, programs: offers }, getBuffer: () => exchange });
  standalone.render(testViewer, activePlayer, () => {});
  dispatch({ type: 'nativeResult', session: 1, empty: true, composed: false });
  assert.equal(external.programs, offers);
  dispatch({ type: 'nativeReady', available: false });
  assert.equal(button.hidden, true);
  assert.equal(external.programs, null);
}
fx.dispose();
console.log('Particle sampling, placement, simulation, timeline and native playback checks passed.');
