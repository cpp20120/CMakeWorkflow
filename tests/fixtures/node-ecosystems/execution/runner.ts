import assert from 'node:assert/strict';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { parseArgs } from 'node:util';

const { values, positionals } = parseArgs({
  allowPositionals: true,
  options: {
    suite: { type: 'string' },
    case: { type: 'string', multiple: true },
    shard: { type: 'string' },
    mode: { type: 'string' }
  }
});
const [command] = positionals;
const output = process.env.CMWF_ARTIFACT_DIRECTORY;
if (!output) throw new Error('Missing workflow artifact directory.');
const tests = [
  { id: 'editor.open', suite: 'editor', name: 'Open document', source: 'runner.ts' },
  { id: 'editor.save', suite: 'editor', name: 'Save document', source: 'runner.ts' },
  { id: 'workspace.file', suite: 'workspace', name: 'Read file', source: 'runner.ts' },
  { id: 'workspace.path', suite: 'workspace', name: 'Resolve path', source: 'runner.ts' }
];
function write(file: string, value: unknown) {
  writeFileSync(join(output!, file), JSON.stringify(value));
}

if (command === 'discover') {
  write('discovery.json', {
    schemaVersion: 1, selectSuite: true, selectCase: true, selectShard: true, tests
  });
} else if (command === 'run') {
  if (values.mode === 'hang') await new Promise(() => setInterval(() => {}, 1_000));
  if (values.mode === 'crash') process.exit(71);
  let selected = tests.filter(test => !values.suite || test.suite === values.suite);
  if (values.case) selected = selected.filter(test => values.case!.includes(test.id));
  if (values.shard) {
    const [index, count] = values.shard.split('/').map(Number);
    assert.ok(Number.isInteger(index) && Number.isInteger(count) && index >= 1 && count >= index);
    selected = selected.filter((_, position) => position % count === index - 1);
  }
  assert.ok(selected.length > 0, 'No cases match the selection.');
  const cases = selected.map(test => {
    const start = performance.now();
    try {
      assert.ok(values.mode !== 'fail' || test.id !== 'editor.open', 'Fixture assertion failed.');
      return { ...test, outcome: 'Passed', attempt: 1, durationSeconds: (performance.now() - start) / 1_000 };
    } catch (error) {
      return { ...test, outcome: 'Failed', attempt: 1, message: String(error), durationSeconds: (performance.now() - start) / 1_000 };
    }
  });
  write('results.json', { schemaVersion: 1, cases });
  write('attachment.json', { fixture: 'external-typescript', selected: selected.map(test => test.id) });
  process.exitCode = cases.some(test => test.outcome === 'Failed') ? 1 : 0;
} else {
  throw new Error('Expected discover or run.');
}
