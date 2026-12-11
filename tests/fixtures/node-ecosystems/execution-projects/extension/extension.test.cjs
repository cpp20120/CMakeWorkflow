const assert = require('node:assert/strict');
const fs = require('node:fs');
const { test } = require('node:test');

test('packaged entry exists', () => assert.equal(fs.existsSync('dist/extension.js'), true));
