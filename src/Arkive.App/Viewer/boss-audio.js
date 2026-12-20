import { planCue, cueVoices, switchKey, timeline } from './boss-audio-plan.js';

// User choices belong to this occurrence only. A repeated event in a different
// stage (or from a second actor) can legitimately use another source.
export function syncSource(cue) {
  if (cue.sources?.length === 1 && !cue.missing) return cue.sources[0];
  return cue.sources?.includes(cue.chosen) ? cue.chosen : null;
}

export function crossingCues(cues, previous, time) {
  return cues.filter(cue => syncSource(cue) != null && cue.time <= time &&
    (previous == null || previous > time ? cue.time >= time : cue.time > previous));
}

export function createAttackAudio($, post, seek, pause) {
  let context, gain, request, cues = [], pending = false, previous, audition, playing = false;
  const active = new Map(), clips = new Map(), queue = [];
  const history = new Map(), switches = new Map();
  const voice = $('voiceLanguage'), voiceStatus = $('voiceStatus');
  let scheduled = [], languages = {}, variants = {}, nextTake, preference = '';
  function requestedLanguage(id, choice = preference) {
    return variants[id]?.[choice] != null && languages[id]?.toLowerCase() !== choice ? choice : '';
  }
  function clipName(id) {
    const selected = variants[id]?.[preference];
    const language = selected != null ? preference : languages[id]?.toLowerCase();
    if (!language || language === 'sfx') return String(id);
    const fallback = preference && preference !== language ? ', fallback' : '';
    const name = language === 'english(us)' ? 'English' : language === 'korean' ? 'Korean' : language;
    return (selected ?? id) + ' (' + name + fallback + ')';
  }
  function describeVoices() {
    const localized = Object.keys(languages).filter(id => languages[id].toLowerCase() !== 'sfx');
    const fallback = localized.some(id => !variants[id]?.[preference] && languages[id].toLowerCase() !== preference);
    voiceStatus.hidden = !cues[0]?.sources || !preference || (localized.length > 0 && !fallback);
    voiceStatus.textContent = voiceStatus.hidden ? '' : localized.length ? 'Unavailable voices use the labelled fallback.' :
      'No localized voices available on this path.';
  }
  let loading, used = 0;
  const sync = $('syncAudio'), list = $('audioList'), status = $('audioStatus');

  function unlock() {
    if (!context) {
      context = new AudioContext();
      gain = context.createGain();
      gain.connect(context.destination);
      gain.gain.value = Number($('cueVolume').value) / 100;
    }
    context.resume().catch(() => { status.textContent = 'Audio unavailable.'; });
  }

  function stop() {
    previous = null;
    audition = null;
    playing = false;
    for (const node of active.keys()) node.stop();
    active.clear();
  }

  function play(id, speed, age, voice) {
    const buffer = clips.get(id);
    const pitch = 2 ** (Math.max(-2400, Math.min(2400, voice?.cents ?? 0)) / 1200);
    if (!buffer || age * pitch >= buffer.duration || document.hidden) return;
    const node = context.createBufferSource(), level = context.createGain();
    node.buffer = buffer;
    node.playbackRate.value = speed * pitch;
    const volume = 10 ** (Math.min(12, voice?.db ?? 0) / 20);
    const fade = (voice?.fadeMs ?? 0) / 1000;
    level.gain.value = volume;
    if (fade > age) {
      level.gain.setValueAtTime(volume * age / fade, context.currentTime);
      level.gain.linearRampToValueAtTime(volume, context.currentTime + (fade - age) / speed);
    }
    node.connect(level).connect(gain);
    node.onended = () => { active.delete(node); level.disconnect(); };
    active.set(node, { voice, pitch, level });
    node.start(0, age * pitch);
  }

  function stopTarget(event, speed, age) {
    for (const [node, { voice, level }] of active) {
      if (!voice?.path.includes(event.target) || (event.local && event.actor !== voice.actor)) continue;
      const end = context.currentTime + Math.max(0, event.fadeMs / 1000 - age) / speed;
      if (level.gain.cancelAndHoldAtTime) level.gain.cancelAndHoldAtTime(context.currentTime);
      else level.gain.cancelScheduledValues(context.currentTime);
      level.gain.linearRampToValueAtTime(0, end);
      node.stop(end);
    }
  }

  function makeTake(state) {
    const plans = new Map();
    for (const cue of [...cues].sort((a, b) => a.time - b.time))
      if (cue.rules) plans.set(cue, planCue(cue, state, switches));
    return { state, plans };
  }

  function take() {
    const current = nextTake ?? makeTake(history);
    if (current.state !== history) {
      history.clear();
      for (const [key, state] of current.state) history.set(key, state);
    }
    for (const [cue, plan] of current.plans) cue.plan = plan;
    scheduled = timeline(cues);
    // Warm the next loop before its first frame. A switch change invalidates the
    // lookahead without consuming any of the sequence or shuffle history.
    nextTake = makeTake(structuredClone(history));
    render();
    summary();
    prepare();
  }

  function pump() {
    if (loading != null || !queue.length) return;
    loading = queue.shift();
    post({ type: 'attackAudio', request, source: loading, language: requestedLanguage(loading) });
  }

  function load(id, first = false) {
    if (clips.has(id) || id === loading || queue.includes(id)) return;
    if (first) queue.unshift(id);
    else queue.push(id);
    pump();
  }

  function prepare() {
    if (!cues.length) return;
    if (!cues[0].sources) {
      if (!pending) {
        status.textContent = 'Checking local sound banks…';
        post({ type: 'attackAudio', request });
        pending = true;
      }
    } else if (sync.checked) {
      queue.length = 0;
      if (audition != null) load(audition, true);
      for (const event of scheduled) if (event.id != null) load(event.id);
      for (const [cue, plan] of nextTake?.plans ?? [])
        if (cue.chosen == null) for (const voice of plan.voices) load(voice.id);
      summary();
    }
  }

  function summary() {
    const assigned = cues.filter(c => c.plan || syncSource(c) != null);
    const chosen = assigned.filter(c => c.chosen != null).length;
    const unresolved = cues.filter(c => !c.plan && !c.sources?.length).length;
    const manual = cues.length - assigned.length - unresolved;
    const ready = assigned.filter(c => cueVoices(c).every(v => clips.get(v.id))).length;
    status.textContent = `${cues.length} cues · ${assigned.length - chosen} auto` +
      (chosen ? ` · ${chosen} chosen` : '') + ` · ${manual} manual · ${unresolved} unresolved` +
      (sync.checked ? ` · ${ready} ready${loading != null ? '…' : ''}` : '');
  }

  function render() {
    describeVoices();
    list.replaceChildren();
    const groups = $('audioSwitches');
    groups.replaceChildren();
    const seen = new Set();
    $('newTake').disabled = !cues.some(cue => cue.rules?.actions.some(a => a.isPlay));
    for (const cue of cues) {
      for (const node of Object.values(cue.rules?.nodes ?? {})) {
        const sw = node.switch;
        if (!sw) continue;
        const key = switchKey(sw, cue.actor);
        if (seen.has(key)) continue;
        seen.add(key);
        const label = document.createElement('label'), pick = document.createElement('select');
        label.append(`${sw.groupType} ${sw.groupId} · ${cue.actor}`, pick);
        pick.add(new Option('Bank default', ''));
        for (const branch of sw.cases) pick.add(new Option(String(branch.switchId), String(branch.switchId)));
        pick.value = String(switches.get(key) ?? '');
        pick.onchange = () => {
          if (pick.value) switches.set(key, Number(pick.value));
          else switches.delete(key);
          nextTake = null;
          pause();
          take();
        };
        groups.append(label);
      }
      const row = document.createElement('div'), jump = document.createElement('button');
      jump.textContent = cue.time.toFixed(3) + ' s';
      jump.onclick = () => seek(cue.time);
      row.append(jump, `${cue.actor} · step ${cue.step}`);
      const local = document.createElement('div');
      local.className = 'muted';
      local.textContent = `${cue.animation || 'no clip'} +${cue.offset.toFixed(3)} s`;
      row.append(local);
      const title = document.createElement('div');
      title.textContent = cue.event || 'Unnamed event';
      row.append(title);
      if (cue.plan && cue.chosen == null) {
        const description = document.createElement('div');
        description.className = 'muted';
        const voices = cue.plan.voices;
        const layers = voices.map(v => clipName(v.id) + (v.delay > 0 ? ' +' + v.delay.toFixed(3) + ' s' : ''));
        description.textContent = voices.length ? (voices.length > 1 ? 'Layers · ' : 'Auto · ') + layers.join(' + ') :
          cue.rules.actions.some(a => a.isPlay) ? 'Silent this take' : 'Stop previous sound';
        row.append(description);
      }
      if (cue.sources?.length) {
        const choices = document.createElement('select');
        choices.setAttribute('aria-label', 'Source for ' + title.textContent);
        for (const id of cue.sources) choices.add(new Option(clipName(id), String(id)));
        const button = document.createElement('button');
        if (cue.plan?.voices.length) choices.value = String(cue.plan.voices[0].id);
        button.textContent = 'Audition';
        button.onclick = () => {
          unlock();
          pause();
          const id = Number(choices.value);
          if (clips.get(id)) play(id, 1, 0);
          else {
            clips.delete(id);
            audition = id;
            load(id, true);
          }
        };
        row.append(choices, button);
        if (cue.sources.length > 1 || cue.missing) {
          const label = document.createElement('label'), use = document.createElement('input');
          use.type = 'checkbox';
          use.checked = cue.chosen != null;
          if (use.checked) choices.value = String(cue.chosen);
          label.append(use, cue.plan ? 'Override with this clip' : 'Use this clip at this time');
          row.append(label);
          use.onchange = choices.onchange = () => {
            cue.chosen = use.checked ? Number(choices.value) : null;
            scheduled = timeline(cues);
            if (cue.plan) render();
            if (sync.checked) prepare();
            else summary();
          };
        }
      }
      if (cue.missing) {
        const missing = document.createElement('details');
        const heading = document.createElement('summary');
        heading.textContent = `${cue.missing} missing clip${cue.missing === 1 ? '' : 's'}`;
        missing.append(heading, 'No local media found for source IDs ' + cue.missingIds.join(', '));
        row.append(missing);
      }
      else if (!cue.plan && cue.sources && !cue.sources.length)
        row.append(!cue.event ? 'No event name' : cue.hasPlayTarget ? 'No supported clip' : 'No indexed play target');
      list.append(row);
    }
  }

  async function receive(message) {
    if (message.request !== request) return;
    if (message.source == null) {
      pending = false;
      if (message.error) { status.textContent = message.error; return; }
      languages = message.languages ?? {};
      variants = message.variants ?? {};
      cues.forEach((cue, i) => {
        const event = message.events[i];
        cue.sources = event.available;
        cue.missing = event.missing;
        cue.missingIds = event.missingIds ?? [];
        cue.hasPlayTarget = event.hasPlayTarget;
        cue.rules = message.rules?.[message.ids?.[i]];
      });
      take();
      return;
    }
    const id = message.source;
    const stale = () => message.request !== request || (message.language ?? '') !== requestedLanguage(id) || id !== loading;
    if (stale()) return;
    try {
      if (message.error) throw new Error(message.error);
      const data = Uint8Array.from(atob(message.bytes), c => c.charCodeAt(0));
      const buffer = await context.decodeAudioData(data.buffer);
      if (stale()) return;
      const bytes = buffer.length * buffer.numberOfChannels * 4;
      const limit = 64 * 1024 * 1024;
      if (used + bytes > limit) {
        const required = new Set(scheduled.map(e => e.id));
        for (const [key, old] of clips) {
          if (required.has(key) || !old) continue;
          used -= old.length * old.numberOfChannels * 4;
          clips.delete(key);
          if (used + bytes <= limit) break;
        }
        if (used + bytes > limit) throw new Error('Preview memory full. Use Explore → Sounds.');
      }
      used += bytes;
      clips.set(id, buffer);
      if (audition === id) play(id, 1, 0);
    } catch (error) {
      if (stale()) return;
      clips.set(id, null);
      status.textContent = `Clip ${id}: ${error.message}`;
    }
    if (audition === id) audition = null;
    loading = null;
    pump();
    if (clips.get(id)) summary();
  }

  function show(open) {
    $('audioPanel').hidden = !open;
    $('audioButton').setAttribute('aria-expanded', String(open));
    if (open) prepare();
    else if (!sync.checked) stop();
  }

  function clearPlayback() {
    stop();
    clips.clear();
    used = queue.length = 0;
    loading = null;
  }

  function reset(id, events = []) {
    clearPlayback();
    languages = {};
    variants = {};
    scheduled = [];
    nextTake = null;
    history.clear();
    switches.clear();
    pending = false;
    request = id;
    cues = events.map(cue => ({ ...cue, chosen: null }));
    $('audioButton').disabled = id == null;
    status.textContent = cues.length ? '' : 'No timed events for this path.';
    render();
    if (sync.checked || !$('audioPanel').hidden) prepare();
  }

  function update(time, speed, running) {
    if (!$('audioPanel').hidden) {
      for (let i = 0; i < cues.length; i++)
        list.children[i].classList.toggle('current', cues[i].time <= time && time < cues[i].time + .35);
    }
    if (!sync.checked || !running || document.hidden) return;
    if (previous != null && time < previous) {
      stop();
      previous = -1;
      if (cues[0]?.sources) take();
    }
    playing = true;
    for (const event of scheduled) {
      if (event.time > time) break;
      if (previous == null ? event.time < time : event.time <= previous) continue;
      if (event.target != null) stopTarget(event, speed, time - event.time);
      else play(event.id, speed, time - event.time, event);
    }
    previous = time;
  }

  voice.onchange = () => {
    if (voice.value === preference) return;
    pause();
    // Keep the current take, switch state and already decoded shared effects.
    stop();
    const changed = id => requestedLanguage(id) !== requestedLanguage(id, voice.value);
    for (const [id, buffer] of clips) {
      if (!changed(id)) continue;
      if (buffer) used -= buffer.length * buffer.numberOfChannels * 4;
      clips.delete(id);
    }
    if (loading != null && changed(loading)) loading = null;
    queue.length = 0;
    preference = voice.value;
    render();
    prepare();
  };
  $('newTake').onclick = () => { pause(); take(); };
  sync.onchange = () => {
    stop();
    queue.length = 0;
    if (sync.checked) { unlock(); prepare(); }
    else if (cues[0]?.sources) summary();
  };
  $('cueVolume').oninput = event => {
    if (gain) gain.gain.value = Number(event.target.value) / 100;
  };
  document.addEventListener('visibilitychange', () => { if (document.hidden) stop(); });
  return { receive, show, reset, update, stop, start(time) { previous = time - 1e-7; },
    speed(value) { if (playing) for (const [node, { pitch }] of active) node.playbackRate.value = value * pitch; }
  };
}
