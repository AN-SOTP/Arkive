// Translate the orbit pivot and eye together, independent of animation sampling.
// Cap elapsed time after a stalled frame and speed after a teleport or loop.
export function trackRaidCamera(viewer, followed, target, elapsed) {
  const x = target.x - followed.x, z = target.z - followed.z;
  const distance = Math.hypot(x, z);
  if (!Number.isFinite(distance) || !distance) return false;
  const dt = Math.max(0, Math.min(elapsed, 1 / 24));
  const blend = distance < .001 ? 1 : Math.min(-Math.expm1(-dt * 15), 44 * dt / distance);
  const dx = x * blend, dz = z * blend;
  followed.x += dx;
  followed.z += dz;
  viewer.camera.position.x += dx;
  viewer.camera.position.z += dz;
  viewer.controls.target.x += dx;
  viewer.controls.target.z += dz;
  viewer.controls.update();
  viewer.requestRender();
  return blend < 1;
}

// Move to the adjacent sample even after pausing between frames. Do not accumulate
// fractional frame durations, or wrap the last key back onto the first one.
export function adjacentFrame(position, direction) {
  return direction > 0 ? Math.floor(position + 1e-7) + 1 : Math.ceil(position - 1e-7) - 1;
}

// Use the source animation's time base (including the stage's playback rate).
// Unanimated sections and the 2D map use the effect simulation's 60 Hz clock.
export function stepTime(time, direction, end, player) {
  time = Math.max(0, Math.min(time, end));
  const stage = player?.stages.findLast(s => direction > 0 ? s.begins <= time : s.begins < time);
  const start = stage?.begins ?? 0;
  const clip = stage && player.clips.get(stage.anim);
  const rate = clip?.rate > 0 ? clip.rate * (stage.rate || 1) : 60;
  const next = adjacentFrame((time - start) * rate, direction);
  const limit = player?.stages.find(s => s.begins > time)?.begins ?? end;
  return Math.max(start, Math.min(start + next / rate, limit, end));
}

export function frameDirection(event) {
  if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey ||
      event.isComposing || event.target.isContentEditable ||
      event.target.closest?.('select, textarea, input:not(#timeSlider):not(#motionFrame), dialog, [role="textbox"]')) return 0;
  return event.key === 'ArrowLeft' ? -1 : event.key === 'ArrowRight' ? 1 : 0;
}

export function attackDetails(state, { difficulty, warnings, renderer, arena }) {
  const { boss, attack, time, path, variant } = state;
  const index = attack.variantStarts.indexOf(variant);
  const step = path.find(s => time >= s.start && time < s.end) ?? path.at(-1);
  const stage = s => `#${s.stage.index + 1} ${s.stage.anim || s.stage.name}`;
  return [
    `${boss.name} · ${boss.actionFile} · ${boss.model}`,
    `${attack.title} · skill ${attack.id} · ${attack.name}`,
    (index < 0 ? 'Unlinked' : 'Variant ' + (index + 1)) + ': ' +
      path.map(s => stage(s) + (s.exit?.stages.length > 1 ? ` [option ${s.pick + 1}]` : '')).join(' → '),
    `Time: ${time.toFixed(3)} s` + (step ? ` · ${stage(step)} +${(time - step.start).toFixed(3)} s` : ''),
    `Difficulty filter: ${difficulty} · Warnings: ${warnings}`,
    state.sample || state.target ? `Projectile sample: ${state.sample} · Target: ${state.target}` : '',
    state.overlay ? 'Overlay: ' + state.related.find(entry => entry.match)?.id : '',
    state.mode === '3d' ? `3D · Arena: ${arena} · ${renderer}` : '2D map',
  ].filter(Boolean).join('\n');
}

// The viewers run on a local HTTPS origin. If clipboard access is unavailable,
// leave the exact snapshot selected so it can still be copied manually.
export async function copyDetails(button, text) {
  try {
    await navigator.clipboard.writeText(text);
    const toast = document.createElement('div');
    toast.className = 'copy-feedback';
    toast.setAttribute('role', 'status');
    toast.textContent = 'Copied to clipboard';
    (button.closest('dialog') ?? button.ownerDocument.body).append(toast);
    setTimeout(() => toast.remove(), 1500);
  } catch {
    const field = document.createElement('textarea');
    field.readOnly = true;
    field.value = text;
    field.setAttribute('aria-label', 'Press Ctrl+C to copy');
    const dialog = detailsDialog('Press Ctrl+C to copy', field);
    dialog.showModal();
    field.select();
  }
}

export function detailsDialog(title, content, action) {
  const dialog = document.createElement('dialog');
  dialog.className = 'viewer-details';
  const heading = document.createElement('strong');
  heading.textContent = title;
  const close = document.createElement('button');
  close.textContent = 'Close';
  close.onclick = () => dialog.close();
  dialog.append(heading, content);
  if (action) dialog.append(action);
  dialog.append(close);
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  document.body.append(dialog);
  return dialog;
}
