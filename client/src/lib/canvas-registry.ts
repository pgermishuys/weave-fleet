import { defineAsyncComponent, type Component } from "vue";
import {
  File,
  FileCode,
  FileJson,
  FileText,
  FolderTree,
  GitCompare,
  Globe,
  History,
  ListChecks,
  Network,
  PanelsTopLeft,
  Paperclip,
  Puzzle,
} from "lucide-vue-next";
import BrowserCanvas from "@/components/canvas/BrowserCanvas.vue";
import DeclaredCanvas from "@/components/canvas/DeclaredCanvas.vue";
import AgentsCanvas from "@/components/canvas/AgentsCanvas.vue";
import ChangesCanvas from "@/components/canvas/ChangesCanvas.vue";
import ModPaneCanvas from "@/components/canvas/ModPaneCanvas.vue";
import PageCanvas from "@/components/canvas/PageCanvas.vue";
import FilesCanvas from "@/components/canvas/FilesCanvas.vue";
import ProgressCanvas from "@/components/canvas/ProgressCanvas.vue";
import TurnsCanvas from "@/components/canvas/TurnsCanvas.vue";
import VisualCanvas from "@/components/canvas/VisualCanvas.vue";
import SessionContextCanvas from "@/components/session-context/SessionContextCanvas.vue";
import { defineContributionPoint } from "@/lib/contributions";
import type { DeclaredKind } from "@/lib/declared-canvas";
import { modPanes, modPaneOwner } from "@/lib/mods/points";
import { browserPage, shownPage, type ServerCanvasSnapshot } from "@/lib/server-canvas";
import { plainTerminalText } from "@/lib/tool-output";
import type { CanvasInstance, CanvasKind } from "@/stores/canvases";
import { serverCanvasTabId, visualCanvasTitle } from "@/stores/canvases";
import { useFileBuffersStore } from "@/stores/file-buffers";
import type { VisualPayload } from "@/lib/visual-payload";

/** A count or an attention dot shown on a canvas tab. */
export interface CanvasTabBadge {
  /** A number, or short text such as "7/17". */
  count?: number | string;
  attention?: boolean;
  /** Screen-reader text for the badge. */
  label?: string;
}

export interface CanvasTypeDefinition {
  kind: CanvasKind;
  label: string;
  icon: Component;
  component: Component;
  /** Lists the kinds in this order. */
  order?: number;
  /** What the kind's component is given for a canvas. Without it, the session id. */
  props?: (canvas: CanvasInstance, sessionId: string) => Record<string, unknown>;
  /** The tab's title. Without it, the kind's label. */
  title?: (canvas: CanvasInstance) => string;
  /** The tab's icon, when it depends on the canvas. Without it, the kind's `icon`. */
  tabIcon?: (canvas: CanvasInstance) => Component;
  /** Whether the tab has a close button. Without it, it does. */
  closable?: (canvas: CanvasInstance) => boolean;
  /** Runs when the tab is closed in the store: drop whatever the kind keeps for it. */
  onClose?: (sessionId: string, canvas: CanvasInstance) => void;
  /** Turns what the server stores into a tab; null when the snapshot is unusable. Only kinds the server stores have it. */
  fromServer?: (snapshot: ServerCanvasSnapshot) => CanvasInstance | null;
  /** A person can open it from the + menu and the launcher; the kinds are listed by this number. */
  pickable?: number;
  /** Whether the tab has unsaved changes (a dot, and closing asks first). */
  isDirty?: (sessionId: string, canvas: CanvasInstance) => boolean;
}

// The editor is its own chunk (CodeMirror and its languages), loaded when the first file opens.
const FileCanvas = defineAsyncComponent(() => import("@/components/canvas/FileCanvas.vue").then((module) => module.default));

/** Every kind of canvas the right panel can show, and what each one is called, looks like and renders as. */
export const canvasTypes = defineContributionPoint<CanvasTypeDefinition, CanvasKind>({
  name: "canvas kinds",
  idOf: (type) => type.kind,
});

canvasTypes.contribute("core", ([
  { kind: "changes", label: "Changes", icon: GitCompare, component: ChangesCanvas, closable: () => false, pickable: 2 },
  { kind: "files", label: "Files", icon: FolderTree, component: FilesCanvas, pickable: 3 },
  { kind: "context", label: "Context", icon: Paperclip, component: SessionContextCanvas, pickable: 0 },
  { kind: "progress", label: "Progress", icon: ListChecks, component: ProgressCanvas, pickable: 1 },
  { kind: "turns", label: "Turns", icon: History, component: TurnsCanvas, pickable: 4 },
  { kind: "agents", label: "Agents", icon: Network, component: AgentsCanvas, pickable: 5 },
  {
    kind: "visual",
    label: "Document",
    icon: FileText,
    component: VisualCanvas,
    props: (canvas, sessionId) => (canvas.payload ? { payload: canvas.payload } : { sessionId }),
    title: (canvas) => (canvas.payload ? visualCanvasTitle(canvas.payload) : "Document"),
    tabIcon: (canvas) => (canvas.payload ? visualIcon(canvas.payload) : FileText),
  },
  {
    kind: "browser",
    label: "Browser",
    icon: Globe,
    component: BrowserCanvas,
    props: (canvas, sessionId) =>
      canvas.browser && canvas.server
        ? { sessionId, canvasId: canvas.server.canvasId, url: canvas.browser.url, appId: canvas.browser.appId }
        : { sessionId },
    title: (canvas) => canvas.browser?.title ?? "Browser",
    fromServer: (snapshot) => ({
      id: serverCanvasTabId(snapshot.canvasId),
      kind: "browser",
      browser: { ...browserPage(snapshot.state), title: plainTerminalText(snapshot.title) },
      server: { canvasId: snapshot.canvasId, kind: "browser", version: snapshot.version },
    }),
  },
  {
    kind: "page",
    label: "Page",
    icon: PanelsTopLeft,
    component: PageCanvas,
    props: (canvas, sessionId) => (canvas.page ? { sessionId, page: canvas.page } : { sessionId }),
    title: (canvas) => canvas.page?.title ?? "Page",
    fromServer: (snapshot) => ({
      id: serverCanvasTabId(snapshot.canvasId),
      kind: "page",
      page: { ...shownPage(snapshot.state), title: plainTerminalText(snapshot.title) },
      server: { canvasId: snapshot.canvasId, kind: "page", version: snapshot.version },
    }),
  },
  {
    kind: "file",
    label: "File",
    icon: File,
    component: FileCanvas,
    props: (canvas, sessionId) =>
      canvas.file ? { sessionId, path: canvas.file.path, view: canvas.file.view } : { sessionId },
    title: (canvas) => (canvas.file ? fileName(canvas.file.path) : "File"),
    tabIcon: (canvas) => (canvas.file ? fileIcon(canvas.file.path) : File),
    onClose: (sessionId, canvas) => {
      if (canvas.file) useFileBuffersStore().remove(sessionId, canvas.file.path);
    },
    isDirty: (sessionId, canvas) => !!canvas.file && useFileBuffersStore().isDirty(sessionId, canvas.file.path),
  },
  {
    kind: "mod",
    label: "Mod",
    icon: Puzzle,
    component: ModPaneCanvas,
    props: (canvas, sessionId) =>
      canvas.modPane ? { sessionId, paneId: canvas.modPane.paneId, mod: canvas.modPane.mod } : { sessionId },
    title: (canvas) => canvas.modPane?.title ?? "Mod",
    // A closed pane is gone for the phone's menu too, wherever the tab was closed from.
    onClose: (sessionId, canvas) => {
      if (canvas.modPane) modPanes.removeByOwner(modPaneOwner(sessionId, canvas.modPane.mod, canvas.modPane.paneId));
    },
  },
] satisfies CanvasTypeDefinition[]).map((type, index) => ({ ...type, order: index })));

/** The definition of a canvas kind. A kind nobody contributed has no definition, and asking for it throws. */
export function canvasType(kind: CanvasKind): CanvasTypeDefinition {
  const type = canvasTypes.get(kind);
  if (!type) throw new TypeError(`No canvas kind "${kind}" is registered.`);
  return type;
}

/** The kinds a person can open from the + menu, in the registry's order. */
export function pickableCanvasTypes(): CanvasTypeDefinition[] {
  return canvasTypes.items.value
    .filter((type) => type.pickable !== undefined)
    .sort((a, b) => a.pickable! - b.pickable!);
}

const VISUAL_ICONS: Record<VisualPayload["$type"], Component> = {
  markdown: FileText,
  html: Globe,
};

export function visualIcon(payload: VisualPayload): Component {
  return VISUAL_ICONS[payload.$type];
}

const CODE_FILE = /\.(?:[cm]?[jt]sx?|vue|svelte|cs|fs|go|rs|py|rb|java|kt|swift|c|cc|cpp|h|hpp|php|sh|ps1|sql|css|scss|less|html?|xml|csproj|props|targets|slnx|ya?ml|toml)$/i;

export function fileName(path: string): string {
  return path.slice(path.lastIndexOf("/") + 1) || path;
}

export function fileIcon(path: string): Component {
  if (/\.(?:json|jsonc|json5)$/i.test(path)) return FileJson;
  if (/\.(?:md|markdown|mdx|txt|rst)$/i.test(path)) return FileText;
  if (CODE_FILE.test(path)) return FileCode;
  return File;
}

export function canvasTitle(canvas: CanvasInstance): string {
  const type = canvasType(canvas.kind);
  return type.title?.(canvas) ?? type.label;
}

export function canvasIcon(canvas: CanvasInstance): Component {
  const type = canvasType(canvas.kind);
  return type.tabIcon?.(canvas) ?? type.icon;
}

/** Whether the server stores canvases of this kind, so this client can show them. */
export function isServerCanvasKind(kind: string | undefined): boolean {
  return !!kind && !!canvasTypes.get(kind)?.fromServer;
}

export function isCanvasClosable(canvas: CanvasInstance): boolean {
  return canvasTypes.get(canvas.kind)?.closable?.(canvas) ?? true;
}

// ── Declared kinds (Labs → Canvas kinds) ────────────────────────────────────────

/** The icons a package can name; anything else gets the page icon. */
const DECLARED_ICONS: Record<string, Component> = { "list-checks": ListChecks };

const DECLARED_OWNER = "declared";

/**
 * One generic contribution for each kind the server declares: the tab is the package's frame, so a new package needs no client
 * code. Called with the kinds `GET /api/canvas-kinds` lists, which is none while Canvas kinds is off.
 */
export function contributeDeclaredKinds(kinds: readonly DeclaredKind[]): void {
  canvasTypes.removeByOwner(DECLARED_OWNER);
  canvasTypes.contribute(DECLARED_OWNER, kinds.map((kind) => ({
    kind: kind.id,
    label: kind.title,
    icon: DECLARED_ICONS[kind.icon] ?? PanelsTopLeft,
    component: DeclaredCanvas,
    order: 100,
    props: (canvas, sessionId) =>
      canvas.declared && canvas.server
        ? { sessionId, canvasId: canvas.server.canvasId, kind: canvas.kind, version: canvas.server.version, data: canvas.declared }
        : { sessionId },
    title: (canvas) => canvas.declared?.title ?? kind.title,
    fromServer: (snapshot) => ({
      id: serverCanvasTabId(snapshot.canvasId),
      kind: kind.id,
      declared: {
        state: snapshot.state,
        title: plainTerminalText(snapshot.title),
        // `canvas.updated` says who made the version; a list loaded from the server doesn't.
        by: (snapshot as { actor?: string }).actor === "user" ? "you" : (snapshot as { actor?: string }).actor === "agent" ? "agent" : null,
      },
      server: { canvasId: snapshot.canvasId, kind: kind.id, version: snapshot.version },
    }),
  } satisfies CanvasTypeDefinition)));
}

/** Whether a kind is one a package declares. */
export function isDeclaredKind(kind: string): boolean {
  return canvasTypes.ownerOf(kind) === DECLARED_OWNER;
}
