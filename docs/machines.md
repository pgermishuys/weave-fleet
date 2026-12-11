# Machines

Fleet can work with sessions on more than one computer, and on your phone (see [phone.md](phone.md)). Every machine runs its own Fleet and keeps its own
sessions, repositories, worktrees, harness installs and provider credentials. A session stays on the machine it
started on. A client (the web app today, native apps later) keeps a list of machines, shows every machine's
sessions, and works in one of them at a time.

This page has two parts: how to make a machine reachable, and the contract a client uses to talk to one.

## Making a machine reachable

A Fleet only listens on `127.0.0.1` (port 6262) by default, so nothing else can reach it. There are two ways to open it up.
Both assume the devices can already reach each other, for example over [Tailscale](https://tailscale.com).

### Listen on the network

```sh
fleet --host 0.0.0.0
```

Bound to anything other than loopback, Fleet asks every request for its access token, its own machine's
included. Open the `/login?token=…` link Fleet prints at startup once, and the browser remembers the sign-in.

On a tailnet, `--host <the machine's 100.x address>` listens only there.

### Behind `tailscale serve` (HTTPS)

```sh
fleet --require-token
tailscale serve --bg --https=443 http://127.0.0.1:6262
```

`tailscale serve` gives the machine a real certificate on `https://<machine>.<tailnet>.ts.net`. HTTPS
certificates have to be switched on for the tailnet (admin console → DNS → HTTPS Certificates). The proxy
connects to Fleet over loopback, so **`--require-token` is required**. Without it a loopback-bound Fleet signs in
every request that arrives over loopback, and through the proxy that means every device on the tailnet. Fleet
also refuses auto sign-in to any loopback request that carries a proxy's forwarding headers, but don't rely on
that alone.

Use HTTPS when the client page is served over HTTPS. A browser won't let an `https://` page call an `http://`
machine.

### The access token

Settings → Machines → **This machine** shows the token and the addresses other devices can use. Fleet keeps the
token next to its database (`fleet.machine.json`, readable only by you), so it survives restarts. **Replace
token** there locks out every device that has the old one.

`WEAVE_FLEET_AUTH_TOKEN` (16 characters or more) fixes the token instead. Then only changing the variable changes
it.

The token is a full grant: whoever has it can do anything the Fleet can, including reading files, running
agents and opening terminals. Treat it like a password.

### Run a node without the web UI

A machine that only does the work, such as a server or a Mac mini under the desk, doesn't need Fleet's web app.
Set it up with one command:

```sh
fleet node up
```

It asks how your other machines should reach this one, keeps the node running in the background and prints a pairing
link. See [Set a machine up with `fleet node up`](#set-a-machine-up-with-fleet-node-up). To run a node in the
foreground instead, for example in a container, start it with the flags:

```sh
fleet node --host 0.0.0.0
```

A node is the same Fleet API, hub and terminals, with two differences:

- **No web app.** A browser at `/` or `/add-machine` gets a short page saying it's a Fleet node and how to add it;
  anything else gets the same as JSON (`{ kind: "fleet-node", message, docs }`). Other pages are `404`.
- **The token on every request**, whatever address it listens on, this machine's own requests included (as
  `--require-token`).

At startup it says to run `fleet node pair` on this machine and paste the link that prints into Settings → Machines →
**Add a machine** in another Fleet; it names the file that holds the master token for scripts. The token is kept next
to its database, as on any Fleet (see [The access token](#the-access-token)). `fleet node` takes `--host`, `--port`, `--data-dir` and `--profile`, like
`fleet`. Behind `tailscale serve`, leave out `--host`.

A node pairs phones too: `fleet node up` and `fleet node pair` print a QR code in the terminal beside the code, and the
phone app scans it. The code carries every address the node can be reached on (Tailscale, the home network, the host
name, and a phone address if one is set), best first, as `urls` in the pairing payload; `url` stays the first, so an
older phone reads that one. The phone tries each address, checks the machine's id there before it sends the code, and
keeps the ones that answer. `POST /api/machine/pairing` takes an optional `baseUrl` (an address of your own, which goes
first); with none it uses what Fleet listens on, and answers `400` when that is loopback only.

### Add a node with a pairing link

You don't have to paste the node's master token. On the node, while it is running:

```sh
fleet node pair
```

It prints one pairing link, `<address>/add-machine#<CODE>`, for example
`http://100.64.90.72:6262/add-machine#K3MQ-9ZDT`. The address keeps its scheme and port; the code sits in the
fragment, so it never reaches a server log. When the node has several reachable addresses, the link uses the first
(tailnet first) and the others are listed under "Also reachable at". When the node only listens on loopback, it says
so and tells you to run `fleet node up` and pick Tailscale or Local network, and prints no link.

In the other Fleet, open Settings → Machines → **Add a machine** and paste the link into **Pairing link**. Fleet looks
at the machine first, without using the code up, and shows its name, system, Fleet version and how it was reached,
with a note on what adding it means: sessions started there run there, this Fleet can run agents, change files and
open terminals on it, and it keeps a key of its own for this Fleet. **Add falcon** adds it. A bare address works too:
a Code field appears. The code works once and expires after 10 minutes. A browser that opens the link lands on the
node's own page, which says to paste it into Fleet instead.

What the other Fleet gets is a token of its own, a device of kind `machine` (named after that Fleet's machine). The
node lists it in `GET /api/machine/devices` and removes it with `DELETE /api/machine/devices/{id}`; the other Fleet
loses access at once and nothing else changes. The master token never leaves the node. Like a phone's token, a
machine token can't manage access (no pairing codes, no device list). `fleet node pair` takes `--port`, `--data-dir`
and `--profile` like `fleet node`: use the ones the node was started with.

With an address typed, the master-token form is still there under **Advanced**.

### Found: a machine that is waiting

While `fleet node pair` (or `fleet node up`, which runs it) has a live code, the machine tells Tailscale and the home network it is waiting. In the Fleet you work from, Settings → Machines → Add a machine opens on **Found**: it lists the waiting machines, with where it saw each one. You check the code and add it; nothing is pasted.

- **What is said.** The machine's id, its name, its port and the first four characters of its code, never anything that adds it. The rest of the code is typed from the terminal, so the machine you add is the one in front of you. Adding goes through the same path as a pasted link (`POST /api/machines/pair`).
- **Tailscale.** Fleet asks `tailscale status --json` (the reader `MachineCandidates` uses too) and asks each online peer, on Fleet's port, `GET /api/pairing/waiting`.
- **Home network.** A one-second UDP broadcast on port 6263 while the code is live (`FLEET_FOUND_PORT` changes it). It is a plain datagram, not mDNS: nothing to install and no admin rights on Windows, macOS or Linux, and no clash with the system's own mDNS responder on port 5353. Fleet listens only while Found is open, and asks only the address that sent it (this computer, the home network or Tailscale) and only believes it when that address answers with the same machine id.
- **Stops.** When the code is used or runs out.
- **"atlas wants to join your Fleet".** Every connected screen looks every 20 seconds (`GET /api/machines/found`, which a paired phone or signed-in screen may read; only the owner adds). The desktop app and browsers show a notice with an Add button that opens Add a machine → Found, where the code is checked. The native phone app shows the same line as a banner on the Sessions screen, asked for from the machine it is paired with. Nothing is pushed: Fleet has no native push sender, so a screen that isn't open doesn't hear.
- **The desktop app's first run.** The window looks once for a machine that is waiting. If it finds one it shows "Found your Fleet" with the same code check, and after joining asks "Where should new sessions run?". If nothing is waiting it shows nothing and doesn't look again; Add a machine → Found is always there.

### On a new server: `install.sh --join`

Settings → Machines → Add a machine → **On a new server** gives one line to paste on a server that has no Fleet yet (in a terminal or a cloud server's start-up script):

```sh
curl -fsSL https://github.com/pgermishuys/weave-fleet/releases/latest/download/install.sh | sh -s -- --join 'http://100.64.0.2:6262,http://192.168.1.20:6262#J8RT-4WXN'
```

- **The line.** The machine you're on makes a join code (`POST /api/machines/join-code`, owner only) and the line carries every address that machine can be reached at, like a pairing code does. The code works once and for 30 minutes, lives in memory only and is stored hashed. The tab counts down, offers a new code when it runs out, and closes with "Added atlas" when a machine joins.
- **On the server.** `install.sh` installs Fleet, runs `fleet node up --yes` (a machine with no screen, kept running as a service) and then `fleet node join '<line>'`, printing each step. `--yes` picks Tailscale when it is on, else "only over SSH", which no other machine can reach: join then says so and to run `fleet node up --lan` first.
- **Joining.** `fleet node join` asks the machine running here (`POST /api/machine/join`, with its own token over loopback). That machine makes a pairing code of its own and sends it with the join code to the Fleet (`POST /api/pairing/join`, rate limited like pairing). The Fleet uses the join code up first, then adds the machine the way Add a machine does, with a key the new machine made for it. The master tokens never cross the network. The Fleet then introduces the new machine to every other machine (see above). A Fleet on an older build keeps no list, so it lists the new machine only itself, and `join` says so.
- **Errors.** A code that expired, was used, or never existed gives "This join code has expired or was already used. Make a new one in Add a machine → On a new server." A new machine the Fleet can't reach back says so, and the code is used up.
- **Windows.** `fleet node join` is in `launcher.cmd` too; `install.sh` is Linux and macOS only.

### Set a machine up from here (over SSH)

No command on the other machine: if you can `ssh` to it, Fleet sets it up. Settings → Machines → **Add a machine** →
**Set it up from here**. It is the first card when Fleet sees at least one machine, and sits next to **Paste a pairing
link**.

The list holds the hosts in `~/.ssh/config` on the machine running Fleet (wildcard entries are skipped) and the online
peers of `tailscale status --json`, when `tailscale` is installed (`FLEET_TAILSCALE_EXECUTABLE` picks another one). A
host that is in both is one row. Machines already added are left out. Nothing is scanned: each shown row (the first eight
matching the search) is looked at once, three at a time, with one short `ssh` that prints the operating system and the
Fleet version. The row then says "SSH works · no Fleet yet", "Fleet 0.65.2" or "can't log in over SSH". Type
`user@host[:port]` in the search to set up a machine that isn't listed. A Windows peer is not looked at.

Fleet runs your own `ssh`, so your keys, agent and `StrictHostKeyChecking` apply. It always uses `BatchMode=yes`: it
never asks for a password and never trusts an unknown host key on its own (run `ssh host` once to accept it). **Set up**
(no Fleet yet) and **Add** (Fleet is there) show four steps, live, and **Show the commands** lists exactly what runs:

1. **Log in over SSH**: the look above.
2. **Install Fleet**: skipped when Fleet is there. Otherwise the install command from the [README](../README.md#install),
   up to 3 minutes. Linux and macOS only; no sudo, no prompts.
3. **Start it in the background**: when no node answers, `fleet node install-service` starts a background service named
   `fleet-node` (a systemd user service on Linux, a LaunchAgent on macOS) that listens on `127.0.0.1` only, so it opens no
   port and leaves other services alone (see [Keep a node running](#keep-a-node-running); `fleet node uninstall-service`
   removes it). Fleet waits up to 30 seconds for the node to answer.
4. **Pair and add the machine**: `fleet node pair --json` on the node through SSH gives a one-time code (`code`,
   `machineName`, `addresses`, `link`); Fleet opens a tunnel, `ssh -N -L 127.0.0.1:<free port>:127.0.0.1:6262 host`, uses
   `http://127.0.0.1:<port>` as the machine's address and redeems the code through it, exactly like a pairing link.

It installs Fleet only, never a harness: set OpenCode, Claude Code and the rest up there the way you would anywhere. The
set-up runs on the server, so closing the dialog doesn't stop it. A failure names the step that broke, with the same
panel as every other machine failure (`ssh-key-rejected`, `ssh-host-key`, `ssh-host-key-changed`, `ssh-refused`,
`ssh-timed-out`, `name-not-found`, `ssh-unreachable`, `ssh-missing`, `install-no-curl`, `install-failed`, `install-unsupported`, `service-failed`, `not-starting`). A machine Fleet
can't log in to or can't set up (Windows) offers **Use a link**, which opens the other card with a hint to run
`fleet node up` there.

Fleet keeps the tunnel open: when ssh exits it starts it again after 1 s, doubling up to 30 s. The machine's row says
"Over SSH as user@host" and shows "Tunnel down" while it's down. Removing the machine, or stopping Fleet, ends the
tunnel; on Linux a Fleet that is killed outright also ends it within seconds, and on Windows a Job Object does.
The saved destination (`ssh_destination`, migration 067) brings the tunnel back when Fleet starts, on the same local port
if it's still free. For a node that listens on another port than 6262, start Fleet with `FLEET_SSH_NODE_PORT`;
`FLEET_SSH_EXECUTABLE` picks another `ssh`.

The API (owner only): `GET /api/machines/candidates` lists the rows and the commands; `POST /api/machines/candidates/probe`
with `{"destination": "falcon"}` looks at one; `POST /api/machines/setup` with the same body starts a set-up and answers
`{ id, status, steps, machine, error, diagnosis }`; `GET /api/machines/setup/{id}` reads it again (`status` is `running`,
`done` or `failed`, and a finished set-up is kept for 10 minutes).

### Set a machine up with `fleet node up`

On the machine you want to add, with Fleet installed:

```sh
fleet node up
```

It asks how other machines should reach this one:

| Choice | Listens on | Good for |
|---|---|---|
| **Tailscale** (preselected when `tailscale` is installed and signed in) | Tailscale and the local network (`0.0.0.0`), never a public address | only your devices can reach it; on the same network it still answers when Tailscale is off |
| **Local network** | `0.0.0.0` | anyone on the network can try a code |
| **Only over SSH** | `127.0.0.1` | other machines connect from Settings → Machines → Add a machine → Set it up from here |

Then it installs the background service below with that choice, waits until the machine answers, and prints the
pairing link from `fleet node pair`. Each finished step prints a ✓ line. Run it again to change the choice. When
nothing changes it says the machine is already running, and prints a fresh link.

For scripts, give the choice as a flag, so nothing is asked: `--tailscale`, `--lan` or `--ssh-only`. `--yes` also
doesn't ask: it keeps what is set up, else uses Tailscale when it is up, else `--ssh-only`. Without a terminal and
without one of these, `fleet node up` exits with an error. `--port`, `--data-dir` and `--profile` work as in
`fleet node`; `--host` doesn't, because the choice sets it. On Linux and macOS it writes the service and on Windows the
scheduled task, as `fleet node install-service` does, which stays the way to pass any other `--host`.

With **Tailscale** the node also passes `--private-networks` (`Fleet__PrivateNetworksOnly=true`): it drops, without
an answer, any request that arrives on one of its public addresses, and answers only on loopback, the private ranges
(10/8, 172.16/12, 192.168/16), link-local, Tailscale's 100.64/10 and IPv6 unique-local. An older install that
listened on the tailnet address alone is still shown as Tailscale and moves to this when you run `fleet node up` again.

### One machine, several addresses

A machine is reached at whichever of its addresses answers. Fleet keeps a list for each one: the address it was added
with, and the ones the machine reports itself in `GET /api/machine` (`addresses`): its Tailscale name and IP, its
local network addresses and its host name. They're learned each time Fleet connects and again every minute, so a new
DHCP lease is picked up on its own and an address the machine no longer has drops away (one you added stays).

The default order is Tailscale first (its name, then its IP), then the local network, then the host name. Tailscale
goes first because it is encrypted; the local network is used when Tailscale doesn't answer. Drag the addresses into
your own order under Settings → Machines; a new address goes in after the last one of its own or an earlier kind, and
one that replaces an old address of the same kind takes its place.

Fleet starts with the address that worked last. When that doesn't answer, it tries the others in order, about 3
seconds each, starting the next before the last gives up. Before any token goes to an address it asks who answers there
with `GET /api/machine/id`, which needs no token and answers `{ id, apiVersion }` for any origin. Only an address where
the machine's own id answers is used, so a device that took over an old address never sees the token; the list shows
it as "Another device". While on a lower address, Fleet looks for a better one every minute (the web app also when the
network comes back or the tab is in front again) and moves only once a connection there is up, then closes the old one.
The home Fleet and each browser tab pick on their own, because they may sit on different networks: `GET /api/machines`
gives each machine's `addresses` with home's last result at each, and `baseUrl` is the one home uses.

The phone app does the same for each machine it's paired with: it learns the addresses from the machine, takes the
order from home when the phone is paired with home too, and picks, probes and moves back the same way (every minute,
and when the app comes back to the front). Its Machines screen says how it's connected and lists the addresses with
arrows to reorder them; a new order is saved on home with the phone's own key (a phone can change the order and
nothing else). The phone pairs over https, and uses plain http only to a machine's Tailscale and home-network
addresses, after its id answers there.

### Keep a node running

`fleet node install-service` keeps the node running: now, when you log in, and after a crash. It takes the same
options as `fleet node`:

```sh
fleet node install-service --host 0.0.0.0
```

| | What it installs | Logs |
|---|---|---|
| Linux | a systemd user service, `fleet-node.service` | `journalctl --user -u fleet-node` |
| macOS | a LaunchAgent, `io.tryweave.fleet-node` | `~/Library/Logs/fleet-node.log` |
| Windows | a scheduled task, **Fleet node**, that starts when you log on | |

- **It runs as you**, so harness sign-ins, git credentials and repositories work as they do in your shell. On
  Linux and macOS it keeps the `PATH` you installed it with. On a Linux machine nobody logs in to, also run
  `loginctl enable-linger "$USER"`, or it stops when you log out.
- **It runs the launcher**, so a staged update applies when the node restarts. A node updates itself when nothing
  is working on it (see [Updating your machines](#updating-your-machines)).
- **It's always called fleet-node.** It never touches a `fleet.service` you run for the full Fleet. Running it again
  updates it.
- **A node needs its own data directory.** If the full Fleet also runs on that machine, add `--profile node`.
  Otherwise the node stops at once, because another Fleet holds the data.
- `--print` shows what it would write and run, and changes nothing.
- `fleet node uninstall-service` stops the node and removes the service. Its data stays.

### Keeping a headless machine up

`deploy/fleet-user.service` is a systemd user unit for a machine without a desktop session:

```sh
cp deploy/fleet-user.service ~/.config/systemd/user/fleet.service
systemctl --user daemon-reload
systemctl --user enable --now fleet.service
loginctl enable-linger "$USER"   # keep it running when you're logged out
```

## Switching machines

Nothing in Fleet reloads to change machine: no blank window, a session on another machine shows in a fraction of a
second, and its row in the sessions list is the one marked open, under its machine's heading. Every machine's heading
looks the same; the session header's machine chip says which machine the open session is on. The machine you're on is
the machine of the session you have open; with none open, the one you last chose with **Work here** in this tab, else
the machine that served the page. A link to a session on another machine opens it in place on that page.

- **Sessions, Settings, Automations, Workflows and Analytics follow the machine you're on.** Each of Settings,
  Automations, Workflows and Analytics has its own machine switch at the top of its menu; picking a machine there
  changes only that view, and each opens on the machine you're on again the next time you visit it. The dashboard and
  the new-session page follow it too.
- **Settings:** Appearance and Machines are marked **This browser**, because they belong to this browser, not to a
  machine. Folders, Harnesses, What agents can do, Skills & tools, Memory, Updates & about and API keys ask the machine
  shown. General and Labs say they come in a later step while another machine is shown, rather than showing the live
  machine's settings as that machine's. On What agents can do, the list of machines this machine may send work to isn't
  shown for another machine yet, and Dream each night doesn't offer to open its automation.
- **Work here** (right-click a machine's heading in the sessions list) and **Work here** on a machine's card in
  Settings → Machines make that machine the one you're on and go to its first page, in place. The composer's "fix the
  harness" link for another machine opens Settings on that machine's Harnesses page, in place. Jobs, Fleet, automation
  runs, the composer and message links open another machine's sessions in place too.
- Other machines are checked every 15 seconds, and their event connections are held open, so a click doesn't wait to
  connect. Turn on **Keep every machine live** in Settings → Labs for live updates instead of the check.
- **Still reloads:** forgetting the machine the page is connected to, and the way back to this computer when that
  machine can't be reached. The page's own connection is to the machine that served it; the other machines are
  reached from it.

## Updating your machines

Every Fleet downloads a new release by itself and switches to it when it restarts. With updates in Machines on,
Settings → Machines shows every machine's version next to whether it can be reached, and you can restart them into
the update. It's Experimental: turn on **Updates in Machines** in Settings → Features.

### What Machines shows

Each machine's card gets a version line: the version it runs, the one it would move to, and where it is: up to date,
downloading, downloaded and when it will switch ("updates itself when its 2 sessions finish"), or went back to its
old version. A machine that can't be reached shows the version it was last seen on. A machine too old to report its
updates says so. The menu on the right of the line is that machine's rule (see [Rules](#rules)).

A line above the cards is about the release: "Fleet 0.59.1 is out" with **What's new**, how many machines have it
downloaded, the rule every machine follows by default, **Check now** (asks every Fleet for a release) and **Update
machines now**. When there's nothing to do it's one quiet line saying every machine that can be reached is on the
latest version, and when it last checked.

A chip at the foot of the session list counts the machines that can update ("↑ 2 machines can update"), or follows a rollout
("Updating machines · 1 of 3"), and opens Settings → Updates & about. The desktop app's own update stays in Settings →
Updates & about, whose Fleet line points to its Machines group when an update is waiting.

### Restarting into an update

- **Restart into 0.59.1** on a machine's card restarts that Fleet into the update it has downloaded. On this machine
  the page reloads when it's back.
- **Update machines now** restarts the other machines that have an update downloaded, one at a time, from this
  Fleet, so it carries on if you close the tab. This machine is never part of it. It skips a machine that can't be
  reached, has nothing newer or can't restart itself. If sessions are working or waiting for your answer, it waits
  for them (up to 30 minutes, then leaves that machine for later). Then it restarts the machine and waits up to 3
  minutes for it to come back on the new version.
- It **stops at the first failure**: a machine that doesn't come back, or that comes back on its old version. The
  machines after it are left alone. While it runs, the release line says which machine it's on and which come
  next, and **Stop after falcon** (the machine it's on) ends it early.

A restart never cuts off work. A Fleet with a session in a turn, including one stopped on a question or a permission
ask, answers `409` and stays up. Prompts that arrive while it counts are turned away, not cut off.

### How a Fleet restarts itself

The Fleet exits with code `85`, and the launcher (`scripts/launcher.sh`, or `launcher.cmd` on Windows) starts itself
again, which applies the staged update first. Any other exit code is passed on as it is. A node service restarts on
any exit, so it comes back the same way.

Restart isn't offered, and the card says why, when:

- it's the desktop app, which installs its own updates;
- it isn't an installed Fleet (for example one run from source);
- it wasn't started by the launcher or a node service. Restart it by hand once; after that it can restart itself.

### Going back

A new version is on trial after it's applied. It has to finish starting (migrations run, listening) within 120
seconds (`FLEET_UPDATE_TRIAL_SECONDS` changes that), and not exit before then. If it doesn't, the launcher puts the
old version back, along with the database files as they were before the new version ran, and starts that. It writes
`update-failed.json` next to the install, with the version it kept, the one that failed and why. The machine's card says the
update didn't start and that the machine went back. A Fleet whose rule restarts it by itself doesn't try that
version again. The note goes when a later version starts.

### Rules

A rule says when a Fleet restarts itself into an update it has downloaded:

| Rule | What it does |
|---|---|
| Ask me first | Waits until you press Restart. |
| When nothing is working | Restarts once no session has worked or waited for you for a minute. It looks every 15 seconds. |
| Only overnight | The same, but only between 02:00 and 05:00 on that machine's clock. |

Until you choose, a node updates when nothing is working and a full Fleet asks. Choose a default for every machine
from **Machines update** on the release line, and give a machine its own rule from the menu on its card. **Update machines now** doesn't
wait for the rule. The desktop app always asks, because you're using it.

The Fleet you're using gives each machine its rule and checks every 30 seconds, so a machine that reports a
different rule gets the right one back. A node keeps its rule next to its database (`<database name>.update.json`),
so it acts on it even when that Fleet is off. After a machine updated itself, the web app tells you once ("falcon
updated to 0.59.1, at 03:12, overnight") for 3 days, with a **What's new** button.

### Who can do it

Only the machine's owner token can restart a Fleet, change its rule or start a rollout. An agent gets `403`, and so
does a paired phone. A hosted Fleet updates itself and has none of this. The other machines are called with the
token this Fleet keeps for each of them.

## When a machine can't be reached

Fleet says which step broke instead of "couldn't reach". Adding or pairing a machine that fails answers `400` with
`{ error, diagnosis }`: `error` is one line (what older clients show), `diagnosis` is
`{ code, headline, steps, try }`. `steps` are six checks in order, each `{ label, state, detail }` with `state` `ok`,
`failed` or `notChecked`: **Name found**, **Machine answers**, **Port answers**, **It's Fleet**, **Version fits**,
**Key accepted**. Steps before the broken one are `ok`, steps after it `notChecked`. Settings → Machines shows the
headline on the machine's card, with the steps under **Details**, and the same under Add a machine. The headlines,
by `code`:

### Can't find falcon
`name-not-found`. Nothing on this network knows the name. Check the address. For a `*.ts.net` name the Try line says to turn on MagicDNS in Tailscale on this machine, or to paste the 100.x
address `fleet node pair` lists under Also reachable at, with the code.

### falcon isn't answering
`not-answering`. Nothing came back in 5 seconds: the machine is off, behind a firewall, or not on your tailnet.

### Can't connect to falcon
`cant-connect`. Another network failure, or a secure connection that couldn't be opened. Use an http address inside
your tailnet, or the machine's `tailscale serve` address.

### Fleet isn't running on falcon
`fleet-not-running`. The connection was refused: the machine is up and Fleet is not. On it, run `fleet node up`.

### falcon isn't Fleet
`not-fleet`. Something answered, but not the way Fleet does. Check the port (Fleet's default is 6262).

### falcon sends you elsewhere
`redirected`. The address redirects; use the address it redirects to.

### Fleet on falcon is too old
`too-old`. It has no `GET /api/machine`. Update Fleet there.

### Fleet on falcon speaks another version
`version-mismatch`. Its machine contract number differs from this Fleet's. Update the older one.

### falcon signs in another way
`unsupported-sign-in`. It uses an identity provider, which machines don't support yet.

### falcon didn't accept the key
`key-rejected`. The token or code was turned away. Run `fleet node pair` on it for a new code, or paste its current
token. The same code shows when this Fleet can't read the token it saved (its keys changed).

### That code has expired
`code-expired`. Pairing codes work once and only for a few minutes. Run `fleet node pair` for a new one.

### Fleet on falcon is too old for pairing links
`no-pairing-links`. It has no pairing route at all, which is different from knowing the route and not the code (that is
**That code has expired**). Update Fleet there, or add it with its master token under Advanced.

### Too many codes tried
`too-many-codes`. The machine paused after wrong codes. Wait a minute.

The headlines for setting a machine up over SSH name **SSH reaches it**, **SSH logs in**, **Fleet installs** or
**Fleet starts** as the broken step, and the set-up card marks **Log in over SSH** or **Install Fleet** as failed:

### Fleet couldn't run ssh
`ssh-missing`. Install OpenSSH and make sure `ssh` is on the PATH of the machine running Fleet.

### SSH doesn't trust falcon yet
`ssh-host-key`. The host key isn't one you have accepted. Run `ssh falcon` once and accept its key. Fleet never trusts
a host key on its own.

### falcon's SSH host key has changed
`ssh-host-key-changed`. The key isn't the one you accepted before. If you expect that (a reinstall), run
`ssh-keygen -R falcon`, then `ssh falcon` once. If you don't expect it, don't connect.

### SSH turned your keys away at falcon
`ssh-key-rejected`. No key you have loaded was accepted. Fleet never asks for a password: load a key in ssh-agent or set
`IdentityFile` for the host in `~/.ssh/config`.

### falcon refuses SSH connections
`ssh-refused`. The machine answered and nothing listens for SSH on that port. Turn on SSH there (Remote Login on a
Mac, the `sshd` service on Linux), or check the port.

### falcon isn't answering on SSH
`ssh-timed-out`. Nothing came back before ssh gave up. Check that the machine is on, on the same network or tailnet,
and that no firewall blocks the SSH port.

### SSH can't reach falcon
`ssh-unreachable`. Any other connection failure; the detail has ssh's own words.

### falcon has no curl
`install-no-curl`. The installer needs `curl`. Install it, or install Fleet there yourself and run `fleet node up`.

### The install on falcon stopped
`install-failed`. The installer failed; the detail has its last lines. Fix what it says, or install Fleet there yourself.

### Fleet can't install itself on falcon
`install-unsupported`. Fleet installs itself over SSH on Linux and macOS only.

### Fleet's service on falcon couldn't start
`service-failed`. Fleet is installed but its background service didn't start. On it, run `fleet node up` in a terminal.

### Fleet on falcon isn't answering
`not-starting`. Fleet is installed and started, but nothing answers on port 6262. Its log says why
(`journalctl --user -u fleet-node`, or `~/Library/Logs/fleet-node.log` on macOS).

Two more headlines come from the browser, not the server. **This page can't call falcon** (`https-page`) shows when
the page is https and the machine's address is http: the browser blocks that call, so use the machine's
`tailscale serve` address. **The SSH tunnel to falcon is down** (`tunnel-down`) shows for a machine added over SSH
whose tunnel isn't up; Fleet opens it again by itself.

While a machine isn't answering, Fleet keeps the last headline for it in memory (not in the database; it starts again
when Fleet restarts) and sends it as `diagnosis` on that machine's entry in `GET /api/machines`. The sidebar shows it
as the tooltip of "unreachable", and the phone's machine row says it instead of "Unreachable". Clients that don't know
the field ignore it.

## Adding a machine to a client

In Fleet: Settings → Machines → **Add a machine**. Paste the machine's URL and its token. Fleet checks both
against `GET /api/machine` before saving them.

The list lives on the machine that served the page (`/api/machines`, below), so every browser on it, and its paired
phones, see the same machines. A browser that kept its own list before copies it there once.

The sidebar lists every machine's sessions, grouped by machine. The machine you're working in is live: its
conversations stream, and diffs, files, terminals, Settings, Automations, Workflows and Analytics belong to it.
Clicking a session on another machine opens it where you are, without a reload, and makes that machine the one you're
on. Its conversation, Changes, Files and terminals come from its own machine, over that machine's connection with its
token. Other machines' rows refresh every 15 seconds. A machine that stops answering keeps its last rows, dimmed and
marked unreachable, and shows "not answering" on its sessions (row, header and conversation) rather than a Working that
never ends. If it's the one you're working in, its header turns red, and a reload offers the way back to this machine.

With **Keep every machine live** on (Settings → Labs), every machine's rows update as they change instead. **Work
here** (right-click a machine's heading) makes a machine the one you're on. Another machine's rows offer **Copy
path**, not Open in: the folder is on that machine. Its projects work as this machine's do: the **+** on a project
starts a session on that machine in that project, and right-clicking a project renames, moves or deletes it there.

An automation can run on another machine in the list: pick it with the Machine chip under the automation's box. The
automation, its schedule and its runs stay on the machine that holds it. Each run starts its session (or workflow run)
on the other machine through that machine's own API, with the token kept for it: `POST /api/sessions`,
`POST /api/sessions/{id}/prompt` or `POST /api/workflows/runs`, the same bodies the web app sends. If that machine
doesn't answer, or turns the token away, the run is skipped and says why. It isn't retried or moved elsewhere.

## The client contract

This is what any client relies on. The web app is one client. A native app would speak the same contract.

### Identity: `GET /api/machine`

```json
{
  "id": "4f6c2d1e9b7a4c3d8e2f1a0b9c8d7e6f",
  "name": "hangar",
  "hostName": "hangar",
  "os": "linux",
  "version": "0.36.0",
  "apiVersion": 1,
  "authMode": "token",
  "remoteReachable": true,
  "requiresToken": true,
  "webApp": true,
  "publicUrl": "https://hangar.tail9c2e.ts.net",
  "capabilities": {
    "harnesses": [
      { "type": "opencode", "name": "OpenCode", "available": true, "enabled": true, "version": "1.18.32", "permissionLevel": "edits" },
      { "type": "claude-code", "name": "Claude Code", "available": false, "enabled": false, "version": null, "permissionLevel": "ask" }
    ],
    "sessions": { "working": 2, "needsYou": 1 },
    "peerMessages": true,
    "permissionLevel": "edits"
  },
  "update": {
    "status": "staged",
    "latestVersion": "0.37.0",
    "stagedVersion": "0.37.0",
    "checkedAt": "2026-10-20T08:00:00.0000000+00:00",
    "canRestart": true,
    "restartUnavailableReason": null,
    "rolledBack": null,
    "rule": "idle",
    "ruleSource": "set",
    "lastUpdate": { "from": "0.36.0", "to": "0.37.0", "at": "2026-10-19T03:12:00.0000000+00:00", "trigger": "overnight" }
  }
}
```

- `id` never changes: not on restart, port change or rename. Key everything about a machine by it, not by its
  URL. The same machine can move address.
- `apiVersion` is the version of this contract. It goes up when a client talking to another machine would
  break. Adding a field doesn't bump it. A client should refuse a machine whose `apiVersion` it doesn't know,
  rather than half-work.
- `authMode` is `token` (local mode: present the access token) or `sign-in` (a hosted Fleet with an identity
  provider, which this contract doesn't cover yet).

- `webApp` says whether the machine serves the web app at its own address. A node (`fleet node`) doesn't, so a
  client doesn't send anyone to its pages; its sessions open from a Fleet that has it in its list. Fleets before it
  leave it out, and they serve the web app.
- `publicUrl` is the address phones should use for the machine, when someone saved one (null otherwise). Pairing
  puts it in the QR code.
- `capabilities` says what the machine can run and how busy it is. Fleets before it leave it out; the `machine` in a
  pairing answer has it `null`.
  - `harnesses`: each harness the machine knows, as it last checked them. `available` means installed and working
    there, `enabled` that its user hasn't turned it off (every harness is on until they do); a new session can use
    one only when both are true. `null` until the machine has checked once. Reading `/api/machine` never starts a
    check, so a harness installed since shows up after something on that machine asks for the harness list again.
  - `sessions`: how many of the caller's sessions there are `working` (in a turn) or `needsYou` (stopped on a
    question or a permission ask). Top-level sessions only, counted as the session list shows them.
  - `permissionLevel`: what agents there may do without asking (Settings → Permissions: `ask`, `edits` or `all`),
    for a harness with no level of its own; each harness's `permissionLevel` is its own, or this. Work another machine
    sends there runs under it. Fleets before it leave both out.
  - `peerMessages`: whether the machine takes messages from sessions on other machines
    ([`/api/machine/peer`](#sessions-on-other-machines-apimachinepeer)). `true` in local mode. Fleets before it
    leave it out, and don't.

- `update` is where the machine is with updating itself (only `GET` fills it in; Fleets before it leave it out).
  Adding it didn't bump `apiVersion`.
  - `status`: `unknown`, `uptodate`, `available`, `downloading`, `staged`, `error` or `managed` (the desktop app
    updates it). `latestVersion`, `stagedVersion` (downloaded, waiting for a restart) and `checkedAt` come with it.
  - `canRestart` says whether it can restart itself into a staged update; `restartUnavailableReason` says why not.
    Fleets that predate restarting leave both out.
  - `rolledBack`: `{ from, to, reason, at }` for an update that didn't start and was undone, until a later one starts.
  - `rule`: `ask`, `idle` or `overnight`. `ruleSource` is `set` when someone gave it one, `default` otherwise.
  - `lastUpdate`: `{ from, to, at, trigger }` for the update it last restarted into, kept until the next.
    `trigger` is `manual`, `rollout`, `idle` or `overnight`.

  Local mode, owner only: `POST /api/update/apply` restarts into the staged update (`202`, or `409` when nothing is
  staged, a session is working or waiting for you, or it can't restart itself), `PUT /api/update/rule` with
  `{ "rule": "ask" | "idle" | "overnight" | null }`, and `POST`, `GET` and `DELETE /api/update/rollout` for a rollout.
  An agent or a device token gets `403`.

`PUT /api/machine` with `{ "name": "…", "publicUrl": "…" }` changes either for every client (local mode only, owner
only: `403` for a device token or an agent). A
field left out stays as it is; an empty name goes back to the host name, an empty `publicUrl` clears it.

### Authentication

Present the token as `Authorization: Bearer <token>` on every HTTP request.

A browser `WebSocket` and `EventSource` can't set headers. On those, and only on those, pass the token as
`?access_token=<token>`: on `/hubs/*` and on WebSocket upgrades. Anywhere else a token in the query is ignored,
so it never has to sit in a URL that ends up in logs or history.

A wrong token is always a `401`. It never falls back to another way of signing in.

There are two kinds of token, and clients treat both as opaque strings:

- **The machine token**: one per machine, full rights (see [The access token](#the-access-token)).
- **Device tokens**: one per paired device (a phone), made by [pairing](#pairing-and-devices). A device token can do
  everything the machine token can (start sessions, steer, answer asks, `!` commands, `/btw`) **except** manage
  access: it can't read or replace the machine token, pair or remove devices, or change the machine list (`403`).
  Only a hash of its secret is stored; it stops working when the device is removed, or after 30 days without use
  (each use moves that forward).

A browser signed in with a device token (pairing, or `/auth/token-login`) gets a sign-in cookie that carries the
device's rights and stops working when the device does. Agents calling back into Fleet never have owner rights.

Clients that aren't browsers (native apps, CLIs) should use the header everywhere, including on WebSocket
upgrades.

### Cross-origin requests (browsers only)

A request that presents the token may come from any origin: Fleet answers the CORS preflight and the request
itself with `Access-Control-Allow-Origin` set to the caller's origin. Credentials are never allowed
cross-origin, so send `credentials: "omit"`. The token is the whole credential. A request without a token gets
no CORS headers from another origin.

The CORS rules are the same for device tokens: a request presenting any token may come from any origin, never with
credentials.

### Access: `GET /api/machine/access`, `POST /api/machine/access/token`

Local mode only, owner only (`403` for a device token). Returns the token, where it comes from (`saved`, `environment`, `ephemeral`), the bind
address, and `addresses`, the URLs another device might use (tailnet first, then LAN, then host name).
`POST …/token` replaces the token and returns the same shape. It returns `409` when `WEAVE_FLEET_AUTH_TOKEN`
fixes the token.

### Pairing and devices

Local mode only.

- `POST /api/machine/pairing` (owner) with `{ "baseUrl": "https://hangar.tail9c2e.ts.net" }` makes a one-time code:
  `{ secret, manualCode, expiresAt, url, payload }`. `url` is what the QR code shows:
  `<baseUrl>/pair#p=<base64url(payload)>`, and `payload` is version 1 of what any client reads from it:
  `{ "v": 1, "machineId", "machineName", "url", "secret" }`. `manualCode` is the same code to type (`XXXX-XXXX`,
  Crockford base32). A code works once, for 10 minutes; at most 5 are live; codes live in memory, so a restart
  forgets them. A node (`fleet node`) returns `409`: it doesn't serve the page the link opens.
- `POST /api/pairing/preview` (anyone) with `{ "secret" }` or `{ "manualCode" }`: `{ machineId, machineName, os,
  expiresAt, version }` (`version` is missing from a Fleet older than the link), or `404` when the code is unknown, used or expired. Doesn't use the code up.
- `POST /api/pairing/redeem` (anyone) with the code and `{ "deviceName", "platform" }` (`ios`, `android`, `other`;
  a name of 1–60 characters): `{ deviceId, token, machine }`, where `machine` is the `GET /api/machine` shape. It also
  signs the browser in with a device cookie. `404` for a used or expired code; a bad name doesn't use the code up.
  `/api/pairing/*` takes 10 requests a minute in all, and typed codes 5 a minute. `"kind": "machine"` (another
  Fleet redeeming) makes a device of kind `machine` and sets no cookie; any other kind is `400`.
- `POST /api/machine/pairing/code` (owner): `{ manualCode, expiresAt, machineId, machineName, addresses, link }`, a code for
  another Fleet to redeem. `link` is the pairing link for the first address (null when there is none). Works on a node
  too (`fleet node pair` calls it).
- `POST /api/machines/pair/preview` (owner) with `{ baseUrl, code }`: this Fleet previews the code at that address
  without using it up and returns `{ machineId, name, os, version, baseUrl }`; `400` with the reason when it can't, or
  when the address is this machine.
- `POST /api/machines/pair` (owner) with `{ baseUrl, code }`: this Fleet previews the code at that address, refuses its
  own id, redeems it as a machine and saves the machine with the token it got.
- `GET /api/machine/devices` (owner): `{ devices: [{ id, name, platform, createdAt, lastUsedAt, pairedVia, kind }] }`.
- `DELETE /api/machine/devices/{id}` (owner): removes the device. Its token stops working at once, its open hub
  connections and terminals are closed, its push subscriptions go, and the tokens its home got it on other machines
  are removed there.
- `POST /api/machine/devices/me/token` (a paired device, by cookie or token): a new token for the device itself, as
  `{ deviceId, token, machine }` like redeem; its old token stops working. For a phone that's signed in but lost its
  token: an iPhone's Home Screen app starts with a copy of Safari's cookies and none of its storage. `400` for an
  owner, `401` for a removed device.
- `POST /api/machine/devices` (the machine token only, not a cookie) with `{ name, platform, pairedVia }`:
  `{ deviceId, token }`. Another machine (a phone's home) calls this to get the phone a token here; see device grants.

Secrets travel only in request bodies, never in a query string, and Fleet never logs them.

### The machine list: `/api/machines`

Each machine keeps the list of other machines its clients know.

- `GET /api/machines`: `{ machines: [{ id, name, baseUrl, os, status, addedAt, lastSeenAt, token, agentWork }] }`. `token` is the
  other machine's token for the owner, `null` for a device. `status` is what this machine last saw: `unknown`,
  `online`, `unreachable` or `unauthorized` (it turned the token away).
- `POST /api/machines` (owner) with `{ baseUrl, token }`: Fleet asks the machine who it is with that token (contract
  1, token auth, not this machine) and keeps it. These calls go out from Fleet: http(s) only, 5-second timeout, no
  redirects.
- `PUT /api/machines/{id}` (owner) with any of `{ baseUrl, token, name, agentWork }`; a new address or token is
  checked first. `{ addresses }` puts the machine's addresses in a new order (every one of them; a list that changed
  meanwhile is turned away with 400). A paired phone may send `{ addresses }` alone and nothing else (403), and its
  answer carries no token. `agentWork` says whether agents here can send that machine work (see below): `ask` (the
  default), `always` or `never`; anything else is `400`. Adding the machine again keeps it. (It replaced the
  `agentsAllowed` switch: a machine allowed before became `always`, the rest `ask`.)
- `POST /api/machines/{id}/check` (owner): asks the saved machine who it is with its saved token and answers
  `{ reachable, error, diagnosis }`. It writes nothing. `diagnosis` is `null` when the machine answers.
- `DELETE /api/machines/{id}` (owner). First removes the device tokens this machine got its phones there; if that
  machine doesn't answer, those tokens stay until they're removed on it (or go unused for 30 days).
- `POST /api/machines/import` (owner) with `{ machines: [{ id, name, baseUrl, token, os, addedAt }] }`: saves a
  browser's own list as it is (no call to each machine), idempotent by id; skips this machine and bad addresses.
- `POST /api/machines/{id}/device-grant` (a paired device): a device grant. Home asks machine `{id}` for a device
  token named "<phone> via <home>" with the machine token it keeps, records only that machine's id for the device, and
  returns `{ machineId, baseUrl, token }` to the phone. Asking again replaces the grant: the old token there is
  removed first, and if that machine can't be reached nothing changes (`502`).

Machine tokens are kept encrypted (Data Protection). Home keeps one SignalR connection per listed machine (its
machine token as the bearer, the `sessions` topic) to push those machines' notifications to its phones; it doesn't
forward one that names a machine other than the one it came from, and labels each with the id and name in its own
list.

### Sessions on other machines: `/api/machine/peer`

An agent in a session on one machine can talk to a session on another. The agent never calls the other machine: it
calls one of Fleet's tools, its own Fleet works out which session is calling (as it does for `fleet_message` on one
machine), and that Fleet calls here with the machine token it keeps for this machine. The agent never sees the token.

- `POST /api/machine/peer/sessions/{id}/message` with `{ fromMachineId, fromMachineName, fromSessionId, fromTitle,
  text }`: delivers `text` to session `{id}` as `fleet_message` does, wrapped to say who sent it:
  `<fleet-session-message from="…" title="…" machine="…" machine-name="…">`. It never arrives as the user's own
  prompt. It sends `session.messaged` with `fromMachineId` on the session's topic. Returns `{ sessionId, title,
  messageId }`; `messageId` is the id the session's harness got for the message, when it gives one. `400` names a
  missing field, or `fromMachineId` being this machine; `404` when there's no such session here.
- `GET /api/machine/peer/sessions/{id}/page?before=&limit=`: a page of the session's conversation, `{ title, text }`,
  as `fleet_session_read` shows it to an agent. `limit` is 1 to 50.

Only the machine token may call them (local mode only). A paired device gets `403`, and so do the owner's browser,
loopback without the token, and an agent on this machine. **A machine trusts the sender a token holder names exactly
as far as it trusts that token.** Whoever has the token can already do anything here; naming the sender only marks
the message as a peer's rather than the user's. The Fleet sending it names only a session it resolved from its own
agent's process, never one the agent wrote.

### Agents hand work to another machine

An agent can start a session on a machine in this Fleet's list, give it a task, and message and read it there. Each
machine has one setting, **Agents here can send it work** on its card in Settings → Machines (`agentWork`):

- **Ask** (the default): the first time an agent sends that machine work, Fleet asks in the conversation, the way a
  permission ask shows, and the tool call waits for the answer: *Allow once*, *Always for <machine>* (saves `always`)
  or *Not <machine>* (saves `never`, and the agent is told the user said no). It asks on `fleet_session_start`, and on
  `fleet_message` to a session there the agent didn't start or message before. In a run nobody watches (an automation,
  a workflow step), Settings → Permissions' **Unattended runs** decides instead: `all` goes ahead, `same` asks and
  waits, `deny` refuses.
- **Always**: it goes ahead.
- **Never**: agents don't see the machine.

The work runs under that machine's own permission level (its `capabilities.permissionLevel`), which the ask and the
machine's card show. The setting is read when the tool is called, so a change counts in the current turn. Sessions get
the tools (`fleet_machine_list`, `fleet_session_start`, and `fleet_message` / `fleet_session_read` with a `machine`)
whenever at least one machine isn't Never; with none, they get none of them. With Messages between sessions off, an
agent still has `fleet_message`, but only for sessions on other machines.

Fleet's ask is a `permission.asked` event like a harness's, with an id starting `fleet-handoff-` and a `handoff`
object (`machine`, `os`, `folder`, `branch`, `harness`, `task`, `session`, `level`); it's answered with
`POST /api/sessions/{id}/permissions/{askId}` (`once`, `always` or `reject`) like any other. The plugins hold each call
for under a minute and make it again while the user decides. This Fleet works out which session is calling and makes
every call to the other machine itself, with the token it keeps:

- `fleet_machine_list`: `GET /api/machine` and `GET /api/repositories` there, when the tool is called.
- `fleet_session_start`: `GET /api/machine` (it must say `peerMessages`, or the agent is told to update Fleet there),
  then `POST /api/sessions` there with no prompt. With a branch, the session gets a fresh worktree of
  `origin/<branch>`, which that machine fetches; without one, it works in the folder as it is. Then the task goes as a
  peer message from the calling session.
- `fleet_message` / `fleet_session_read` with a `machine`: the peer endpoints above.

The new session is a normal session there, in the sidebar under that machine. Its first message says which session on
which machine sent it. The reply stays there: the agent reads it with `fleet_session_read`, or asks to be told
(`notifyWhenDone` on `fleet_session_start` or `fleet_message`). Then this Fleet follows that session over the hub
connection it keeps to the machine (`SubscribeToSessionAsync`), and reads its events as for a session here:
- a reply whose parent is the message arms the wait;
- `turn.failed` says why it failed;
- `session.idled` sends the update, `<fleet-session-update … machine="…" machine-name="…">` with the reply read from
  `GET /api/sessions/{id}/messages` there.

It doesn't depend on `session_notification`, which a machine leaves out while someone is looking at the session. Each
time the subscription takes (at first, and after a reconnect), this Fleet also asks whether that turn already ended,
from the session's state and messages there, so a reply that came while the connection was down still arrives. It stops
following once nobody waits, or after a day.

### Push: `/api/push/*`

Local mode only. Web Push with VAPID; each machine's key pair is kept in `fleet.push.json` beside its database
(readable only by you). The VAPID subject is `Fleet:Push:Subject` (default `https://tryweave.io`).

- `GET /api/push/vapid`: `{ publicKey }`, for `pushManager.subscribe({ applicationServerKey })`.
- `PUT /api/push/subscriptions` with `{ endpoint, keys: { p256dh, auth }, kinds?, quietWhenDesk?, previousEndpoint? }`:
  saves where to push. `kinds` is any of `permission`, `question`, `finished`, `failed`, `workflow` (left out: what
  the subscription had, else all). `previousEndpoint` names a subscription the browser rotated, whose choices carry
  over and which is then removed. Returns `{ channel, kinds, quietWhenDesk, createdAt, lastSuccessAt }`.
- `POST /api/push/subscriptions/lookup` with `{ endpoint }`: the same shape, or `404`.
- `DELETE /api/push/subscriptions` with `{ endpoint }`.
- `POST /api/push/test` with `{ endpoint }`: pushes a test to that subscription; `{ outcome }` is `delivered`, `gone`
  (and removed), `retry_later` or `failed`.

The endpoint must be an `https://` address with a DNS name (no IP address, `localhost` or local name): Fleet posts to
it, without following redirects. The endpoint is a capability URL, so it only travels in bodies. A device manages only the subscriptions it made; the
owner manages any. A subscription the push service says is gone (`404`/`410`), or that fails 10 times in a row, is
removed.

A push is JSON, version 1, under 1 KB: `{ "v": 1, "machineId", "machineName", "sessionId", "kind", "reason",
"title", "body", "url", "tag", "requestId"? }`. `url` is `/phone/s/<machineId>/<sessionId>?ask=<requestId>` on the
phone's home machine; `tag` is `<machineId>:<sessionId>`.

The hub takes `SetPresenceAsync(visible, formFactor)` (`desktop` or `phone`) every 30 seconds from each window;
subscriptions with "quiet while I'm at the desk" get nothing while a desktop window on this machine is visible.

### Notifications on the `sessions` topic

`session_notification` is sent for every session that needs you, finished or failed while no tab was looking at it,
whatever the desktop notifications setting: the browser applies that setting, and a phone's home machine listens for
it on other machines. Its payload: `{ sessionId, reason, kind, requestId, machineId, machineName, title, body }`.
`reason` is `needs_you`, `finished` or `failed`; `kind` is finer (`permission`, `question`, `finished`, `failed`,
`workflow`); `requestId` is the permission ask's id. Fleets before this didn't send `kind`, `requestId` or the machine.

### Everything else

Once connected, a machine is the same Fleet API the web app always used: `/api/sessions`, the SignalR hub at
`/hubs/session-events`, and terminal sockets at `/api/sessions/{id}/terminals/{terminalId}/socket`. Session ids
are GUIDs and unique across machines. A client still has to remember which machine a session came from, because
nothing about the id says so.

### Known limits

- The browser canvas (app previews) of another machine doesn't load in the web app, because it relies on that
  machine's cookie. The canvas says so and links to the session on the machine's own URL, when it serves the web app
  (`webApp`). A node doesn't, so its previews can't be opened from the web app yet.
- The machine token has no scopes. Paired devices get their own tokens with one limit (no managing access); there
  are no finer scopes.

## Your Fleet

Always on: there is no switch (it left Labs on 20 November 2026). An older install's stored `YourFleet` preference is ignored. The plan is in `.weave/plans/machines-setup-journeys.md`. This first slice
changes one thing: a screen signed in as the owner on a machine (a browser, the desktop app's window) can ask that
machine for its own key on any machine in its list, the way a paired phone does.

- The list is the one this page already describes (`GET /api/machines`); nothing parallel is kept.
- `POST /api/machines/{id}/device-grant` takes `{ "screenId", "name" }` from the owner when Your Fleet is on. The key is a
  device token on the other machine named "`name` via `home`". It is recorded under `screen:{screenId}` beside a phone's
  grants, so removing the machine removes it, and asking again replaces it.
- A machine added by its pairing code holds a machine-kind device token. Such a token may now also make a device token
  (`POST /api/machine/devices`) and remove one a machine made (`DELETE /api/machine/devices/{id}` for a device with a
  home); everything else on those endpoints stays the owner's.
- The phone pages (`/phone`) of a browser that isn't a paired phone keep the keys in `localStorage["weave:screen-keys"]`,
  apart from a phone's credentials, so the browser never looks paired (no push subscription).

### Every machine keeps the list (Your Fleet, second slice)

Add atlas through hangar and then workbench through atlas: hangar, atlas and workbench each list the
other two. A screen connected to any one of them gets a key for each, now and for machines added later. No machine is the
home.

- **Introductions.** A machine mints the key another machine uses to reach it (a machine-kind device token on itself,
  `POST /api/machine/devices` with `"kind": "machine"`) and never hands on a key it was given, nor its owner token.
  Whoever introduces two machines asks each to mint a key for the other, with the token it already holds for both, and
  delivers the keys with `POST /api/machine/introductions` (`{ machineId, name, os, addresses, token, introducedBy }`).
  The receiving machine asks each address who answers (`GET /api/machine/id`, no token) and sends the key only to the
  one that answers as that machine. A key nobody took is removed again. A machine reached over SSH isn't handed on: its
  address is a tunnel only this machine has.
- **Roster copy and catch-up.** Each machine compares its list with every machine in it whenever its own list changes
  and whenever a machine answers again (`FleetRoster.SyncWithAsync`), and introduces whatever is missing: itself to that
  machine, and each of its other machines to it. A machine that was off catches up when it's back, because the others
  then compare lists with it. The machine row records who introduced it (`machines.introduced_by`), and the keys an
  introduction made on another machine sit in `device_grants` under `machine:{id}`.
- **What a machine-kind token may do.** Make device tokens (including machine-kind ones), take introductions, and remove
  only the devices it made itself (`devices.created_by`). Everything else is the owner's.
- **Screens.** An open `/phone` page looks at the list every 30 seconds and when the page comes back, and asks for a key
  for any machine it doesn't show yet.
- **Removal.** See the next section.

### Forgetting and removing reach every machine (Your Fleet, third slice)

Forget atlas on any machine (or screen) and it is gone from every machine; remove a phone or a browser
on any machine and it loses its keys on every machine. A machine that was off hears when it is back.

- **Removals.** A machine keeps what was forgotten or removed in `fleet_removals` (`id`, `kind`, `removed_at`,
  `removed_by`): kind `machine` for a forgotten machine, `grantee` for a phone or a browser (a phone's device id, or
  `screen:{id}`). The machine the user did it on keeps one, applies it, and tells every machine in its list
  (`POST /api/machine/removals`, `{ from, removals }`, a machine's key or the owner's token only). Each machine that takes in a removal it didn't have applies it and tells its own list, so it spreads where
  the first machine can't reach. `GET /api/machine/removals` lists them.
- **Forgetting a machine.** `DELETE /api/machines/{id}` : the phones' and browsers' keys
  on atlas are removed (as before), the keys this machine asked other machines to make for atlas are removed there
  (`device_grants` under `machine:{id}`), the keys this machine made for atlas are revoked (`devices.made_for`),
  atlas is told, and the row is deleted. Atlas, told by a machine that forgot it, drops that machine from its list and
  revokes the keys it made for it, the key that machine used, and the keys it holds for it. A machine reached over SSH
  is the exception: its address is a tunnel only this machine has, so it is removed here and nowhere else.
- **Removing a phone or a browser.** The owner removing a device (`DELETE /api/machine/devices/{id}`) removes its
  *grantee*: the phone's own device id, or for a key a home asked this machine for (`devices.made_for`, set by the
  home when it mints one) the id of the phone or `screen:{id}` it is for. Every machine revokes the keys made for it and
  the phone itself when it's paired there (so a phone removed on atlas is unpaired from its home, workbench). Removing a
  key a machine made for another machine is not a removal of the machine.
- **No new keys.** `POST /api/machines/{id}/device-grant` answers 403 "This device was removed from your Fleet." for a
  removed phone or browser, and `POST /api/machine/devices` refuses (409) to make a key for anything removed. A phone
  that was unpaired gets its usual 401 from home. The web phone pages stop asking for the rest of the page load.
- **Offline catch-up.** Whenever two machines compare lists (when either list changes, when a machine answers again, and
  before introductions in each pass) they first compare removals: each takes the ones the other has that it hasn't, and
  sends the ones the other lacks. So a machine that was off applies what it missed, and a list that still has a forgotten
  machine can't introduce it again.
- **Adding it back on purpose.** Adding a forgotten machine again by its pairing code or token clears the removal on the
  machine it is added on. A removal only applies to a machine added before it, and a machine added after is introduced to
  the rest with the time it was added (`Introduction.since`), which clears the removal on each machine that holds one. A
  machine introducing *itself* has no such time, so a forgotten machine can't talk its way back in. Times are each
  machine's own clock; a removal dated more than five minutes ahead is taken as now.
- **Leaving the Fleet whole.** The removal sent to the forgotten machine carries `fleet`: the ids of the other machines in
  the forgetter's list. The forgotten machine (atlas) drops the machine that told it and, with it, every machine it learned
  through that Fleet (the ones in `fleet`, and any it or they introduced), their keys it made and the phones' keys on them.
  So atlas's list is empty of hangar and workbench even when hangar couldn't tell workbench to tell atlas. A machine atlas
  added by itself that isn't in that Fleet stays: atlas is a machine of its own now. No removal is kept for the dropped
  machines (they weren't forgotten), so atlas can be joined to another Fleet later.

### One list of screens (Your Fleet, fourth slice)

A phone or browser has one identity across the Fleet: its device on the machine it paired with (none for a browser) and
the keys the other machines made for it (`devices.made_for` is its phone id or `screen:{id}`, `paired_via` the machine it
connected through). Settings → Machines lists each once.

- `GET /api/machine/screens` (owner): this machine asks every machine in its list for `GET /api/machine/screens/local`
  (the machine token or a machine-kind key; what that machine holds, other machines' keys left out), then groups by identity.
  The name and platform are the phone's own when a machine holds the phone itself, otherwise the key's name without
  " via home". Last seen is the latest on any machine. A machine that doesn't answer within five seconds (or is too old to
  know the route) is in `notAnswering` and the page says so; the rest still list.
- `DELETE /api/machine/screens/{id}` (owner) removes by that identity, with the removal of the section above.
- **Why ask rather than copy.** The list changes whenever a phone is used, so a copy would be stale or would need a sync
  of its own, and removals already cover the part that has to be exact. Asking costs one small request per machine each
  time the page opens, and nothing new is stored.

### The Machines page

Settings → Machines is two lists and, behind each machine's **Manage** button, its own page.

- **Your machines.** Every machine this client knows, each with one line on how a phone reaches it (`lib/machine-reach-line.ts`,
  with the rules of `lib/phone-reach.ts`): "Reaches your phone over Tailscale and the home network", "Only on Tailscale",
  "Only this machine" (the desktop app before it lets others reach it), "Off since 08:40" or "Not reachable".
- **Phones and browsers.** The phones and browsers that have keys on this machine, with Add your phone and Remove. The list is the whole Fleet's: each phone or browser shows once, with its own name, its platform, the
  machine it connected through and when it was last seen on any machine. Remove reaches every machine, and any machine's
  list shows it. See "One list of screens" below.
- **A machine's page** (`MachinePage.vue`, titled with the machine and a "‹ Machines" trail): rename, Work here, Forget,
  agents sending work, jobs, the key this browser holds for it (New token) and its addresses in order. The machine this
  client is signed in to also holds the access token, its addresses and who may reach it (the old "Let other devices reach
  This machine" block).

### The native phone app

At a machine the app is paired with (its home), the app asks home for its own key on every other
machine in home's list, so it never pairs them one by one. Nothing new on the server: the app reads
`GET /api/machines` (no tokens for a phone) and calls
`POST /api/machines/{id}/device-grant` with its own device token, exactly as the web phone does.

- Each key is stored like a paired machine's (Keychain / Keystore), marked `via` the home that made it. Machines the app
  paired itself never ask others for keys, so keys don't chain.
- The addresses are home's, in the owner's order, minus any the phone mustn't send a key over (`routes-core`'s `canUse`).
  A key that the other machine turns away (the phone was removed there) is asked for again on the next pass.
- A pass runs each time home's connection comes up and every minute while the app is in front. The first list the app
  reads is not news; a machine that appears in a later one is announced on the Sessions screen as "atlas joined your
  Fleet" (tap: Machines; cross: dismiss), once the key is in hand, so a machine that was away when it was added is
  announced when it answers.
- Removing such a machine on the phone keeps it removed (it isn't asked for again); pairing it by hand undoes that.
- A phone removed from the Fleet (on any machine) is unpaired from its home: home answers 401, which the app already
  treats as removed, so it isn't given a fresh key.
- Not yet: the notification is in the app, not a system push. The native app has no push channel (Fleet's only sender is
  web push; the `apns` / `fcm` senders the dispatcher leaves room for don't exist).

### Upgrading from before Your Fleet was always on

An install that had Your Fleet off (the Labs default) and added machines the old way (pairing code or machine token,
no roster) keeps every one of them: the rows and their tokens are not touched. On start, and again whenever its list
changes or a machine answers, the machine compares lists with each machine (`FleetRosterSync` → `FleetRoster.SyncAllAsync`),
so the machines it already holds get introduced to each other and each machine hears about this one. Every key is made
by the machine it is for (a machine-kind device token) and the owner token is never sent on. A stored `YourFleet`
preference from before is ignored and not cleaned up: nothing reads it.

### A machine nobody can reach (the desktop app with reach off)

Introductions need an address to deliver a key to, and the desktop app has none until "Add your phone" turns reach on.
So it **pulls** instead. When it compares lists with a machine it can reach and that machine lists machines it lacks, it
asks `POST /api/machine/pull` (machine token or machine-kind key; body `{ machineId, name, have }`). That machine asks each
of the others, through the key it holds there, to mint a machine-kind key for the caller (the same mint call an
introduction uses, `device_grants` under `machine:{caller}`, `devices.made_for`), and hands the keys back as introductions,
which the caller takes in like any other (`FleetRoster.AcceptAsync`, so each machine is checked to answer as itself and a
forgotten one isn't taken back). No owner token is sent on, and a machine that is already in `have` is not asked for again.
The desktop app then reaches every machine outbound. Nothing can reach it, so the others don't list it.

It looks for what the others gained once a minute (`FleetRosterSync`), since nothing tells it. Changing who can reach it
(`PUT /api/machine/reach`) compares lists at once (`FleetRoster.RequestSync`), so what waited on an address goes without a
restart.
