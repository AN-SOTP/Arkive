import { Quaternion, Vector3 } from 'three';

// Simulate only unkeyed, weighted hair and garment chains. Each link follows the
// animation's world-space tip. Applying a local swing preserves twist, length and
// scale, even when the character is assembled from several independent skeletons.
function family(bone) {
  if (!bone?.isBone) return null;
  const name = bone.name.toLowerCase();
  if (/^b_hair\d*_/.test(name)) return 'hair';
  return /^b_(?:skirt|cape|cloth|mantle|capatcloth)\d*_/.test(name) ? 'cloth' : null;
}

function chains(root, clip) {
  const keyed = new Set(), active = new Set(), links = [];
  clip.tracks.forEach((track, i) => {
    if (track.rotations > 1 || track.positions > 1)
      for (const bone of clip.bones[i] ?? []) keyed.add(bone);
  });
  const collect = object => {
    if (object.userData.attached) return;
    if (object.isSkinnedMesh) {
      const { skinIndex, skinWeight } = object.geometry.attributes;
      const bones = object.skeleton.bones;
      if (skinIndex && skinWeight && bones.some(b => family(b))) {
        const used = new Set();
        for (let i = 0; i < skinIndex.count; i++)
          for (let j = 0; j < skinIndex.itemSize; j++)
            if (skinWeight.getComponent(i, j) > 0) used.add(skinIndex.getComponent(i, j));
        for (const index of used) {
          let bone = bones[index];
          while (family(bone) && !active.has(bone)) {
            active.add(bone);
            bone = bone.parent;
          }
        }
      }
    }
    object.children.forEach(collect);
  };
  collect(root);
  root.traverse(bone => {
    if (!active.has(bone) || keyed.has(bone)) return;
    const children = bone.children.filter(b => b.isBone);
    if (children.length !== 1) return;
    const child = children[0], hair = family(bone) === 'hair';
    if (family(child) !== family(bone) || keyed.has(child) || child.position.lengthSq() < 1e-12) return;
    links.push({ bone, child, authored: new Quaternion(), position: new Vector3(), velocity: new Vector3(),
      target: new Vector3(), last: new Vector3(), frequency: hair ? 28 : 21, limit: hair ? .36 : .24 });
  });
  return links;
}

export function secondaryMotion(root, clip) {
  const links = chains(root, clip);
  const speed = new Vector3(), offset = new Vector3(), slope = new Vector3(), axis = new Vector3();
  const swing = new Quaternion();
  let previous = null, applied = false;
  function restore() {
    if (applied) for (const link of links) link.bone.quaternion.copy(link.authored);
    applied = false;
  }
  function step(time) {
    if (!links.length) return;
    const dt = time - previous;
    // A continuous looping idle can cross its seam without losing momentum. Large
    // discontinuities are checked per link below, independently of the clip duration.
    const reset = previous === null || dt < 0 || dt > .12;
    previous = time;
    root.updateWorldMatrix(true, true);
    // Capture the entire target pose before modifying any parent.
    for (const link of links) {
      link.authored.copy(link.bone.quaternion);
      link.target.setFromMatrixPosition(link.child.matrixWorld);
    }
    for (const { bone, child, position, velocity, target, last, frequency: w, limit } of links) {
      const length = axis.setFromMatrixPosition(bone.matrixWorld).distanceTo(target);
      if (reset || last.distanceToSquared(target) > 16 * length * length) {
        position.copy(target);
        velocity.set(0, 0, 0);
      } else if (dt > 0) {
        // Exact critically damped spring for a linearly moving target over dt.
        speed.subVectors(target, last).multiplyScalar(1 / dt);
        offset.subVectors(position, last).addScaledVector(speed, 2 / w);
        slope.subVectors(velocity, speed).addScaledVector(offset, w);
        const decay = Math.exp(-w * dt);
        offset.addScaledVector(slope, dt);
        position.copy(target).addScaledVector(speed, -2 / w).addScaledVector(offset, decay);
        velocity.copy(slope).addScaledVector(offset, -w).multiplyScalar(decay).add(speed);
      }
      last.copy(target);
      if (reset) continue;
      bone.worldToLocal(axis.copy(position));
      if (axis.lengthSq() < 1e-12 || child.position.lengthSq() < 1e-12) continue;
      swing.setFromUnitVectors(offset.copy(child.position).normalize(), axis.normalize());
      const angle = 2 * Math.acos(Math.min(1, swing.w));
      if (angle > limit) swing.slerp(identity, 1 - limit / angle);
      bone.quaternion.multiply(swing).normalize();
    }
    applied = !reset;
  }
  return { restore, step, count: links.length };
}
const identity = new Quaternion();
