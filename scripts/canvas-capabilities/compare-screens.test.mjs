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
