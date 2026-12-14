import { EventEmitter } from "node:events";
import type { AppUpdater, ProgressInfo, UpdateInfo } from "electron-updater";

/**
 * How the app updates itself while it's unsigned. Windows and the AppImage download in the background and install
 * when you restart or quit. macOS can't install into an unsigned app, and the .deb would need a password prompt, so
 * those only say a new version is out and link to it.
 */
export type UpdateMode = "install" | "notify" | "off";

export function updateMode(input: { packaged: boolean; platform: NodeJS.Platform; env: NodeJS.ProcessEnv }): UpdateMode {
  const { packaged, platform, env } = input;
  if (env.FLEET_DESKTOP_UPDATES === "off" || !packaged) return "off";
  if (platform === "win32") return "install";
  if (platform === "linux") return env.APPIMAGE ? "install" : "notify";
  return "notify";
}

export type UpdateStatus = "off" | "idle" | "checking" | "available" | "downloading" | "ready" | "error";

/** What the UI shows (window.fleetDesktop.getUpdateState). */
export interface UpdateState {
  status: UpdateStatus;
  mode: UpdateMode;
  currentVersion: string;
  /** The newer version, once there is one. */
  version?: string;
  /** Download progress, 0–100. */
  percent?: number;
  /** Where to download it by hand (notify mode). */
  releaseUrl?: string;
  error?: string;
  checkedAt?: string;
}

export type UpdaterEvent =
  | { type: "checking" }
  | { type: "available"; version: string }
  | { type: "not-available" }
  | { type: "progress"; percent: number }
  | { type: "downloaded"; version: string }
  | { type: "error"; message: string };

export const RELEASES = "https://github.com/pgermishuys/weave-fleet/releases";

/** The next state after an updater event. Pure, so the rules can be tested without electron-updater. */
export function nextState(state: UpdateState, event: UpdaterEvent, now: Date): UpdateState {
  const base = { mode: state.mode, currentVersion: state.currentVersion };
  switch (event.type) {
    case "checking":
      // A background re-check doesn't hide an update that's already waiting.
      return state.status === "ready" || state.status === "downloading" ? state : { ...base, status: "checking" };
    case "available":
      // Checking again (Help → Check for Updates…) finds the version that's already downloaded: it stays ready.
      if (state.status === "ready" && state.version === event.version) return state;
      return state.mode === "install"
        ? { ...base, status: "downloading", version: event.version, percent: 0, checkedAt: now.toISOString() }
        : { ...base, status: "available", version: event.version, releaseUrl: event.version.includes("-dev.") ? `${RELEASES}/tag/dev` : `${RELEASES}/tag/v${event.version}`, checkedAt: now.toISOString() };
    case "not-available":
      return state.status === "ready" ? state : { ...base, status: "idle", checkedAt: now.toISOString() };
    case "progress":
      return state.status === "downloading" ? { ...state, percent: Math.round(event.percent) } : state;
    case "downloaded":
      return { ...base, status: "ready", version: event.version, checkedAt: state.checkedAt ?? now.toISOString() };
    case "error":
      // A failed background check keeps a downloaded update installable.
      return state.status === "ready" ? state : { ...base, status: "error", error: event.message, checkedAt: now.toISOString() };
  }
}

/**
 * What Help → Check for Updates… says in a dialog, or null when the UI shows the update itself (one is ready or can be
 * downloaded).
 */
export function updateCheckMessage(state: UpdateState): string | null {
  switch (state.status) {
    case "off":
      return "This build of Fleet doesn't update itself.";
    case "idle":
      return `You're on the latest version (${state.currentVersion}).`;
    case "checking":
      return "Fleet is already checking for updates.";
    case "downloading":
      return `Fleet ${state.version ?? "update"} is downloading. Fleet lets you know when it's ready to install.`;
    case "error":
      return `Couldn't check for updates: ${state.error ?? "unknown error"}`;
    case "available":
    case "ready":
      return null;
  }
}

export type UpdateChannel = "stable" | "dev";

/** Where a check looks: the bundled GitHub feed (stable releases), or one generic feed (the dev release, a local test feed). */
export type Feed = { kind: "github" } | { kind: "generic"; url: string };

export const DEV_FEED = `${RELEASES}/download/dev`;
const STABLE_LATEST_API = "https://api.github.com/repos/pgermishuys/weave-fleet/releases/latest";

/** The manifest electron-builder publishes for a platform. */
export function manifestName(platform: NodeJS.Platform): string {
  return platform === "win32" ? "latest.yml" : platform === "linux" ? "latest-linux.yml" : "latest-mac.yml";
}

/** SemVer precedence (build metadata ignored), enough for 0.76.3, 0.76.3-dev.52 and 0.76.3-dev.9. */
export function compareVersions(a: string, b: string): number {
  const parse = (v: string) => {
    const [core, pre] = v.replace(/^v/, "").split("+")[0]!.split(/-(.*)/s);
    return { nums: core!.split(".").map((n) => Number.parseInt(n, 10) || 0), pre: pre ? pre.split(".") : [] };
  };
  const x = parse(a);
  const y = parse(b);
  for (let i = 0; i < 3; i++) {
    const d = (x.nums[i] ?? 0) - (y.nums[i] ?? 0);
    if (d !== 0) return Math.sign(d);
  }
  if (x.pre.length === 0 || y.pre.length === 0) return x.pre.length === y.pre.length ? 0 : x.pre.length === 0 ? 1 : -1;
  for (let i = 0; i < Math.max(x.pre.length, y.pre.length); i++) {
    const l = x.pre[i];
    const r = y.pre[i];
    if (l === undefined) return -1;
    if (r === undefined) return 1;
    const ln = /^\d+$/.test(l);
    const rn = /^\d+$/.test(r);
    if (ln && rn) {
      if (Number(l) !== Number(r)) return Number(l) < Number(r) ? -1 : 1;
    } else if (ln !== rn) return ln ? -1 : 1;
    else if (l !== r) return l < r ? -1 : 1;
  }
  return 0;
}

/**
 * The feed for a check. A feed override (FLEET_DESKTOP_UPDATE_URL) always wins. Stable reads GitHub's releases as
 * before. Dev reads the dev release, unless the latest stable release is newer than it (a stable that has caught
 * up with the dev line): then stable.
 */
export function chooseFeed(input: { override?: string; channel: UpdateChannel; devVersion?: string; stableVersion?: string }): Feed {
  if (input.override) return { kind: "generic", url: input.override };
  if (input.channel !== "dev" || !input.devVersion) return { kind: "github" };
  if (input.stableVersion && compareVersions(input.stableVersion, input.devVersion) > 0) return { kind: "github" };
  return { kind: "generic", url: DEV_FEED };
}

export interface FeedResolverOptions {
  platform: NodeJS.Platform;
  override?: string;
  /** The Fleet's update channel (GET /api/desktop/status → updateChannel); anything unreadable is stable. */
  channel: () => Promise<UpdateChannel>;
  fetchText?: (url: string) => Promise<string>;
}

const defaultFetchText = async (url: string): Promise<string> => {
  const response = await fetch(url, { signal: AbortSignal.timeout(10_000), headers: { "user-agent": "weave-fleet-desktop" } });
  if (!response.ok) throw new Error(`${url}: ${response.status}`);
  return response.text();
};

/** Decides the feed before each check, so a channel switch in Settings applies without restarting the app. */
export function makeFeedResolver(options: FeedResolverOptions): () => Promise<{ feed: Feed; channel: UpdateChannel }> {
  const fetchText = options.fetchText ?? defaultFetchText;
  return async () => {
    const channel = await options.channel().catch((): UpdateChannel => "stable");
    if (options.override || channel !== "dev") return { feed: chooseFeed({ override: options.override, channel }), channel };
    let devVersion: string | undefined;
    try {
      devVersion = /^version:\s*['"]?([^\s'"]+)/m.exec(await fetchText(`${DEV_FEED}/${manifestName(options.platform)}`))?.[1];
    } catch {
      // No dev build for this platform yet: stable.
    }
    let stableVersion: string | undefined;
    if (devVersion) {
      try {
        stableVersion = (JSON.parse(await fetchText(STABLE_LATEST_API)) as { tag_name?: string }).tag_name?.replace(/^v/, "");
      } catch {
        // GitHub's API not answering: the dev feed stands.
      }
    }
    return { feed: chooseFeed({ channel, devVersion, stableVersion }), channel };
  };
}

/** When the person was last told a build is out (notify-only installs on Dev say so at most once a day). */
export interface NoticeStore {
  last(): string | undefined;
  save(at: string): void;
}

export const NOTICE_EVERY_MS = 24 * 60 * 60 * 1000;

export function noticeDue(last: string | undefined, now: Date): boolean {
  const at = last ? Date.parse(last) : Number.NaN;
  return Number.isNaN(at) || now.getTime() - at >= NOTICE_EVERY_MS;
}

const CHECK_EVERY_MS = 4 * 60 * 60 * 1000;
const FIRST_CHECK_AFTER_MS = 10_000;

/** Wraps electron-updater: checks now and every four hours, and keeps an UpdateState for the UI. */
export class Updates extends EventEmitter<{ state: [UpdateState] }> {
  private current: UpdateState;
  private timer: NodeJS.Timeout | undefined;
  private feedKey: string | undefined;
  private channel: UpdateChannel = "stable";
  private background = false;

  constructor(
    private readonly updater: AppUpdater | null,
    mode: UpdateMode,
    currentVersion: string,
    private readonly resolveFeed?: () => Promise<{ feed: Feed; channel: UpdateChannel }>,
    private readonly notices?: NoticeStore,
  ) {
    super();
    this.current = { status: mode === "off" ? "off" : "idle", mode, currentVersion };
    if (!updater || mode === "off") return;

    updater.autoDownload = mode === "install";
    updater.autoInstallOnAppQuit = mode === "install";
    updater.allowPrerelease = false;
    updater.on("checking-for-update", () => this.apply({ type: "checking" }));
    updater.on("update-available", (info: UpdateInfo) => this.apply({ type: "available", version: info.version }));
    updater.on("update-not-available", () => this.apply({ type: "not-available" }));
    updater.on("download-progress", (progress: ProgressInfo) => this.apply({ type: "progress", percent: progress.percent }));
    updater.on("update-downloaded", (info: UpdateInfo) => this.apply({ type: "downloaded", version: info.version }));
    updater.on("error", (error: Error) => this.apply({ type: "error", message: error.message }));
  }

  get state(): UpdateState {
    return this.current;
  }

  start(): void {
    if (this.current.mode === "off") return;
    this.timer = setTimeout(() => {
      void this.check(true);
      this.timer = setInterval(() => void this.check(true), CHECK_EVERY_MS);
    }, FIRST_CHECK_AFTER_MS);
  }

  stop(): void {
    clearTimeout(this.timer);
    clearInterval(this.timer);
  }

  /** `background` is the timer's check; Help → Check for Updates… is not, and always answers. */
  async check(background = false): Promise<UpdateState> {
    if (!this.updater || this.current.mode === "off") return this.current;
    try {
      await this.chooseFeed();
      this.background = background;
      await this.updater.checkForUpdates();
    } catch (error) {
      this.apply({ type: "error", message: (error as Error).message });
    }
    return this.current;
  }

  /** Quits and installs a downloaded update, then starts the new version. The caller stops Fleet first. */
  install(): void {
    if (this.current.status === "ready") this.updater?.quitAndInstall(true, true);
  }

  private async chooseFeed(): Promise<void> {
    if (!this.resolveFeed || !this.updater) return;
    const { feed, channel } = await this.resolveFeed();
    this.channel = channel;
    const key = feed.kind === "github" ? "github" : feed.url;
    // Stable keeps the feed the app shipped with, untouched, until a feed has been set.
    if (key === this.feedKey || (key === "github" && this.feedKey === undefined)) return;
    this.feedKey = key;
    this.updater.setFeedURL(
      feed.kind === "github" ? { provider: "github", owner: "pgermishuys", repo: "weave-fleet" } : { provider: "generic", url: feed.url },
    );
  }

  private apply(event: UpdaterEvent): void {
    if (event.type === "available" && this.current.mode === "notify" && this.channel === "dev" && this.background) {
      // Every merge is a dev build: the timer says so once a day, not every four hours.
      const now = new Date();
      if (this.current.status === "available" && this.current.version === event.version) return;
      if (!noticeDue(this.notices?.last(), now)) event = { type: "not-available" };
      else this.notices?.save(now.toISOString());
    }
    this.current = nextState(this.current, event, new Date());
    this.emit("state", this.current);
  }
}
