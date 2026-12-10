import { it } from 'node:test';
import assert from 'node:assert/strict';
import { candidateKey, selectedUpdates } from '../src/utils/winGetSelection.ts';

it('selects only the reviewed source and target version', () => {
  const first = { packageId: 'Vendor.App', name: 'App', availableVersion: '2', installedVersion: '1', source: 'winget', isAmbiguous: false };
  const rows = [first, { ...first, source: 'msstore' }, { ...first, availableVersion: '3' }];
  for (const row of rows) assert.deepEqual(selectedUpdates(rows, [candidateKey(row)]), [row]);
});
