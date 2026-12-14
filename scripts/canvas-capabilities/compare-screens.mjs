#!/usr/bin/env node
// Compares two folders of canvas E2E screenshots (<id>-<variant>.png), pair by pair.
//
//   node scripts/canvas-capabilities/compare-screens.mjs --base <dir> --head <dir> --out <dir> [options]
//
// For each file name in both folders it counts the pixels that differ (any channel by more than --threshold, default 16)
// and writes compare.json, a self-contained compare.html and, per pair, <name>.side.png (base | head) and <name>.heat.png
// (the head dimmed, differing pixels red). A report, not a gate: it exits 0 unless --max-percent is given and exceeded.
// No dependencies: a small PNG reader and writer on node:zlib (8-bit grey, RGB, RGBA and palette, not interlaced).
//
// Options: --base-label <text> (default "base"), --head-label <text> (default "head"), --threshold <n>, --max-percent <p>
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';

const SIGNATURE = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

export function decodePng(buffer) {
  if (!buffer.subarray(0, 8).equals(SIGNATURE)) throw new Error('not a PNG');
  let pos = 8, header = null, palette = null, trns = null;
  const data = [];
  while (pos < buffer.length) {
    const length = buffer.readUInt32BE(pos);
    const type = buffer.toString('latin1', pos + 4, pos + 8);
    const body = buffer.subarray(pos + 8, pos + 8 + length);
    pos += 12 + length;
    if (type === 'IHDR') header = { width: body.readUInt32BE(0), height: body.readUInt32BE(4), depth: body[8], color: body[9], interlace: body[12] };
    else if (type === 'PLTE') palette = body;
    else if (type === 'tRNS') trns = body;
    else if (type === 'IDAT') data.push(body);
    else if (type === 'IEND') break;
  }
  if (!header) throw new Error('PNG has no header');
  const { width, height, depth, color, interlace } = header;
  if (depth !== 8 || interlace !== 0) throw new Error(`unsupported PNG (depth ${depth}, interlace ${interlace})`);
  const channels = { 0: 1, 2: 3, 3: 1, 4: 2, 6: 4 }[color];
  if (!channels) throw new Error(`unsupported PNG colour type ${color}`);
  const raw = zlib.inflateSync(Buffer.concat(data));
  const stride = width * channels;
  const rows = Buffer.alloc(stride * height);
  for (let y = 0; y < height; y++) {
    const filter = raw[y * (stride + 1)];
    const src = y * (stride + 1) + 1;
    for (let x = 0; x < stride; x++) {
      const a = x >= channels ? rows[y * stride + x - channels] : 0;
      const b = y > 0 ? rows[(y - 1) * stride + x] : 0;
      const c = x >= channels && y > 0 ? rows[(y - 1) * stride + x - channels] : 0;
      let value = raw[src + x];
      if (filter === 1) value += a;
      else if (filter === 2) value += b;
      else if (filter === 3) value += (a + b) >> 1;
      else if (filter === 4) {
        const p = a + b - c, pa = Math.abs(p - a), pb = Math.abs(p - b), pc = Math.abs(p - c);
        value += pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
      } else if (filter !== 0) throw new Error(`bad PNG filter ${filter}`);
      rows[y * stride + x] = value & 255;
    }
  }
  const rgba = Buffer.alloc(width * height * 4);
  for (let i = 0; i < width * height; i++) {
    const s = i * channels, d = i * 4;
    if (color === 6) rows.copy(rgba, d, s, s + 4);
    else if (color === 2) { rgba[d] = rows[s]; rgba[d + 1] = rows[s + 1]; rgba[d + 2] = rows[s + 2]; rgba[d + 3] = 255; }
    else if (color === 0) { rgba[d] = rgba[d + 1] = rgba[d + 2] = rows[s]; rgba[d + 3] = 255; }
    else if (color === 4) { rgba[d] = rgba[d + 1] = rgba[d + 2] = rows[s]; rgba[d + 3] = rows[s + 1]; }
    else { const k = rows[s]; rgba[d] = palette[k * 3]; rgba[d + 1] = palette[k * 3 + 1]; rgba[d + 2] = palette[k * 3 + 2]; rgba[d + 3] = trns && k < trns.length ? trns[k] : 255; }
  }
  return { width, height, rgba };
}

const crcTable = Array.from({ length: 256 }, (_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; return c >>> 0; });
const crc32 = (buf) => { let c = 0xffffffff; for (const byte of buf) c = crcTable[(c ^ byte) & 255] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; };

export function encodePng({ width, height, rgba }) {
  const chunk = (type, body) => {
    const out = Buffer.alloc(12 + body.length);
    out.writeUInt32BE(body.length, 0);
    out.write(type, 4, 'latin1');
    body.copy(out, 8);
    out.writeUInt32BE(crc32(out.subarray(4, 8 + body.length)), 8 + body.length);
    return out;
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width, 0);
  header.writeUInt32BE(height, 4);
  header[8] = 8; header[9] = 6;
  const raw = Buffer.alloc((width * 4 + 1) * height);
  for (let y = 0; y < height; y++) rgba.copy(raw, y * (width * 4 + 1) + 1, y * width * 4, (y + 1) * width * 4);
  return Buffer.concat([SIGNATURE, chunk('IHDR', header), chunk('IDAT', zlib.deflateSync(raw)), chunk('IEND', Buffer.alloc(0))]);
}

/** Compares two decoded images; differing size counts every pixel of the larger canvas that isn't in both as different. */
export function compareImages(a, b, threshold = 16) {
  const width = Math.max(a.width, b.width), height = Math.max(a.height, b.height);
  const heat = Buffer.alloc(width * height * 4);
  let different = 0;
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      const d = (y * width + x) * 4;
      const inA = x < a.width && y < a.height, inB = x < b.width && y < b.height;
      let differs = !(inA && inB);
      if (inA && inB) {
        const pa = (y * a.width + x) * 4, pb = (y * b.width + x) * 4;
        for (let c = 0; c < 4; c++) if (Math.abs(a.rgba[pa + c] - b.rgba[pb + c]) > threshold) { differs = true; break; }
      }
      if (differs) { heat[d] = 255; heat[d + 3] = 255; different++; }
      else if (inB) {
        const pb = (y * b.width + x) * 4;
        for (let c = 0; c < 3; c++) heat[d + c] = 128 + (b.rgba[pb + c] >> 2);
        heat[d + 3] = 255;
      } else heat[d + 3] = 255;
    }
  }
  return { width, height, different, total: width * height, percent: (different / (width * height)) * 100, heat: { width, height, rgba: heat } };
}

function sideBySide(a, b) {
  const height = Math.max(a.height, b.height), gap = 8, width = a.width + gap + b.width;
  const rgba = Buffer.alloc(width * height * 4, 255);
  const blit = (img, left) => { for (let y = 0; y < img.height; y++) img.rgba.copy(rgba, (y * width + left) * 4, y * img.width * 4, (y + 1) * img.width * 4); };
  blit(a, 0);
  blit(b, a.width + gap);
  return { width, height, rgba };
}

const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);

export function compareFolders({ base, head, out, baseLabel = 'base', headLabel = 'head', threshold = 16 }) {
  // download-artifact puts each artifact in a folder of its own (screens/canvas-e2e-screens/x.png): look in every folder.
  const walk = (dir) => fs.readdirSync(dir, { withFileTypes: true })
    .flatMap((e) => (e.isDirectory() ? walk(path.join(dir, e.name)) : e.name.endsWith('.png') ? [path.join(dir, e.name)] : []));
  const index = (dir) => new Map((fs.existsSync(dir) ? walk(dir) : []).map((f) => [path.basename(f), f]).sort(([x], [y]) => (x < y ? -1 : 1)));
  const baseIndex = index(base), headIndex = index(head);
  const baseFiles = [...baseIndex.keys()], headFiles = [...headIndex.keys()];
  fs.mkdirSync(out, { recursive: true });
  const pairs = [];
  for (const name of headFiles.filter((f) => baseFiles.includes(f))) {
    const a = decodePng(fs.readFileSync(baseIndex.get(name)));
    const b = decodePng(fs.readFileSync(headIndex.get(name)));
    const result = compareImages(a, b, threshold);
    const stem = name.replace(/\.png$/, '');
    fs.writeFileSync(path.join(out, `${stem}.side.png`), encodePng(sideBySide(a, b)));
    fs.writeFileSync(path.join(out, `${stem}.heat.png`), encodePng(result.heat));
    pairs.push({ name, different: result.different, total: result.total, percent: result.percent, sizeBase: [a.width, a.height], sizeHead: [b.width, b.height] });
  }
  const report = {
    baseLabel, headLabel, threshold,
    onlyInBase: baseFiles.filter((f) => !headFiles.includes(f)),
    onlyInHead: headFiles.filter((f) => !baseFiles.includes(f)),
    pairs,
    worstPercent: pairs.reduce((m, p) => Math.max(m, p.percent), 0),
    changed: pairs.filter((p) => p.different > 0).length,
  };
  fs.writeFileSync(path.join(out, 'compare.json'), JSON.stringify(report, null, 2));
  fs.writeFileSync(path.join(out, 'compare.html'), html(report));
  return report;
}

const pct = (p) => `${p.toFixed(3)}%`;

export function summary(report) {
  const lines = [`### Canvas screenshots: ${report.headLabel} against ${report.baseLabel}`, '',
    `${report.pairs.length} pairs compared, ${report.changed} differ, worst ${pct(report.worstPercent)} (a pixel differs past ${report.threshold} per channel).`, ''];
  const shown = report.pairs.filter((p) => p.different > 0).sort((x, y) => y.percent - x.percent).slice(0, 15);
  if (shown.length) {
    lines.push('| Screenshot | Differing pixels |', '| --- | ---: |', ...shown.map((p) => `| ${p.name} | ${pct(p.percent)} (${p.different}) |`), '');
  }
  if (report.onlyInHead.length) lines.push(`Only in ${report.headLabel}: ${report.onlyInHead.join(', ')}`, '');
  if (report.onlyInBase.length) lines.push(`Only in ${report.baseLabel}: ${report.onlyInBase.join(', ')}`, '');
  return lines.join('\n');
}

function html(report) {
  const rows = report.pairs.slice().sort((x, y) => y.percent - x.percent).map((p) => {
    const stem = esc(p.name.replace(/\.png$/, ''));
    return `<tr class="${p.different ? 'diff' : 'same'}"><td>${esc(p.name)}</td><td class="n">${pct(p.percent)}</td><td class="n">${p.different}</td>`
      + `<td><a href="${stem}.side.png">side by side</a> · <a href="${stem}.heat.png">heat</a></td></tr>`
      + (p.different ? `<tr><td colspan="4"><img loading="lazy" src="${stem}.heat.png" alt="Where ${stem} differs"></td></tr>` : '');
  }).join('\n');
  return `<!doctype html><html lang="en"><meta charset="utf-8"><title>Canvas screenshots compared</title>
<style>body{font:14px system-ui,sans-serif;margin:24px;color:#222}table{border-collapse:collapse}td{padding:4px 12px;border-bottom:1px solid #ddd}
.n{text-align:right;font-variant-numeric:tabular-nums}tr.diff td:first-child{color:#b00}img{max-width:480px;border:1px solid #ccc}</style>
<h1>Canvas screenshots: ${esc(report.headLabel)} against ${esc(report.baseLabel)}</h1>
<p>${report.pairs.length} pairs, ${report.changed} differ, worst ${pct(report.worstPercent)}. A pixel differs when a channel is off by more than ${report.threshold}.</p>
<table><tr><th>Screenshot</th><th>Differing</th><th>Pixels</th><th>Images</th></tr>${rows}</table>
${report.onlyInHead.length ? `<p>Only in ${esc(report.headLabel)}: ${esc(report.onlyInHead.join(', '))}</p>` : ''}
${report.onlyInBase.length ? `<p>Only in ${esc(report.baseLabel)}: ${esc(report.onlyInBase.join(', '))}</p>` : ''}</html>`;
}

if (import.meta.url === `file://${process.argv[1]}`) {
  const args = {};
  for (let i = 2; i < process.argv.length; i += 2) args[process.argv[i].replace(/^--/, '')] = process.argv[i + 1];
  if (!args.base || !args.head || !args.out) { console.error('usage: compare-screens.mjs --base <dir> --head <dir> --out <dir>'); process.exit(2); }
  const report = compareFolders({ base: args.base, head: args.head, out: args.out, baseLabel: args['base-label'], headLabel: args['head-label'], threshold: args.threshold ? Number(args.threshold) : 16 });
  let text = summary(report);
  // Nothing to compare is a finding, never a quiet "0 pairs".
  const empty = report.pairs.length === 0;
  if (empty) text = `### Canvas screenshots: NOT COMPARED\n\n:warning: 0 pairs compared (${report.baseLabel}: ${report.onlyInBase.length} screenshots, ${report.headLabel}: ${report.onlyInHead.length}). The screenshots of the two sides did not line up.\n\n` + text;
  console.log(text);
  if (process.env.GITHUB_STEP_SUMMARY) fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, text + '\n');
  if (empty) { console.error('::error::0 screenshot pairs compared'); process.exit(1); }
  if (args['max-percent'] && report.worstPercent > Number(args['max-percent'])) process.exit(1);
}
