import { writeFileSync } from 'node:fs';
import { join } from 'node:path';

writeFileSync(join(process.env.CMWF_ARTIFACT_DIRECTORY, 'bundle.js'), 'export const value = 42;\n');
