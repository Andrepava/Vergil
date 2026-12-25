import { it } from 'node:test';
import assert from 'node:assert/strict';
import { translateMessage } from '../src/i18n/translations.ts';
import { actionable, candidateKey, selectedUpdates, selectionCounts } from '../src/utils/winGetSelection.ts';

it('keeps catalog counts and bulk selection consistent for the six offered updates', () => {
  const rows = (['NoInstaller', 'NoInstaller', 'NotApplicable', 'Integrity', 'InUse', null] as const)
    .map((selectionReason, i) => ({ packageId: 'Test.' + i, name: 'Test', source: 'winget', installedVersion: '1',
      availableVersion: '2', isAmbiguous: i === 5, selectionReason }));
  assert.deepEqual(selectionCounts(rows), { offered: 6, actionable: 1, blocked: 4, excluded: 1, retryable: 1 });
  assert.deepEqual(selectedUpdates(rows, rows.map(candidateKey)), [rows[4]]);
  assert.equal(actionable({ ...rows[4], selectionReason: 'Pinned' }), false);
  assert.equal(actionable({ ...rows[4], selectionReason: 'HistoryUnavailable' }), false);
  assert.equal(actionable({ ...rows[4], selectable: false }), false);
  assert.notEqual(candidateKey(rows[4]), candidateKey({ ...rows[4], installedVersion: '1.0' }));
});

it('explains each outcome in Italian and localizes the Windows restart instructions', () => {
  for (const [reason, expected] of Object.entries({
    NoInstaller: /Nessun installer applicabile/, Integrity: /integrità non superata/,
    NotApplicable: /reinstallazione manuale/, InUse: /in uso/, ReportedSuccess: /univocamente/,
    DifferentVersion: /diversa da quella richiesta/, historicalPending: /Verifica lo stato/,
    uncertain: /Impossibile confermare/, verified: /installata verificata/
  })) assert.match(translateMessage('it', 'security.winget.' + reason), expected);
  for (const field of ['deferred', 'prerequisite', 'initiated', 'failed']) {
    const text = translateMessage('it', 'notif.winget.summary', { [field]: 'Test.App' });
    assert.equal(text.includes('Riavvia il sistema'), field === 'deferred' || field === 'prerequisite');
  }
});

it('retains deferred restart evidence without prompting a restart during confirmed installer activity', () => {
  for (const language of ['en', 'it'] as const) {
    const params = { deferred: 'Test.Earlier', installerActive: '1', halted: '1', stopReason: 'descendants',
      stopPackage: 'Test.Later', verified: '1', failed: '0', skipped: '0', pending: '1', withheldCount: '1', inconclusive: '0' };
    const text = translateMessage(language, 'notif.winget.summary', params);
    assert.doesNotMatch(text, /manually|manualmente|Start →/);
    assert.ok(text.includes(translateMessage(language, 'notif.winget.restartPending', params)));
    assert.ok(text.includes(translateMessage(language, 'security.winget.InstallerActive')));
  }
});

it('selects only the reviewed source and target version', () => {
  const first = { packageId: 'Vendor.App', name: 'App', availableVersion: '2', installedVersion: '1', source: 'winget', isAmbiguous: false };
  const rows = [first, { ...first, source: 'msstore' }, { ...first, availableVersion: '3' }];
  for (const row of rows) assert.deepEqual(selectedUpdates(rows, [candidateKey(row)]), [row]);
});

it('renders batch counts, deferrals and stop reasons in both languages', () => {
  for (const language of ['en', 'it'] as const) {
    const params = {
      verified: '2', failed: '1', skipped: '3', inconclusive: '4', pending: '0',
      withheldCount: '2', withheld: 'Test.E, Test.F', deferred: 'Test.A, Test.B', halted: '1'
    };
    for (const reason of ['initiated', 'prerequisite', 'busy']) {
      const text = translateMessage(language, 'notif.winget.summary', { ...params, [reason]: 'Test.D' });
      assert.match(text, language === 'it' ? /Verificati 2.*non riusciti 1.*ignorati 3/ : /Verified 2.*failed 1.*skipped 3/);
      if (reason === 'initiated') {
        assert.doesNotMatch(text, /manually|manualmente/);
      } else {
        assert.match(text, language === 'it' ? /Riavvia Windows manualmente/ : /Restart Windows manually/);
      }
      assert.ok(text.includes(translateMessage(language, 'notif.winget.' + reason, { [reason]: 'Test.D' })));
      assert.ok(text.includes(params.withheld) && text.includes(params.deferred));
      assert.doesNotMatch(text, /[{}]|notif\./);
    }
    const clean = translateMessage(language, 'notif.winget.summary', {
      ...params, withheld: '', halted: '0', deferred: ''
    });
    assert.doesNotMatch(clean, /Windows|interrotta|stopped/);
  }
});

it('identifies the interrupted package and persistence stage separately from withheld packages', () => {
  const cases = [
    ['intentPersistence', 'update intent', 'richiesta di aggiornamento'],
    ['dispatchPersistence', 'dispatch record', 'avvio previsto'],
    ['runningPersistence', 'running state', 'stato di esecuzione'],
    ['terminalPersistence', 'final state', 'stato finale']
  ];
  for (const language of ['en', 'it'] as const) {
    for (const [stopReason, en, it] of cases) {
      const beforeLaunch = stopReason === 'intentPersistence' || stopReason === 'dispatchPersistence';
      const text = translateMessage(language, 'notif.winget.summary', {
        verified: '1', failed: beforeLaunch ? '1' : '0', skipped: '0', inconclusive: '0',
        pending: beforeLaunch ? '0' : '1', withheldCount: '1', withheld: 'Test.C', deferred: 'Test.A',
        halted: '1', stopReason, stopPackage: 'Test.B'
      });
      assert.ok(text.includes(language === 'en' ? en : it));
      if (beforeLaunch) assert.match(text, language === 'en' ? /WinGet was not launched/ : /WinGet non è stato avviato/);
      assert.match(text, /Test\.B.*Windows.*Test\.A.*Test\.C/);
      assert.doesNotMatch(text, /[{}]|notif\./);
    }
  }
});
