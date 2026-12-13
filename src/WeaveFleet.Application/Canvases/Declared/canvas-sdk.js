// Fleet's canvas SDK: what a declared canvas kind's frame uses to talk to Fleet. Fleet injects it into every HTML file of a
// package, as window.fleetCanvas. The frame is sandboxed (no Fleet origin), so everything goes by postMessage with the
// canvas that shows it, and only that canvas's messages are read.
//
//   const { state, version, can } = await fleetCanvas.connect()   // can.write: false for a read-only view
//   fleetCanvas.onState(({ state, version, by }) => draw(state))  // every change, yours included; by: "you" | "agent"
//   await fleetCanvas.write([{ op: "replace", path: "/steps/0/done", value: true }], { ifVersion: version })
//     // rejects with { stale, version, state, error }; stale means the canvas moved on: draw `state`, then decide
//   fleetCanvas.reply("text")       // puts text in the user's composer; they send it
//   fleetCanvas.attention("label")  // a dot on the tab until the user looks
(() => {
  const listeners = new Set();
  const pending = new Map();
  let current = null;
  let waiting = [];
  let counter = 0;
  const send = (message) => parent.postMessage(message, "*");

  addEventListener("message", (event) => {
    const m = event.data;
    if (event.source !== parent || !m || typeof m.type !== "string") return;
    if (m.type === "fleet:canvas-state") {
      current = { state: m.state, version: m.version, by: m.by ?? null, can: { write: m.canWrite === true } };
      for (const resolve of waiting) resolve(current);
      waiting = [];
      for (const listener of listeners) listener(current);
    } else if (m.type === "fleet:canvas-write-result") {
      const call = pending.get(m.id);
      if (!call) return;
      pending.delete(m.id);
      if (m.ok) call.resolve({ version: m.version, state: m.state });
      else call.reject({ stale: m.stale === true, version: m.version, state: m.state, error: m.error });
    }
  });

  window.fleetCanvas = {
    connect() {
      send({ type: "fleet:canvas-hello" });
      return current ? Promise.resolve(current) : new Promise((resolve) => waiting.push(resolve));
    },
    onState(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    write(patch, { ifVersion } = {}) {
      const id = ++counter;
      return new Promise((resolve, reject) => {
        pending.set(id, { resolve, reject });
        send({ type: "fleet:canvas-write", id, patch, ifVersion });
      });
    },
    reply: (text) => send({ type: "fleet:canvas-reply", text: String(text) }),
    attention: (label) => send({ type: "fleet:canvas-attention", label: String(label ?? "") }),
  };
})();
