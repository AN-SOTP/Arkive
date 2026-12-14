import * as THREE from 'three';

const subdivisions = 26;
export const ribbonStrip = new THREE.PlaneGeometry(1, 1, subdivisions, 1);

export function ribbonBuffers(instanced) {
  return {
    before: instanced('iBefore', 4), end: instanced('iEnd', 4), after: instanced('iAfter', 3),
    color: instanced('iEndColor', 4), dynamic: instanced('iEndDyn', 4), uv: instanced('iRibbonUv', 4),
  };
}

// A segment shares its end tangent and facing with the next segment. UV0 stretches
// over the whole trail, UV1 tiles by distance from the newest point.
export function writeRibbon(emitter, count) {
  const { positions, sizes, dynamics, colors, ribbon, ribbonFields: f } = emitter;
  // Several simulation ticks can share a socket pose. Keep the newest sample at each stop.
  let knots = 0;
  const scale = Math.max(1e-6, emitter.particles.at(-1)?.worldScale ?? 1);
  for (let i = 0; i < count; i++) {
    const a = i * 4, last = (knots - 1) * 4;
    if (knots && Math.abs(positions[a] - positions[last]) < scale * 1e-3 &&
        Math.abs(positions[a + 1] - positions[last + 1]) < scale * 1e-3 &&
        Math.abs(positions[a + 2] - positions[last + 2]) < scale * 1e-3) knots--;
    if (knots !== i) {
      positions.copyWithin(knots * 4, a, a + 4);
      sizes.copyWithin(knots * 4, a, a + 4);
      colors.copyWithin(knots * 4, a, a + 4);
      dynamics.copyWithin(knots * 4, a, a + 4);
    }
    knots++;
  }
  const segments = Math.max(0, knots - 1);
  const cap = Math.max(1, Math.min(subdivisions, 1 + (ribbon.maxtessellationbetweenparticles ?? 25)));
  const step = ribbon.distancetessellationstepsize ?? 15;
  const tangentScale = Math.max(0, ribbon.tangenttessellationscalar ?? 5);
  let distance = 0;
  for (let i = segments - 1; i >= 0; i--) {
    const a = i * 4, b = a + 4;
    const prev = Math.max(0, a - 4), next = Math.min(segments * 4, b + 4);
    for (let j = 0; j < 3; j++) {
      f.before[a + j] = positions[prev + j];
      f.end[a + j] = positions[b + j];
      f.after[i * 3 + j] = positions[next + j];
    }
    for (let j = 0; j < 4; j++) {
      f.color[a + j] = colors[b + j];
      f.dynamic[a + j] = dynamics[b + j];
    }
    const length = Math.hypot(positions[b] - positions[a], positions[b + 1] - positions[a + 1],
      positions[b + 2] - positions[a + 2]) / scale;
    const dx = positions[b] - positions[prev], dy = positions[b + 1] - positions[prev + 1], dz = positions[b + 2] - positions[prev + 2];
    const ex = positions[next] - positions[a], ey = positions[next + 1] - positions[a + 1], ez = positions[next + 2] - positions[a + 2];
    const norm = Math.hypot(dx, dy, dz) * Math.hypot(ex, ey, ez);
    const cosine = norm > 0 ? THREE.MathUtils.clamp((dx * ex + dy * ey + dz * ez) / norm, -1, 1) : -1;
    const bend = Math.acos(cosine) / Math.PI;
    const byDistance = step > 0 ? length / step : 0;
    f.before[a + 3] = Math.min(cap, 1 + Math.floor(byDistance) + Math.floor(bend * tangentScale));
    f.end[a + 3] = sizes[b];
    f.uv[a] = (segments - i) / segments;
    f.uv[a + 1] = (segments - i - 1) / segments;
    f.uv[a + 3] = ribbon.tilingdistance > 0 ? distance / ribbon.tilingdistance : f.uv[a + 1];
    distance += length;
    f.uv[a + 2] = ribbon.tilingdistance > 0 ? distance / ribbon.tilingdistance : f.uv[a];
  }
  return segments;
}

export const ribbonVertex = varyings => `
  attribute vec4 iPos, iSize, iColor, iDyn, iBefore, iEnd, iEndColor, iEndDyn, iRibbonUv;
  attribute vec3 iAfter;
  uniform float flipUv;
  ${varyings}
  vec3 joinTangent(vec3 a, vec3 b) {
    float x = length(a), y = length(b);
    if (x == 0.0 || y == 0.0) return a + b;
    return (a * y + b * x) / (x + y);
  }
  void main() {
    float t = min(1.0, floor(uv.x * ${subdivisions}.0 + 0.5) / iBefore.w);
    vec3 d = iEnd.xyz - iPos.xyz;
    vec3 m0 = joinTangent(iPos.xyz - iBefore.xyz, d);
    vec3 m1 = joinTangent(d, iAfter - iEnd.xyz);
    vec3 c = 3.0 * d - 2.0 * m0 - m1;
    vec3 b = m0 + m1 - 2.0 * d;
    vec3 point = iPos.xyz + t * (m0 + t * (c + t * b));
    vec3 tangent = mat3(modelViewMatrix) * (m0 + t * (2.0 * c + 3.0 * t * b));
    vec3 center = (modelViewMatrix * vec4(point, 1.0)).xyz;
    if (length(tangent) < 1e-7) tangent = mat3(modelViewMatrix) * d;
    tangent = normalize(tangent);
    vec3 across = cross(tangent, -center);
    if (length(across) < 1e-7) across = cross(tangent, abs(tangent.y) < 0.9 ? vec3(0,1,0) : vec3(1,0,0));
    across = normalize(across);
    float width = abs(mix(iSize.x, iEnd.w, t)) * length(modelViewMatrix[0].xyz);
    vec3 pos = center + across * (uv.y - 0.5) * width;
    gl_Position = projectionMatrix * vec4(pos, 1.0);
    vClip = gl_Position * 100.0;
    vColor = mix(iColor, iEndColor, t);
    vDyn = mix(iDyn, iEndDyn, t);
    float v = flipUv > 0.5 ? 1.0 - uv.y : uv.y;
    vUv = vec4(mix(iRibbonUv.x, iRibbonUv.y, t), v, mix(iRibbonUv.z, iRibbonUv.w, t), v);
    vBasisX = vec4(-tangent * mat3(viewMatrix), 0.0);
    vBasisZ = vec4(cross(across, tangent) * mat3(viewMatrix), 1.0);
    vLocal = vec2(0.0); vSub = 0.0; vCam = vec3(0,0,1); vFacing = 1.0;
  }`;
