import { it } from 'node:test';
import assert from 'node:assert/strict';
import { translateMessage } from '../src/i18n/translations.ts';
import { candidateKey, selectedUpdates } from '../src/utils/winGetSelection.ts';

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
