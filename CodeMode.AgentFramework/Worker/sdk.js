// Runs only inside the disposable JS VM. The host authorizes every message.
((paths, input, source) => {
  const pending = [];
  let finished, active;
  const json = JSON.stringify;
  const evaluate = eval;
  const request = (op, path, args = {}) => new Promise((resolve, reject) => {
    pending.push({ frame: json({ op, path, args }), resolve, reject });
  });
  const call = (path, args) => request("call", path, args);
  const sdk = Object.freeze({
    search: query => request("search", query),
    describe: path => request("describe", path),
    call,
    async step(name, fn) {
      const { replay, value } = await request("step", name);
      if (replay) return value;
      return request("record", name, { value: (await fn()) ?? null });
    },
    async run(name, args = {}) {
      const snippet = await request("run", name, args);
      return (0, evaluate)(snippet)(args);
    }
  });
  const groups = Object.create(null);
  for (const path of paths) {
    const parts = path.split(".");
    if (parts.length !== 2) continue;
    const [group, method] = parts;
    (groups[group] ??= Object.create(null))[method] = args => call(path, args);
  }
  for (const [key, group] of Object.entries(groups))
    Object.defineProperty(globalThis, key, { value: Object.freeze(group) });
  Object.defineProperty(globalThis, "codemode", { value: sdk });
  Object.defineProperty(globalThis, "__poll", { value: () => {
    if (finished) {
      if (pending.length) throw Error("Await every tool call");
      return finished;
    }
    active = pending.shift();
    if (!active) throw Error("Promise cannot make progress");
    return active.frame;
  }});
  Object.defineProperty(globalThis, "__reply", { value: result => active.resolve(result) });
  Promise.resolve().then(() => (0, evaluate)(source)(input))
    .then(value => { finished = json({ op: "done", value: value ?? null }); })
    .catch(e => { finished = json({ op: "error", error: String(e) }); });
})
