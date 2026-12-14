// The base pass can raise rim intensity to the fourth power. Roll off only the high end,
// independently of the material's masked emissive detail.
export function applyPreviewLighting(values, { rimIntensitySlot: rim, emissiveIntensitySlot: glow }) {
  if (rim != null && values[rim] > 1) {
    const excess = values[rim] - 1;
    values[rim] = 1 + excess / (1 + excess * 1.8);
  }
  if (glow != null && values[glow] > 0) {
    values[glow] *= 1 + 1.4 / (1 + values[glow] * .35);
  }
}

// Evaluate the bound expression in child-first order, without allocating per frame.
export function animateUniforms(programs, vectors) {
  const updates = programs.map(({ slot, width, nodes }) => {
    const values = nodes.map(node => node.value ?? new Float32Array(4));
    const target = vectors[slot >> 2];
    return time => {
      for (let i = 0; i < nodes.length; i++) {
        const { op, args, count } = nodes[i];
        const out = values[i];
        if (op === 'constant') continue;
        if (op === 'time') { out.fill(time); continue; }
        const a = values[args[0]], b = values[args[1]];
        if (op === 'length') { out.fill(Math.hypot(a[0], a[1], a[2], a[3])); continue; }
        if (op === 'math' && count === 4) {
          out.fill(a[0]*b[0] + a[1]*b[1] + a[2]*b[2] + a[3]*b[3]);
          continue;
        }
        for (let j = 0; j < 4; j++) {
          const x = a[j], y = b?.[j];
          switch (op) {
            case 'math': out[j] = math(count, x, y); break;
            case 'append': out[j] = j < count ? x : b[j - count]; break;
            case 'clamp': out[j] = Math.min(Math.max(x, y), values[args[2]][j]); break;
            case 'sin': out[j] = Math.sin(x); break;
            case 'cos': out[j] = Math.cos(x); break;
            case 'sqrt': out[j] = Math.sqrt(Math.max(0, x)); break;
            case 'floor': out[j] = Math.floor(x); break;
            case 'ceil': out[j] = Math.ceil(x); break;
            case 'abs': out[j] = Math.abs(x); break;
            case 'periodic': case 'frac': out[j] = x - Math.floor(x); break;
            default: out[j] = x;
          }
        }
      }
      const result = values[values.length - 1];
      for (let j = 0; j < width; j++) target.setComponent((slot & 3) + j, Number.isFinite(result[j]) ? result[j] : 0);
    };
  });
  return time => { for (const update of updates) update(time); };
}

function math(operation, a, b) {
  switch (operation) {
    case 0: return a + b;
    case 1: return a - b;
    case 2: case 5: return a * b;
    case 3: return b === 0 ? 0 : a / b;
    case 10: return Math.max(a, b);
    case 11: return Math.min(a, b);
    case 12: return b === 0 ? 0 : a % b;
    default: return a;
  }
}
