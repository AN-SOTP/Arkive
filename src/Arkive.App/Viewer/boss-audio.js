function canSync(cue) {
  return cue.sources?.length === 1 && !cue.missing;
}

export function crossingCues(cues, previous, time) {
  return cues.filter(cue => canSync(cue) && cue.time <= time &&
    (previous == null || previous > time ? cue.time >= time : cue.time > previous));
}

export function createAttackAudio($, post, seek, pause) {
  let context, gain, request, cues = [], pending = false, previous, audition, playing = false;
  const active = new Set(), clips = new Map(), queue = [];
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
    for (const node of active) node.stop();
    active.clear();
  }

  function play(id, speed, age) {
    const buffer = clips.get(id);
    if (!buffer || age >= buffer.duration || document.hidden) return;
    const node = context.createBufferSource();
    node.buffer = buffer;
    node.playbackRate.value = speed;
    node.connect(gain);
    node.onended = () => active.delete(node);
    active.add(node);
    node.start(0, age);
  }

  function pump() {
    if (loading != null || !queue.length) return;
    loading = queue.shift();
    post({ type: 'attackAudio', request, source: loading });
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
      for (const cue of cues) if (canSync(cue)) load(cue.sources[0]);
      summary();
    }
  }

  function summary() {
    const single = cues.filter(canSync);
    const unresolved = cues.filter(c => !c.sources?.length);
    const manual = cues.length - single.length - unresolved.length;
    const ready = single.filter(c => clips.get(c.sources[0])).length;
    status.textContent = `${cues.length} cues · ${single.length} single · ${manual} manual · ${unresolved.length} unresolved` +
      (sync.checked ? ` · ${ready} ready${loading != null ? '…' : ''}` : '');
  }

  function render() {
    list.replaceChildren();
    for (const cue of cues) {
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
      if (cue.sources?.length) {
        const choices = document.createElement('select');
        choices.setAttribute('aria-label', 'Source for ' + title.textContent);
        for (const id of cue.sources) choices.add(new Option(String(id), String(id)));
        const button = document.createElement('button');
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
      }
      if (cue.missing) row.append(`${cue.missing} missing clip${cue.missing === 1 ? '' : 's'}`);
      else if (cue.sources && !cue.sources.length)
        row.append(!cue.event ? 'No event name' : cue.hasPlayTarget ? 'No supported clip' : 'No indexed play target');
      list.append(row);
    }
  }

  async function receive(message) {
    if (message.request !== request) return;
    if (message.source == null) {
      pending = false;
      if (message.error) { status.textContent = message.error; return; }
      cues.forEach((cue, i) => {
        const event = message.events[i];
        cue.sources = event.available;
        cue.missing = event.missing;
        cue.hasPlayTarget = event.hasPlayTarget;
      });
      render();
      summary();
      prepare();
      return;
    }
    const id = message.source;
    if (id !== loading) return;
    try {
      if (message.error) throw new Error(message.error);
      const data = Uint8Array.from(atob(message.bytes), c => c.charCodeAt(0));
      const buffer = await context.decodeAudioData(data.buffer);
      if (message.request !== request) return;
      const bytes = buffer.length * buffer.numberOfChannels * 4;
      if (used + bytes > 64 * 1024 * 1024) throw new Error('Preview memory full. Use Explore → Sounds.');
      used += bytes;
      clips.set(id, buffer);
      if (audition === id) play(id, 1, 0);
    } catch (error) {
      if (message.request !== request) return;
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

  function reset(id, events = []) {
    stop();
    clips.clear();
    used = queue.length = 0;
    loading = null;
    pending = false;
    request = id;
    cues = events;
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
    if (previous != null && time < previous) stop();
    playing = true;
    for (const cue of crossingCues(cues, previous, time)) play(cue.sources[0], speed, time - cue.time);
    previous = time;
  }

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
  return { receive, show, reset, update, stop, start(time) { previous = time === 0 ? -1 : time; },
    speed(value) { if (playing) for (const node of active) node.playbackRate.value = value; }
  };
}
