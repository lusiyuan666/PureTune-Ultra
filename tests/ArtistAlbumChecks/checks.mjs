import assert from 'node:assert/strict';
import { albumColumns, albumMoved } from '../../web/src/albumGrid.ts';
for (let w = 160; w < 4000; w++) {
  const count = albumColumns(w);
  const card = (w - 20 * (count - 1)) / count;
  assert.ok(card >= 160 && count >= 1 && count <= 8);
  assert.ok(count === 8 || (w - 20 * count) / (count + 1) < 160);
}
assert.equal(albumMoved(5, 5, 8, 9), false);
assert.equal(albumMoved(5, 5, 11, 5), true);
console.log("PASS album grid widths and pointer threshold");
