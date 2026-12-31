import { captureFrame, writeFrame } from './native-frame.js';
import { captureScene } from './native-scene.js';
import { copyDetails, detailsDialog } from './playback-tools.js';

export function createEffectPreview(button, host, viewerWindow) {
  let timer, available, thumbnail;
  function awaitHost(handshake) {
    clearTimeout(timer);
    available = undefined;
    if (host) timer = setTimeout(() => {
      available = false;
      if (handshake) playback.unavailable('Timed out waiting for the Direct3D host.');
      viewerWindow()?.arkiveViewer?.requestRender();
    }, handshake ? 60000 : 3000);
  }
  const playback = createNativePlayback(button, null, message => host.postMessage(message),
    () => !button.hidden, viewerWindow);
  host?.addEventListener('message', ({ data }) => {
    if (data?.type === 'load') {
      thumbnail = data.libraryThumbnail;
      awaitHost(data.nativeHandshake);
      playback.switchAttack();
      button.hidden = true;
    } else if (data?.type === 'nativeReady') {
      clearTimeout(timer);
      playback.switchAttack();
      button.hidden = !data.available;
      available = data.available;
      if (data.available) playback.enable();
      else playback.unavailable(data.error || 'No native renderer data for this preview.');
    } else if (data?.type === 'nativeResult') {
      const frame = playback.show(data);
      if (!thumbnail || !frame) return;
      const id = thumbnail;
      thumbnail = null;
      const still = document.createElement('canvas');
      const scale = Math.min(1, 512 / Math.max(frame.width, frame.height));
      still.width = Math.max(1, Math.round(frame.width * scale));
      still.height = Math.max(1, Math.round(frame.height * scale));
      still.getContext('2d').drawImage(frame, 0, 0, still.width, still.height);
      host.postMessage({ type: 'libraryThumbnail', id, image: still.toDataURL('image/jpeg', .92).split(',')[1] });
    }
  });
  return {
    render: playback.render, refresh: playback.refresh, capture: playback.capture,
    get awaiting() { return !!host && (available === undefined || playback.awaiting); },
    get preferred() { return !!host && (available === undefined || available && playback.enabled); },
    reload() {
      clearTimeout(timer);
      playback.switchAttack();
      timer = setTimeout(playback.start, 180);
    },
  };
}

export function createNativePlayback(button, status, post, ready, viewerWindow, onDisabled, onArenaFrame, effectsOnly = false) {
  const host = window.chrome?.webview;
  let enabled = button.hasAttribute?.('data-default') ?? false, session = 0, serial = 0, buffer, canvas, timer, last;
  let preferred = enabled;
  let slotBytes, nextSlot = 0, slots = 1;
  const pending = [];
  const images = [];
  let programs;
  let cached, sceneError, exporting = false;
  const previousMeshes = new Map();
  const details = button.ownerDocument?.querySelector('[data-render-info]');
  let summary = 'Waiting for preview', failure = '', dimensions = '';
  function diagnostics() {
    const win = viewerWindow();
    const viewer = win?.arkiveViewer;
    const state = viewer?.state;
    const model = state?.scene?.object;
    const player = win?.arkiveSkills?.player;
    const clip = win?.arkiveAnimation?.animation?.clip;
    const surface = viewer?.renderer?.domElement;
    return [
      model?.objectName && `${[model.packageAlias, model.objectName].filter(Boolean).join('.')} · LOD ${state.lod} · ${state.shading}`,
      player?.playing && player.data ? `${player.data.name} · ${player.time.toFixed(3)} s` :
        clip && `${clip.name} · ${clip.rate} fps`,
      player?.playing && player.missing?.size && 'Missing animations: ' + [...player.missing].join(', '),
      surface && `Viewport ${surface.width} × ${surface.height}`,
      dimensions, summary,
      failure && !summary.includes(failure) && 'Direct3D issue: ' + failure,
    ].filter(Boolean).join('\n');
  }
  details?.addEventListener('click', () => {
    const info = document.createElement('pre');
    info.textContent = diagnostics();
    const copy = document.createElement('button');
    copy.textContent = 'Copy diagnostics';
    copy.onclick = () => copyDetails(copy, info.textContent);
    detailsDialog('Render diagnostics', info, copy).showModal();
  });
  function issue(reason) {
    failure = reason || '';
    if (!details) return;
    details.textContent = failure ? '⚠ Renderer' : 'ⓘ';
    details.title = failure ? failure + ' · View render diagnostics' : 'View render diagnostics';
    details.toggleAttribute('data-issue', !!failure);
  }
  function report(text) {
    summary = text;
    if (button.title === text) return;
    button.toggleAttribute('data-fallback', text.startsWith('WebGL'));
    button.title = text;
    if (status) status.textContent = text;
  }
  function clear() {
    if (canvas) canvas.hidden = true;
    for (const frame of pending) frame.stale = true;
    if (last) last.viewer.requestRender();
    last = null;
  }
  function stop(error, switchingAttack = false) {
    clearTimeout(timer);
    issue(error);
    if (!error) dimensions = '';
    if (buffer) {
      viewerWindow()?.arkiveSkills?.external?.setSimulation(null);
      const view = viewerWindow()?.arkiveViewer;
      if (view) view.nativeCount = 0;
    }
    if (session) post({ type: 'nativeStop', session, switchingAttack });
    if (buffer) host.releaseBuffer(buffer);
    session = 0;
    cached = sceneError = null;
    previousMeshes.clear();
    for (const job of pending) job.reject?.(new Error(error || 'Native session ended.'));
    pending.length = images.length = nextSlot = 0;
    buffer = null;
    programs = null;
    clear();
    canvas?.remove();
    canvas = null;
    if (error) enabled = false;
    button.classList.toggle('active', enabled);
    button.setAttribute('aria-pressed', String(enabled));
    if (!enabled) onDisabled?.(error);
    report(error ? 'WebGL · ' + error : enabled ? 'Waiting for 3D view…' : 'WebGL · Direct3D 11 disabled');
    viewerWindow()?.arkiveViewer?.requestRender();
  }
  function timeout(upload = false) {
    timer = setTimeout(() => stop('Direct3D did not respond.'), upload ? 60000 : 15000);
  }
  function start() {
    if (!enabled || session || !ready()) return;
    issue(null);
    dimensions = '';
    button.classList.toggle('active', true);
    button.setAttribute('aria-pressed', 'true');
    report('Preparing Direct3D…');
    session = ++serial;
    timeout();
    post({ type: 'nativeStart', session });
  }
  button.addEventListener('click', () => {
    preferred = enabled = !enabled;
    stop();
    start();
  });
  window.addEventListener('pagehide', () => stop());
  window.addEventListener('palettechange', clear);
  host?.addEventListener('sharedbufferreceived', event => {
    if (event.additionalData?.type !== 'nativeLive') return;
    const shared = event.getBuffer();
    if (session !== event.additionalData.session || buffer) { host.releaseBuffer(shared); return; }
    clearTimeout(timer);
    buffer = shared;
    slotBytes = event.additionalData.slotBytes ?? shared.byteLength;
    slots = shared.byteLength === slotBytes * 2 ? 2 : 1;
    programs = event.additionalData.programs;
    if (programs && Object.keys(programs).length) viewerWindow()?.arkiveSkills?.external?.setSimulation(programs);
    report('D3D11 · waiting for effects');
    viewerWindow()?.arkiveViewer?.requestRender();
  });
  function show(message) {
    if (!session || message.session !== session) return;
    clearTimeout(timer);
    if (message.error) { stop(message.error); return; }
    if (message.slot !== undefined && pending[0]?.slot !== message.slot) { stop('Unexpected frame order.'); return; }
    const frame = pending.shift();
    if (frame?.resolve) {
      if (message.focus) { frame.resolve({ focus: message.focus }); return; }
      if (message.sceneError || !message.composed) frame.reject(new Error(message.sceneError || 'No native scene.'));
      else {
        const { width, height, slot, baking } = frame;
        const pixels = new Uint8ClampedArray(buffer, slot * slotBytes, width * height * (baking ? 5 : 4)).slice();
        frame.resolve({ width, height, pixels: pixels.subarray(0, width * height * 4), coverage: pixels.subarray(width * height * 4), text: message.text });
      }
      return;
    }
    if (pending.length) timeout(pending[0].upload);
    if (message.surface && frame?.viewer.arena) frame.viewer.arenaSurface = message.surface;
    if (message.sceneError) {
      if (frame?.viewer.arena || frame?.viewer.map) { stop(message.sceneError); return; }
      issue(sceneError = message.sceneError);
      clear();
      viewerWindow()?.arkiveViewer?.requestRender();
      return;
    }
    if (!frame || frame.stale) { viewerWindow()?.arkiveViewer?.requestRender(); return; }
    if (frame.viewer.arena) onArenaFrame?.(message.composed ? message.arenaFloor : null);
    try {
      dimensions = `Last frame ${frame.width} × ${frame.height} · ${frame.time.toFixed(3)} s`;
      report((message.composed ? sceneError ? 'Hybrid · WebGL scene + D3D11 effects · ' : 'D3D11 · ' : 'WebGL · ') + (message.text || 'No native scene'));
      last = frame;
      frame.viewer.nativeCount = message.particles ?? 0;
      if (!message.composed) {
        if (!message.empty) { stop(message.text || 'Incomplete native frame'); return; }
        if (canvas) canvas.hidden = true;
        frame.viewer.requestRender();
        return;
      }
      const { width, height } = frame;
      if (!canvas) {
        const doc = frame.viewer.renderer.domElement.ownerDocument;
        canvas = doc.createElement('canvas');
        canvas.id = 'nativeScene';
        (doc.getElementById('overlay2d') ?? doc.getElementById('loading') ?? doc.getElementById('hint')).before(canvas);
      }
      if (canvas.width !== width || canvas.height !== height) {
        canvas.width = width;
        canvas.height = height;
      }
      let image = images[frame.slot];
      if (!image || image.width !== width || image.height !== height) {
        const pixels = new Uint8ClampedArray(buffer, frame.slot * slotBytes, width * height * 4);
        image = images[frame.slot] = new ImageData(pixels, width, height);
      }
      canvas.getContext('2d', { alpha: false }).putImageData(image, 0, 0);
      canvas.hidden = false;
      if (frame.redraw) frame.viewer.requestRender();
      return canvas;
    } catch (error) { stop(error.message); }
  }
  async function capture(viewer, player, output, bakeSlot, size, lod) {
    if (exporting || !host) throw new Error('No native export slot.');
    exporting = true;
    const baking = output >= 2 && output <= 4;
    try {
      const deadline = performance.now() + 15000;
      while ((!buffer || pending.length) && performance.now() < deadline) {
        if (!enabled && !button.hidden) break;
        await new Promise(resolve => setTimeout(resolve, 16));
      }
      if (!buffer || pending.length || sceneError) throw new Error(sceneError || 'Native export not ready.');
      viewer.camera.updateMatrixWorld();
      const source = { ...viewer, grid: null, baking };
      if (baking) source.state = { ...viewer.state, lod, debugOutput: null, toggles: {},
        shading: viewer.state.shading === 'game' ? 'game' : 'recipe' };
      const scene = captureScene(source, player, baking ? null : cached);
      if (!scene) throw new Error('No native scene to capture.');
      if (baking) scene.overlays = [];
      const frame = captureFrame(source, player, true, scene);
      if (frame.omitted || frame.pendingMesh) throw new Error('Incomplete native export.');
      frame.output = output;
      frame.bakeSlot = bakeSlot;
      if (baking) frame.width = frame.height = size;
      const length = writeFrame(buffer, frame, null, nextSlot * slotBytes, slotBytes);
      if (output !== 6) cached = scene.scene;
      last = null;
      previousMeshes.clear();
      return await new Promise((resolve, reject) => {
        pending.push({ viewer, slot: nextSlot, upload: true, width: frame.width, height: frame.height, baking, resolve, reject });
        nextSlot = (nextSlot + 1) % slots;
        timeout(true);
        post({ type: 'nativeDraw', session, size: length });
      });
    } finally {
      exporting = false;
      viewer.requestRender();
    }
  }
  function render(viewer, player, drawScene) {
    if (exporting) return !!canvas && !canvas.hidden;
    if (!buffer || !player?.warm || player.playing === false || !ready()) { clear(); return false; }
    try {
      const surface = viewer.renderer.domElement;
      viewer.camera.updateMatrixWorld();
      const solo = viewerWindow().arkiveSkills?.external.solo;
      const key = [player.revision, viewer.state.geometryRevision, viewer.state.poseRevision,
        player.flash?.x, player.flash?.y, player.flash?.z, player.flash?.w, ...viewer.camera.matrixWorld.elements,
        ...viewer.camera.projectionMatrix.elements, ...Object.values(viewer.state.toggles), viewer.state.lod,
        viewer.state.light, viewer.state.lightingRevision, viewer.state.shading, viewer.state.debugOutput,
        viewer.state.isolatedSection, solo?.system, solo?.index, viewer.arena && viewer.arenaFloor === false].join(',');
      const prior = pending.at(-1) ?? last;
      if (prior && (prior.viewportWidth !== surface.width || prior.viewportHeight !== surface.height ||
          player.time < prior.time || player.time > prior.time + .5 ||
          (player.time === prior.time && prior.key !== key && !viewer.map && !viewer.state.model))) clear();
      if (pending.length) {
        prior.redraw = player.time !== prior.time || key !== prior.key;
        if (pending.length >= slots || !prior.redraw || prior.upload || prior.stale)
          return !prior.stale && (prior.upload || !!canvas && !canvas.hidden);
      }
      if (last?.time === player.time && last.key === key) return !!canvas && !canvas.hidden;
      let scene;
      if (!effectsOnly && !sceneError && (viewer.grid || viewer.map)) {
        try { scene = captureScene(viewer, player, cached); }
        catch (error) {
          if (viewer.arena || viewer.map) { stop(error.message); return false; }
          issue(sceneError = error.message);
        }
      }
      if (!scene) drawScene();
      const frame = captureFrame(viewer, player, true, scene);
      // Geometry and shader selection finish asynchronously. onGeometry requests another
      // frame on success or failure. Don't disable D3D11 for the entire attack while waiting.
      if (frame.pendingMesh) { clear(); return false; }
      if (scene?.parts.length && !viewer.map && !viewer.state.debugOutput) {
        const scale = Math.min(2, 3840 / frame.width, 2160 / frame.height,
          Math.sqrt(4194304 / (frame.width * frame.height)));
        if (scale > 1) {
          frame.resolve2x = scale === 2;
          frame.width = Math.round(frame.width * scale);
          frame.height = Math.round(frame.height * scale);
        }
      }
      if (frame.omitted || frame.groups.length > 1024) {
        stop(frame.omission ?? 'Emitter group limit');
        return false;
      }
      if (!scene && !frame.groups.length) {
        viewer.nativeCount = 0;
        clear();
        report(sceneError ? 'WebGL · no active native emitters' : 'D3D11 · no active emitters');
        return false;
      }
      let size;
      try { size = writeFrame(buffer, frame, previousMeshes, nextSlot * slotBytes, slotBytes); }
      catch (error) {
        if (!scene) throw error;
        if (viewer.arena || viewer.map) { stop(error.message); return false; }
        issue(sceneError = error.message);
        clear();
        viewer.requestRender();
        return false;
      }
      previousMeshes.clear();
      frame.meshes.forEach((mesh, i) => previousMeshes.set(mesh, i));
      if (scene) cached = scene.scene;
      pending.push({ viewer, key, slot: nextSlot, upload: !!scene?.upload, viewportWidth: surface.width, viewportHeight: surface.height,
        width: frame.resolve2x ? frame.width / 2 : frame.width, height: frame.resolve2x ? frame.height / 2 : frame.height, time: player.time });
      nextSlot = (nextSlot + 1) % slots;
      if (scene?.upload) report('Direct3D · preparing model and textures…');
      if (pending.length === 1) timeout(scene?.upload);
      post({ type: 'nativeDraw', session, size });
      return !!canvas && !canvas.hidden;
    } catch (error) { stop(error.message); return false; }
  }
  return { render, capture, show, start, stop, clear, enable: () => { preferred = enabled = true; stop(); start(); },
    get diagnostics() { return diagnostics(); },
    unavailable: reason => stop(reason),
    get enabled() { return enabled; },
    get awaiting() { return !!session && !buffer; },
    refresh: () => { if (programs) viewerWindow()?.arkiveSkills?.external?.setSimulation(programs, true); },
    get preparing() { return !!session && (!buffer || pending.some(frame => frame.upload)); },
    switchAttack() {
      enabled = preferred;
      stop(null, true);
    } };
}
