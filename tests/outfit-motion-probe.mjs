// Offline only: measure possible helper coverage on supplied Arkive GLBs. No writer,
// no new bones in saved assets and no claim that the client runs these controllers.
import { registerHooks } from 'node:module';
import { readFileSync } from 'node:fs';
import assert from 'node:assert/strict';
import { basename } from 'node:path';

const viewer = new URL('../src/Arkive.App/Viewer/', import.meta.url);
registerHooks({resolve(n, c, next) {
  return next(n === 'three' ? new URL('vendor/three/three.module.min.js', viewer).href : n, c);
}});
const THREE = await import('three');
const { GLTFLoader } = await import(new URL('vendor/three/addons/loaders/GLTFLoader.js', viewer));
const { bodyMotion } = await import(new URL('body-motion.js', viewer));
const normalize = bone => bone.name.toLowerCase().replace(/__arkive_\d+$/, '');
const V = THREE.Vector3;
const specs = [
  ['abdomen', 'bip001-spine', .03, 72, 12],
  ['thigh-l', 'bip001-l-thigh', .02, 95, 10],
  ['thigh-r', 'bip001-r-thigh', .02, 95, 10]
];
for (const file of process.argv.slice(2)) {
  const data = readFileSync(file);
  const root = (await new GLTFLoader().parseAsync(data.buffer.slice(data.byteOffset, data.byteOffset + data.byteLength), '')).scene;
  root.updateMatrixWorld(true);
  let mesh;
  root.traverse(m => { if (!mesh && m.isSkinnedMesh) mesh = m; });
  const { skinIndex, skinWeight, position } = mesh.geometry.attributes;
  const bones = mesh.skeleton.bones.slice(), inverses = mesh.skeleton.boneInverses.slice();
  const find = key => bones.findIndex(b => normalize(b) === key);
  const original = Array.from({length: position.count}, (_, i) => mesh.getVertexPosition(i, new V()));
  const probes = [];
  for (const [key, name, travel, stiffness, damping] of specs) {
    const index = find(name);
    if (index < 0) continue;
    const parent = bones[index], helper = new THREE.Bone();
    helper.name = 'probe-' + key;
    parent.add(helper);
    // Splitting an existing influence onto a coincident child preserves the
    // bind and animated transforms when no secondary displacement is applied.
    const joint = bones.push(helper) - 1;
    inverses.push(inverses[index].clone());
    const origin = new V().setFromMatrixPosition(inverses[index].clone().invert());
    const height = new V().setFromMatrixPosition(inverses[find('bip001-head')].clone().invert()).y;
    let full = 0;
    const affected = [];
    for (let i = 0; i < position.count; i++) {
      const p = new V().fromBufferAttribute(position, i).sub(origin).divideScalar(height);
      const radius = key === 'abdomen' ? Math.hypot((p.y + .02) / .085, p.z / .10) :
        Math.abs((p.y + .105) / .088);
      if (radius >= 1 || (key === 'abdomen' && p.x <= .015)) continue;
      let base = -1, spare = -1;
      for (let k = 0; k < 4; k++) {
        if (skinWeight.getComponent(i, k) === 0) spare = k;
        else if (skinIndex.getComponent(i, k) === index) base = k;
      }
      if (base < 0) continue;
      const w = skinWeight.getComponent(i, base);
      const amount = .32 * w * (1 - radius * radius) ** 2;
      if (amount < 1/255) continue;
      if (spare < 0) { full++; continue; }
      skinIndex.setComponent(i, spare, joint);
      skinWeight.setComponent(i, spare, amount);
      skinWeight.setComponent(i, base, w - amount);
      affected.push(i);
    }
    probes.push({ key, full, affected, bone: helper.name, travelCm: travel * 100, stiffness, damping,
      resetCm: 256, translateX: true, translateY: true, translateZ: true });
  }

  mesh.bind(new THREE.Skeleton(bones, inverses), mesh.bindMatrix);
  function check() {
    root.updateMatrixWorld(true);
    const v = new V();
    assert(original.every((p, i) => mesh.getVertexPosition(i, v).distanceTo(p) < 1e-6));
  }
  check();
  const results = [];
  for (const probe of probes) {
    const solver = bodyMotion(root, [{part: 0, chest: false, springs: [probe]}], {hips: 100});
    solver.pulse();
    for (let i = 0; i < 8; i++) { solver.restore(); solver.step(1/60); }
    root.updateMatrixWorld(true);
    let peak = 0;
    const v = new V(), ids = new Set(probe.affected);
    for (let i = 0; i < original.length; i++) {
      const d = mesh.getVertexPosition(i, v).distanceTo(original[i]);
      if (ids.has(i)) peak = Math.max(peak, d);
      else assert(d < 1e-6);
    }
    if (ids.size) assert(peak > 0 && peak <= probe.travelCm * .00321);
    solver.reset();
    check();
    results.push(probe.key + ': ' + ids.size + ' free / ' + probe.full + ' full / ' + (peak * 1000).toFixed(2) + ' mm');
  }
  console.log(basename(file), results.join(', '));
}
