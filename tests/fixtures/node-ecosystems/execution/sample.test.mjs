import assert from 'node:assert/strict';
import test from 'node:test';

test('workspace script runs in the selected package', () => {
  assert.equal(process.env.npm_package_name, 'cmwf-execution-fixture');
});
