import test from 'node:test';
import assert from 'node:assert/strict';
import { decodePng, encodePng, compareImages } from './compare-screens.mjs';

const solid = (w, h, [r, g, b]) => {
  const rgba = Buffer.alloc(w * h * 4);
  for (let i = 0; i < w * h; i++) rgba.set([r, g, b, 255], i * 4);
  return { width: w, height: h, rgba };
};

test('a PNG survives a round trip', () => {
  const img = solid(5, 3, [10, 200, 30]);
  const back = decodePng(encodePng(img));
  assert.equal(back.width, 5);
  assert.deepEqual([...back.rgba], [...img.rgba]);
});

test('identical images differ in 0 pixels, and small steps stay under the threshold', () => {
  assert.equal(compareImages(solid(4, 4, [0, 0, 0]), solid(4, 4, [0, 0, 0])).different, 0);
  assert.equal(compareImages(solid(4, 4, [0, 0, 0]), solid(4, 4, [16, 0, 0])).different, 0);
  assert.equal(compareImages(solid(4, 4, [0, 0, 0]), solid(4, 4, [17, 0, 0])).different, 16);
});

test('a different size counts the extra area as different', () => {
  const r = compareImages(solid(2, 2, [0, 0, 0]), solid(4, 2, [0, 0, 0]));
  assert.equal(r.different, 4);
  assert.equal(r.total, 8);
});

test('pairs are found whichever folder each artifact sits in (download-artifact nests them)', async () => {
  const fs = await import('node:fs'), os = await import('node:os'), path = await import('node:path');
  const { compareFolders } = await import('./compare-screens.mjs');
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'cmp-'));
  const png = encodePng(solid(3, 3, [1, 2, 3]));
  fs.mkdirSync(path.join(root, 'base'));
  fs.mkdirSync(path.join(root, 'head/canvas-e2e-screens'), { recursive: true });
  fs.writeFileSync(path.join(root, 'base/a-dark.png'), png);
  fs.writeFileSync(path.join(root, 'head/canvas-e2e-screens/a-dark.png'), png);
  const report = compareFolders({ base: path.join(root, 'base'), head: path.join(root, 'head'), out: path.join(root, 'out') });
  assert.equal(report.pairs.length, 1);
  assert.equal(report.worstPercent, 0);
});
