import { spawnSync } from 'node:child_process';
import { join } from 'node:path';

const result = spawnSync(process.execPath, [
  '--test', '--test-reporter=junit',
  '--test-reporter-destination=' + join(process.env.CMWF_ARTIFACT_DIRECTORY, 'results.xml'),
  ...process.argv.slice(2)
], { stdio: 'inherit' });
process.exitCode = result.status ?? 1;
