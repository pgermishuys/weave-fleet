#!/usr/bin/env bash
# Starts a throwaway Fleet for the native-app walk-through: a scripted model (fakellm.py), OpenCode 2, Fleet on
# 127.0.0.1:5431 asking for a key, one session with a reply, and "Ask before changes" on so commands wait for you.
# OpenCode 2 is the version ci.yml pins (OPENCODE2_VERSION, installed by the workflow; opencode2 on PATH). Everything
# Fleet and OpenCode write goes under a fresh scratch HOME made here, never the caller's: Fleet deletes and rewrites
# ~/.weave/fleet.db.
# Writes FLEET_URL, LLM_URL (the scripted model, which walk.yaml releases), PAIR_CODE, SCRATCH_HOME, SESSION_ID and
# FLEET_E2E_DIR to $GITHUB_ENV when set, else prints them.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
WORK=${FLEET_E2E_DIR:-$(mktemp -d)}
PORT=5431
LLM_PORT=5031
command -v opencode2 > /dev/null || { echo "opencode2 isn't on PATH"; exit 1; }
[ -z "${OPENCODE2_VERSION:-}" ] || opencode2 --version | grep -qF "$OPENCODE2_VERSION" || { echo "opencode2 isn't $OPENCODE2_VERSION"; exit 1; }
# opencode2 may live under the real HOME; keep its folder on PATH, then move to the scratch one.
OC_DIR=$(dirname "$(command -v opencode2)")
REAL_HOME=$HOME
export HOME=$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/fleet-e2e-home.XXXXXX")
[ "$HOME" != "$REAL_HOME" ] || { echo "scratch HOME equals the real one"; exit 1; }
export PATH="$OC_DIR:$PATH"
# GitHub's runners point XDG_CONFIG_HOME (and friends) at the real home; OpenCode would read its config from there and
# run a real model instead of the scripted one.
export XDG_CONFIG_HOME="$HOME/.config" XDG_DATA_HOME="$HOME/.local/share" XDG_CACHE_HOME="$HOME/.cache" XDG_STATE_HOME="$HOME/.local/state"
unset OPENCODE_CONFIG OPENCODE_CONFIG_DIR OPENCODE_CONFIG_CONTENT OPENCODE_DB
# dotnet keeps its first-run files and NuGet cache under HOME; the built Fleet doesn't need either.
export DOTNET_CLI_HOME="$HOME" DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
mkdir -p "$WORK/fleet" "$HOME/.config/opencode" "$HOME/src/demo-app/pages"

cat > "$HOME/.config/opencode/opencode.json" <<JSON
{
  "\$schema": "https://opencode.ai/config.json",
  "model": "fakellm/fake-model",
  "small_model": "fakellm/fake-model",
  "provider": { "fakellm": { "npm": "@ai-sdk/openai-compatible", "options": { "baseURL": "http://127.0.0.1:$LLM_PORT/v1", "apiKey": "x" },
    "models": { "fake-model": { "name": "Fake", "tool_call": true, "limit": { "context": 300000, "output": 4000 } } } } }
}
JSON

python3 "$ROOT/mobile/e2e/fakellm.py" $LLM_PORT "$WORK/fakellm.log" > /dev/null 2>&1 &

# A page the agent shows with fleet_page_show: three options, a click on one is a pick Fleet's bar can send.
cat > "$HOME/src/demo-app/pages/paging.html" <<'HTML'
<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>How should the results table page?</title>
<style>
  /* Fleet gives a page that uses its variables its ground, text and padding; the page adds none of its own. */
  body { margin: 0; font: var(--fleet-font-size, 15px)/1.45 var(--fleet-font-sans, system-ui, sans-serif); color: var(--fleet-text, #222); background: var(--fleet-bg, #fff); }
  h1 { font-size: 1.25em; margin: 0 0 4px; }
  p.lead { margin: 0 0 16px; color: var(--fleet-muted, #666); }
  .option { display: block; width: 100%; box-sizing: border-box; text-align: left; margin: 0 0 10px; padding: 12px 14px; cursor: pointer;
    font: inherit; color: inherit; background: var(--fleet-surface, #f5f5f5); border: 1px solid var(--fleet-border, #ddd); border-radius: var(--fleet-radius, 8px); }
  .option b { display: block; }
  .option span { color: var(--fleet-muted, #666); }
  .option.selected { background: var(--fleet-accent-surface, #e6efff); border-color: var(--fleet-accent, #2f6fed); box-shadow: 0 0 0 1px var(--fleet-accent, #2f6fed); }
</style></head>
<body>
  <h1>How should the results table page?</h1>
  <p class="lead">Tap one; the bar below sends it.</p>
  <button class="option" data-fleet-choice="infinite" data-fleet-summary="Infinite scroll"><b>A. Infinite scroll</b><span>Rows load as you reach the bottom.</span></button>
  <button class="option" data-fleet-choice="paged" data-fleet-summary="Paged table"><b>B. Paged table</b><span>Twenty rows a page, with next and previous.</span></button>
  <button class="option" data-fleet-choice="monthly" data-fleet-summary="Month by month"><b>C. Month by month</b><span>One month at a time, newest first.</span></button>
  <script>
    document.addEventListener("click", function (e) {
      var o = e.target.closest("[data-fleet-choice]");
      if (!o) return;
      document.querySelectorAll(".option.selected").forEach(function (x) { x.classList.remove("selected"); });
      o.classList.add("selected");
    });
  </script>
</body></html>
HTML

# A 40-line module for the scripted model's edit-file keyword: its edit changes three lines in the middle.
mkdir -p "$HOME/src/demo-app/src"
python3 - "$HOME/src/demo-app/src/paginate.py" <<'PY'
import sys
head = ['"""Splits a list of rows into pages."""', "", "DEFAULT_SIZE = 20", "", ""]
for n in range(1, 4):
    head += [f"def page_{n}(rows, size=DEFAULT_SIZE):", f'    """Page {n} of the rows."""', f"    start = {n - 1} * size", "    return rows[start:start + size]", "", ""]
body = ["def last_page(total, size=DEFAULT_SIZE):", '    """The index of the last page."""',
        "    last = total // size", "    if last * size == total:", "        last -= 1", "    return last", "", ""]
tail = ["def first_page(rows, size=DEFAULT_SIZE):", '    """Page 0 of the rows."""', "    return rows[:size]", "", "",
        "def page_count(total, size=DEFAULT_SIZE):", '    """How many pages total rows need."""', "    return last_page(total, size) + 1"]
open(sys.argv[1], "w").write("\n".join(head + body + tail) + "\n")
PY
( cd "$HOME/src/demo-app" && git init -q && echo "# demo" > README.md && git add . && git -c user.email=e2e@example.com -c user.name=e2e commit -qm init )

# Fleet's build output sits under a runtime folder (bin/Debug/net10.0/<rid>/) on some platforms.
DLL=$(find "$ROOT/src/WeaveFleet.Api/bin/Debug" -name WeaveFleet.Api.dll -not -path "*/ref/*" | head -1)
Fleet__Host=127.0.0.1 Fleet__Port=$PORT Fleet__Auth__RequireToken=true Fleet__DatabasePath="$WORK/fleet/fleet.db" \
  Fleet__AnalyticsEnabled=false Fleet__Update__CheckOnStartup=false ASPNETCORE_ENVIRONMENT=Production \
  dotnet "$DLL" > "$WORK/fleet.log" 2>&1 &
for _ in $(seq 120); do grep -q "Now listening" "$WORK/fleet.log" 2>/dev/null && break; sleep 1; done
grep -q "Now listening" "$WORK/fleet.log" || { tail -50 "$WORK/fleet.log"; exit 1; }

TOKEN=$(python3 -c "import json,sys;print(json.load(open(sys.argv[1]))['accessToken'])" "$WORK/fleet/fleet.machine.json")
export FLEET_TOKEN=$TOKEN
. "$ROOT/mobile/e2e/api.sh"
BASE=http://127.0.0.1:$PORT

api -X POST $BASE/api/workspace-roots -d "{\"path\":\"$HOME/src\"}" > /dev/null
# On before the first session: the harness reads it when the session starts, to offer waitForChoice.
api -X PUT $BASE/api/preferences/PageChoice -d '{"value":"true"}' > /dev/null
SESSION=$(FLEET_URL=$BASE FLEET_TOKEN=$TOKEN SCRATCH_HOME=$HOME bash "$ROOT/mobile/e2e/new-session.sh")
api -X PUT $BASE/api/preferences/PermissionLevel -d '{"value":"ask"}' > /dev/null
CODE=$(api -X POST $BASE/api/machine/pairing -d "{\"baseUrl\":\"$BASE\"}" | json_field manualCode)

out=${GITHUB_ENV:-/dev/stdout}
{ echo "FLEET_URL=$BASE"; echo "LLM_URL=http://127.0.0.1:$LLM_PORT"; echo "PAIR_CODE=$CODE"; echo "SCRATCH_HOME=$HOME"; echo "SESSION_ID=$SESSION"; echo "FLEET_TOKEN=$TOKEN"; echo "FLEET_E2E_DIR=$WORK"; } >> "$out"
echo "Fleet ready: session $SESSION, code $CODE"
