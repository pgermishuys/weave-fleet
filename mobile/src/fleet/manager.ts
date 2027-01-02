// Every paired machine's connection and session list, in one place. No React Native in here: the app tells it when it
// goes to the background (`setForeground`), and hooks.ts reads it.
import { interruptedEntries, interruptionOf, type InterruptedEntry, type Interruption } from "~/fleet/interruption-core";
import { applySessionsEvent, sectionSessions, type SessionEntry, type SessionSection } from "~/fleet/session-list";
import { pinnedEntries, projectEntries, type ProjectEntry, type ProjectSummary } from "~/fleet/projects-core";
import { networkOnline, PROBE_EVERY_MS, whileConnected, type OsNetworkState } from "~/fleet/reach-core";
import { machineApi, type MachineApi, type SessionListItem } from "~/fleet/api";
import { MachineHub, type ConnectionState } from "~/fleet/hub";
import { phoneTailnet, type PhoneTailnet } from "@fleet/lib/phone-reach";
import type { Machine, MachinesStore } from "~/fleet/machines-core";
import { MachineData } from "~/fleet/machine-data";
import type { OfflineStore } from "~/fleet/offline-core";
import { SessionStore } from "~/fleet/session-store";
import { machineFromGrant, machinesToJoin, Roster, type JoinedNotice, type WantingNotice } from "~/fleet/your-fleet-core";
import {
  adoptOrder, betterAddress, canUse, isBest, learnAddresses, orderForHome, pickAddress, probeFor, recordOutcomes, RECHECK_MS,
  reorderAddresses, seedAddresses, type MachineAddress, type Probe, type ProbeOutcome,
} from "~/fleet/routes-core";

export interface MachineView {
  machineId: string;
  machineName: string;
  /** The address in use. */
  baseUrl: string;
  /** Every address, in the order to try them, with what came of the phone's last try of each. */
  addresses: MachineAddress[];
  state: ConnectionState;
  /** When the connection went down, as a timestamp; null while it is up or before the phone saw it fail. */
  offlineSince: number | null;
}

export interface FleetSnapshot {
  machines: MachineView[];
  /** Whether this phone is on the tailnet, inferred from which addresses answer. */
  tailnet: PhoneTailnet;
  /** This phone has reached a machine over Tailscale before, so the app is installed. */
  everOnTailnet: boolean;
  sections: SessionSection[];
  /** Every machine's projects, the ones with something going on first. */
  projects: ProjectEntry[];
  /** Pinned sessions across machines, in pin order. */
  pinned: SessionEntry[];
  /** Bumped each time a machine's list is read again, so a project screen reading its own list reads it again too. */
  listVersion: number;
  /** Sessions a restart cut off, on every machine. */
  interrupted: InterruptedEntry[];
  /** True until each machine has answered once. */
  loading: boolean;
  /** Machines that joined the Fleet since the phone last looked (Your Fleet), newest first. */
  joined: JoinedNotice[];
  /** Machines waiting to join the Fleet, as the machines the phone is paired with see them (Your Fleet). */
  wanting: WantingNotice[];
}

interface Conn {
  machine: Machine;
  /** What the api and the hub read on every call: a pick changes the address for both at once. */
  route: { baseUrl: string; token: string };
  hub: MachineHub;
  api: MachineApi;
  items: SessionListItem[];
  /** The machine's projects, or null before they've been read. */
  projects: ProjectSummary[] | null;
  loaded: boolean;
  fetchTimer: ReturnType<typeof setTimeout> | null;
  /** Every minute while in front: learn the machine's addresses again, and look for a better one. */
  recheckTimer: ReturnType<typeof setInterval> | null;
  picking: Promise<boolean> | null;
  moving: boolean;
  offlineSince: number | null;
  /**
   * The phone knows the machine can't be reached now (a probe got no answer) though its connection is still being
   * made: it reads offline, not "connecting", until the connection is up again.
   */
  away: boolean;
  /** A probe of the machine on its way, while its connection is being made. */
  probing: boolean;
  /** While it's away: probes it every PROBE_EVERY_MS, to connect as soon as it answers. */
  awayTimer: ReturnType<typeof setInterval> | null;
  /** What came of the last probe of each address, for the machine screen. */
  outcomes: Record<string, ProbeOutcome>;
  outcomesAt: Date | null;
  /** The paired machine that lists this one as its own (home), and home's order, when there is one. */
  home: { machineId: string; order: string[] } | null;
  /** Its harnesses, repositories, projects' sessions, worktrees and models, as screens have read them. */
  data: MachineData;
}

export class FleetManager {
  private conns = new Map<string, Conn>();
  private sessionStores = new Map<string, SessionStore>();
  private listeners = new Set<() => void>();
  private foreground = true;
  /** Whether the OS says the phone has a network at all: without one, no machine can be reached. */
  private network = true;
  private networkCheck: (() => Promise<OsNetworkState | null>) | null = null;
  /** How often a machine known to be away is probed. */
  private awayProbeMs = PROBE_EVERY_MS;
  private cached: FleetSnapshot = { machines: [], tailnet: "unknown", everOnTailnet: false, sections: [], projects: [], pinned: [], listVersion: 0, interrupted: [], loading: false, joined: [], wanting: [] };
  private joined: JoinedNotice[] = [];
  private wantingBy = new Map<string, WantingNotice[]>();
  private wantingDismissed = new Set<string>();
  private joining = new Set<string>();
  private listVersion = 0;
  private liveListeners = new Set<(machineId: string) => void>();

  /**
   * `probe` asks who answers at an address, `makeHub` opens a machine's hub; tests replace them. `offline` is the
   * phone's copy of what it has shown, so it opens again without the machine.
   */
  constructor(
    private store: MachinesStore,
    private probe: (machineId: string) => Probe = probeFor,
    private makeHub: (...args: ConstructorParameters<typeof MachineHub>) => MachineHub = (...args) => new MachineHub(...args),
    private roster: Roster = new Roster({ get: async () => null, set: async () => {}, remove: async () => {} }),
    private offline?: OfflineStore,
  ) {
    store.subscribe(() => this.sync());
    this.sync();
  }

  /** Make the connections match the paired machines. */
  private sync() {
    const paired = this.store.all();
    for (const [id, conn] of this.conns) {
      const now = paired.find((m) => m.machineId === id);
      // A new address in use or a new order keeps the connection: only pairing again (a new key) starts over.
      if (now && now.token === conn.machine.token) {
        conn.machine = now;
        continue;
      }
      this.drop(conn);
      this.conns.delete(id);
    }
    for (const machine of paired) if (!this.conns.has(machine.machineId)) this.conns.set(machine.machineId, this.connect(machine));
    // Pairing a machine by hand again undoes removing it from this phone.
    for (const machine of paired) if (!machine.via) void this.roster.undecline(machine.machineId);
    this.publish();
  }

  private connect(machine: Machine): Conn {
    const route = { baseUrl: machine.baseUrl, token: machine.token };
    const conn: Conn = {
      machine,
      route,
      items: [],
      projects: null,
      loaded: false,
      fetchTimer: null,
      recheckTimer: null,
      picking: null,
      moving: false,
      offlineSince: null,
      away: false,
      probing: false,
      awayTimer: null,
      outcomes: {},
      outcomesAt: null,
      home: null,
      data: new MachineData(() => this.conns.get(machine.machineId)?.api),
      api: machineApi(route, () => conn.hub.markSignedOut(), () => this.pick(conn)),
      // Each time it's (back) up: read the list, learn the addresses, and look for a better one (the phone may have
      // joined another network while it was in the background).
      hub: this.makeHub(route, (state) => {
        // The time the connection went down, kept until it is up again.
        if (state === "connected") {
          conn.offlineSince = null;
          conn.away = false;
          this.stopAwayProbes(conn);
        } else if (state === "offline" && conn.offlineSince === null) conn.offlineSince = Date.now();
        // Being made again (the app back in front, or the connection lost): a quick probe says whether the machine is
        // there at all. SignalR's own tries can hang for as long as the network stays silent.
        if ((state === "connecting" || state === "reconnecting") && !conn.away) this.probeWhileConnecting(conn);
        this.publish();
      }, () => {
        for (const listener of this.liveListeners) listener(machine.machineId);
        void this.refetch(conn);
        conn.data.refreshAll();
        void this.learn(conn).then(() => this.tryBetter(conn));
        void this.joinFleet(conn);
      }, async () => void (await this.pick(conn))),
    };
    conn.hub.subscribeSessions((event) => {
      const next = applySessionsEvent(conn.items, event);
      if (next.list !== conn.items) {
        conn.items = next.list;
        this.publish();
      }
      if (next.refetch) this.refetchSoon(conn);
    });
    // The list as the phone last saw it, until the machine answers.
    void this.offline?.readList(machine.machineId).then((saved) => {
      if (!saved || conn.loaded || conn.items.length > 0 || this.conns.get(machine.machineId) !== conn) return;
      conn.items = saved.items;
      conn.projects = saved.projects;
      this.publish();
    });
    if (this.running) this.resume(conn);
    return conn;
  }

  private resume(conn: Conn) {
    conn.hub.start();
    if (!conn.recheckTimer) conn.recheckTimer = setInterval(() => void this.recheck(conn), RECHECK_MS);
  }

  private pause(conn: Conn) {
    if (conn.recheckTimer) clearInterval(conn.recheckTimer);
    conn.recheckTimer = null;
    this.stopAwayProbes(conn);
    void conn.hub.stop();
  }

  private drop(conn: Conn) {
    if (conn.fetchTimer) clearTimeout(conn.fetchTimer);
    this.pause(conn);
  }

  // ─── Addresses ────────────────────────────────────────────────────────────

  private addressesOf(conn: Conn): MachineAddress[] {
    return conn.machine.addresses ?? seedAddresses(conn.route.baseUrl);
  }

  private remember(conn: Conn, outcomes: Record<string, ProbeOutcome>) {
    if (Object.keys(outcomes).length === 0) return;
    conn.outcomes = { ...conn.outcomes, ...outcomes };
    conn.outcomesAt = new Date();
    this.publish();
  }

  /** Makes `url` the address in use for the api and the hub's next connect, and remembers it for next time. */
  private async use(conn: Conn, url: string) {
    conn.route.baseUrl = url;
    this.publish();
    await this.store.update(conn.machine.machineId, { baseUrl: url });
  }

  /**
   * Picks the address to connect on: the one in use when it answers as this machine, else the first in the order
   * that does. One pick per machine at a time; callers that ask meanwhile share it. True when it moved.
   */
  pick(conn: Conn): Promise<boolean> {
    const addresses = this.addressesOf(conn);
    if (addresses.filter((a) => canUse(a.url)).length < 2) return Promise.resolve(false);
    if (conn.picking) return conn.picking;
    conn.picking = (async () => {
      const before = conn.route.baseUrl;
      const picked = await pickAddress(addresses, before, this.probe(conn.machine.machineId));
      this.remember(conn, picked.outcomes);
      if (picked.url === before || conn.route.baseUrl !== before) return false;
      await this.use(conn, picked.url);
      return true;
    })().finally(() => (conn.picking = null));
    return conn.picking;
  }

  /**
   * Moves to a better address that answers again, once the hub's connection there is up (see `MachineHub.moveTo`);
   * a better address that won't hold one leaves the working connection alone.
   */
  async tryBetter(conn: Conn): Promise<void> {
    const addresses = this.addressesOf(conn);
    if (conn.moving || conn.picking || conn.hub.state !== "connected" || isBest(addresses, conn.route.baseUrl)) return;
    conn.moving = true;
    try {
      const before = conn.route.baseUrl;
      const { winner, outcomes } = await betterAddress(addresses, before, this.probe(conn.machine.machineId));
      this.remember(conn, outcomes);
      if (!winner || conn.route.baseUrl !== before) return;
      if (await conn.hub.moveTo(winner)) await this.use(conn, winner);
    } finally {
      conn.moving = false;
    }
  }

  /**
   * Learns where the machine answers now (it reports its addresses itself), and the owner's order from home when the
   * phone is paired with that too.
   */
  async learn(conn: Conn): Promise<void> {
    const id = conn.machine.machineId;
    const reported = await conn.api.machine().then((m) => m.addresses?.map((a) => a.url) ?? null, () => null);
    let home: Conn["home"] = null;
    for (const other of this.conns.values()) {
      if (other === conn || other.hub.state !== "connected") continue;
      const listed = await other.api.machines().then((r) => r.machines.find((m) => m.id === id), () => undefined);
      if (!listed?.addresses?.length) continue;
      home = { machineId: other.machine.machineId, order: listed.addresses.map((a) => a.url) };
      break;
    }
    conn.home = home;

    // From the list as it is now: the owner may have reordered it while the reads were out.
    const current = this.addressesOf(conn);
    let addresses = reported ? learnAddresses(current, reported, conn.route.baseUrl) : current;
    if (home && !conn.machine.ownOrder) addresses = adoptOrder(addresses, home.order);
    if (JSON.stringify(addresses) !== JSON.stringify(current)) {
      await this.store.update(id, { addresses });
      this.publish();
    }
  }

  private async recheck(conn: Conn) {
    if (conn.hub.state !== "connected") return;
    await this.learn(conn);
    await this.tryBetter(conn);
    await this.joinFleet(conn);
  }

  // ─── Your Fleet (Labs) ────────────────────────────────────────────────────

  /**
   * At a machine the phone paired with, asks it for the phone's own key on every other machine in
   * its list, so each is reached directly and none has to be paired. A machine that is new to the list since the last
   * time is announced (`joined`). One pass per machine at a time. A key this machine gave out that the other machine
   * turned away is asked for again.
   */
  async joinFleet(conn: Conn): Promise<void> {
    const home = conn.machine;
    if (home.via || conn.hub.state !== "connected" || this.joining.has(home.machineId)) return;
    this.joining.add(home.machineId);
    try {
      const { machines: listed } = await conn.api.machines();
      await this.lookForWaiting(conn, listed.map((m) => m.id));
      const fresh = await this.roster.see([home.machineId, ...listed.map((m) => m.id)]);
      const declined = await this.roster.declined();
      const paired = this.store.all();
      const wanted = [
        ...machinesToJoin(listed, paired, home.machineId, declined),
        ...listed.filter((m) => paired.some((p) => p.machineId === m.id && p.via === home.machineId) && this.conns.get(m.id)?.hub.state === "signed-out"),
      ];
      for (const machine of wanted) {
        try {
          const made = machineFromGrant(machine, await conn.api.deviceGrant(machine.id), home.machineId, Date.now());
          if (!made) continue;
          await this.store.add(made);
          await this.roster.joined(made.machineId);
          if (fresh.has(machine.id)) {
            this.joined = [{ machineId: made.machineId, machineName: made.machineName, at: Date.now() }, ...this.joined.filter((j) => j.machineId !== made.machineId)];
            this.publish();
          }
        } catch {
          // This one is away or refused; the next pass asks again.
        }
      }
    } catch {
      // Home didn't answer; the next pass asks again.
    } finally {
      this.joining.delete(home.machineId);
    }
  }

  /** Asks home who is waiting to join. One it already lists, or that this phone already holds, isn't. */
  private async lookForWaiting(conn: Conn, listedIds: string[]) {
    const waiting = await conn.api.found().then((r) => r.machines).catch(() => []);
    const known = new Set([conn.machine.machineId, ...listedIds, ...this.store.all().map((m) => m.machineId)]);
    this.wantingBy.set(conn.machine.machineId, waiting.filter((m) => !known.has(m.machineId)).map((m) => ({ machineId: m.machineId, machineName: m.name })));
    this.publish();
  }

  dismissWanting(machineId: string) {
    this.wantingDismissed.add(machineId);
    this.publish();
  }

  dismissJoined(machineId?: string) {
    this.joined = machineId ? this.joined.filter((j) => j.machineId !== machineId) : [];
    this.publish();
  }

  /** The person removed a machine from this phone. One it got a key for through Your Fleet isn't asked for again. */
  async forget(machineId: string): Promise<void> {
    if (this.store.get(machineId)?.via) await this.roster.decline(machineId);
    await this.store.remove(machineId);
    await this.offline?.forgetMachine(machineId);
    this.dismissJoined(machineId);
  }

  /**
   * Puts a machine's addresses in the owner's order: kept on the phone, and saved on its home too when the phone is
   * paired with that and home takes it. Throws when the list changed meanwhile.
   */
  async reorder(machineId: string, urls: string[]): Promise<void> {
    const conn = this.conns.get(machineId);
    if (!conn) return;
    const addresses = reorderAddresses(this.addressesOf(conn), urls);
    if (!addresses) throw new Error("The addresses changed meanwhile. Try again.");
    let savedOnHome = false;
    const home = conn.home && this.conns.get(conn.home.machineId);
    if (conn.home && home) {
      const order = orderForHome(addresses, conn.home.order);
      savedOnHome = await home.api.reorderAddresses(machineId, order).then(() => true, () => false);
      if (savedOnHome) conn.home = { ...conn.home, order };
    }
    // Home's order would put it back on the next read when home didn't take it.
    await this.store.update(machineId, { addresses, ownOrder: !savedOnHome });
    this.publish();
    void this.tryBetter(conn);
  }

  private refetchSoon(conn: Conn) {
    if (conn.fetchTimer) return;
    conn.fetchTimer = setTimeout(() => {
      conn.fetchTimer = null;
      void this.refetch(conn);
    }, 400);
  }

  async refetch(conn: Conn): Promise<void> {
    const [items, projects] = await Promise.all([
      // A 401 already marked the machine signed out; otherwise the list stays as it was.
      Promise.resolve().then(() => conn.api.sessions()).catch(() => null),
      // Without its projects the rows still group by the names the sessions carry.
      Promise.resolve().then(() => conn.api.projects()).catch(() => null),
    ]);
    if (items) conn.items = items;
    if (projects) conn.projects = projects;
    // A project's older sessions are read when the list is: on a reconnect, coming back to the app, a pull to refresh.
    conn.data.projectSessions.refreshAll();
    conn.loaded = true;
    this.listVersion += 1;
    this.publish();
  }

  /** Read every machine's lists again: after this phone made a session or a project, before its event lands. */
  async refresh(): Promise<void> {
    await Promise.all([...this.conns.values()].map((conn) => this.refetch(conn)));
  }

  /** Read one machine's lists again: after this phone made a project there. Another machine being away doesn't hold it. */
  async refreshMachine(machineId: string): Promise<void> {
    const conn = this.conns.get(machineId);
    if (conn) await this.refetch(conn);
  }

  /** Whether the sockets are running: false between the app going to the background and coming back. */
  get isForeground(): boolean {
    return this.foreground;
  }

  /** The sockets run while the app is in front and the phone has a network. */
  private get running(): boolean {
    return this.foreground && this.network;
  }

  /**
   * The OS says the phone has a network (or hasn't). Gone: every machine is unreachable at once, so sends on their way
   * are called off and new ones wait, and the sockets stop trying until it's back. Back: they connect again at once,
   * without waiting out their retry pauses.
   */
  setNetwork(online: boolean) {
    if (online === this.network) return;
    this.network = online;
    for (const conn of this.conns.values()) {
      if (this.running) {
        this.resume(conn);
        void this.refetch(conn);
      } else {
        this.pause(conn);
      }
    }
    this.publish();
  }

  /** The app moved to the background (stop the sockets) or came back (start them, read the lists again). */
  setForeground(foreground: boolean) {
    this.foreground = foreground;
    for (const conn of this.conns.values()) {
      if (this.running) {
        this.resume(conn);
        void this.refetch(conn);
      } else {
        this.pause(conn);
      }
    }
    // In the background the system may end the app without a word: what's waiting to be saved is written now.
    if (!foreground) void this.offline?.flush();
  }

  /** Called each time a machine's connection is (back) up. */
  onMachineLive(listener: (machineId: string) => void): () => void {
    this.liveListeners.add(listener);
    return () => this.liveListeners.delete(listener);
  }

  /** Whether the machine's connection is up: what the phone sends waits until it is. */
  isConnected(machineId: string): boolean {
    return this.network && this.conns.get(machineId)?.hub.state === "connected";
  }

  /**
   * A signal for one send to the machine, aborted when it can't be reached (see reach-core): no network, its
   * connection gone, or, hearing nothing from it while the send waits, a probe that gets no answer.
   */
  whileConnected(machineId: string): { signal: AbortSignal; done: () => void } {
    const conn = this.conns.get(machineId);
    return whileConnected({
      connected: () => this.isConnected(machineId),
      subscribe: this.subscribe,
      probe: conn ? () => conn.api.ping() : undefined,
      lastHeard: () => conn?.hub.lastHeard ?? 0,
      onUnreachable: () => this.markUnreachable(machineId),
    });
  }

  /**
   * A probe found the machine gone while its connection still looked up (Wi-Fi up, machine away: the socket takes half
   * a minute to notice). The connection starts over, so the machine reads as away now, and comes back when it answers.
   */
  markUnreachable(machineId: string) {
    const conn = this.conns.get(machineId);
    if (!conn || conn.hub.state !== "connected") return;
    this.markAway(conn);
    // Not stop-then-start: stopping a connection whose connect hangs never finishes, and the hub stayed stopped.
    if (this.running) conn.hub.restart();
  }

  private markAway(conn: Conn) {
    conn.away = true;
    if (conn.offlineSince === null) conn.offlineSince = Date.now();
    // The OS may never say the way is back (a VPN up throughout): the machine is asked every few seconds.
    if (!conn.awayTimer) conn.awayTimer = setInterval(() => { if (this.running) this.probeMachine(conn); }, this.awayProbeMs);
    this.publish();
  }

  private stopAwayProbes(conn: Conn) {
    if (conn.awayTimer) clearInterval(conn.awayTimer);
    conn.awayTimer = null;
  }

  /** While the connection is being made: no answer from the machine means it's away, whatever the connection says. */
  private probeWhileConnecting(conn: Conn) {
    this.probeMachine(conn);
  }

  /**
   * Asks the machine if it's there, now. No answer: with its connection up, the connection starts over
   * (markUnreachable, which calls off sends on their way); while it's being made, the machine reads away.
   */
  private probeMachine(conn: Conn) {
    if (conn.probing) return;
    conn.probing = true;
    void conn.api.ping().then((there) => {
      conn.probing = false;
      if (this.conns.get(conn.machine.machineId) !== conn) return;
      const state = conn.hub.state;
      // It answers: connect now, without waiting out a retry pause or a connect hanging since the network went.
      if (there) {
        if (state !== "connected" && this.running) conn.hub.reconnectNow();
        return;
      }
      if (state === "connected") this.markUnreachable(conn.machine.machineId);
      else if (!conn.away && (state === "connecting" || state === "reconnecting")) this.markAway(conn);
    });
  }

  /**
   * What the OS says about the phone's network, as it changes or when asked. None at all: every machine is away at
   * once. Anything else may still have cut the way to a machine (a VPN left up in airplane mode reads as connected),
   * so every machine is probed now, instead of waiting for a send or the socket's half-minute timeout.
   */
  networkChanged(state: OsNetworkState | null | undefined) {
    const online = networkOnline(state);
    this.setNetwork(online);
    if (!online || !this.running) return;
    // A machine not connected is tried now (the way may be back); a connected one is probed (the way may be gone).
    for (const conn of this.conns.values()) {
      if (conn.hub.state === "connected") this.probeMachine(conn);
      else conn.hub.reconnectNow();
    }
  }

  /**
   * Asks the OS about the phone's network now (hooks.ts gives the way): at each send and each time the app comes to the
   * front. Some phones tell of the network going late, or never, so the listener alone can't be trusted.
   */
  setNetworkCheck(check: () => Promise<OsNetworkState | null>) {
    this.networkCheck = check;
  }

  recheckNetwork() {
    void this.networkCheck?.().then((state) => { if (state !== null) this.networkChanged(state); }, () => {});
  }

  /** The machine's projects as last read, or null before they have been. */
  projectsOf(machineId: string): readonly ProjectSummary[] | null {
    return this.conns.get(machineId)?.projects ?? null;
  }

  hubFor(machineId: string): MachineHub | undefined {
    return this.conns.get(machineId)?.hub;
  }

  /** Where the machine answers now and the phone's token there, for a socket the api doesn't make (a terminal's). */
  routeOf(machineId: string): { baseUrl: string; token: string } | undefined {
    return this.conns.get(machineId)?.route;
  }

  /** What the app has read from the machine beyond its sessions list. */
  dataOf(machineId: string): MachineData | undefined {
    return this.conns.get(machineId)?.data;
  }

  /** The one store for a session, made on first use and kept (with what it read) while the app runs. */
  sessionStore(machineId: string, sessionId: string): SessionStore {
    const key = `${machineId}\n${sessionId}`;
    let store = this.sessionStores.get(key);
    if (!store) {
      const offline = this.offline;
      const keep = offline && {
        read: () => offline.readSession(machineId, sessionId),
        save: (saved: Parameters<OfflineStore["saveSession"]>[2]) => offline.saveSession(machineId, sessionId, saved),
      };
      store = new SessionStore(sessionId, () => this.conns.get(machineId)?.hub, () => this.conns.get(machineId)?.api, undefined, keep);
      this.sessionStores.set(key, store);
    }
    return store;
  }

  apiFor(machineId: string): MachineApi | undefined {
    return this.conns.get(machineId)?.api;
  }

  /** The machine's newest sessions as the list has them, kept live by the sessions topic. */
  itemsOf(machineId: string): readonly SessionListItem[] {
    return this.conns.get(machineId)?.items ?? [];
  }

  /**
   * The session's activity as the list has it, kept live by the sessions topic. A session's own stream folds
   * `waiting_input` into idle when it starts from a snapshot, so a wait (a question, a pick on a page) is read here.
   */
  activityOf(machineId: string, sessionId: string): string | undefined {
    return this.conns.get(machineId)?.items.find((item) => item.session.id === sessionId)?.activityStatus ?? undefined;
  }

  /** The session's cut-off mark as the list has it, kept live by `session.interrupted`. */
  interruptionOf(machineId: string, sessionId: string): Interruption | null {
    const item = this.conns.get(machineId)?.items.find((i) => i.session.id === sessionId);
    return item ? interruptionOf(item) : null;
  }

  /** Stop all: every machine with sessions Fleet is continuing by itself stops doing so. */
  async stopAutomatic(): Promise<void> {
    const auto = [...this.conns.values()].filter((c) => interruptedEntries([{ machineId: "", machineName: "", items: c.items }]).some((e) => e.interruption.auto));
    await Promise.all(auto.map((c) => c.api.stopAutomatic()));
    await Promise.all(auto.map((c) => this.refetch(c)));
  }

  private publish() {
    const conns = [...this.conns.values()];
    for (const c of conns) if (c.loaded) this.offline?.saveList(c.machine.machineId, { items: c.items, projects: c.projects });
    const views: MachineView[] = conns.map((c) => ({
      machineId: c.machine.machineId,
      machineName: c.machine.machineName,
      baseUrl: c.route.baseUrl,
      addresses: c.outcomesAt ? recordOutcomes(this.addressesOf(c), c.outcomes, c.outcomesAt) : this.addressesOf(c),
      state: c.away && (c.hub.state === "connecting" || c.hub.state === "reconnecting") ? "offline" : c.hub.state,
      offlineSince: c.offlineSince,
    }));
    const tailnet = phoneTailnet(views);
    if (tailnet === "on") void this.store.markTailnetSeen();
    this.cached = {
      tailnet,
      everOnTailnet: this.store.tailnetSeen || tailnet === "on",
      interrupted: interruptedEntries(conns.map((c) => ({ machineId: c.machine.machineId, machineName: c.machine.machineName, items: c.items }))),
      machines: views,
      sections: sectionSessions(conns.map((c) => ({ machineId: c.machine.machineId, machineName: c.machine.machineName, items: c.items }))),
      projects: projectEntries(conns.map((c) => ({ machineId: c.machine.machineId, machineName: c.machine.machineName, items: c.items, projects: c.projects }))),
      pinned: pinnedEntries(conns.map((c) => ({ machineId: c.machine.machineId, machineName: c.machine.machineName, items: c.items }))),
      listVersion: this.listVersion,
      joined: this.joined,
      wanting: [...new Map([...this.wantingBy.values()].flat().filter((w) => !this.wantingDismissed.has(w.machineId)).map((w) => [w.machineId, w])).values()],
      loading: conns.some((c) => !c.loaded && c.hub.state !== "signed-out" && c.hub.state !== "offline"),
    };
    for (const listener of this.listeners) listener();
  }

  subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener);
    return () => this.listeners.delete(listener);
  };

  snapshot = (): FleetSnapshot => this.cached;
}
