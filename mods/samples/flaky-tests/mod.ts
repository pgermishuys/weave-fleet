import type { Register } from "fleet-mods";

// Shows a mod that declares canvas kinds (mod.json, `canvases`): "board" is drawn by board.html in a sandboxed frame, "list" by
// this mod's own Pane hook. Both hold the same state, which the agent fills with fleet_canvas_write. The `quarantine` action asks
// the user first (asks: true); once they allow it, the hook below runs and marks the test through a patch.
interface Flaky {
  name: string;
  failures: number;
  quarantined: boolean;
}

export const register: Register = (on) => {
  on("canvas.act", { action: "quarantine" }, ($, e) => {
    const wanted = (e.input as { test?: unknown } | null)?.test;
    const tests = ((e.state as { tests?: Flaky[] } | null)?.tests ?? []) as Flaky[];
    const at = tests.findIndex((t) => t.name === wanted);
    if (at < 0) return { refused: `There's no test called ${JSON.stringify(wanted)} on the list.` };
    return {
      summary: `Quarantined ${tests[at]!.name}`,
      patch: [{ op: "replace", path: `/tests/${at}/quarantined`, value: true }],
    };
  });

  on("ui.render", { component: "Pane" }, ($, e, next) => {
    if (e.component !== "Pane" || e.props.kind !== "list") return next(e);
    const { Box, Text, Pill } = $.ui.resolve(e);
    const tests = ((e.props.state as { tests?: Flaky[] } | null)?.tests ?? []) as Flaky[];
    if (tests.length === 0) return Box({ children: [Text({ children: ["No flaky tests yet."] })] });
    return Box({
      flexDirection: "column",
      gap: 2,
      children: tests.map((t) =>
        Box({
          flexDirection: "row",
          gap: 2,
          alignItems: "center",
          children: [
            Pill({ tone: t.quarantined ? "neutral" : "warn", label: t.quarantined ? "Quarantined" : `${t.failures} failures` }),
            Text({ children: [t.name] }),
          ],
        }),
      ),
    });
  });
};
