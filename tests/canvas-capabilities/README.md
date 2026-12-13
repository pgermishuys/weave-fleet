# Canvas capabilities

`capabilities.json` lists every capability of Fleet's canvases (the right panel's tabs and everything that opens, draws
or closes one) and the checks that prove it. CI's **Canvas proof** job reads the results the test jobs already produce
and fails when a listed check failed, didn't run or was skipped. It uploads `proof.html`, a page of
capability → checks → green or red, as the `canvas-proof` artifact, beside the same page from main's last green run.

The point: a change to the canvases can't quietly lose a behaviour. If a refactor deletes or renames a test, the check
that named it goes red until the manifest says what now proves that capability.

## The manifest

```json
{ "capabilities": [ {
  "id": "app-strip",
  "group": "Apps (strip on a browser tab)",
  "what": "Start/Restart, Stop, Output; only with appId",
  "setups": ["D", "N"],
  "checks": [
    { "suite": "client", "file": "client/src/components/canvas/__tests__/BrowserCanvas.test.ts",
      "name": "BrowserCanvas > offers Start for a stopped app, and shows the current run's output while it starts" }
  ]
} ] }
```

- `setups`: where it has to work. D desktop alone, N node + desktop, MM several machines, Br browser, Ph phone app,
  PW phone web (`/phone`).
- `checks`: `suite` is `client` (vitest), `dotnet` (any .NET test project, including IntegrationTests in the Live job),
  `e2e` (the Playwright project) or `mobile` (the phone app's `bun test`). `file` is the repo path of the test file.
  `name` is the test's name as the runner reports it:
  - **client** and **mobile**: the describe blocks and the test, joined with ` > `: `useCanvasesStore file tabs > unpinFile > leaves a preview alone`.
  - **dotnet** and **e2e**: the fully qualified name from the TRX: `WeaveFleet.Application.Tests.Canvases.CanvasOpsTests.Open_Page_NeedsAnObject`.
    A `[Theory]` is named by its method; every row has to pass.
- `"checks": []` is a gap, shown as "no check yet". The proof warns about gaps for now (`--allow-uncovered`); once the
  unit and E2E pieces of the canvas work have landed, the flag comes off and a gap fails CI.

## Adding a capability or a check

1. Write the test the way you would anyway.
2. Add its name to the capability's `checks` (or add the capability). Copy names, don't paraphrase:
   - vitest: `cd client && bunx vitest run <file> --reporter=json --outputFile=/tmp/v.json`, then the name is
     `[...ancestorTitles, title].join(' > ')` of each entry in `testResults[].assertionResults`.
   - .NET: `node scripts/canvas-capabilities/list-dotnet-tests.mjs <path/to/Tests.cs>` lists the names.
3. Run the proof (below). A typo in a name shows up as "did not run".

A pull request that touches the manifest or the script runs every suite (`.github/scripts/ci-changes.sh`), so a name
that doesn't exist can't pass as "not run on this pull request".

## Running the proof locally

```sh
# 1. Results of the suites you care about, in any folder:
cd client && bunx vitest run src/stores src/components/canvas --reporter=json --outputFile=$TMPDIR/results/vitest.json
dotnet test tests/WeaveFleet.Application.Tests --filter "FullyQualifiedName~.Canvases." --logger trx --results-directory $TMPDIR/results
(cd mobile && bun test src/fleet --reporter=junit --reporter-outfile=$TMPDIR/results/mobile.xml)

# 2. The proof. Suites you didn't run are listed in --not-run, otherwise their checks fail as "did not run".
node scripts/canvas-capabilities/proof.mjs --results $TMPDIR/results --out $TMPDIR/proof \
  --allow-uncovered --not-run e2e
# open $TMPDIR/proof/proof.html
```

Other options: `--screens <dir>` links `<capability id>-*.png` screenshots from each capability (E2E tests save them
as `canvas-e2e-screens`), `--compare <older proof.json>` shows two runs side by side, `--label` and `--compare-label`
name them. `node --test scripts/canvas-capabilities/proof.test.mjs` runs the script's own tests.

## In CI

The job runs after the test jobs, reuses their artifacts (`client-test-results-*` with a vitest JSON next to the JUnit
file, `dotnet-unit-test-results-*`, `dotnet-live-test-results-*`, `e2e-test-results-*`, `mobile-test-results-*`) and so
adds no second test run.

- **Pull request**: a suite the path filters skipped (the Changed paths job) shows its checks as "not run on this pull
  request" and doesn't fail: nothing the PR touched can have broken it. A capability is "proven" only when all its checks
  ran green, so one that leans on a skipped suite reads "not run here". main's last proof is shown beside this one.
- **Push to main and dispatches**: nothing is skipped. Every listed check has to have run and passed.
