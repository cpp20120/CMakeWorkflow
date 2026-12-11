import { equal } from 'node:assert/strict';
import test from 'node:test';

test('pnpm selected the core package', () => equal(process.env.npm_package_name, '@cmwf/core-example'));
