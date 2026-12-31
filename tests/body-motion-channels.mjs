// Exercise the actual viewer solver with a minimal split outfit and no game data.
import { registerHooks } from 'node:module';
import assert from 'node:assert/strict';
const viewer = new URL('../src/Arkive.App/Viewer/', import.meta.url);
registerHooks({ resolve(name, context, next) {
  return next(name === 'three' ? new URL('vendor/three/three.module.min.js', viewer).href : name, context);
} });
const T = await import('three');
const { bodyMotion } = await import(new URL('body-motion.js', viewer));
const root = new T.Group();
const bones = ['bip001-pelvis_900', 'bip001-l-thigh_900', 'b_thightwist_r_01_900'].map(name => {
  const bone = new T.Bone();
  bone.name = name;
  root.add(bone);
  return bone;
});
const mesh = new T.SkinnedMesh();
mesh.userData.part = 1;
mesh.bind(new T.Skeleton(bones));
mesh.geometry.setAttribute('skinIndex', new T.Uint16BufferAttribute([0, 1, 2, 0], 4));
mesh.geometry.setAttribute('skinWeight', new T.Float32BufferAttribute([.3, .3, .4, 0], 4));
root.add(mesh);
const springs = bones.map(({name}, i) => ({
  bone: name, stiffness: i ? 76 : 64, damping: i ? 7 : 8, travelCm: i ? 5 : 5.4, resetCm: 256,
  translateX: true, translateY: true, translateZ: true
}));
const controls = { hips: 175, belly: 0, thighs: 0 };
const solver = bodyMotion(root, [{part: 1, chest: false, supportsAnatomical: true, springs}], controls);
assert.deepEqual(solver.channels, new Set(['belly', 'thighs']));
for (const [belly, thighs] of [[0, 0], [100, 0], [0, 100], [125, 70], [1, 200]]) {
  Object.assign(controls, {belly, thighs});
  solver.reset();
  solver.pulse();
  const peaks = [0, 0, 0];
  for (let i = 0; i < 150; i++) {
    solver.restore();
    solver.step(1 / 60);
    bones.forEach((b, j) => peaks[j] = Math.max(peaks[j], b.position.length()));
  }
  assert.equal(peaks[1], peaks[2]);
  peaks.forEach((p, j) => {
    assert.equal(p > 0, (j ? thighs : belly) > 0);
    assert.ok(p <= (j ? thighs * .0005 : belly * .00054) + 1e-7);
  });
  solver.restore();
  assert.ok(bones.every(b => b.position.length() === 0));
}
console.log('Independent belly and thigh channels, limits and reset passed.');
