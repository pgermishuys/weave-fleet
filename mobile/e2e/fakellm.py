"""Scripted OpenAI-compatible model for the native-client experiment, as OpenCode 2 calls it (its tool names: shell,
subagent, write and edit with a path, question).

Replies word by word (so streaming shows), and on keywords in the last user text:
  run-tests -> calls the shell tool once (a fixed `printf` listing, then `echo tests passed`; no user, group or home path), then says "run N of the suite, All 42 tests pass"
  ask-me    -> calls the question tool with two choices
  show-page -> calls fleet_page_show on pages/paging.html (waitForChoice), then says "Going with **<pick>**, run N"
  slow-task -> calls the shell tool with a 45 s command, so the session stays working
  long-reply -> a reply taller than the screen, ending "That's every step, run N.". It stops after Step 20 and goes on
                only once the walk posts to /release (or after 5 minutes), so the walk sees it streaming however slow
                the device is
  spawn-agent -> calls the subagent tool, so the harness starts a child session; the child's own turn gets a one
                line reply and ends, then the parent says "Sub-agent reported: ..., run N". Fleet shows the delegation: the
                child under its parent in the session list, in the Progress panel and in the conversation
  background-work -> calls the subagent tool with a sub-agent whose own turn streams for about 30 s (a shell call would
                wait for an answer under "ask"), so Fleet's running-work strip shows it for that long, then the child ends
                and the parent says "Background work finished, run N". (The subagent tool blocks its parent until the
                child ends, so the work is "running" while the parent is too.)
  ask-permission -> calls the write tool on notes/report.md in the session's folder, which the harness asks permission for
                when Fleet's PermissionLevel preference is "ask" (start-fleet.sh sets it); on allow it says "Wrote the report,
                run N", on deny "Couldn't write the report, run N". With the level on "allow everything" there's no card.
  write-file -> calls the write tool on src/page_size.py (a new file of about 15 lines) in the session's folder, then says
                "Wrote src/page_size.py."
  edit-file -> calls the edit tool on src/paginate.py (start-fleet.sh makes it, 39 lines), changing 3 lines in the middle,
                so the diff has unchanged runs of 10+ lines on both sides, then says "Edited src/paginate.py."
                Both need "Allow once" under "ask", like ask-permission.
Anything else gets a short Markdown reply.
"""
import json, os, re, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PORT = int(sys.argv[1])
LOG = open(sys.argv[2], "a")

PAGE_SIZE_PY = """\"\"\"How many rows a page holds.\"\"\"

DEFAULT_PAGE_SIZE = 20
MAX_PAGE_SIZE = 100


def clamp_page_size(requested):
    \"\"\"Keeps a requested page size between 1 and the maximum.\"\"\"
    if requested is None:
        return DEFAULT_PAGE_SIZE
    return max(1, min(int(requested), MAX_PAGE_SIZE))


def page_count(total_rows, page_size):
    \"\"\"The number of pages needed for total_rows.\"\"\"
    size = clamp_page_size(page_size)
    return (total_rows + size - 1) // size
"""
# src/paginate.py as start-fleet.sh writes it: these three lines sit in the middle of 39 (25 lines before, 11 after).
PAGINATE_OLD = "    last = total // size\n    if last * size == total:\n        last -= 1\n"
PAGINATE_NEW = "    last = (total + size - 1) // size - 1\n    if last < 0:\n        last = 0\n"

REPLY = (
    "Here's the plan.\n\n"
    "1. **Read** the failing test and the code it covers.\n"
    "2. **Fix** the off-by-one in `paginate()`.\n"
    "3. **Run** the suite again.\n\n"
    "Say `run-tests` and I'll run them now."
)


def text_of(m):
    c = m.get("content")
    if isinstance(c, str):
        return c
    if isinstance(c, list):
        return " ".join(p.get("text", "") for p in c if isinstance(p, dict))
    return ""


def last_user_text(msgs):
    for m in reversed(msgs):
        if m["role"] == "user":
            return text_of(m)
    return ""


def is_system_update(m):
    """OpenCode 2 adds a <system-update> note as a user message after a tool result when its tool catalog changed: it
    says nothing about what the conversation is waiting on."""
    return m.get("role") == "user" and text_of(m).lstrip().startswith("<system-update>")


# Set by POST /release, cleared when a long reply starts: the reply holds at HOLD_AT until then.
RELEASE = threading.Event()
HOLD_AT = "\n21. "
HOLD_MAX = 300


def next_run(msgs, phrase):
    """The walk runs twice (light, dark) in one conversation; the number lets it wait for the new reply. It's counted
    from the conversation, not kept here, so a walk run again on a fresh session starts at run 1."""
    return 1 + sum(phrase in text_of(m) for m in msgs if m["role"] == "assistant")


def tool_call_name(msgs):
    """The name of the tool call the last tool message answers."""
    want = msgs[-1].get("tool_call_id")
    for m in reversed(msgs):
        for c in m.get("tool_calls") or []:
            if c.get("id") == want:
                return c["function"]["name"]
    return ""


class H(BaseHTTPRequestHandler):

    def log_message(self, *a):
        pass

    def do_GET(self):
        body = json.dumps({"data": [{"id": "fake-model", "object": "model"}]}).encode()
        self.send_response(200); self.send_header("content-type", "application/json")
        self.send_header("content-length", str(len(body))); self.end_headers(); self.wfile.write(body)

    def do_POST(self):
        if self.path == "/release":
            RELEASE.set()
            LOG.write(f"{time.strftime('%H:%M:%S')} release\n"); LOG.flush()
            self.send_response(204); self.end_headers()
            return
        req = json.loads(self.rfile.read(int(self.headers["content-length"])))
        msgs = req.get("messages", [])
        while msgs and is_system_update(msgs[-1]):
            msgs = msgs[:-1]
        last_role = msgs[-1]["role"] if msgs else "?"
        text = last_user_text(msgs)
        tools = [t["function"]["name"] for t in req.get("tools", [])]
        LOG.write(f"{time.strftime('%H:%M:%S')} last={last_role} text={text[:60]!r} tools={len(tools)} {tools}\n"); LOG.flush()
        page_tool = next((t for t in tools if t.endswith("fleet_page_show")), None)

        call, reply, pace, hold = None, None, 0.06, None
        slow = "slow-task" in text and "shell" in tools
        task_done = last_role == "tool" and tool_call_name(msgs) == "subagent"
        if task_done:
            head = "Background work finished" if "background-work" in text else "Sub-agent reported: the off-by-one is in paginate()"
            reply = f"{head}, run {next_run(msgs, head)} of the suite."
        elif last_role == "tool" and tool_call_name(msgs) in ("write", "edit") and ("write-file" in text or "edit-file" in text):
            ok = "error" not in str(msgs[-1].get("content", "")).lower() and "rejected" not in str(msgs[-1].get("content", "")).lower()
            name = "src/page_size.py" if "write-file" in text else "src/paginate.py"
            reply = f"{'Wrote' if 'write-file' in text else 'Edited'} {name}." if ok else f"Couldn't change {name}."
        elif last_role == "tool" and tool_call_name(msgs) == "write":
            ok = "error" not in str(msgs[-1].get("content", "")).lower() and "rejected" not in str(msgs[-1].get("content", "")).lower()
            reply = f"{'Wrote the report' if ok else 'Couldn' + chr(39) + 't write the report'}, run {next_run(msgs, 'the report, run ')}."
        elif last_role == "tool" and page_tool and "fleet_page_show" in str(msgs[-1].get("name", "")) + tool_call_name(msgs):
            m = re.search(r'"[Ss]ummary"\s*:\s*"([^"]*)"', str(msgs[-1].get("content", "")))
            reply = f"Going with **{m.group(1) if m else 'nothing'}**, run {next_run(msgs, 'Going with ')} of the suite."
        elif last_role == "tool":
            reply = f"Ran it, run {next_run(msgs, 'Ran it, run ')} of the suite. **All 42 tests pass** and the build is clean."
        elif "title" in text.lower() and "generate" in text.lower() or (msgs and "title" in str(msgs[0].get("content", ""))[:400].lower() and not tools):
            reply = "Fix pagination off-by-one"
        elif "background-child" in text:
            # Streams for about 30 s (60 words, 0.5 s each) rather than calling bash, which "ask" would hold for an answer.
            reply = " ".join(f"Migrating-batch-{i}" for i in range(1, 60)) + " Migrated the cache."
            pace = 0.5
        elif "spawn-child" in text:
            reply = "The off-by-one is in paginate(): it stops one page early."
        elif "spawn-agent" in text and "subagent" in tools:
            call = ("subagent", {"description": "Find the off-by-one", "agent": "general", "subagent_type": "general",
                             "prompt": "spawn-child: find the off-by-one in paginate() and say where it is, in one line."})
        elif "background-work" in text and "subagent" in tools:
            call = ("subagent", {"description": "Migrate the cache", "agent": "general", "subagent_type": "general",
                             "prompt": "background-child: migrate the cache."})
        elif "ask-permission" in text and "write" in tools:
            call = ("write", {"path": os.path.join(os.environ["HOME"], "src/demo-app/notes/report.md"),
                              "content": "# Report\n\nThe off-by-one is fixed.\n"})
        elif "write-file" in text and "write" in tools:
            call = ("write", {"path": os.path.join(os.environ["HOME"], "src/demo-app/src/page_size.py"), "content": PAGE_SIZE_PY})
        elif "edit-file" in text and "edit" in tools:
            call = ("edit", {"path": os.path.join(os.environ["HOME"], "src/demo-app/src/paginate.py"),
                             "oldString": PAGINATE_OLD, "newString": PAGINATE_NEW})
        elif slow:
            call = ("shell", {"command": "sleep 45 && echo migrated", "description": "Migrate the cache"})
        elif "show-page" in text and page_tool:
            call = (page_tool, {"path": os.path.join(os.environ["HOME"], "src/demo-app/pages/paging.html"),
                                "placement": "tab", "title": "Three ways to page the results", "waitForChoice": True})
        elif "run-tests" in text and "shell" in tools:
            call = ("shell", {"command": "printf 'README.md\\nsrc\\ntests\\npackage.json\\n' && echo tests passed", "description": "Run the tests"})
        elif "long-reply" in text:
            reply = "Every step:\n\n" + "\n".join(f"{i}. Step {i}" for i in range(1, 41)) + f"\n\nThat's every step, run {next_run(msgs, 'every step, run ')}."
            # The walk scrolls up while this streams, then checks the turn hasn't finished. Maestro's steps take
            # anywhere from 1 s to 40 s each (run 42364181801: the iOS walk's swipes took 33 s, and a 100 s reply
            # had finished before the check), so no pace is slow enough: hold the rest until the walk says so.
            pace, hold = 0.3, HOLD_AT
            RELEASE.clear()
        elif "ask-me" in text and "question" in tools:
            call = ("question", {"questions": [{"header": "Database", "question": "Which database should the cache use?",
                                                "options": [{"label": "SQLite", "description": "Local file"},
                                                            {"label": "Redis", "description": "Shared server"}]}]})
        else:
            reply = REPLY

        self.send_response(200); self.send_header("content-type", "text/event-stream"); self.end_headers()

        def chunk(delta, finish=None):
            d = {"id": "x", "object": "chat.completion.chunk", "created": int(time.time()), "model": "fake-model",
                 "choices": [{"index": 0, "delta": delta, "finish_reason": finish}]}
            self.wfile.write(f"data: {json.dumps(d)}\n\n".encode()); self.wfile.flush()

        if call:
            chunk({"role": "assistant", "tool_calls": [{"index": 0, "id": "call_%d" % int(time.time() * 1000), "type": "function", "function": {"name": call[0], "arguments": ""}}]})
            chunk({"tool_calls": [{"index": 0, "function": {"arguments": json.dumps(call[1])}}]})
            chunk({}, "tool_calls")
        else:
            chunk({"role": "assistant", "content": ""})
            head, sep, tail = reply.partition(hold) if hold else (reply, "", "")
            for n, part in enumerate([head, sep + tail] if sep else [head]):
                if n:
                    LOG.write(f"{time.strftime('%H:%M:%S')} hold\n"); LOG.flush()
                    deadline = time.time() + HOLD_MAX
                    # An SSE comment now and then, so nothing between here and the app takes the quiet for a dead stream.
                    while not RELEASE.wait(2) and time.time() < deadline:
                        self.wfile.write(b": hold\n\n"); self.wfile.flush()
                for word in part.split(" "):
                    chunk({"content": word + " "})
                    time.sleep(pace)
            chunk({}, "stop")
        self.wfile.write(b"data: [DONE]\n\n"); self.wfile.flush()


ThreadingHTTPServer(("127.0.0.1", PORT), H).serve_forever()
