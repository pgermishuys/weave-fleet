# Projects, then the session tree

The desktop sidebar loads the newest 100 sessions and sorts them into projects. A busy project fills the 100 and the
others look empty. This replaces the sidebar's loading with: the project list up front, a project's sessions when you pick
it, a session's children when you open it, and its conversation when you click it. Live changes stream in; nothing polls.

Mockups: `C:\fb\mockups\session-sidebar\tree.html` (agreed layout: option 1, projects on top, the session tree below, no
date groups).

## Constitution alignment

- **Projects are the organizing unit:** the project list is the sidebar's top level.
- **Real-time by default, no polling:** the sidebar's tree updates from hub events, not the 15 s poll.
- **UI/UX is the product:** the API is shaped by what the sidebar draws (rollups computed on the server).
- **Clean separation:** the tree is built in the Application layer from a light repository read; SQLite stays behind
  `ISessionRepository`.

## Scope

In: the live machine's sidebar on the desktop (projects on top, session tree below), the server reads and events it
needs, and a stored last-activity time.

Out, unchanged for now (follow-ups):
- `sessionsStore.sessions` and `useSessions()` stay as they are: the command palette, dashboard, restart notice,
  RunningWorkCounter, GitHub pages and the Agents tab still read the newest-100 list. The sidebar keeps calling
  `useSessions()` so they keep working.
- Other machines' sessions in the sidebar keep today's rendering (their cached newest 100, nested on the client), shown
  when one of their projects is picked.
- The archived view keeps today's rendering.
- The phone (PWA `components/phone` and the native app).

## Server

### Last activity

Migration `079_session_last_activity.sql`: `ALTER TABLE sessions ADD COLUMN last_activity_at TEXT`, backfilled for
listable sessions with the later of `created_at` and their newest message (`messages.timestamp`), normalised with
`strftime('%Y-%m-%dT%H:%M:%fZ', …)`. Index `(user_id, project_id, last_activity_at DESC)`.

Set it to now when a session is created and when a turn starts (where `turn_started_at` is set).

### The tree (Application: `Sessions/Tree/SessionTree.cs`)

A session's **tree parent** is its lineage parent (`lineageOf` in `client/src/lib/session-lineage.ts`, ported):
`spawn_kind = 'fork'` → `forked_from ?? spawned_by`, else `spawned_by ?? forked_from`; none when
`lineage_detached_at` is set. Only listable sessions take part (`parent_session_id IS NULL AND side_of_session_id IS
NULL`, retention matches). A session is a **root** of project P when it is in P and its tree parent is missing, not
listable, in another project, or a loop.

Built in memory from a light read (`ISessionRepository.ListTreeNodesAsync(retentionStatuses)`: id, project_id, the
lineage columns, pin_order, created_at, last_activity_at, status, turn_waiting). ~2,000 rows today.

Rollups per session over its descendants: `childCount` (direct children), `descendantCount`, `liveCount` (descendants
working), `waitingCount` (descendants waiting on you), `treeActivityAt` (max last activity over the session and its
descendants). Working and waiting use `SessionActivityTracker` (effective activity status) like the list does.

### Endpoints

`GET /api/projects` adds, per project: `rootCount` (roots), `liveCount`, `waitingCount` (sessions in the project, any
depth), `lastActivityAt`. `sessionCount` stays.

`GET /api/sessions/tree?projectId=&parentId=&limit=&before=&retentionStatus=` returns
`{ items: SessionTreeItem[], nextBefore: string | null }`:
- `projectId` without `parentId`: the project's roots. Pinned first (by `pin_order`), then by `treeActivityAt` desc.
  `before` is an opaque cursor (`treeActivityAt|id`) for the next page; pinned only on the first page.
- `parentId`: that session's tree children, all of them, by `treeActivityAt` desc (no paging).
- Each item is today's `SessionListResponse` (same builder) plus `childCount`, `descendantCount`, `liveCount`,
  `waitingCount`, `treeActivityAt`, `treeParentId`.
- With roots, the response also carries the live descendants of the page's roots (`items` include them, each with
  `treeParentId`), and the chain of tree parents between each live descendant and its root, so an auto-opened parent
  needs no second request.
- `projectId=__scratch__` for sessions without a project.

`GET /api/sessions/tree/search?q=&limit=50`: listable sessions whose title contains `q` (case-insensitive), newest
activity first, across projects, same item shape.

### Events (topic `sessions`)

Existing: `session_created`, `session_archived`, `session_unarchived`, `session_deleted`, `activity_status`.
New: `session_changed { sessionId, projectId }` from rename, move to project, pin/unpin, lineage move out/back, tags.
New: `session_activity { sessionId, at }` when last activity moves (turn start).

## Client

### Store: `stores/session-tree.ts`

- `projects`: summaries from `GET /api/projects` (with rollups).
- `rows: Map<id, SessionTreeItem>`: every row the tree has loaded.
- `roots: Map<projectId, { ids: string[], nextBefore, loading, error }>`.
- `children: Map<parentId, { ids: string[], loading, error }>`: only for parents whose children were fetched.
- `selectedProject` (persisted per machine), `expanded` overrides.
- `sessionsStore.patchSession` / `upsertSession` / `removeSession` also apply to `rows`, so every existing live handler
  (activity, progress, tokens, branch, terminal…) reaches the tree. `sessionById` falls back to `rows`.

### Live updates

- `session_created`, `session_changed`, `session_unarchived`: fetch the row (`GET /api/sessions/tree?ids=`… or the
  single-session tree read), then place it: its tree parent's children if loaded, else bump the parent's counts by
  refetching the parent row; a root of a loaded project goes in by `treeActivityAt`.
- `session_archived`, `session_deleted`: remove from `rows`, roots, children; refetch the parent row.
- `activity_status` (working/idle/waiting transitions) and `session_activity`: patch the row; debounce (1 s) a refetch of
  the project summaries and of the ancestors of that session that are loaded.
- Order holds while the pointer is over the tree or it's scrolled down; moves apply when it's back at the top or the
  pointer leaves.
- On reconnect: refetch projects, the selected project's loaded pages and loaded children.

### Sidebar

`SessionsPanel.vue`: the project list on top (Now, Pinned, the live machine's projects, then each other machine's
projects under its name), a resize handle, then the picked project's tree. Keeps: New session / New project, the
filter (server search), drag a session onto a project in the list to move it, drag into Pinned to pin, drafts (picking
the draft's project), selection and bulk archive, the Archive drop zone, context menus, running subagent rows, workflow
run groups, the archived view (today's rendering).

`SessionTree.vue` (new) renders a project's roots with `SessionItem` rows, a disclosure on parents (count, live badge
while closed), opening a level at a time; a parent opened by itself (something inside working or open) shows only those
children plus "Show all N". "Load more" at the bottom.

### Tests

Server: `SessionTree` (roots, loops, cross-project parent, detached, rollups, ordering, cursor), endpoint contract,
migration backfill. Client: the store (placement of created/changed/removed rows, hold while reading), `SessionTree.vue`,
the panel (project list, picking, drag to project), mock API support for the new endpoints, ui-crawl screens.
