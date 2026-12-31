import { Vector3, Quaternion, Matrix4, Euler } from 'three';

// Preview the one-link, locked-pivot AnimDynamics controls. Work in the authored
// bone frame. Swapping Y/Z changes handedness, so angular axes also change sign.
function jointState(bone, spec) {
  const vector = ([x, y, z]) => new Vector3(x, z, y);
  const arm = vector(spec.offset).negate();
  const box = vector(spec.extents);
  const inertia = new Vector3();
  for (const [a,b,c] of [['x','y','z'],['y','z','x'],['z','x','y']])
    inertia[a] = (box[b] ** 2 + box[c] ** 2) / 3 + arm[b] ** 2 + arm[c] ** 2;
  return { bone, spec, arm, inertia,
    min: vector(spec.maximum).multiplyScalar(-Math.PI / 180),
    max: vector(spec.minimum).multiplyScalar(-Math.PI / 180),
    pivot: new Vector3(), last: new Vector3(), speed: new Vector3(), force: new Vector3(),
    angle: new Vector3(), velocity: new Vector3(), frame: new Quaternion(), authored: new Quaternion() };
}

// EFSkelControl_Spring targets measured on the selected outfit, before skinning.
// Metres, Y up (game X,Y,Z -> viewer X,Z,Y). Not a cloth or collision solver.
export function bodyMotion(root, bindings, response) {
  const links = [], joints = [], drivers = [], seen = new Set();
  for (const { part, chest, springs, supportsAnatomical, joints: controls = [], drivers: oscillators = [] } of bindings) {
    const mapped = new Map(springs.map(s => [s.bone, s]));
    const active = new Set();
    root.traverse(mesh => {
      if (!mesh.isSkinnedMesh || (mesh.userData.part ?? 0) !== part) return;
      const { skinIndex, skinWeight } = mesh.geometry.attributes;
      if (!skinIndex || !skinWeight) return;
      const used = new Set();
      for (let i = 0; i < skinIndex.count; i++)
        for (let j = 0; j < skinIndex.itemSize; j++)
          if (skinWeight.getComponent(i, j) > 0) used.add(skinIndex.getComponent(i, j));
      for (const joint of used) {
        let bone = mesh.skeleton.bones[joint];
        while (bone?.isBone && !active.has(bone)) {
          active.add(bone);
          bone = bone.parent;
        }
      }
    });
    for (const bone of active) {
      const name = bone.name.toLowerCase().replace(/__arkive_\d+$/, '');
      const driver = oscillators.find(c => c.bone === name);
      if (driver && !seen.has(bone)) {
        seen.add(bone);
        drivers.push({ bone, driver, authored: new Vector3() });
      }
      const joint = controls.find(c => c.bone === name);
      if (joint && !seen.has(bone)) {
        seen.add(bone);
        joints.push(jointState(bone, joint));
      }
      const spec = mapped.get(name);
      if (!spec || seen.has(bone)) continue;
      seen.add(bone);
      const helper = /_90[0-4]$/.test(name);
      const key = !helper ? (chest ? 'chest' : 'hips') : !supportsAnatomical ? 'helper' :
        (name.includes('thigh') ? 'thighs' : 'belly');
      links.push({ bone, spec, key, authored: new Vector3(), orientation: new Quaternion(),
        target: new Vector3(), last: new Vector3(), velocity: new Vector3(), tip: new Vector3(), point: new Vector3(),
        child: bone.children.find(b => b.isBone && active.has(b)) });
    }
  }
  const error = new Vector3(), local = new Vector3(), rest = new Vector3(), anchorSpeed = new Vector3();
  const worldToParent = new Matrix4(), swing = new Quaternion();
  const frame = new Quaternion(), inverse = new Quaternion(), euler = new Euler(), torque = new Vector3();
  function constrain(v, spec) {
    v.applyQuaternion(inverse);
    if (!spec.translateX) v.x = 0;
    if (!spec.translateZ) v.y = 0;
    if (!spec.translateY) v.z = 0;
    v.applyQuaternion(frame);
  }
  let applied = false, reset = true, pulseTime = Infinity, driveTime = 0;
  function restore() {
    if (applied) for (const d of drivers) d.bone.position.copy(d.authored);
    if (applied) for (const j of joints) j.bone.quaternion.copy(j.authored);
    if (applied) for (const link of links) {
      link.bone.position.copy(link.authored);
      link.bone.quaternion.copy(link.orientation);
    }
    applied = false;
  }

  function stepJoint(j, dt, steps, h, bump) {
    const { bone, arm, angle, velocity, spec, frame, pivot, last, speed, force, inertia } = j;
    j.authored.copy(bone.quaternion);
    frame.setFromRotationMatrix(worldToParent.extractRotation(bone.matrixWorld)).normalize();
    // Acceleration of the authored centre, including rotation of the pivot.
    // Use centimetres here, like the exported extents and spring constants.
    pivot.setFromMatrixPosition(bone.matrixWorld).multiplyScalar(100);
    pivot.add(local.copy(arm).applyQuaternion(frame));
    pivot.y += bump * 100;
    if (reset || dt < 1e-5 || dt > .2 || pivot.distanceToSquared(last) > 256 ** 2) {
      last.copy(pivot);
      speed.setScalar(0);
      angle.setScalar(0);
      velocity.setScalar(0);
      return;
    }
    local.subVectors(pivot, last).multiplyScalar(1 / dt);
    force.subVectors(speed, local).multiplyScalar(1 / dt);
    speed.copy(local);
    last.copy(pivot);
    force.y -= 980 * spec.gravity;
    torque.crossVectors(arm, force.applyQuaternion(inverse.copy(frame).invert()));
    // Unit-mass box inertia around the joint. Integrate implicitly so abrupt
    // pose changes cannot drive the constrained angle past its authored stops.
    for (const axis of ['x','y','z']) {
      const k = spec.angularSpring / inertia[axis];
      const drag = 1 + h * spec.damping + k * h * h;
      for (let i = 0; i < steps; i++) {
        velocity[axis] = (velocity[axis] + h * (torque[axis] / inertia[axis] - k * angle[axis])) / drag;
        angle[axis] += h * velocity[axis];
        if (angle[axis] < j.min[axis] || angle[axis] > j.max[axis]) {
          angle[axis] = Math.max(j.min[axis], Math.min(j.max[axis], angle[axis]));
          velocity[axis] = 0;
        }
      }
    }
    bone.quaternion.multiply(swing.setFromEuler(euler.set(angle.x, angle.y, angle.z)));
  }

  function step(dt) {
    if (!links.length && !drivers.length && !joints.length) return;
    // Diagnostic reference waveform only. Apply before sampling the world
    // positions of both followers so they receive the exact same input.
    if (drivers.length && dt > 0 && dt <= .2) driveTime += dt;
    for (const { bone, driver, authored } of drivers) {
      authored.copy(bone.position);
      // The serialized period covers a round trip (~15.4 cycles/10 s at .65).
      const u = 1 - Math.abs((.5 + 2 * driveTime / driver.periodSeconds) % 2 - 1);
      const cm = driver.strokeCm * (2 * u * u * (3 - 2 * u) - 1);
      local.setScalar(0).setComponent([0, 2, 1][driver.axis], cm * .01);
      bone.position.add(local.applyQuaternion(bone.quaternion));
    }
    root.updateWorldMatrix(true, true);
    // A short, reversible acceleration of the attachment point. Never write it
    // into the animation, the spring recipe or the model's rest transform.
    const t = pulseTime / .26;
    const bump = t < 1 ? .078 * Math.sin(Math.PI * t) ** 2 : 0;
    pulseTime += dt;
    const steps = Math.max(1, Math.ceil(Math.min(.2, dt) * 240)), h = dt / steps;
    for (const j of joints) stepJoint(j, dt, steps, h, bump);
    for (const link of links) {
      const { bone, child, spec, key, authored, orientation, target, last, velocity, point, tip } = link;
      authored.copy(bone.position);
      orientation.copy(bone.quaternion);
      target.setFromMatrixPosition(bone.matrixWorld);
      target.y += bump;
      target.z += bump * .35;
      if (reset || dt > .2 || dt < 0 || target.distanceTo(last) > spec.resetCm * .01) {
        last.copy(target);
        point.copy(target);
        velocity.set(0, 0, 0);
        continue;
      }
      // Match OutfitMotion.Scale, including older response-only presets.
      const anatomical = key === 'belly' || key === 'thighs';
      const ratio = key === 'helper' ? 1 : (response[key] ?? (anatomical ? 0 : 100)) / 100;
      if (ratio === 0) {
        last.copy(target);
        point.copy(target);
        velocity.setScalar(0);
        continue;
      }
      const k = spec.stiffness / Math.max(.5, ratio) * ((response[key + 'Stiffness'] ?? 100) / 100);
      const limit = spec.travelCm * ratio * .01;
      const damping = spec.damping * (key === 'hips' ? (response.hipsDamping ?? 100) / 100 : 1);
      // Constrain in the authored bone frame *before* limiting travel. Motion
      // along a locked axis must not use up a single-axis spring's travel.
      const constrained = !spec.translateX || !spec.translateY || !spec.translateZ;
      if (constrained) {
        frame.setFromRotationMatrix(worldToParent.extractRotation(bone.matrixWorld)).normalize();
        inverse.copy(frame).invert();
        constrain(velocity, spec);
      }
      // A moving spring mount damps relative velocity, not world velocity.
      // Scope this to the calibrated translation helpers. Keep the stock
      // chest/hip response and the existing hard displacement stop.
      const relative = (key === 'helper' || anatomical) && dt > 1e-5;
      if (relative) {
        anchorSpeed.subVectors(target, last).multiplyScalar(1 / dt);
        if (constrained) constrain(anchorSpeed, spec);
      }
      for (let i = 1; i <= steps; i++) {
        rest.lerpVectors(last, target, i / steps);
        error.subVectors(rest, point);
        if (constrained) {
          constrain(error, spec);
          point.copy(rest).sub(error);
        }
        if (relative) velocity.addScaledVector(anchorSpeed, damping * h);
        velocity.addScaledVector(error, k * h).multiplyScalar(1 / (1 + damping * h));
        point.addScaledVector(velocity, h);
        error.subVectors(point, rest);
        if (error.lengthSq() > limit * limit) {
          error.normalize();
          point.copy(rest).addScaledVector(error, limit);
          velocity.addScaledVector(error, -Math.max(0, velocity.dot(error)));
        }
      }
      last.copy(target);
      error.subVectors(point, target);
      if (constrained) constrain(error, spec);
      // A GLB can use centimetres under a scaled root. Convert the world displacement
      // as a vector (no translation), including the parent's scale as well as its rotation.
      worldToParent.copy(bone.parent.matrixWorld).invert().setPosition(0, 0, 0);
      local.copy(error).applyMatrix4(worldToParent);
      bone.position.add(local);
      if (child && (spec.rotateX || spec.rotateY || spec.rotateZ)) {
        tip.copy(child.position).applyQuaternion(orientation);
        local.add(tip);
        if (local.lengthSq() > 1e-10 && tip.lengthSq() > 1e-10) {
          swing.setFromUnitVectors(tip.normalize(), local.normalize());
          if (!spec.rotateX) swing.x = 0;
          if (!spec.rotateZ) swing.y = 0;
          if (!spec.rotateY) swing.z = 0;
          bone.quaternion.premultiply(swing.normalize());
        }
      }
    }
    reset = false;
    applied = true;
  }
  return {
    channels: new Set(links.map(link => link.key)),
    restore, step,
    reset() { restore(); reset = true; pulseTime = Infinity; driveTime = 0; },
    pulse() { pulseTime = 0; },
    get pulsing() { return pulseTime < 2.4; },
  };
}
