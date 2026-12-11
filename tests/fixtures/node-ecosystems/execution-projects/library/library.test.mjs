import { equal } from 'node:assert/strict';
import test from 'node:test';
import { square } from './dist/index.js';

test('square of a negative number', () => equal(square(-3), 9));
