import createClient from "openapi-fetch";
import type { paths } from "./generated/schema";
import type { SessionProgressSummary } from "@/lib/session-progress";
import type { ScheduledRetry } from "@/lib/turn-retry";
import type { SessionInterruption } from "@/lib/session-interruption";
import type { SessionFailure } from "@/lib/session-failure";
import { apiUrlOn, setApiBase } from "@/lib/api-client";
import { getActiveMachine, isRead, machineRequestInit, type MachineConnection } from "@/lib/machines";
import { baseUrlOf, repickAddress } from "@/lib/machine-routes";

/**
 * Typed API client for Weave Fleet API
 * 
 * Usage:
 * ```ts
 * import { api } from '@/api/client';
 * 
 * // Get all sessions
 * const { data, error } = await api.GET("/api/sessions");
 * 
 * // Create a new session
 * const { data, error } = await api.POST("/api/sessions", {
 *   body: {
 *     workspaceId: "default",
 *     title: "New session"
 *   }
 * });
 * ```
 */

const csrfCookieName = ".WeaveFleet.CSRF";

/**
 * `setApiBase` lives with the other request paths in `@/lib/api-client`; it is re-exported here for callers
 * that already import it from this module.
 */
export { setApiBase };

function getCookieValue(name: string): string | null {
  if (typeof document === "undefined") {
    return null;
  }

  const cookies = document.cookie.split(";");
  for (const cookie of cookies) {
    const [rawName, ...rawValue] = cookie.trim().split("=");
    if (rawName === name) {
      return decodeURIComponent(rawValue.join("="));
    }
  }

  return null;
}

/** A same-origin path as the full URL a browser would make of it; runtimes without a page need it spelled out. */
function resolveOnPage(url: string): string {
  const page = typeof window === "undefined" ? undefined : window.location?.href;
  return page ? new URL(url, page).href : url;
}

/**
 * A typed client whose every request goes to the machine `machineOf` names when the request is made (null: home).
 *
 * The client builds every request with an empty base, so it gets `/api/...`; its `Request` resolves that path against
 * the machine then. Resolving it once, when the client was created, is what left `setApiBase` without effect on these
 * calls. Its fetch:
 * - Attaches the CSRF token to mutating requests on the home machine
 * - Sends cookies to the home machine, and another machine's token (never cookies) to that machine
 */
function createApiClient(machineOf: () => MachineConnection | null) {
  const RequestOnMachine = (typeof Request === "undefined"
    ? undefined
    : class extends Request {
      constructor(input: RequestInfo | URL, init?: RequestInit) {
        super(typeof input === "string" ? resolveOnPage(apiUrlOn(machineOf(), input)) : input, init);
      }
    }) as typeof Request | undefined;

  const fetchOnMachine: typeof fetch = (input, init) => {
    // openapi-fetch passes a Request object as `input` with headers already set.
    // Merge headers from both the Request and any init overrides.
    const requestHeaders = input instanceof Request ? input.headers : new Headers();
    const initHeaders = new Headers(init?.headers);
    const headers = new Headers(requestHeaders);

    // Layer init headers on top (overrides request headers)
    initHeaders.forEach((value, key) => {
      headers.set(key, value);
    });

    const machine = machineOf();
    const method = (init?.method ?? (input instanceof Request ? input.method : "GET")).toUpperCase();

    // Attach CSRF token to mutating requests
    if (!machine && !["GET", "HEAD", "OPTIONS", "TRACE"].includes(method)) {
      const csrfToken = getCookieValue(csrfCookieName);
      if (csrfToken) {
        headers.set("X-CSRF-Token", csrfToken);
      }
    }

    const requestInit = machineRequestInit(machine, { ...init, headers });
    if (!machine || !isRead(method)) return fetch(input, requestInit);
    // A read that can't reach the machine goes again once another of its addresses answers.
    const before = baseUrlOf(machine);
    return fetch(input, requestInit).catch(async (error: unknown) => {
      if (!(await repickAddress(machine))) throw error;
      const moved = (url: string) => url.startsWith(before) ? baseUrlOf(machine) + url.slice(before.length) : url;
      return input instanceof Request
        ? fetch(new Request(moved(input.url), input), requestInit)
        : fetch(moved(typeof input === "string" ? input : input.toString()), requestInit);
    });
  };

  return createClient<paths>({
    baseUrl: "",
    fetch: fetchOnMachine,
    ...(RequestOnMachine ? { Request: RequestOnMachine } : {}),
  });
}

/** The client for the machine the app is working in. */
export const api = createApiClient(getActiveMachine);

export type ApiClient = typeof api;

const machineClients = new Map<string, ApiClient>();

/**
 * A client for one machine (null: home) whichever machine is live: the new-session box starts a session on a machine
 * the app isn't working in. The live machine's is `api` itself.
 */
export function apiOnMachine(machine: MachineConnection | null): ApiClient {
  if ((machine?.id ?? null) === (getActiveMachine()?.id ?? null)) return api;
  const key = machine ? `${machine.id}\n${machine.baseUrl}\n${machine.token}` : "home";
  let client = machineClients.get(key);
  if (!client) {
    client = createApiClient(() => machine);
    machineClients.set(key, client);
  }
  return client;
}

export type { paths, components } from "./generated/schema";

// ─── Schema Type Re-exports ─────────────────────────────────────────────────
// Convenient aliases for commonly-used OpenAPI schema types

import type { components } from "./generated/schema";

export type CreateSessionRequest = components["schemas"]["CreateSessionApiRequest"];

export interface CreateSessionResponse {
  instanceId: string;
  workspaceId: string;
  session: FleetSession;
  /** The branch the server gave a new worktree, which the naming templates decided. */
  branch?: string | null;
  /** The harness the session runs on. */
  harnessType: string;
}

export type ClientConfigResponse = components["schemas"]["ClientConfigResponse"];
export type UserMeResponse = components["schemas"]["UserMeResponse"];
export type AddSessionSourceRequest = components["schemas"]["AddSessionSourceApiRequest"];
export type ForkSessionRequest = components["schemas"]["ForkSessionApiRequest"];
export type SendPromptRequest = components["schemas"]["SendPromptApiRequest"];
export type SendCommandRequest = components["schemas"]["SendCommandApiRequest"];
export type SessionOrigin = components["schemas"]["SessionOriginDto"];
export type SessionProvenanceRecord = components["schemas"]["SessionOriginRecordDto"];
export type CreateProjectRequest = components["schemas"]["CreateProjectRequest"];
export type UpdateProjectRequest = components["schemas"]["UpdateProjectRequest"];
export type ReorderProjectRequest = components["schemas"]["ReorderProjectRequest"];
export type AddWorkspaceRootRequest = components["schemas"]["AddWorkspaceRootRequest"];
export type UpdateSessionRetentionRequest = components["schemas"]["UpdateSessionRetentionRequest"];
export type CredentialSummary = components["schemas"]["CredentialResponse"];
export type FleetSession = Omit<components["schemas"]["SessionFleetInfo"], "tags"> & {
  tags: readonly string[];
};
export type SessionSourceKey = components["schemas"]["SessionSourceKey"];
export type SessionSourceSelection = components["schemas"]["SessionSourceSelection"];
export type SessionActionCapabilities = components["schemas"]["SessionActionCapabilities"];

// ─── Manual Type Definitions ────────────────────────────────────────────────
// These types are not in the OpenAPI schema (endpoints return content?: never)
// or have different shapes than the schema. They should eventually be added to
// the OpenAPI spec.
//
// NOTE: Some types override the generated schema types because the OpenAPI
// generator produces `number | string` for numeric fields, but the API actually
// returns numbers and the frontend expects numbers.

export interface SessionSourceInputField {
  name: string;
  valueType: string;
  required: boolean;
  allowedValues: string[] | null;
  description: string | null;
}

export interface SessionSourceDescriptor {
  key: SessionSourceKey;
  displayName: string;
  kind: "workspace" | "context" | "hybrid";
  inputFields: SessionSourceInputField[];
  producesWorkspace: boolean;
  producesContext: boolean;
  requiresConfirmation: boolean;
}

export interface SessionSourceCatalogResponse {
  sources: SessionSourceDescriptor[];
}

export interface SessionSourcePreview {
  originLabel: string;
  content: string;
  isTruncated: boolean;
  characterCount: number;
}

export interface PreviewSessionSourceResponse {
  preview: SessionSourcePreview;
}

export interface PreviewSessionSourceRequest {
  source: SessionSourceSelection;
}

export interface ForkSessionResponse {
  instanceId: string;
  workspaceId: string;
  session: FleetSession;
  forkedFromSessionId: string;
  /** The harness the fork runs on. */
  harnessType: string;
}

export interface SendCommandResponse {
  success: boolean;
  sessionId: string;
}

export interface AutocompleteCommand {
  name: string;
  description?: string;
  /** "skill" or "command"; left out when the harness can't tell, as on Claude Code, where both run from `/name`. */
  kind?: "skill" | "command" | null;
  /** A skill the model can't load (Claude Code's `disable-model-invocation`). */
  userOnly?: boolean;
}

export interface AutocompleteAgent {
  name: string;
  description?: string;
  mode: string;
  color?: string;
  model?: { modelID: string; providerID: string };
  hidden?: boolean;
}

export interface AvailableModel {
  id: string;
  name: string;
  variants?: string[];
  /** How expensive the model is: low, medium, high or very_high; only some harnesses say. */
  priceTier?: string | null;
  /** The class of model, such as powerful; shown as the price chip's tooltip. */
  capability?: string | null;
  /** The model's context window in tokens, when the catalog has it. */
  contextWindow?: number | null;
}

export interface AvailableProvider {
  id: string;
  name: string;
  models: AvailableModel[];
}

/** A model as `{ providerID, modelID }`, the way the harness names one. */
export interface ModelReference {
  providerID: string;
  modelID: string;
}

/**
 * What a harness offers in a folder before a session exists there (`GET /api/harnesses/{type}/catalog`).
 * `supported` is false when the harness can't say without a session; the lists are then empty.
 */
export interface HarnessCatalog {
  supported: boolean;
  agents: AutocompleteAgent[];
  providers: AvailableProvider[];
  /** The agent a prompt goes to when it names none. */
  defaultAgent: string | null;
  /** The model a prompt gets when neither it nor its agent names one; null when only the harness knows. */
  defaultModel: ModelReference | null;
}

export interface DirectoryEntry {
  name: string;
  path: string;
  isGitRepo: boolean;
}

export interface DirectoryListResponse {
  entries: DirectoryEntry[];
  currentPath: string | null;
  parentPath: string | null;
  roots: string[];
  /** Whether `currentPath` is a folder that's there. */
  exists: boolean;
  /** When it isn't, the deepest folder above it that is. */
  nearestExisting: string | null;
}

/** One folder as the new-session folder picker sees it. */
export interface FolderInspection {
  path: string;
  exists: boolean;
  isGitRepo: boolean;
  isWithinRoots: boolean;
}

export interface FileDiffItem {
  file: string;
  before: string;
  after: string;
  additions: number;
  deletions: number;
  status: "added" | "deleted" | "modified";
  isBinary?: boolean;
  isTruncated?: boolean;
  binary?: boolean;
  truncated?: boolean;
}

export interface SessionDiffsResponse {
  diffs: FileDiffItem[];
  available: boolean;
  /** What the changes are compared with; null when they aren't available. */
  base?: SessionDiffBase | null;
  /** Set when git refuses the folder (another user owns it): why, and the command that lets git read it. */
  refusal?: { message: string; fixCommand: string } | null;
}

/**
 * "branch": where the folder's branch left `branch` (the repository's main branch), at `commit`, as a pull
 * request shows it. "session": the folder as it was when the session started (on main, or a detached HEAD).
 */
export interface SessionDiffBase {
  kind: "branch" | "session";
  branch?: string | null;
  commit?: string | null;
}

export interface HarnessCapabilities {
  requiresInitialPrompt: boolean;
  supportsAgents: boolean;
  supportsModelSelection: boolean;
  supportsCommands: boolean;
  supportsForking: boolean;
  supportsResume: boolean;
  supportsImageAttachments: boolean;
  supportsStreaming: boolean;
  supportsDelegation: boolean;
  /** Sessions can start with a profile: harness config kept in Fleet and picked per session. */
  supportsProfiles?: boolean;
  /** Fleet can sign in to the harness's providers (`/api/harnesses/{type}/sign-in`). Off when Fleet runs with sign-in. */
  supportsProviderSignIn?: boolean;
  /** Sessions can be workflow steps: the harness hides the step tool from every other session. */
  supportsWorkflowSteps?: boolean;
  /** The harness can ask about a session off the record, leaving its history alone: recaps and Save as workflow…. */
  supportsOffTheRecordPrompt?: boolean;
  /** A message sent while a turn runs can go into that turn (steer) instead of waiting in the queue. */
  supportsSteering?: boolean;
  /** With steering: Enter sends into the running turn and queueing is the extra step (OpenCode 2, Claude Code). */
  steersByDefault?: boolean;
  /** With steering: when the agent reads a steered message. `next-step` waits for a running tool call to finish. */
  steerDelivery?: "next-step" | "immediate" | null;
  /** The user can run a shell command in the session's folder from the composer (`!git status`). */
  supportsShellCommands?: boolean;
  /** A session can fork into a side conversation at its last finished turn (`/btw` in the composer). */
  supportsSideConversations?: boolean;
  /** The agent can use its own browser tab while Settings → Permissions is on (natively, or through Fleet's tools). */
  supportsAgentBrowser?: boolean;
  /** The agent has Fleet's tools: an `@`-referenced session goes as a link it reads with `fleet_session_read`, not a recap. */
  supportsFleetTools?: boolean;
  /** Settings → Permissions levels apply: Fleet turns them into the harness's own rules, and its asks come to Fleet. */
  supportsPermissionLevels?: boolean;
}

/** How a harness describes itself (`HarnessPresentation` on the server). Missing from Fleets older than it. */
export interface HarnessPresentation {
  /** Where it comes in lists, lowest first. The server already sends harnesses in this order. */
  order: number;
  /** The name where room is short (the status bar), e.g. "Claude"; null for the display name. */
  shortName?: string | null;
  eyebrow: string;
  description: string;
  /** One line for choosing it during setup. */
  pitch?: string | null;
  /** An icon key: `terminal`, `hexagon`, `infinity` or `plug`. */
  icon: string;
  /** What Fleet hands the harness at each permission level; null when it can't take one. */
  permissionModes?: Record<"ask" | "edits" | "all", string> | null;
  /** How the agent gets its browser tab; null without `supportsAgentBrowser`. */
  agentBrowser?: string | null;
  /** Shown under the profile editor, with `code` in backticks; null without `supportsProfiles`. */
  profileNote?: string | null;
}

/** An on/off switch a harness has in Settings → Harnesses, kept as the preference `key` ("true" or "false"). */
export interface HarnessSetting {
  key: string;
  label: string;
  description: string;
  /** Whether it's on while the preference is unset. */
  default: boolean;
}

/** A field a sign-in method asks for besides the key or browser (`HarnessSignInField` on the server). */
export interface HarnessSignInField {
  key: string;
  /** `string` (a choice when it has options), `boolean`, `number`, `integer`, `multiselect` or `external` (a link). */
  type: string;
  title?: string | null;
  description?: string | null;
  required: boolean;
  /** Not asked; its default is sent. */
  hidden: boolean;
  placeholder?: string | null;
  default?: unknown;
  options?: { value: string; label: string; description?: string | null }[] | null;
  /** Asked only when every condition holds: field `key`'s answer is (`eq`) or isn't (`neq`) `value`. */
  when?: { key: string; op: "eq" | "neq"; value: unknown }[] | null;
  url?: string | null;
}

/** One way to sign in to a provider. */
export interface HarnessSignInMethod {
  type: "key" | "oauth" | "command" | "env";
  /** Names an `oauth` or `command` method. */
  id?: string | null;
  label: string;
  fields: HarnessSignInField[];
  /** For `command`: what the harness would run. Fleet doesn't run it. */
  command?: string[] | null;
  /** For `env`: the variables the harness reads. */
  environmentVariables?: string[] | null;
}

/** A sign-in a provider has: one the harness keeps (`credential`) or a variable in its environment (`env`). */
export interface HarnessSignInConnection {
  kind: "credential" | "env";
  id: string;
  label: string;
  /** The one the provider uses. */
  active: boolean;
}

export interface HarnessSignInProvider {
  id: string;
  name: string;
  methods: HarnessSignInMethod[];
  /** The one in use first. */
  connections: HarnessSignInConnection[];
}

/** `GET /api/harnesses/{type}/sign-in`. */
export interface HarnessSignIns {
  providers: HarnessSignInProvider[];
  /** Where the harness keeps its sign-ins, and what signing in here changes. */
  note?: string | null;
}

/** A browser sign-in the harness started. */
export interface HarnessSignInAttempt {
  id: string;
  /** The provider's sign-in page. */
  url: string;
  /** What to do there; may carry a code to enter. */
  instructions: string;
  /** The provider shows a code to paste back. */
  needsCode: boolean;
  expiresAt: string;
  /**
   * The provider sends the browser back to this address on the computer Fleet runs on. A browser on another device
   * can't open it; the address it landed on can be pasted back instead.
   */
  callbackAddress?: string | null;
}

export type HarnessSignInState = "pending" | "complete" | "failed" | "expired" | "gone";

export interface HarnessSignInAttemptStatus {
  status: HarnessSignInState;
  message?: string | null;
}

/** A harness profile, as `GET /api/harnesses/{type}/profiles` lists it. */
export interface HarnessProfile {
  id: string;
  harnessType: string;
  name: string;
  /** The config itself; for OpenCode, an opencode.json layered over the user's own. */
  content: string;
  isDefault: boolean;
  /** Sessions that use it and aren't archived. */
  openSessions: number;
  createdAt: string;
  updatedAt: string;
}

/** What the harness said when it tried a profile. */
export interface HarnessProfileCheck {
  ok: boolean;
  error?: string | null;
  details?: string[] | null;
}

/** Which Weave a harness loaded: Weave (`config.weave`) or Weave Legacy (`weave-opencode.jsonc`). */
export type WeaveFlavor = "weave" | "legacy";

/** A Weave plugin a harness loaded, or tried to. */
export interface WeaveInstall {
  flavor: WeaveFlavor;
  package: string;
  /** The plugin as the harness listed it: a package with its version, or a `file://` path. */
  entry: string;
  /** Whether this version reads the folder Fleet points it at (Weave 0.2.0-next.1+, Legacy 0.9.0+). */
  acceptsFleetConfig: boolean;
  /** Why the harness couldn't load it, when it's in the plugin list but didn't load. */
  error?: string | null;
  /** Fleet put this entry in the harness's config (Add Weave), so it can take it out again. */
  addedByFleet?: boolean;
}

/** What Fleet found in one harness. `checked` is false when Fleet can't hand it a config; `note` says why. */
export interface WeaveHarnessDetection {
  harnessType: string;
  harnessName: string;
  checked: boolean;
  installs: WeaveInstall[];
  note?: string | null;
  /** The config file Add Weave would write, when Fleet can add Weave to this harness. */
  addTo?: string | null;
}

/** `POST`/`DELETE /api/weave/harnesses/{type}/plugin`: what Add Weave or Remove did. */
export interface WeavePluginChange {
  configPath: string;
  entry: string;
  /** After an add, whether the harness loaded Weave; after a remove, whether it no longer does. */
  loaded: boolean;
  message: string;
  config: WeaveConfigView;
}

/** What a harness loaded when it tried a draft. */
export interface WeaveCheck {
  ok: boolean;
  agents: string[];
  error?: string | null;
  details?: string[] | null;
}

export interface WeaveHarnessCheck {
  harnessType: string;
  harnessName: string;
  flavor: WeaveFlavor;
  check: WeaveCheck;
}

/** How far a save has got in running processes: each folder reloads once nothing is running in it. */
export interface WeaveApplyStatus {
  folders: { directory: string; reloaded: boolean }[];
  error?: string | null;
}

/** `GET /api/weave`: which Weave each harness loads, and the config Fleet keeps (files by path in its folder). */
export interface WeaveConfigView {
  source: "own" | "fleet";
  files: Record<string, string>;
  updatedAt?: string | null;
  harnesses: WeaveHarnessDetection[];
  apply?: WeaveApplyStatus | null;
}

/** `PUT /api/weave`: when a check failed nothing was saved, and `config` is null. */
export interface WeaveSaveResult {
  saved: boolean;
  checks: WeaveHarnessCheck[];
  config?: WeaveConfigView | null;
}

/** `GET /api/weave/own`: the user's own Weave files. */
export interface WeaveOwnConfig {
  flavor: WeaveFlavor;
  path: string;
  files: Record<string, string>;
}

/** Sent as `harnessProfileId` to start a session without a profile, even when there's a default. */
export const NO_PROFILE = "none";

/** What a harness needs before sessions can use it (`HarnessStates` on the server). */
export type HarnessState = "ready" | "not-installed" | "sign-in-required" | "not-working" | "update-needed";

/** An update Fleet started for a harness (`HarnessUpdateJob` on the server). */
export interface HarnessUpdateJob {
  phase: "waiting" | "running" | "succeeded" | "failed";
  /** What happened, in a sentence; while running, a harness Fleet downloads itself reports its progress here. */
  message?: string | null;
  /** The last lines the updater printed. */
  output?: string | null;
  /** While waiting: sessions still working. */
  workingSessions: number;
  fromVersion?: string | null;
  toVersion?: string | null;
}

/** The last time Fleet updated a harness by itself (`HarnessLastUpdate` on the server). */
export interface HarnessLastUpdate {
  from: string;
  to: string;
  at: string;
}

/** A harness's latest version and any update Fleet is running. Missing in cloud mode. */
export interface HarnessUpdateInfo {
  latestVersion?: string | null;
  updateAvailable: boolean;
  minimumVersion?: string | null;
  /** The update command as you'd type it. */
  command?: string | null;
  /** Fleet downloads this harness itself and it isn't installed: it can be installed from here. */
  canInstall?: boolean;
  /** What Fleet's own install or update downloads, and where it goes. */
  installPlan?: string | null;
  job?: HarnessUpdateJob | null;
  /** The update Fleet made by itself that put it on this version. */
  lastUpdate?: HarnessLastUpdate | null;
}

/** How to install a harness or sign in to it on the machine Fleet runs on. Fleet types these; the user runs them. */
export interface HarnessSetup {
  installCommand?: string | null;
  signInCommand?: string | null;
  docsUrl?: string | null;
  /** Where to download it by hand, when there's no installer to type on this platform. */
  downloadUrl?: string | null;
  /** How it's (or will be) installed here, in a few words, for a harness with more than one way. */
  mode?: string | null;
  /** The folders the install uses: program, settings, data. */
  folders?: readonly HarnessFolder[] | null;
  /** What to know about this install, one sentence each. */
  notes?: readonly string[] | null;
  /** Where the user can install it, when there's more than one place to pick; the recommended one first. */
  installChoices?: readonly HarnessInstallChoice[] | null;
}

export interface HarnessFolder {
  label: string;
  path: string;
}

/** One place a harness can be installed, with what picking it means. */
export interface HarnessInstallChoice {
  id: string;
  label: string;
  description: string;
  command: string;
  folders: readonly HarnessFolder[];
  recommended: boolean;
}

export interface HarnessInfo {
  type: string;
  displayName: string;
  available: boolean;
  userEnabled: boolean;
  /** Why it isn't available, in a sentence the user can act on. */
  reason?: string | null;
  capabilities: HarnessCapabilities;
  state: HarnessState;
  /** The version the harness executable reports. */
  version?: string | null;
  /** Where Fleet found the harness executable. */
  executablePath?: string | null;
  /** The version of a program the harness drives (GitHub Copilot's CLI). */
  cliVersion?: string | null;
  /** How to install it or sign in to it here; missing when Fleet can't help. */
  setup?: HarnessSetup | null;
  update?: HarnessUpdateInfo | null;
  /** When Fleet last checked the harnesses (ISO). Missing from Fleets that check on every request. */
  checkedAt?: string | null;
  presentation?: HarnessPresentation | null;
  settings?: readonly HarnessSetting[] | null;
  /** A session that names no harness starts on this one: the user's pick, or the server's fallback. */
  isDefault?: boolean;
}

export interface WorkspaceRootItem {
  id: string | null;
  path: string;
  source: "env" | "user";
  exists: boolean;
}

export interface WorkspaceRootsResponse {
  roots: WorkspaceRootItem[];
}

export interface AddWorkspaceRootResponse {
  id: string;
  path: string;
}

export interface ScannedRepository {
  name: string;
  path: string;
  parentRoot: string;
}

export interface RepositoryScanResponse {
  repositories: ScannedRepository[];
  scannedAt: number;
}

export interface WorktreeInfo {
  path: string;
  branch: string | null;
  commitHash: string | null;
}

export interface RepositoryWorktreesResponse {
  worktrees: WorktreeInfo[];
}

export interface RepositoryInfo {
  name: string;
  path: string;
  branch: string | null;
  lastCommit: {
    hash: string;
    message: string;
    author: string;
    date: string;
  } | null;
  remotes: Array<{ name: string; url: string }>;
}

export interface RepositoryInfoResponse {
  repository: RepositoryInfo;
}

export interface BranchInfo {
  name: string;
  shortHash: string;
  message: string;
  author: string;
  authorEmail: string;
  date: string;
  isCurrent: boolean;
  isRemote: boolean;
}

export interface TagInfo {
  name: string;
  shortHash: string;
  date: string;
  tagger: string;
  taggerEmail: string;
}

export interface CommitInfo {
  hash: string;
  shortHash: string;
  message: string;
  author: string;
  authorEmail: string;
  date: string;
}

export interface GitHubRemoteInfo {
  owner: string;
  repo: string;
  repoUrl: string;
  issuesUrl: string;
  pullsUrl: string;
}

export interface RemoteInfo {
  name: string;
  url: string;
  github: GitHubRemoteInfo | null;
}

export interface RepositoryDetail {
  name: string;
  path: string;
  branch: string | null;
  uncommittedCount: number;
  totalCommitCount: number;
  firstCommitDate: string | null;
  lastCommitDate: string | null;
  branches: BranchInfo[];
  tags: TagInfo[];
  recentCommits: CommitInfo[];
  remotes: RemoteInfo[];
  readmeContent: string | null;
  readmeFilename: string | null;
  /** The default branch, e.g. `main`; null when there's neither an origin default nor a local main or master. */
  defaultBranch: string | null;
  /** Where a new worktree starts when no base is chosen, e.g. `origin/main`; null means the current HEAD. */
  defaultBase: string | null;
}

export interface RepositoryDetailResponse {
  repository: RepositoryDetail;
}

export interface HistorySession {
  id: string;
  harnessSessionId: string | null;
  instanceId: string;
  title: string | null;
  status: string;
  retentionStatus: "active" | "archived";
  directory: string;
  workspaceDisplayName: string | null;
  createdAt: string;
  stoppedAt: string | null;
  archivedAt: string | null;
}

export interface HistoryResponse {
  sessions: HistorySession[];
  total: number;
}

export interface IntegrationStatusInfo {
  id: string;
  name: string;
  status: "connected" | "disconnected" | "error";
  connectedAt?: string;
}

export interface PluginCatalogResponse {
  plugins: Array<{
    id: string;
    name: string;
    version: string;
    description?: string;
  }>;
  statuses: Array<{
    pluginId: string;
    status: "loaded" | "error" | "disabled";
    error?: string;
  }>;
}

export interface DeviceCodeResponse {
  userCode: string;
  verificationUri: string;
  deviceCode: string;
  expiresIn: number;
  interval: number;
}

export interface PollRequest {
  deviceCode: string;
}

export interface PollResponse {
  status: "pending" | "complete" | "expired" | "denied" | "error";
  interval?: number;
  message?: string;
}

// ─── Type Overrides for Numeric Fields ─────────────────────────────────────
// The OpenAPI generator produces `number | string` for numeric fields, but the
// API actually returns numbers. These overrides ensure type safety in the frontend.

// ─── Type Overrides for Enums ──────────────────────────────────────────────
// The OpenAPI generator produces `number` for enums, but the API serializes them
// as strings. These overrides ensure type safety in the frontend.

export type SkillSource = "GitHub" | "Local" | "Bundled";

export interface SessionListItem {
  instanceId: string;
  workspaceId: string;
  workspaceDirectory: string;
  workspaceDisplayName: string | null;
  isolationStrategy: string;
  sessionStatus: string;
  session: FleetSession;
  instanceStatus: string;
  parentSessionId?: string | null;
  sourceDirectory?: string | null;
  branch?: string | null;
  activityStatus?: string | null;
  /** While the harness retries: from the session list, then the activity_status push. */
  retryAttempt?: number | null;
  /** When Fleet tries a turn a model provider's limit stopped again; kept current by `session.retry` on `sessions`. */
  scheduledRetry?: ScheduledRetry | null;
  /** When a Fleet restart cut off the session's turn and the user hasn't carried on; kept current by `session.interrupted` on `sessions`. */
  interrupted?: SessionInterruption | null;
  /** When the session's last turn stopped on a failure and no turn has started since; kept current by `session.failure` on `sessions`. */
  failed?: SessionFailure | null;
  /** How many attempts the harness makes in all, when it says. */
  retryMaxAttempts?: number | null;
  /** Why the model call failed, e.g. "API overloaded (529)". */
  retryMessage?: string | null;
  /** When the harness tries again (ISO). */
  retryNext?: string | null;
  lifecycleStatus: string;
  retentionStatus: string;
  archivedAt?: string | null;
  /** When Fleet removed the session's worktree checkout to save space; null while it has one. */
  checkoutRemovedAt?: string | null;
  /** Client-only: the checkout is being put back. */
  checkoutRestoring?: boolean;
  typedInstanceStatus: string;
  isHidden: boolean;
  totalTokens?: number | null;
  totalCost?: number | null;
  projectId?: string | null;
  projectName?: string | null;
  harnessType: string;
  capabilities?: SessionActionCapabilities;
  /** The workflow run this session is a step of; the list nests it under the run. */
  workflowRunId?: string | null;
  origin?: SessionOrigin | null;
  tags: readonly string[];
  /** How far along the session is, when the server has seen a todo list for it. */
  progress?: SessionProgressSummary | null;
  /** The agent a prompt that names none goes to; null for the harness's default. */
  selectedAgent?: string | null;
  /** The model a prompt that names none gets; null for the agent's or the harness's default. */
  selectedModel?: ModelReference | null;
  /** Client-only: the model that answered last, from the open stream — what the header names when nothing is chosen. */
  lastAssistantModelId?: string | null;
  /** How much work the session's agent left running (subagents, background shells, monitors), when the list was loaded. */
  runningWorkCount?: number;
  /** How many pages the agent has open in page tabs; kept current by `session.pages` on `sessions`. Pages in the conversation aren't counted. */
  pageCount?: number;
  /** When the newest of those pages was shown (ISO); null when there are none. */
  lastPageShownAt?: string | null;
  /** The session this one is a fork of. */
  forkedFromSessionId?: string | null;
  /** The session whose agent started this one. */
  spawnedBySessionId?: string | null;
  /** How the session came to be: `fork`, `api`, `message`, `automation` or `workflow`; null when the user started it. */
  spawnKind?: string | null;
  /** When the user moved it out of the session it came from; it stands on its own since. */
  lineageDetachedAt?: string | null;
  /** A terminal has the session open now (Claude Code started there): the row's "In terminal" chip. */
  inTerminal?: boolean;
  /** Where it sits in the Pinned group above the projects (ascending); null when it isn't pinned. */
  pinOrder?: number | null;
}

export interface AnalyticsSummary {
  totalTokens: number;
  totalCost: number;
  totalEstimatedCost: number;
  sessionCount: number;
  messageCount: number;
  topModels: AnalyticsTopItem[];
  topProjects: AnalyticsTopItem[];
}

export interface AnalyticsTopItem {
  name: string;
  tokens: number;
  cost: number;
}

export interface DailyAnalytics {
  date: string;
  tokens: number;
  cost: number;
  estimatedCost: number;
  sessions: number;
  messages: number;
}

export interface SessionAnalytics {
  sessionId: string;
  title: string | null;
  projectId: string | null;
  projectName: string | null;
  tokens: number;
  cost: number;
  estimatedCost: number;
  models: string[];
  durationSeconds: number | null;
  createdAt: string;
}

export interface ModelAnalytics {
  modelId: string;
  providerId: string;
  tokens: number;
  cost: number;
  estimatedCost: number;
  messageCount: number;
  avgCostPerMessage: number;
}

export interface FleetSummaryResponse {
  activeSessions: number;
  idleSessions: number;
  totalTokens: number;
  totalCost: number;
  queuedTasks: number;
}

export interface StoreCredentialRequest {
  label: string;
  namespace: string;
  kind: string;
  value: string;
  metadata: string | null;
}

export interface ProjectResponse {
  id: string;
  name: string;
  description: string | null;
  type: string;
  position: number;
  sessionCount: number;
  /** Sessions the user started (the tree's roots), how many in the project are working or waiting, any depth. */
  rootCount?: number;
  liveCount?: number;
  waitingCount?: number;
  lastActivityAt?: string | null;
  createdAt: string;
  updatedAt: string;
}

/** A row of the session tree: a list row, with what's under it (`GET /api/sessions/tree`). */
export interface SessionTreeItem extends SessionListItem {
  /** The session it nests under in the tree, or null for a root of its project. */
  treeParentId: string | null;
  childCount: number;
  descendantCount: number;
  /** Sessions under it working, and waiting on you. */
  liveCount: number;
  waitingCount: number;
  /** Its latest activity or its descendants', whichever is later. */
  treeActivityAt: string | null;
}

export interface SessionTreePage {
  items: SessionTreeItem[];
  nextBefore: string | null;
}

// ─── Session File Browser Types (re-exported from generated schema) ────────

export type BrowseDirectoryEntry = components["schemas"]["BrowseEntryDto"];
export type BrowseDirectoryResponse = components["schemas"]["BrowseSessionDirectoryResponse"];
export type FileContentResponse = components["schemas"]["ReadSessionFileResponse"];
