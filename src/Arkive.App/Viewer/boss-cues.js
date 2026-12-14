// Find a playable route to a warning, without assuming the server picks the first branch.
export function justGuardRoutes(attack, mode) {
  const routes = new Map();
  for (const start of attack.variantStarts) {
    const queue = [{ index: start, choices: [] }];
    const seen = new Set([start]);
    for (const { index, choices } of queue) {
      const stage = attack.stages[index];
      if (!stage || choices.length >= 80) continue;
      const exit = stage.events.find(event => event.kind === 'move');
      const options = exit?.stages ?? [];
      const warning = stage.events.find(event => event.justGuard && event.start <= stage.duration + 1e-4 &&
        (mode == null || !event.modes || event.modes.includes(mode)));
      if (warning) {
        const stay = options.indexOf(-1);
        if (!options.length || warning.start <= exit.start + 1e-4 || stay >= 0) {
          routes.set(start, options.length && warning.start > exit.start + 1e-4 ? [...choices, stay] : choices);
          break;
        }
      }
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
