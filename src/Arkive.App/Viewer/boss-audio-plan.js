// Resolve one preview of a path before decoding. Scrubbing and pausing keep the
// same choices. New takes and timeline loops share per-container play history.
function pickChild(pick, state, random) {
  const items = pick.playlist.filter(item => !pick.usesWeights || item.weight > 0);
  if (pick.mode === 'sequence') {
    const i = state.next ?? 0;
    if (pick.restartBackward && items.length > 1) {
      if (i === items.length - 1) state.back = true;
      if (i === 0) state.back = false;
      state.next = i + (state.back ? -1 : 1);
    } else state.next = (i + 1) % items.length;
    return items[i].nodeId;
  }
  const recent = state.recent ??= [];
  const bag = state.bag ??= new Set();
  let pool = items.filter(item => !bag.has(item.nodeId));
  if (!pool.length) { bag.clear(); pool = items; }
  while (recent.length && pool.every(item => recent.includes(item.nodeId))) recent.shift();
  pool = pool.filter(item => !recent.includes(item.nodeId));
  const weight = item => pick.usesWeights ? item.weight : 1;
  let at = random() * pool.reduce((sum, item) => sum + weight(item), 0);
  const id = (pool.find(item => (at -= weight(item)) < 0) ?? pool.at(-1)).nodeId;
  if (pick.randomMode === 'shuffle') bag.add(id);
  recent.push(id);
  if (recent.length > pick.avoidRepeatCount) recent.shift();
  return id;
}

export function planCue(cue, history, switches, random = Math.random) {
  const { rules, actor } = cue;
  const voices = [], stops = [];
  const zero = { db: 0, cents: 0, delay: 0, path: [] };
  const offset = range => range ? range.min + (range.max - range.min) * random() : 0;
  function inherit(id, base) {
    const node = rules.nodes[id], p = node.properties;
    return {
      db: base.db + (p?.volumeDb ?? 0) + (p?.makeUpGainDb ?? 0) + offset(p?.volumeRandomDb),
      cents: base.cents + (p?.pitchCents ?? 0) + offset(p?.pitchRandomCents),
      delay: base.delay + node.delay, path: [...base.path, id]
    };
  }
  function visit(id, base) {
    const node = rules.nodes[id], mix = inherit(id, base);
    if (node.source != null) voices.push({ ...mix, id: node.source });
    else if (node.pick) {
      const key = (node.pick.global ? '*' : actor) + ':' + id;
      if (!history.has(key)) history.set(key, {});
      visit(pickChild(node.pick, history.get(key), random), mix);
    } else if (node.switch) {
      const sw = node.switch, value = switches.get(switchKey(sw, actor)) ?? sw.defaultSwitchId;
      const branch = sw.cases.find(c => c.switchId === value) ?? sw.cases.find(c => c.switchId === sw.defaultSwitchId);
      for (const child of branch.nodeIds) visit(child, mix);
    } else for (const child of node.layers) visit(child, mix);
  }
  for (const action of rules.actions) {
    const { delayMs, fadeMs, probability } = action.timing;
    if (probability < 100 && random() * 100 >= probability) continue;
    if (!action.isPlay) {
      stops.push({ target: action.targetId, local: action.typeCode === 0x0103, delay: delayMs / 1000, fadeMs });
      continue;
    }
    const parents = [];
    for (let p = rules.nodes[action.targetId].parent; p; p = rules.nodes[p].parent) parents.push(p);
    const start = voices.length;
    const mix = parents.reverse().reduce((m, id) => inherit(id, m), { ...zero, delay: delayMs / 1000 });
    visit(action.targetId, mix);
    for (let i = start; i < voices.length; i++) voices[i].fadeMs = fadeMs;
  }
  return { voices, stops };
}

export function switchKey(sw, actor) {
  return sw.groupType + ':' + sw.groupId + ':' + (sw.groupType === 'state' ? '*' : actor);
}

export function cueVoices(cue) {
  if (cue.plan && cue.chosen == null) return cue.plan.voices;
  const id = cue.chosen != null && cue.sources.includes(cue.chosen) ? cue.chosen :
    cue.sources?.length === 1 && !cue.missing ? cue.sources[0] : null;
  return id == null ? [] : [{ id, delay: 0, db: 0, cents: 0, path: [] }];
}

export function timeline(cues) {
  return cues.flatMap(cue => [...(cue.plan?.stops ?? []), ...cueVoices(cue)]
    .map(event => ({ ...event, actor: cue.actor, time: cue.time + event.delay })))
    .sort((a, b) => a.time - b.time);
}
