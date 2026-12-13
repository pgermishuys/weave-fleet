// Lists the xunit tests in a .cs file as the TRX names them (Namespace.Class[+Nested].Method), for a capability's checks:
//   node scripts/canvas-capabilities/list-dotnet-tests.mjs tests/WeaveFleet.Application.Tests/Canvases/CanvasOpsTests.cs
// A [Theory]'s rows are "Method(arg: …)" in the results; a check names the method and every row has to pass.
import fs from 'node:fs';
function dotnetNames(file) {
  const src = fs.readFileSync(file, 'utf8');
  const lines = src.split('\n');
  let ns = '';
  const stack = []; // {name, depth}
  let depth = 0, pendingTest = false;
  const out = [];
  for (const raw of lines) {
    const line = raw.replace(/\/\/.*$/, '');
    let m;
    if ((m = line.match(/^\s*namespace\s+([\w.]+)\s*;/))) ns = m[1];
    else if ((m = line.match(/^\s*namespace\s+([\w.]+)\s*$/))) ns = m[1];
    if (/\[\s*(Fact|Theory|SkippableFact|SkippableTheory|\w*Fact|\w*Theory)\b/.test(line)) pendingTest = true;
    if ((m = line.match(/^\s*(?:public|internal|private|protected)?\s*(?:sealed\s+|static\s+|abstract\s+|partial\s+)*class\s+(\w+)/)) && !/\bnew\b/.test(line)) {
      stack.push({ name: m[1], depth });
    } else if (pendingTest && (m = line.match(/^\s*(?:public|internal)?\s*(?:async\s+)?(?:static\s+)?[\w<>\[\],.? ]+?\s+(\w+)\s*\(/)) && !/^\s*\[/.test(line)) {
      const cls = stack.map(s => s.name).join('+');
      out.push(`${ns}.${cls}.${m[1]}`);
      pendingTest = false;
    }
    for (const ch of line) { if (ch === '{') depth++; else if (ch === '}') { depth--; while (stack.length && stack[stack.length-1].depth >= depth) stack.pop(); } }
  }
  return out;
}
if (!process.argv[2]) { console.error('usage: list-dotnet-tests.mjs <file.cs>'); process.exit(2); }
for (const n of dotnetNames(process.argv[2])) console.log(n);
