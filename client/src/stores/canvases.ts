import { defineStore } from "pinia";
import { shallowRef } from "vue";
import type { CanvasEvent } from "@/lib/domain-events";
import type { DeclaredCanvasData } from "@/lib/declared-canvas";
import type { McpViewRef } from "@/lib/mcp-views";
import { canvasTypes, isCanvasClosable } from "@/lib/canvas-registry";
import type { BrowserPage, ServerCanvasSnapshot, ShownPage } from "@/lib/server-canvas";
import type { VisualPayload } from "@/lib/visual-payload";
import { plainTerminalText } from "@/lib/tool-output";
import { useFileBuffersStore } from "@/stores/file-buffers";

/**
 * Session-scoped canvas state for the right panel.
 *
 * Each session keeps an ordered list of open canvases and the active one.
 * Changes and Files read the session's diffs and filesystem, Context reads
 * the session's links, and visual canvases carry the payload they render.
 * Server canvases mirror what the server stores for the session: the agent
 * changes them, and the user can only close them.
 */

/** The canvas kinds Fleet's own code names; they are contributed in `lib/canvas-registry.ts`. */
export type CoreCanvasKind = "changes" | "files" | "context" | "progress" | "turns" | "agents" | "visual" | "browser" | "page" | "file";

// A kind is any string, so a contribution can add one; `string & {}` keeps the core ids in editor completions.
export type CanvasKind = CoreCanvasKind | (string & {});

/** Canvases that exist once per session and open from the + menu or on their own. */
export type BuiltInCanvasKind = Exclude<CoreCanvasKind, "visual" | "browser" | "page" | "file">;

/**
 * How a file tab shows its file. Code files have Edit and Diff; Markdown and HTML also have
 * Rendered, and their Edit is labelled Source.
 */
export type FileView = "rendered" | "edit" | "diff";

export interface FileTab {
  path: string;
  /**
   * A preview tab (italic) is replaced by the next file you single-click, unless it has unsaved
   * changes. A kept (pinned) tab isn't; pinning and unpinning switch between the two.
   */
  preview: boolean;
  view: FileView;
}

/** Identifies a canvas the server stores. */
export interface ServerCanvasRef {
  canvasId: string;
  kind: string;
  version: number;
}

export interface CanvasInstance {
  id: string;
  kind: CanvasKind;
  /** Present on visual canvases: the document to render. */
  payload?: VisualPayload;
  /** Present on server canvases, which are browser or page canvases the agent keeps up to date. */
  server?: ServerCanvasRef;
  /** Present on browser canvases: the page and its tab title. */
  browser?: BrowserPage & { title: string };
  /** Present on page canvases: the page Fleet serves and its tab title. */
  page?: ShownPage & { title: string };
  /** Present on declared canvases (Plan): the state the server keeps and the tab's title. */
  declared?: DeclaredCanvasData;
  /** Present on file tabs: the file and how it's shown. */
  file?: FileTab;
  /** Present on mod panes: which pane of which mod this tab draws. */
  modPane?: { paneId: string; title: string; mod: string };
  /** Present on views from MCP tools opened in the side panel: the call's view and what it was given. */
  mcpView?: McpViewTab;
}

/** A view from an MCP tool in a tab: the call it came from, its title ("<server> view"), the view and the call's input. */
export interface McpViewTab {
  callId: string;
  title: string;
  view: McpViewRef;
  toolInput: Record<string, unknown>;
}

export interface SessionCanvases {
  canvases: CanvasInstance[];
  activeId: string;
  /** Visual payloads that appeared in the conversation, oldest first. */
  knownVisuals: VisualPayload[];
  /** Built-in canvases already introduced for this session, so closing one keeps it closed. */
  introduced?: readonly CanvasKind[];
  /**
   * The user opened Changes (from a changed-files card or its tab): the panel makes room for reviewing. Moving to
   * another tab ends it; dragging the gutter wins over it.
   */
  review?: boolean;
  /** Changes should scroll to this file; `seq` makes asking for the same file twice work. */
  reviewFocus?: { path: string; seq: number };
}

const WIDENED_STORAGE_KEY = "weave:canvas-widened";

function defaultSessionCanvases(): SessionCanvases {
  return {
    canvases: [
      { id: "changes", kind: "changes" },
      { id: "files", kind: "files" },
    ],
    activeId: "changes",
    knownVisuals: [],
  };
}

export function visualCanvasTitle(payload: VisualPayload): string {
  const title = payload.title ? plainTerminalText(payload.title).trim() : undefined;
  if (title) return title;

  const path = payload.sourceFilePath?.trim();
  if (path) return path.split("/").pop() || path;

  return "Document";
}

export function visualCanvasId(payload: VisualPayload): string {
  return `visual:${visualCanvasTitle(payload)}`;
}

/** A pane id belongs to its mod: two mods may use the same one. */
export function modPaneCanvasId(mod: string, paneId: string): string {
  return `mod:${mod}:${paneId}`;
}

export function mcpViewCanvasId(callId: string): string {
  return `mcp-view:${callId}`;
}

export function fileCanvasId(path: string): string {
  return `file:${path}`;
}

/** Markdown and HTML open rendered; images are only ever shown; everything else opens in the editor. */
export function hasRenderedView(path: string): boolean {
  return /\.(md|markdown|mdx|html?)$/i.test(path);
}

/** The image types the server's `/files/image` serves (`SessionOrchestrator.ImageContentTypes`). */
export function isImagePath(path: string): boolean {
  return /\.(png|jpe?g|gif|webp|avif|bmp|ico|svg)$/i.test(path);
}

export function defaultFileView(path: string): FileView {
  return hasRenderedView(path) ? "rendered" : "edit";
}

export interface OpenFileOptions {
  /** Keep the tab instead of opening it as a preview. */
  keep?: boolean;
  view?: FileView;
}

export function serverCanvasTabId(canvasId: string): string {
  return `canvas:${canvasId}`;
}

/** The tab for what the server stores, or null for a kind nobody here shows (a retired one from an older server or a stale cache). */
function toServerCanvasInstance(canvas: ServerCanvasSnapshot): CanvasInstance | null {
  return canvasTypes.get(canvas.kind)?.fromServer?.(canvas) ?? null;
}

function withoutCanvas(current: SessionCanvases, canvasId: string): SessionCanvases {
  const index = current.canvases.findIndex((canvas) => canvas.id === canvasId);
  if (index < 0) return current;

  const canvases = current.canvases.filter((canvas) => canvas.id !== canvasId);
  const activeId = current.activeId === canvasId
    ? (canvases[index - 1] ?? canvases[index] ?? canvases[0]).id
    : current.activeId;

  return { ...current, canvases, activeId };
}

function readStoredBoolean(key: string): boolean {
  if (typeof window === "undefined") return false;

  try {
    return window.localStorage.getItem(key) === "true";
  } catch {
    return false;
  }
}

function persistBoolean(key: string, value: boolean): void {
  if (typeof window === "undefined") return;

  try {
    window.localStorage.setItem(key, String(value));
  } catch {
    // localStorage unavailable
  }
}

export const useCanvasesStore = defineStore("canvases", () => {
  const bySession = shallowRef<Record<string, SessionCanvases>>({});
  const widened = shallowRef(readStoredBoolean(WIDENED_STORAGE_KEY));
  /** Tab id → when its content last updated itself (a browser page's hot reload), for a brief pulse on the tab. */
  const updatedAt = shallowRef<Record<string, number>>({});

  function sessionCanvases(sessionId: string): SessionCanvases {
    return bySession.value[sessionId] ?? defaultSessionCanvases();
  }

  function update(sessionId: string, patch: (current: SessionCanvases) => SessionCanvases): void {
    bySession.value = {
      ...bySession.value,
      [sessionId]: patch(sessionCanvases(sessionId)),
    };
  }

  function activate(sessionId: string, canvasId: string): void {
    update(sessionId, (current) =>
      current.canvases.some((canvas) => canvas.id === canvasId)
        ? { ...current, activeId: canvasId, review: canvasId === "changes" && (current.activeId !== "changes" || current.review === true) }
        : current,
    );
  }

  /** Opens Changes for reviewing, scrolled to one file when a path is given. */
  function openChanges(sessionId: string, path?: string): void {
    update(sessionId, (current) => ({
      ...current,
      canvases: current.canvases.some((canvas) => canvas.id === "changes")
        ? current.canvases
        : [{ id: "changes", kind: "changes" }, ...current.canvases],
      activeId: "changes",
      review: true,
      reviewFocus: path ? { path, seq: (current.reviewFocus?.seq ?? 0) + 1 } : current.reviewFocus,
    }));
  }

  /** Open (or focus) one of the built-in singleton canvases. */
  function open(sessionId: string, kind: BuiltInCanvasKind): void {
    update(sessionId, (current) => {
      const exists = current.canvases.some((canvas) => canvas.id === kind);
      return {
        ...current,
        canvases: exists ? current.canvases : [...current.canvases, { id: kind, kind }],
        activeId: kind,
        review: kind === "changes",
        introduced: current.introduced?.includes(kind) ? current.introduced : [...(current.introduced ?? []), kind],
      };
    });
  }

  /**
   * Add a built-in canvas as the first tab, without taking focus, the first time the
   * session has something to show in it. Once introduced (even if closed later), it
   * isn't added again.
   */
  function introduce(sessionId: string, kind: BuiltInCanvasKind): void {
    update(sessionId, (current) => {
      if (current.introduced?.includes(kind)) return current;
      const exists = current.canvases.some((canvas) => canvas.id === kind);
      return {
        ...current,
        canvases: exists ? current.canvases : [{ id: kind, kind }, ...current.canvases],
        introduced: [...(current.introduced ?? []), kind],
      };
    });
  }

  /**
   * Open a visual canvas for a payload. A canvas with the same title is
   * updated in place, so a revised diagram replaces its earlier version.
   */
  function openVisual(sessionId: string, payload: VisualPayload, options: { activate?: boolean } = {}): string {
    const id = visualCanvasId(payload);
    const shouldActivate = options.activate ?? true;

    update(sessionId, (current) => {
      const index = current.canvases.findIndex((canvas) => canvas.id === id);
      const next: CanvasInstance = { id, kind: "visual", payload };
      const canvases = index >= 0
        ? current.canvases.map((canvas, i) => (i === index ? next : canvas))
        : [...current.canvases, next];

      return {
        ...current,
        canvases,
        activeId: shouldActivate ? id : current.activeId,
      };
    });

    return id;
  }

  /** Open (or bring forward) the tab for a mod's pane. A pane id has one tab; opening it again updates it in place. */
  function openModPane(sessionId: string, modPane: NonNullable<CanvasInstance["modPane"]>): string {
    const id = modPaneCanvasId(modPane.mod, modPane.paneId);
    update(sessionId, (current) => {
      const next: CanvasInstance = { id, kind: "mod", modPane };
      const exists = current.canvases.some((canvas) => canvas.id === id);
      return {
        ...current,
        canvases: exists ? current.canvases.map((canvas) => (canvas.id === id ? next : canvas)) : [...current.canvases, next],
        activeId: id,
      };
    });
    return id;
  }

  /** Open (or bring forward) the tab for a call's view from an MCP tool. A call has one tab. */
  function openMcpView(sessionId: string, mcpView: McpViewTab): string {
    const id = mcpViewCanvasId(mcpView.callId);
    update(sessionId, (current) => {
      const next: CanvasInstance = { id, kind: "mcp-view", mcpView };
      const exists = current.canvases.some((canvas) => canvas.id === id);
      return {
        ...current,
        canvases: exists ? current.canvases.map((canvas) => (canvas.id === id ? next : canvas)) : [...current.canvases, next],
        activeId: id,
      };
    });
    return id;
  }

  /** Redraw an open pane's tab (its title) without opening it or bringing it forward. Does nothing if it isn't open. */
  function updateModPane(sessionId: string, modPane: NonNullable<CanvasInstance["modPane"]>): void {
    const id = modPaneCanvasId(modPane.mod, modPane.paneId);
    if (!sessionCanvases(sessionId).canvases.some((canvas) => canvas.id === id)) return;
    update(sessionId, (current) => ({
      ...current,
      canvases: current.canvases.map((canvas) => (canvas.id === id ? { id, kind: "mod", modPane } : canvas)),
    }));
  }

  function close(sessionId: string, canvasId: string): void {
    const closing = sessionCanvases(sessionId).canvases.find((canvas) => canvas.id === canvasId);
    if (closing && !isCanvasClosable(closing)) return;

    update(sessionId, (current) => withoutCanvas(current, canvasId));
    if (closing) canvasTypes.get(closing.kind)?.onClose?.(sessionId, closing);
  }

  /**
   * Open a file in its own tab, or focus it if it's open already. A single click opens a preview
   * tab, which takes the place of the previous preview unless that one has unsaved changes (then
   * it's kept). Opening with `keep` (a double click, Go to file) makes a kept tab.
   */
  function openFile(sessionId: string, path: string, options: OpenFileOptions = {}): string {
    const id = fileCanvasId(path);
    const keep = options.keep ?? false;
    const buffers = useFileBuffersStore();
    let replacedPath: string | null = null;

    update(sessionId, (current) => {
      const existing = current.canvases.find((canvas) => canvas.id === id);
      if (existing?.file) {
        const file: FileTab = {
          ...existing.file,
          preview: existing.file.preview && !keep,
          view: options.view ?? existing.file.view,
        };
        return {
          ...current,
          canvases: current.canvases.map((canvas) => (canvas.id === id ? { ...canvas, file } : canvas)),
          activeId: id,
        };
      }

      const tab: CanvasInstance = {
        id,
        kind: "file",
        file: { path, preview: !keep, view: options.view ?? defaultFileView(path) },
      };
      const previewIndex = current.canvases.findIndex((canvas) => canvas.file?.preview);
      const preview = previewIndex >= 0 ? current.canvases[previewIndex] : undefined;

      if (!keep && preview?.file && !buffers.isDirty(sessionId, preview.file.path)) {
        replacedPath = preview.file.path;
        return {
          ...current,
          canvases: current.canvases.map((canvas, index) => (index === previewIndex ? tab : canvas)),
          activeId: id,
        };
      }

      // An unsaved preview stays open as a kept tab.
      const canvases = current.canvases.map((canvas) =>
        !keep && canvas.file?.preview ? { ...canvas, file: { ...canvas.file, preview: false } } : canvas,
      );
      return { ...current, canvases: [...canvases, tab], activeId: id };
    });

    if (replacedPath) buffers.remove(sessionId, replacedPath);
    return id;
  }

  /** Keep (pin) a preview tab: its pin button, typing in it, or double-clicking it. */
  function keepFile(sessionId: string, path: string): void {
    const id = fileCanvasId(path);
    update(sessionId, (current) => {
      const tab = current.canvases.find((canvas) => canvas.id === id);
      if (!tab?.file?.preview) return current;
      return {
        ...current,
        canvases: current.canvases.map((canvas) =>
          canvas.id === id && canvas.file ? { ...canvas, file: { ...canvas.file, preview: false } } : canvas,
        ),
      };
    });
  }

  /**
   * Unpin a kept tab: it becomes the preview, which the next file you single-click replaces. It
   * takes the place of the previous preview, which closes, unless that one has unsaved changes
   * (then it's kept), as when a click opens a file.
   */
  function unpinFile(sessionId: string, path: string): void {
    const id = fileCanvasId(path);
    const buffers = useFileBuffersStore();
    let replacedPath: string | null = null;

    update(sessionId, (current) => {
      const tab = current.canvases.find((canvas) => canvas.id === id);
      if (!tab?.file || tab.file.preview) return current;

      const preview = current.canvases.find((canvas) => canvas.file?.preview);
      const closePreview = !!preview?.file && !buffers.isDirty(sessionId, preview.file.path);
      if (closePreview) replacedPath = preview!.file!.path;

      const canvases = current.canvases.flatMap((canvas) => {
        if (canvas.id === id && canvas.file) return [{ ...canvas, file: { ...canvas.file, preview: true } }];
        if (canvas === preview && canvas.file) {
          return closePreview ? [] : [{ ...canvas, file: { ...canvas.file, preview: false } }];
        }
        return [canvas];
      });
      const activeId = canvases.some((canvas) => canvas.id === current.activeId) ? current.activeId : id;
      return { ...current, canvases, activeId };
    });

    if (replacedPath) buffers.remove(sessionId, replacedPath);
  }

  function setFileView(sessionId: string, path: string, view: FileView): void {
    const id = fileCanvasId(path);
    update(sessionId, (current) => {
      const tab = current.canvases.find((canvas) => canvas.id === id);
      if (!tab?.file || tab.file.view === view) return current;
      return {
        ...current,
        canvases: current.canvases.map((canvas) =>
          canvas.id === id && canvas.file ? { ...canvas, file: { ...canvas.file, view } } : canvas,
        ),
      };
    });
  }

  /**
   * Replace the session's server canvases with a freshly loaded list, oldest
   * first. Other canvases keep their place; new server canvases go at the end.
   */
  function setServerCanvases(sessionId: string, list: ServerCanvasSnapshot[]): void {
    const loaded = new Map<string, CanvasInstance>();
    for (const item of list) {
      const instance = toServerCanvasInstance(item);
      if (instance) loaded.set(instance.id, instance);
    }

    update(sessionId, (current) => {
      const kept = current.canvases.flatMap((canvas) => {
        if (!canvas.server) return [canvas];
        const next = loaded.get(canvas.id);
        loaded.delete(canvas.id);
        return next ? [next] : [];
      });
      const canvases = [...kept, ...loaded.values()];
      const activeId = canvases.some((canvas) => canvas.id === current.activeId) ? current.activeId : canvases[0].id;

      return { ...current, canvases, activeId };
    });
  }

  /**
   * Apply a canvas event from the session topic. `canvas.updated` adds or
   * redraws the tab without taking focus, `canvas.focused` brings it forward,
   * and `canvas.closed` removes it (a no-op when this tab closed it already).
   */
  function applyCanvasEvent(event: CanvasEvent): void {
    const { sessionId } = event.payload;
    const tabId = serverCanvasTabId(event.payload.canvasId);

    switch (event.type) {
      case "canvas.updated": {
        const next = toServerCanvasInstance(event.payload);
        if (!next) return;

        update(sessionId, (current) => {
          const index = current.canvases.findIndex((canvas) => canvas.id === tabId);
          if (index < 0) return { ...current, canvases: [...current.canvases, next] };

          // Events can overtake a list that was loaded earlier; never go back a version.
          const existing = current.canvases[index].server;
          if (existing && existing.version > event.payload.version) return current;

          return { ...current, canvases: current.canvases.map((canvas, i) => (i === index ? next : canvas)) };
        });
        return;
      }
      case "canvas.focused":
        activate(sessionId, tabId);
        return;
      case "canvas.closed":
        update(sessionId, (current) => withoutCanvas(current, tabId));
        return;
    }
  }

  function markUpdated(tabId: string): void {
    updatedAt.value = { ...updatedAt.value, [tabId]: Date.now() };
  }

  function setKnownVisuals(sessionId: string, payloads: VisualPayload[]): void {
    update(sessionId, (current) => ({ ...current, knownVisuals: payloads }));
  }

  function setWidened(value: boolean): void {
    widened.value = value;
    persistBoolean(WIDENED_STORAGE_KEY, value);
  }

  function toggleWidened(): void {
    setWidened(!widened.value);
  }

  return {
    bySession,
    widened,
    updatedAt,
    sessionCanvases,
    activate,
    open,
    openChanges,
    introduce,
    openVisual,
    openModPane,
    openMcpView,
    updateModPane,
    openFile,
    keepFile,
    unpinFile,
    setFileView,
    close,
    setServerCanvases,
    applyCanvasEvent,
    setKnownVisuals,
    markUpdated,
    setWidened,
    toggleWidened,
  };
});
