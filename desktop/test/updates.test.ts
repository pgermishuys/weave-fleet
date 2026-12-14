import { describe, expect, it } from "vitest";
import { EventEmitter } from "node:events";
import {
  chooseFeed,
  compareVersions,
  DEV_FEED,
  makeFeedResolver,
  nextState,
  noticeDue,
  Updates,
  updateCheckMessage,
  updateMode,
  type UpdateState,
} from "../src/updates";

const now = new Date("2026-09-15T08:00:00Z");
const idle = (mode: UpdateState["mode"] = "install"): UpdateState => ({ status: "idle", mode, currentVersion: "0.24.0" });

describe("update mode", () => {
  it("installs on Windows and from an AppImage", () => {
    expect(updateMode({ packaged: true, platform: "win32", env: {} })).toBe("install");
    expect(updateMode({ packaged: true, platform: "linux", env: { APPIMAGE: "/home/me/Fleet.AppImage" } })).toBe("install");
  });

  it("only tells you about a new version on macOS (unsigned) and from the .deb", () => {
    expect(updateMode({ packaged: true, platform: "darwin", env: {} })).toBe("notify");
    expect(updateMode({ packaged: true, platform: "linux", env: {} })).toBe("notify");
  });

  it("is off in development and when turned off", () => {
    expect(updateMode({ packaged: false, platform: "win32", env: {} })).toBe("off");
    expect(updateMode({ packaged: true, platform: "win32", env: { FLEET_DESKTOP_UPDATES: "off" } })).toBe("off");
  });
});

describe("update state", () => {
  it("downloads a new version where it can install it", () => {
    const downloading = nextState(idle(), { type: "available", version: "0.25.0" }, now);
    expect(downloading).toMatchObject({ status: "downloading", version: "0.25.0", percent: 0 });
    const progressed = nextState(downloading, { type: "progress", percent: 41.6 }, now);
    expect(progressed.percent).toBe(42);
    expect(nextState(progressed, { type: "downloaded", version: "0.25.0" }, now)).toMatchObject({ status: "ready", version: "0.25.0" });
  });

  it("links to the release where it can't install", () => {
    expect(nextState(idle("notify"), { type: "available", version: "0.25.0" }, now)).toMatchObject({
      status: "available",
      version: "0.25.0",
      releaseUrl: "https://github.com/pgermishuys/weave-fleet/releases/tag/v0.25.0",
    });
  });

  it("keeps a downloaded update through later checks and errors", () => {
    const ready: UpdateState = { ...idle(), status: "ready", version: "0.25.0" };
    expect(nextState(ready, { type: "checking" }, now)).toBe(ready);
    expect(nextState(ready, { type: "not-available" }, now)).toBe(ready);
    expect(nextState(ready, { type: "error", message: "offline" }, now)).toBe(ready);
  });

  it("stays ready when a check finds the version it already downloaded", () => {
    const ready = nextState(nextState(idle(), { type: "available", version: "0.25.0" }, now), { type: "downloaded", version: "0.25.0" }, now);
    expect(nextState(ready, { type: "available", version: "0.25.0" }, now)).toBe(ready);
    expect(nextState(ready, { type: "available", version: "0.26.0" }, now)).toMatchObject({ status: "downloading", version: "0.26.0" });
  });

  it("reports a failed check", () => {
    expect(nextState(idle(), { type: "error", message: "offline" }, now)).toMatchObject({ status: "error", error: "offline" });
  });

  it("goes back to idle when there's nothing new", () => {
    const checking = nextState(idle(), { type: "checking" }, now);
    expect(checking.status).toBe("checking");
    expect(nextState(checking, { type: "not-available" }, now)).toMatchObject({ status: "idle", checkedAt: now.toISOString() });
  });

  it("ignores progress when nothing is downloading", () => {
    const state = idle();
    expect(nextState(state, { type: "progress", percent: 50 }, now)).toBe(state);
  });
});

describe("Check for Updates… from the menu", () => {
  it("leaves a found update to the UI's card", () => {
    expect(updateCheckMessage({ ...idle(), status: "ready", version: "0.25.0" })).toBeNull();
    expect(updateCheckMessage({ ...idle("notify"), status: "available", version: "0.25.0" })).toBeNull();
  });

  it("says a found update is still downloading instead of opening a card with nothing to install", () => {
    expect(updateCheckMessage({ ...idle(), status: "downloading", version: "0.25.0", percent: 10 })).toBe(
      "Fleet 0.25.0 is downloading. Fleet lets you know when it's ready to install.",
    );
  });

  it("says when there's nothing new, or the check failed", () => {
    expect(updateCheckMessage(idle())).toBe("You're on the latest version (0.24.0).");
    expect(updateCheckMessage({ ...idle(), status: "error", error: "offline" })).toBe("Couldn't check for updates: offline");
    expect(updateCheckMessage({ ...idle(), status: "off", mode: "off" })).toBe("This build of Fleet doesn't update itself.");
  });
});

describe("versions", () => {
  it("orders stable and dev builds by SemVer", () => {
    expect(compareVersions("0.76.3-dev.52", "0.76.2")).toBe(1);
    expect(compareVersions("0.76.3", "0.76.3-dev.52")).toBe(1);
    expect(compareVersions("0.76.3-dev.9", "0.76.3-dev.52")).toBe(-1);
    expect(compareVersions("0.76.3", "0.76.3")).toBe(0);
  });
});

describe("feed choice", () => {
  it("stays on GitHub's releases on Stable", () => {
    expect(chooseFeed({ channel: "stable", devVersion: "0.76.3-dev.52" })).toEqual({ kind: "github" });
  });
  it("reads the dev release on Dev", () => {
    expect(chooseFeed({ channel: "dev", devVersion: "0.76.3-dev.52", stableVersion: "0.76.2" })).toEqual({ kind: "generic", url: DEV_FEED });
  });
  it("takes stable when it is newer than the dev build", () => {
    expect(chooseFeed({ channel: "dev", devVersion: "0.76.3-dev.52", stableVersion: "0.76.3" })).toEqual({ kind: "github" });
  });
  it("lets a local feed override win", () => {
    expect(chooseFeed({ channel: "dev", override: "http://127.0.0.1:9/", devVersion: "1.0.0" })).toEqual({ kind: "generic", url: "http://127.0.0.1:9/" });
  });
  it("resolves from the channel and the feeds, and falls back to stable", async () => {
    const texts: Record<string, string> = {
      [`${DEV_FEED}/latest-linux.yml`]: "version: 0.76.3-dev.52\npath: x\n",
      "https://api.github.com/repos/pgermishuys/weave-fleet/releases/latest": JSON.stringify({ tag_name: "v0.76.2" }),
    };
    const fetchText = async (url: string) => texts[url] ?? Promise.reject(new Error("404"));
    const dev = makeFeedResolver({ platform: "linux", channel: async () => "dev", fetchText });
    expect((await dev()).feed).toEqual({ kind: "generic", url: DEV_FEED });
    const none = makeFeedResolver({ platform: "win32", channel: async () => "dev", fetchText });
    expect((await none()).feed).toEqual({ kind: "github" });
    const broken = makeFeedResolver({ platform: "linux", channel: async () => Promise.reject(new Error("down")), fetchText });
    expect(await broken()).toEqual({ feed: { kind: "github" }, channel: "stable" });
  });
});

describe("notify-only on Dev", () => {
  const hour = 3600_000;
  it("is due when never told or a day has passed", () => {
    expect(noticeDue(undefined, now)).toBe(true);
    expect(noticeDue(new Date(now.getTime() - 25 * hour).toISOString(), now)).toBe(true);
    expect(noticeDue(new Date(now.getTime() - 2 * hour).toISOString(), now)).toBe(false);
  });

  function fakeUpdater() {
    const emitter = Object.assign(new EventEmitter(), { feeds: [] as unknown[], setFeedURL(f: unknown) { this.feeds.push(f); }, checkForUpdates: async () => undefined });
    return emitter;
  }

  it("says a dev build is out once a day on background checks, always on a manual check", () => {
    const updater = fakeUpdater();
    let last: string | undefined;
    const updates = new Updates(updater as never, "notify", "0.76.2", async () => ({ feed: { kind: "generic", url: DEV_FEED }, channel: "dev" }), {
      last: () => last,
      save: (at) => (last = at),
    });
    const found = () => updater.emit("update-available", { version: "0.76.3-dev.52" });
    return (async () => {
      await updates.check(true);
      found();
      expect(updates.state.status).toBe("available");
      expect(last).toBeDefined();
      updater.emit("update-not-available");
      await updates.check(true);
      found();
      expect(updates.state.status).toBe("idle");
      await updates.check(false);
      found();
      expect(updates.state.status).toBe("available");
      expect(updater.feeds).toEqual([{ provider: "generic", url: DEV_FEED }]);
    })();
  });
});
