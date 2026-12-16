// A fixed projectile can land the warned row after its caster has already moved.
export function alignFixedWarnings(items) {
  for (const warning of items) {
    if (warning.kind !== 'warn' || !warning.hit?.id) continue;
    const area = warning.hit.area;
    if (area.origin || area.shape !== 'fan' || area.inner || !(area.angle > 180 && area.angle < 360)) continue;
    const matches = items.filter(hit => hit.step === warning.step && hit.parent?.kind === 'FixArea' &&
      hit.parent.certain && hit.hit?.id === warning.hit.id && hit.anchor >= warning.time &&
      hit.time <= warning.time + warning.duration + .1 && hit.event.launch && !hit.event.hit.area.origin &&
      !hit.lasting && hit.frame);
    if (matches.length !== 1) continue;
    const [hit] = matches;
    warning.frame = hit.frame;
    warning.anchor = hit.anchor;
    hit.matchedWarning = true;
  }
}

export function groundFan(areas, projectile, time) {
  if (!projectile?.fixedId || !areas) return null;
  const matches = areas.filter(a => a.item?.matchedWarning && a.item.parent?.id === projectile.fixedId &&
    Math.abs(a.time - time) < .002 && a.shape === 'fan' && a.width > 180 && a.width < 360 && !a.inner);
  if (matches.length !== 1) return null;
  const { group, width } = matches[0];
  return [group.position.x, group.position.z, -group.rotation.y, width * Math.PI / 360];
}

// The client gives a random-angle parameter, not the server's roll or distribution.
// Example spreads use a repeatable, centred arc. All effects from one shot share its turn.
export function exampleTurn(launch, spread, sample) {
  if (!launch || !sample || !(spread > 0 && spread <= 360)) return 0;
  let hash = launch.seed ^ Math.imul(sample, 0x9e3779b9);
  hash = Math.imul(hash ^ (hash >>> 16), 0x7feb352d);
  hash = Math.imul(hash ^ (hash >>> 15), 0x846ca68b);
  return (((hash ^ (hash >>> 16)) >>> 0) / 4294967296 - 0.5) * spread;
}

export function sampleProjectile(effect, sample) {
  const { launch, spread } = effect;
  const turn = exampleTurn(launch, spread, sample);
  if (!turn) return effect;
  const radians = turn * Math.PI / 180;
  const cos = Math.cos(radians), sin = Math.sin(radians);
  const x = effect.x - launch.x, y = effect.y - launch.y;
  return { ...effect, x: launch.x + cos * x - sin * y, y: launch.y + sin * x + cos * y, angle: effect.angle + turn };
}

// Example targets are relative to the boss at launch. Neither a player track nor a steering
// rate is available, so only the optional demonstration steers, tightening the turn near the target.
export function tracePath(origin, speed, lifetime, target) {
  if (!target || !(speed > 0 && lifetime > 0)) return null;
  const tx = target === 1 ? 1000 : 700, ty = target === 1 ? 0 : target === 2 ? -700 : 700;
  let { x, y, angle } = origin;
  const points = [{ x, y, angle, time: 0 }];
  const step = Math.max(1 / 60, lifetime / 1200);
  for (let i = 1; i <= 1200; i++) {
    const previous = points.at(-1).time;
    const dt = Math.min(step, lifetime - previous);
    if (dt <= 0) break;
    const dx = tx - x, dy = ty - y, distance = Math.hypot(dx, dy);
    if (distance < 0.001) break;
    const desired = Math.atan2(dy, dx) * 180 / Math.PI;
    const turn = ((desired - angle) % 360 + 540) % 360 - 180;
    const limit = Math.max(180, speed / distance * 90) * dt;
    angle += Math.max(-limit, Math.min(limit, turn));
    if (distance <= speed * dt && Math.abs(turn) <= limit) {
      points.push({ x: tx, y: ty, angle, time: previous + distance / speed });
      break;
    }
    x += Math.cos(angle * Math.PI / 180) * speed * dt;
    y += Math.sin(angle * Math.PI / 180) * speed * dt;
    points.push({ x, y, angle, time: previous + dt });
  }
  return { origin, points, step, duration: points.at(-1).time };
}

export function projectileFrame(frame, flight, age) {
  const { path, angle, speed, lifetime } = flight;
  const elapsed = Math.max(0, Math.min(age, lifetime));
  if (!path) {
    const r = angle * Math.PI / 180;
    return { x: frame.x + Math.cos(r) * speed * elapsed, y: frame.y + Math.sin(r) * speed * elapsed, angle: frame.angle };
  }
  const { origin, points, step } = path;
  const index = Math.min(points.length - 1, Math.floor(elapsed / step));
  const a = points[index], b = points[index + 1] ?? a;
  const t = b === a ? 0 : Math.min(1, (elapsed - a.time) / (b.time - a.time));
  const turn = a.angle + (b.angle - a.angle) * t - origin.angle;
  const c = Math.cos(turn * Math.PI / 180), s = Math.sin(turn * Math.PI / 180);
  const x = frame.x - origin.x, y = frame.y - origin.y;
  return { x: a.x + (b.x - a.x) * t + c * x - s * y,
    y: a.y + (b.y - a.y) * t + s * x + c * y, angle: frame.angle + turn };
}
