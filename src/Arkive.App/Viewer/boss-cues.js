// The two event ranks share a filter and badge. Keep the original rank on the evidence.
export function difficultyMode(item) {
  return item.mode === 'Extreme Normal' || item.mode === 'Extreme Hard' ? 'Extreme' : item.mode;
}

export function matchesDifficulty(item, mode, evidence) {
  if (mode && difficultyMode(item) !== mode) return false;
  if (evidence === 'additions') return mode === 'Extreme' && ['candidate', 'exclusive'].includes(item.evidence);
  return !evidence || item.evidence === evidence || (evidence === 'label' && item.evidence === 'exclusive');
}

// The three-cone check names each outcome in the action file. Derive routes from
// the recorded branches so that duplicated variants and reordered stages still work.
const fusionLabels = new Map([
  ['저지 성공 시', 'All three'], ['좌우측 저지 성공', 'Left and right'],
  ['좌후측 저지 성공', 'Left and rear'], ['우후측 저지 성공', 'Right and rear'],
  ['좌측만 저지 성공', 'Left only'], ['우측만 저지 성공', 'Right only'],
  ['후방만 저지 성공', 'Rear only'], ['3곳 모두 저지 실패', 'None'],
]);

export function fusionOutcomes(attack, start) {
  if (attack.id !== 4300084 || !attack.variantStarts.includes(start)) return [];
  const end = attack.variantStarts.find(index => index > start) ?? attack.stages.length;
  const queue = [{ index: start, choices: [] }], seen = new Set(), routes = new Map();
  for (const { index, choices } of queue) {
    const stage = attack.stages[index];
    if (!stage || seen.has(index) || index < start || index >= end || choices.length >= 80) continue;
    seen.add(index);
    if (fusionLabels.has(stage.name)) {
      routes.set(stage.name, { label: fusionLabels.get(stage.name), index, choices });
      continue;
    }
    const exit = stage.events.find(event => event.kind === 'move');
    if (exit?.condition !== 'Next' && exit?.condition !== 'MultipleStatusEffect') continue;
    exit.stages.forEach((target, pick) => queue.push({ index: target, choices: [...choices, pick] }));
  }
  return routes.size === fusionLabels.size ? [...fusionLabels.keys()].map(name => routes.get(name)) : [];
}

// Some staged actions contain animation or hit branches with no recorded transition
// from a variant start. Offer those separately without adding them to a live route.
export function unlinkedStages(attack) {
  const pending = [...attack.variantStarts], reached = new Set();
  while (pending.length) {
    const index = pending.pop();
    if (reached.has(index) || !attack.stages[index]) continue;
    reached.add(index);
    const exit = attack.stages[index].events.find(event => event.kind === 'move');
    for (const target of exit?.stages ?? []) if (target >= 0) pending.push(target);
  }
  return attack.stages.filter(stage => !reached.has(stage.index) &&
    (stage.anim || stage.visualEnd > 0 || stage.events.some(e => e.kind !== 'move')));
}

export function defaultBranch(options) {
  return options[0] === -2 ? Math.max(0, options.findIndex(target => target >= 0)) : 0;
}

export function stageLength(stage, exit, target) {
  const length = target != null && target >= 0 ? Math.min(exit.start, stage.duration || exit.start) : stage.duration || stage.visualEnd || 0;
  return Math.max(length, 0.01);
}

// The same variant can put a counter and a Just Guard on mutually exclusive branches.
export function bossCueRoutes(attack, mode) {
  const routes = { guard: new Map(), counter: new Map() };
  for (const start of attack.variantStarts) {
    const queue = [{ index: start, choices: [] }];
    const seen = new Set([start]);
    for (const { index, choices } of queue) {
      const stage = attack.stages[index];
      if (!stage || choices.length >= 80) continue;
      const exit = stage.events.find(event => event.kind === 'move');
      const options = exit?.stages ?? [];
      for (const event of stage.events) {
        const cue = event.kind === 'counter' ? routes.counter : event.justGuard ? routes.guard : null;
        if (!cue || cue.has(start) || (mode != null && event.modes && !event.modes.includes(mode))) continue;
        if (event.start <= stageLength(stage, exit, options[defaultBranch(options)]) + 1e-4) cue.set(start, choices);
        else if (options.some(target => target < 0) && event.start <= stageLength(stage, exit, -1) + 1e-4)
          cue.set(start, [...choices, options.findIndex(target => target < 0)]);
      }
      if (routes.guard.has(start) && routes.counter.has(start)) break;
      options.forEach((target, pick) => {
        if (target < 0 || seen.has(target)) return;
        seen.add(target);
        queue.push({ index: target, choices: [...choices, pick] });
      });
    }
  }
  return routes;
}

export function bossCueAt(items, time, mode) {
  let guard;
  for (const item of items) {
    if (item.time > time) break;
    if (item.kind !== 'counter' && !item.guard) continue;
    if (time >= item.time + item.duration) continue;
    if (item.kind === 'counter') return item;
    if (mode == null || !item.event?.modes || item.event.modes.includes(mode)) guard ??= item;
  }
  return guard;
}
