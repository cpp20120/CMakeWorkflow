const assert = require('node:assert/strict');
const { writeFileSync } = require('node:fs');
const { join } = require('node:path');
const vscode = require('vscode');

exports.run = async function () {
  const started = performance.now();
  let outcome = 'Passed';
  let message;
  try {
    const extension = vscode.extensions.getExtension('cmakeworkflow-fixture.cmwf-extension-fixture');
    assert.ok(extension);
    await extension.activate();
    assert.equal(await vscode.commands.executeCommand('cmwfFixture.hello'), 'hello');
  } catch (error) {
    outcome = 'Failed';
    message = String(error);
  }
  writeFileSync(join(process.env.CMWF_ARTIFACT_DIRECTORY, 'electron.json'), JSON.stringify({
    schemaVersion: 1,
    cases: [{ id: 'command.hello', suite: 'extension-host', name: 'Activates the extension and calls its command',
      outcome, attempt: 1, durationSeconds: (performance.now() - started) / 1000, message }]
  }));
  if (outcome !== 'Passed') throw new Error(message);
};
