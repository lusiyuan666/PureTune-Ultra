import assert from 'node:assert/strict';
import {searchKey, switchSearch} from '../../web/src/searchRoutes.ts';

const initial = [{kind:'discover'}, {kind:'search', keyword:'同名', source:'QQ'}];
const other = switchSearch(initial, 'Netease');
assert.equal(other.length, 2);
assert.equal(initial[1].source, 'QQ');
assert.notEqual(searchKey(initial[1]), searchKey(other[1]));
const more = {...other[1], kind:'search_more', section:'tracks'};
assert.equal(searchKey(more, true), searchKey(other[1]));
assert.notEqual(searchKey(more), searchKey(other[1]));
assert.deepEqual(switchSearch(other, 'QQ'), initial);
assert.equal(switchSearch(other, 'Netease'), other);
assert.equal(switchSearch([more], 'QQ')[0], more);
console.log("SearchChecks passed: 8");
