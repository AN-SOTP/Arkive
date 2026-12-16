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
