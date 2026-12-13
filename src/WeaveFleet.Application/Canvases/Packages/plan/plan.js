// Plan: a checklist the user and the agent both change. State is {title, steps: [{text, owner?, done}]}; every change goes
// out as a JSON Patch against the version this view last drew. A write that finds the plan moved on is drawn again from
// what Fleet sent back, and tried once more if the step it touched is still as the user saw it.
const root = document.getElementById("plan");
const logEl = document.getElementById("log");
let current = null;
let editing = -1;
let flash = -1;
let notice = "";
const history = [];

const el = (tag, props = {}, ...children) => {
  const node = Object.assign(document.createElement(tag), props);
  node.append(...children);
  return node;
};

function describe(before, after, by) {
  const who = by === "agent" ? "agent" : by === "you" ? "you" : "someone";
  if (!before) return null;
  if (after.steps.length > before.steps.length) {
    const n = after.steps.length - before.steps.length;
    return `${who} added ${n} step${n === 1 ? "" : "s"}`;
  }
  if (after.steps.length < before.steps.length) return `${who} removed a step`;
  for (let i = 0; i < after.steps.length; i++) {
    const a = after.steps[i], b = before.steps[i];
    if (a.done !== b.done) return `${who} ${a.done ? "ticked" : "unticked"} “${a.text}”`;
    if (a.text !== b.text) return `${who} edited a step`;
  }
  return `${who} changed the plan`;
}

function render() {
  if (!current) return;
  const { state, version, can } = current;
  root.replaceChildren(
    el("div", { className: "plan__head" },
      el("h1", { className: "plan__title" }, state.title),
      el("span", { className: "pill" }, "Plan"),
      el("span", { className: "pill pill--version", title: "The plan's version" }, `v${version}`)),
  );
  state.steps.forEach((step, index) => {
    const box = el("input", { type: "checkbox", checked: step.done, disabled: !can.write });
    box.setAttribute("aria-label", `Done: ${step.text}`);
    box.addEventListener("change", () => change(index, [{ op: "replace", path: `/steps/${index}/done`, value: box.checked }], step));
    const label = editing === index
      ? edit(index, step)
      : el("span", { className: "step__text", title: can.write ? "Click to edit" : "" }, step.text);
    if (editing !== index && can.write) label.addEventListener("click", () => { editing = index; render(); });
    root.append(el("div", { className: `step${step.done ? " step--done" : ""}${flash === index ? " step--flash" : ""}` },
      box, label, ...(step.owner ? [el("span", { className: "step__who" }, step.owner)] : [])));
  });
  if (can.write) {
    const input = el("input", { type: "text", placeholder: "Add a step…", maxLength: 500 });
    input.setAttribute("aria-label", "Add a step");
    input.addEventListener("keydown", (event) => {
      const text = input.value.trim();
      if (event.key !== "Enter" || !text) return;
      input.value = "";
      change(-1, [{ op: "add", path: "/steps/-", value: { text, done: false } }], null);
    });
    root.append(el("div", { className: "add" }, input));
  }
  if (notice) root.append(el("p", { className: "notice", role: "status" }, notice));
  flash = -1;
  logEl.hidden = history.length === 0;
  logEl.replaceChildren(...history.slice(0, 4).map((h) => el("div", {}, el("b", {}, `v${h.version}`), ` · ${h.text}`)));
}

function edit(index, step) {
  const input = el("input", { className: "step__edit", type: "text", value: step.text, maxLength: 500 });
  input.setAttribute("aria-label", "Step text");
  const done = (save) => {
    const text = input.value.trim();
    editing = -1;
    if (save && text && text !== step.text) change(index, [{ op: "replace", path: `/steps/${index}/text`, value: text }], step);
    else render();
  };
  input.addEventListener("keydown", (event) => {
    if (event.key === "Enter") done(true);
    if (event.key === "Escape") done(false);
  });
  input.addEventListener("blur", () => editing === index && done(true));
  queueMicrotask(() => input.focus());
  return input;
}

// `before` is the step as the user saw it. After a stale refusal the write is made again once, only if that step is unchanged.
async function change(index, patch, before, retried = false) {
  notice = "";
  try {
    await fleetCanvas.write(patch, { ifVersion: current.version });
  } catch (refusal) {
    if (!refusal.stale) {
      notice = "Couldn't save that change.";
      return render();
    }
    take(refusal.state, refusal.version, "agent");
    const now = current.state.steps[index];
    if (!retried && (index < 0 || (before && now && now.text === before.text && now.done === before.done))) {
      return change(index, patch, before, true);
    }
    notice = "The plan changed while you were editing, so your change wasn't saved. Try again.";
    render();
  }
}

function take(state, version, by) {
  if (current && version <= current.version) return;
  const text = describe(current?.state, state, by);
  if (text) history.unshift({ version, text });
  if (by === "agent" && current) {
    flash = state.steps.findIndex((s, i) => current.state.steps[i] && s.done !== current.state.steps[i].done);
  }
  current = { ...(current ?? { can: { write: true } }), state, version };
}

fleetCanvas.onState(({ state, version, by, can }) => {
  take(state, version, by);
  current.can = can;
  render();
});
fleetCanvas.connect().then(({ state, version, can }) => {
  if (!current) current = { state, version, can };
  render();
});
