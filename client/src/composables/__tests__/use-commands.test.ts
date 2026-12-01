import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { mount } from "@vue/test-utils";
import { defineComponent, nextTick } from "vue";
import type { SessionListItem } from "@/api/client";

const { navigate, pathname } = vi.hoisted(() => ({
  navigate: vi.fn(),
  pathname: { value: "/" },
}));

vi.mock("@tanstack/vue-router", async () => {
  const { computed } = await import("vue");
  return {
    useRouter: () => ({ navigate }),
    useLocation: ({ select }: { select: (location: { pathname: string }) => string }) =>
      computed(() => select({ pathname: pathname.value })),
  };
});

vi.mock("@/api/client", () => ({ api: { GET: vi.fn(async () => ({ data: [], response: { ok: true } })) } }));

import { useCommands } from "@/composables/use-commands";
import { useSettingsNav } from "@/composables/use-settings-nav";
import { useCanvasesStore } from "@/stores/canvases";
import { useCommandStore } from "@/stores/commands";
import { useFindInFilesStore } from "@/stores/find-in-files";
import { useKeybindingsStore } from "@/stores/keybindings";
import { useNoticesStore } from "@/stores/notices";
import { useModsStore } from "@/stores/mods";
import { useSessionsStore } from "@/stores/sessions";
import { useThemeStore } from "@/stores/theme";
import type { CommandId } from "@/lib/command-ids";
import type { Command } from "@/lib/command-registry";
import { sessionCommands, type SessionCommandName } from "@/lib/session-commands";

function item(id: string, title: string): SessionListItem {
  return {
    harnessType: "opencode",
    instanceId: `inst-${id}`, workspaceId: "w", workspaceDirectory: "/repo", workspaceDisplayName: null, isolationStrategy: "existing",
    sessionStatus: "idle", activityStatus: "idle", session: { id, title, time: { created: 1, updated: 1 }, tags: [] } as never,
    instanceStatus: "running", lifecycleStatus: "running", retentionStatus: "active", typedInstanceStatus: "running",
    isHidden: false, tags: [], projectId: null,
  } as unknown as SessionListItem;
}

/**
 * Listens for a session command the way the conversation does, and records what it was asked.
 * The plumbing lives here only, so the expectations below don't depend on how a command reaches the conversation.
 */
function listenFor(...names: SessionCommandName[]): { calls: Record<string, unknown[]>; stop: () => void } {
  const calls: Record<string, unknown[]> = Object.fromEntries(names.map((name) => [name, []]));
  const handlers = Object.fromEntries(names.map((name) => [name, () => calls[name]!.push({ sessionId: "s1" })]));
  return { calls, stop: sessionCommands.contribute("test", [{ sessionId: "s1", handlers }]) };
}

function press(key: string, init: KeyboardEventInit = {}, target: EventTarget = document.body): KeyboardEvent {
  const event = new KeyboardEvent("keydown", { key, bubbles: true, cancelable: true, ...init });
  target.dispatchEvent(event);
  return event;
}

describe("useCommands", () => {
  let wrapper: { unmount: () => void };
  let commands: ReturnType<typeof useCommandStore>;

  async function start() {
    wrapper = mount(defineComponent({ setup: () => { useCommands(); return () => null; } }), { attachTo: document.body });
    await nextTick();
  }

  const byId = (id: CommandId): Command => {
    const command = commands.getCommand(id);
    if (!command) throw new Error(`no command ${id}`);
    return command;
  };

  beforeEach(() => {
    localStorage.clear();
    commands = useCommandStore();
    navigate.mockReset();
    pathname.value = "/";
    document.documentElement.style.fontSize = "";
  });

  afterEach(() => {
    wrapper?.unmount();
    document.body.innerHTML = "";
  });

  describe("what the palette lists", () => {
    it("lists every command by category (Session, Navigation, View, Fleet), then by label", async () => {
      await start();

      expect(commands.commands.map((command) => `${command.category}: ${command.label}`)).toEqual([
        "Session: Clear draft",
        "Session: Copy session ID",
        "Session: Export as Markdown",
        "Session: Export raw messages (JSON)",
        "Session: Find in files…",
        "Session: Focus prompt",
        "Session: Fork session",
        "Session: Go to file…",
        "Session: Go to session…",
        "Session: Interrupt session",
        "Session: New session",
        "Session: New session in this folder",
        "Session: Next session",
        "Session: Previous session",
        "Session: Refresh sessions",
        "Session: Scroll to bottom",
        "Session: Scroll to top",
        "Navigation: Add a machine",
        "Navigation: Go to Analytics",
        "Navigation: Go to Board",
        "Navigation: Go to Sessions",
        "Navigation: Go to Settings",
        "View: Cycle theme",
        "View: Hide right panel",
        "View: Hide sidebar",
        "View: Show all sessions",
        "View: Show inline tool diffs",
        "View: Show terminal",
        "View: Switch to dark mode",
        "View: Toggle full screen",
        "View: Zoom in",
        "View: Zoom out",
        "Fleet: Open plugins",
        "Fleet: Report a problem",
      ]);
    });

    it("add_machine_opens_settings_machines_with_the_add_form_requested", async () => {
      await start();
      byId("add-machine").action?.();

      const nav = useSettingsNav();
      expect(nav.activeSection.value).toBe("machines");
      expect(nav.addMachineRequested.value).toBe(true);
      expect(navigate).toHaveBeenCalledWith({ to: "/settings" });
    });

    it("find_in_files_opens_the_files_tab_and_asks_it_to_search_inside_files_on_ctrl_shift_f", async () => {
      pathname.value = "/sessions/s1";
      await start();
      const command = byId("find-in-files");

      expect(command.globalShortcut).toMatchObject({ key: "f", platformModifier: true, shiftKey: true });
      expect(command.disabled).toBe(false);
      command.action?.();

      expect(useCanvasesStore().sessionCanvases("s1").activeId).toBe("files");
      expect(useFindInFilesStore().request).toEqual({ sessionId: "s1" });
    });

    it("find_in_files_is_off_with_no_session_open", async () => {
      await start();

      expect(byId("find-in-files").disabled).toBe(true);
    });

    it("carries the keybinding's palette hotkey and global shortcut on the command", async () => {
      await start();

      expect(byId("new-session").paletteHotkey).toBe("n");
      expect(byId("new-session").globalShortcut).toEqual({ key: "n", platformModifier: true, metaKey: true });
      expect(byId("toggle-sidebar").globalShortcut).toEqual({ key: "b", platformModifier: true });
      expect(byId("nav-settings").paletteHotkey).toBe("s");
      expect(byId("nav-board").globalShortcut).toBeUndefined();
    });

    it("disables session commands until a session is open, and shows the one it can move to", async () => {
      useSessionsStore().setSessions([item("s1", "First"), item("s2", "Second")]);
      await start();

      expect(byId("focus-prompt").disabled).toBe(true);
      expect(byId("nav-next-session").disabled).toBe(true);

      useSessionsStore().setActiveSessionId("s1");
      await nextTick();

      expect(byId("focus-prompt").disabled).toBe(false);
      expect(byId("nav-next-session").disabled).toBe(false);
      expect(byId("nav-prev-session").disabled).toBe(false);
    });

    it("drills Go to session into one sub-command per session, the open one disabled", async () => {
      useSessionsStore().setSessions([item("s1", "First"), item("s2", "")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();

      const parent = byId("nav-go-to-session");
      expect(parent.subCommands).toBeUndefined();
      const subs = parent.getSubCommands!();

      expect(subs.map((sub) => [sub.id, sub.label, sub.category, Boolean(sub.disabled)])).toEqual([
        ["nav-session-s1", "First", "Session", true],
        ["nav-session-s2", "s2", "Session", false],
      ]);

      subs[1]!.action();
      expect(useSessionsStore().activeSessionId).toBe("s2");
      expect(navigate).toHaveBeenCalledWith({
        to: "/sessions/$id",
        params: { id: "s2" },
        search: { instanceId: "inst-s2", parentSessionId: undefined },
      });
    });

    it("drops a command from the list when it goes away, and adds it back when it returns", async () => {
      useSessionsStore().setSessions([]);
      await start();
      expect(byId("nav-go-to-session").disabled).toBe(true);

      useSessionsStore().setSessions([item("s1", "First")]);
      await nextTick();
      expect(byId("nav-go-to-session").disabled).toBe(false);
    });

    it("removes everything it listed when it unmounts", async () => {
      await start();
      expect(commands.commands.length).toBeGreaterThan(20);

      wrapper.unmount();

      expect(commands.commands).toEqual([]);
    });
  });

  describe("what a keybinding triggers", () => {
    it("Ctrl K opens the palette, and closes it again, even while typing", async () => {
      await start();
      const field = document.createElement("textarea");
      document.body.append(field);

      expect(press("k", { ctrlKey: true }, field).defaultPrevented).toBe(true);
      expect(commands.paletteOpen).toBe(true);
      press("k", { ctrlKey: true }, field);
      expect(commands.paletteOpen).toBe(false);
    });

    it("runs the command whose shortcut matches, and stops the browser's own action", async () => {
      await start();

      const event = press("=", { ctrlKey: true });

      expect(event.defaultPrevented).toBe(true);
      expect(document.documentElement.style.fontSize).toBe("15.4px"); // 110% of the 14px Appearance default
      press("-", { ctrlKey: true });
      press("-", { ctrlKey: true });
      expect(document.documentElement.style.fontSize).toBe("12.6px");
    });

    it("needs the exact modifiers", async () => {
      await start();

      press("=", {});
      press("=", { ctrlKey: true, shiftKey: true });
      press("=", { ctrlKey: true, altKey: true, key: "x" });

      expect(document.documentElement.style.fontSize).toBe("");
    });

    it("ignores a shortcut while typing in a field, unless the command allows it", async () => {
      await start();
      const field = document.createElement("input");
      document.body.append(field);

      press("=", { ctrlKey: true }, field);

      expect(document.documentElement.style.fontSize).toBe("");
    });

    it("skips a disabled command", async () => {
      useSessionsStore().setSessions([]);
      await start();
      const toggle = vi.spyOn(useThemeStore(), "setTheme");

      // Ctrl+Cmd+T cycles the theme; Ctrl+[ goes to the previous session, which can't while there is none.
      press("[", { ctrlKey: true });
      expect(navigate).not.toHaveBeenCalled();
      press("t", { ctrlKey: true, metaKey: true });
      expect(toggle).toHaveBeenCalledTimes(1);
    });

    it("moves to the next and previous session with Ctrl ] and Ctrl [", async () => {
      useSessionsStore().setSessions([item("s1", "First"), item("s2", "Second"), item("s3", "Third")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();

      press("]", { ctrlKey: true });
      expect(useSessionsStore().activeSessionId).toBe("s2");
      useSessionsStore().setActiveSessionId("s1");
      await nextTick();
      press("[", { ctrlKey: true });
      expect(useSessionsStore().activeSessionId).toBe("s3");
    });

    it("follows a rebound shortcut, and forgets the old one", async () => {
      await start();

      useKeybindingsStore().updateBinding("zoom-in", { globalShortcut: { key: "y", platformModifier: true } });
      await nextTick();
      press("=", { ctrlKey: true });
      expect(document.documentElement.style.fontSize).toBe("");

      press("y", { ctrlKey: true });
      expect(document.documentElement.style.fontSize).toBe("15.4px"); // 110% of the 14px Appearance default
    });

    it("Escape interrupts the open session, but not from inside a dialog", async () => {
      useSessionsStore().setSessions([item("s1", "First")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();
      const dialog = document.createElement("div");
      dialog.setAttribute("data-slot", "dialog-content");
      const inside = document.createElement("button");
      dialog.append(inside);
      document.body.append(dialog);

      expect(press("Escape", {}, inside).defaultPrevented).toBe(false);
      expect(press("Escape").defaultPrevented).toBe(true);
    });

    it("Escape that closes an open menu, popover or picker doesn't also interrupt the session", async () => {
      useSessionsStore().setSessions([item("s1", "First")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();
      const interrupt = vi.fn();
      const stop = vi.spyOn(byId("interrupt-session"), "action").mockImplementation(interrupt);
      for (const slot of ["dropdown-menu-content", "dropdown-menu-sub-content", "context-menu-content", "context-menu-sub-content", "popover-content", "select-content"]) {
        const layer = document.createElement("div");
        layer.setAttribute("data-slot", slot);
        const item = document.createElement("div");
        item.setAttribute("role", "menuitem");
        layer.append(item);
        document.body.append(layer);
        expect(press("Escape", {}, item).defaultPrevented, slot).toBe(false);
      }
      expect(interrupt).not.toHaveBeenCalled();
      stop.mockRestore();
    });

    it("Escape in a text field leaves the session running: the field's own Escape cancels or clears", async () => {
      useSessionsStore().setSessions([item("s1", "First")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();
      const interrupt = vi.fn();
      const stop = vi.spyOn(byId("interrupt-session"), "action").mockImplementation(interrupt);
      const rename = document.createElement("input");
      const notes = document.createElement("textarea");
      const picker = document.createElement("select");
      const editable = document.createElement("div");
      editable.setAttribute("contenteditable", "true");
      const editor = document.createElement("div");
      editor.className = "cm-editor";
      const editorContent = document.createElement("div");
      editorContent.className = "cm-content";
      editorContent.setAttribute("contenteditable", "true");
      const editorLine = document.createElement("span");
      editorContent.append(editorLine);
      editor.append(editorContent);
      document.body.append(rename, notes, picker, editable, editor);

      for (const target of [rename, notes, picker, editable, editorContent, editorLine]) {
        expect(press("Escape", {}, target).defaultPrevented, target.outerHTML).toBe(false);
      }
      expect(interrupt).not.toHaveBeenCalled();
      stop.mockRestore();
    });

    it("Escape in the session's composer still interrupts it", async () => {
      useSessionsStore().setSessions([item("s1", "First")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();
      const interrupt = vi.fn();
      const stop = vi.spyOn(byId("interrupt-session"), "action").mockImplementation(interrupt);
      const composer = document.createElement("textarea");
      composer.setAttribute("data-escape-interrupts", "");
      document.body.append(composer);

      expect(press("Escape", {}, composer).defaultPrevented).toBe(true);
      expect(interrupt).toHaveBeenCalledTimes(1);
      stop.mockRestore();
    });

    it("Escape that a field already handled doesn't interrupt", async () => {
      useSessionsStore().setSessions([item("s1", "First")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();
      const interrupt = vi.fn();
      const stop = vi.spyOn(byId("interrupt-session"), "action").mockImplementation(interrupt);
      const composer = document.createElement("textarea");
      composer.setAttribute("data-escape-interrupts", "");
      composer.addEventListener("keydown", (event) => event.preventDefault());
      document.body.append(composer);

      press("Escape", {}, composer);

      expect(interrupt).not.toHaveBeenCalled();
      stop.mockRestore();
    });

    it("leaves a key alone when something else already handled it", async () => {
      await start();
      const handled = new KeyboardEvent("keydown", { key: "=", ctrlKey: true, bubbles: true, cancelable: true });
      handled.preventDefault();

      document.body.dispatchEvent(handled);

      expect(document.documentElement.style.fontSize).toBe("");
    });
  });

  describe("what the session commands send to the conversation", () => {
    it("sends each one with the open session's id, and nothing while none is open", async () => {
      const heard = listenFor("focus-prompt", "copy-session-id", "export-conversation", "export-raw-messages", "scroll-top", "scroll-bottom");
      useSessionsStore().setSessions([item("s1", "First")]);
      await start();

      byId("focus-prompt").action();
      byId("copy-session-id").action();
      byId("export-conversation").action();
      byId("export-raw-messages").action();
      byId("scroll-to-top").action();
      byId("scroll-to-bottom").action();
      expect(Object.values(heard.calls).flat()).toEqual([]);

      useSessionsStore().setActiveSessionId("s1");
      byId("focus-prompt").action();
      byId("copy-session-id").action();
      byId("export-conversation").action();
      byId("export-raw-messages").action();
      byId("scroll-to-top").action();
      byId("scroll-to-bottom").action();

      expect(heard.calls).toEqual({
        "focus-prompt": [{ sessionId: "s1" }],
        "copy-session-id": [{ sessionId: "s1" }],
        "export-conversation": [{ sessionId: "s1" }],
        "export-raw-messages": [{ sessionId: "s1" }],
        "scroll-top": [{ sessionId: "s1" }],
        "scroll-bottom": [{ sessionId: "s1" }],
      });
      heard.stop();
    });

    it("scrolls nothing with no session open", async () => {
      const heard = listenFor("scroll-top");
      await start();

      byId("scroll-to-top").action();

      expect(heard.calls["scroll-top"]).toEqual([]);
      heard.stop();
    });

    it("sends a shortcut the same as the palette does", async () => {
      const heard = listenFor("focus-prompt");
      useSessionsStore().setSessions([item("s1", "First")]);
      useSessionsStore().setActiveSessionId("s1");
      await start();
      useKeybindingsStore().updateBinding("focus-prompt", { globalShortcut: { key: "y", platformModifier: true } });
      await nextTick();

      press("y", { ctrlKey: true });

      expect(heard.calls["focus-prompt"]).toEqual([{ sessionId: "s1" }]);
      heard.stop();
    });
  });
  describe("zoom", () => {
    const rootPx = (): number => Number.parseFloat(document.documentElement.style.fontSize);

    it("grows the page on the first Zoom in after load, from the Appearance font size", async () => {
      useThemeStore().setFontSize("m"); // what the app does on load: the root is 14px
      await start();

      byId("zoom-in").action();

      expect(rootPx()).toBeCloseTo(15.4); // 110% of 14px
    });

    it("shrinks the page on the first Zoom out after load", async () => {
      useThemeStore().setFontSize("m");
      await start();

      byId("zoom-out").action();

      expect(rootPx()).toBeCloseTo(12.6); // 90% of 14px
    });

    it("stays between 70% and 150% of the Appearance font size", async () => {
      useThemeStore().setFontSize("xl");
      await start();

      for (let i = 0; i < 10; i++) byId("zoom-in").action();
      expect(rootPx()).toBeCloseTo(24); // 150% of 16px
      for (let i = 0; i < 20; i++) byId("zoom-out").action();
      expect(rootPx()).toBeCloseTo(11.2); // 70% of 16px
    });

    it("keeps the zoom when the Appearance font size changes", async () => {
      useThemeStore().setFontSize("m");
      await start();

      byId("zoom-in").action();
      byId("zoom-in").action();
      useThemeStore().setFontSize("xl");

      expect(rootPx()).toBeCloseTo(19.2); // 120% of 16px
    });
  });

  describe("start without mods", () => {
    const withMods = (state: { on: boolean; safeMode: boolean } | null) => {
      useModsStore().modsSwitch = state;
      return vi.spyOn(useModsStore(), "setSafeMode").mockResolvedValue({} as never);
    };

    it("isn't listed while the Mods switch is off or unread", async () => {
      withMods({ on: false, safeMode: false });
      await start();

      expect(commands.getCommand("start-without-mods")).toBeUndefined();
    });

    it("starts without mods from the palette while the switch is on", async () => {
      const setSafeMode = withMods({ on: true, safeMode: false });
      await start();

      expect(byId("start-without-mods").label).toBe("Start without mods");
      expect(byId("start-without-mods").category).toBe("Fleet");
      byId("start-without-mods").action();

      expect(setSafeMode).toHaveBeenCalledWith(true);
    });

    it("turns mods back on when they're stopped", async () => {
      const setSafeMode = withMods({ on: true, safeMode: true });
      await start();
      expect(byId("start-without-mods").label).toBe("Turn mods back on");
      byId("start-without-mods").action();
      expect(setSafeMode).toHaveBeenCalledWith(false);
    });

    it("says so in a notice when the server refuses", async () => {
      const setSafeMode = withMods({ on: true, safeMode: false });
      setSafeMode.mockRejectedValue(new Error("Mods are off."));
      await start();

      byId("start-without-mods").action();
      await vi.waitFor(() => expect(useNoticesStore().notices.map((notice) => notice.body)).toContain("Mods are off."));
    });
  });
});
