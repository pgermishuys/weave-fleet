# Sourced by the walk-through's scripts: calls to the scratch Fleet's API. Needs FLEET_TOKEN.

# api <curl args>: prints the response body. On a status that isn't 2xx it prints the status and Fleet's answer (its
# error says why, e.g. a 409 "Failed to spawn harness") to stderr and fails, instead of handing an empty or error body
# on to whatever reads it.
api() {
  local body status
  body=$(mktemp)
  if ! status=$(curl -sS -o "$body" -w '%{http_code}' -H "Authorization: Bearer $FLEET_TOKEN" -H "content-type: application/json" "$@"); then
    echo "Fleet didn't answer: curl $*" >&2
    rm -f "$body"
    return 1
  fi
  if [ "${status:0:1}" != 2 ]; then
    { echo "Fleet answered HTTP $status to: curl $*"; cat "$body"; echo; } >&2
    rm -f "$body"
    return 1
  fi
  cat "$body"
  rm -f "$body"
}

# json_field <a.b.c>: prints that field of the JSON on stdin. Empty input (a failed api call before it) fails quietly:
# api has already said why.
json_field() {
  python3 -c 'import json,sys
d = sys.stdin.read()
if not d.strip(): sys.exit(1)
v = json.loads(d)
for k in sys.argv[1].split("."): v = v.get(k) if isinstance(v, dict) else None
print(v)' "$1"
}
