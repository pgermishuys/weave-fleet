// Whether the phone can reach a machine. A send that waits on the network shouldn't sit there after the connection has
// gone: it's called off, and goes again when the machine is back. Three things say it's gone, fastest first: the phone
// has no network at all (the OS says so at once), the machine's connection dropped, or a send has waited with nothing
// heard from the machine and a quick probe of it fails (Wi-Fi up, machine gone: the OS can't tell). No React Native in
// here.

/** How long a send waits, hearing nothing from its machine, before the machine is probed. */
export const PROBE_AFTER_MS = 3_000;
/** How often the machine is probed again while the send still waits. */
export const PROBE_EVERY_MS = 5_000;
/** The longest a probe of the machine may take before it counts as no answer. */
export const PROBE_TIMEOUT_MS = 3_000;
/** The longest any other call to a machine waits for its answer. */
export const REQUEST_TIMEOUT_MS = 10_000;

/** What the OS says about the phone's network (expo-network's NetworkState). */
export interface OsNetworkState {
  type?: string;
  isConnected?: boolean;
  isInternetReachable?: boolean;
}

/**
 * Whether the phone has a network a machine could be reached on. Only "none at all" counts as offline: "no internet"
 * doesn't, since a machine on the local network or the tailnet may still answer. Unknown counts as online.
 */
export function networkOnline(state: OsNetworkState | null | undefined): boolean {
  if (!state) return true;
  return !(state.isConnected === false || state.type === "NONE");
}

export interface Watch {
  /** The machine's connection is up (and the phone has a network). */
  connected: () => boolean;
  /** Hears every change of the app's state. */
  subscribe: (listener: () => void) => () => void;
  /** Asks the machine if it's there: false for no answer. Without it, only the connection going calls a send off. */
  probe?: () => Promise<boolean>;
  /** When the phone last heard from the machine (ms), over its connection. */
  lastHeard?: () => number;
  /** A probe found the machine gone while its connection still looked up. */
  onUnreachable?: () => void;
  schedule?: (run: () => void, ms: number) => () => void;
  now?: () => number;
}

const later = (run: () => void, ms: number) => {
  const id = setTimeout(run, ms);
  return () => clearTimeout(id);
};

/**
 * A signal for one send to a machine, aborted as soon as the machine can't be reached: at once if it can't now, when
 * its connection goes, or when it has waited PROBE_AFTER_MS hearing nothing from the machine and a probe fails. Call
 * `done` when the send is over.
 */
export function whileConnected(watch: Watch): { signal: AbortSignal; done: () => void };
export function whileConnected(connected: () => boolean, subscribe: (listener: () => void) => () => void): { signal: AbortSignal; done: () => void };
export function whileConnected(a: Watch | (() => boolean), b?: (listener: () => void) => () => void): { signal: AbortSignal; done: () => void } {
  const watch: Watch = typeof a === "function" ? { connected: a, subscribe: b! } : a;
  const schedule = watch.schedule ?? later;
  const now = watch.now ?? Date.now;
  const controller = new AbortController();
  if (!watch.connected()) {
    controller.abort();
    return { signal: controller.signal, done: () => {} };
  }
  let over = false;
  let cancelTimer = () => {};
  const unsubscribe = watch.subscribe(() => {
    if (over || watch.connected()) return;
    finish();
    controller.abort();
  });
  const finish = () => {
    over = true;
    unsubscribe();
    cancelTimer();
  };
  const check = async () => {
    if (over) return;
    const heard = watch.lastHeard?.() ?? 0;
    // Heard from lately: it's there, and the send is just slow (a long turn, a worktree being made).
    if (now() - heard < PROBE_AFTER_MS) return wait(PROBE_EVERY_MS);
    const there = await watch.probe!().catch(() => false);
    if (over) return;
    if (there) return wait(PROBE_EVERY_MS);
    finish();
    controller.abort();
    watch.onUnreachable?.();
  };
  const wait = (ms: number) => {
    if (!over) cancelTimer = schedule(() => void check(), ms);
  };
  if (watch.probe) wait(PROBE_AFTER_MS);
  return { signal: controller.signal, done: finish };
}

/** `promise`, or a rejection as soon as `signal` aborts: for a wait that must end when the machine is found gone. */
export function untilAborted<T>(promise: Promise<T>, signal: AbortSignal): Promise<T> {
  if (signal.aborted) return Promise.reject(new Error("aborted"));
  return new Promise<T>((resolve, reject) => {
    const onAbort = () => reject(new Error("aborted"));
    signal.addEventListener("abort", onAbort, { once: true });
    promise.then(
      (value) => { signal.removeEventListener("abort", onAbort); resolve(value); },
      (error) => { signal.removeEventListener("abort", onAbort); reject(error); },
    );
  });
}
