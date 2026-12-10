import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { localizeRuntimeText } from '../src/i18n/domainLocalizer.ts';

describe('Task 011F — Recycle Bin Outcome Runtime Localization (EN/IT)', () => {
  it('preserves the unconfirmed S_FALSE disposition and observed count', () => {
    const message = 'Windows Shell returned S_FALSE. Post-operation inspection observed 0 remaining item(s). The deletion outcome is unconfirmed.';
    assert.match(localizeRuntimeText('it', message), /S_FALSE.*0.*non confermato/);
  });

  it('localizes E_UNEXPECTED + verified empty post-observation without claiming already empty or deletion', () => {
    const en =
      'Windows Shell returned E_UNEXPECTED (HRESULT 0x8000FFFF) while emptying the Recycle Bin. Independent post-operation inspection observed 0 remaining items, which reflects only the state after execution and does not prove that the Recycle Bin was already empty beforehand or that items were deleted.';

    assert.equal(localizeRuntimeText('en', en), en);

    const itText = localizeRuntimeText('it', en);
    assert.notEqual(itText, en);
    assert.match(itText, /E_UNEXPECTED \(HRESULT 0x8000FFFF\)/);
    assert.match(itText, /0 elementi residui/);
    assert.match(itText, /non dimostra che il Cestino fosse già vuoto prima/i);
  });

  it('localizes E_UNEXPECTED + nonempty and E_UNEXPECTED + unavailable post-observation preserving HRESULTs and counts', () => {
    const enNonEmpty =
      'Windows Shell failed to empty the Recycle Bin (E_UNEXPECTED, HRESULT 0x8000FFFF). Post-operation inspection still observed 5 item(s) remaining in the Recycle Bin.';
    const itNonEmpty = localizeRuntimeText('it', enNonEmpty);
    assert.notEqual(itNonEmpty, enNonEmpty);
    assert.match(itNonEmpty, /E_UNEXPECTED, HRESULT 0x8000FFFF/);
    assert.match(itNonEmpty, /5 elemento\/i nel Cestino/);

    const enUnavailable =
      'Windows Shell failed to empty the Recycle Bin (E_UNEXPECTED, HRESULT 0x8000FFFF), and post-operation Recycle Bin inspection was unavailable (HRESULT 0x80070005).';
    const itUnavailable = localizeRuntimeText('it', enUnavailable);
    assert.notEqual(itUnavailable, enUnavailable);
    assert.match(itUnavailable, /E_UNEXPECTED, HRESULT 0x8000FFFF/);
    assert.match(itUnavailable, /HRESULT 0x80070005/);
  });

  it('localizes Completed, Cancelled, and post-operation detail notes accurately in Italian', () => {
    const enCompleted =
      'Emptied the live Windows Recycle Bin after native Windows confirmation (post-operation check observed 0 remaining items; exact deleted item count and freed space are unavailable from Windows Shell).';
    const itCompleted = localizeRuntimeText('it', enCompleted);
    assert.notEqual(itCompleted, enCompleted);
    assert.match(itCompleted, /Cestino Windows svuotato/);

    const enCancelled =
      'Recycle Bin emptying was cancelled in the native Windows Shell confirmation dialog (HRESULT 0x800704C7). Post-operation observation shows 4 item(s) currently in the Recycle Bin.';
    const itCancelled = localizeRuntimeText('it', enCancelled);
    assert.notEqual(itCancelled, enCancelled);
    assert.match(itCancelled, /annullato/i);
    assert.match(itCancelled, /HRESULT 0x800704C7/);
    assert.match(itCancelled, /4 elemento\/i/);

    const enPostObs = 'Live post-operation observation: 0 item(s) remaining (0 B).';
    const itPostObs = localizeRuntimeText('it', enPostObs);
    assert.equal(itPostObs, 'Osservazione live post-operazione: 0 elemento/i residui (0 B).');
  });

  it('localizes conservative unsupported-AlreadyEmpty fallback summaries and details in Italian', () => {
    const enDowngraded =
      'Windows Shell returned HRESULT 0x00000000 and independent post-operation inspection observed 0 remaining items, which does not establish whether the Recycle Bin was already empty before execution or whether items were deleted.';
    const itDowngraded = localizeRuntimeText('it', enDowngraded);
    assert.notEqual(itDowngraded, enDowngraded);
    assert.match(itDowngraded, /HRESULT 0x00000000/);
    assert.match(itDowngraded, /non stabilisce se il Cestino fosse già vuoto prima/i);

    const enDetail =
      'Already-empty disposition is not supported by independent initial-state evidence in the current result contract; the empty post-operation observation reflects only the state after execution.';
    const itDetail = localizeRuntimeText('it', enDetail);
    assert.notEqual(itDetail, enDetail);
    assert.match(itDetail, /non è supportata da prove indipendenti sullo stato iniziale/i);

    const enContradicted =
      'Recycle Bin already-empty classification could not be verified (Shell HRESULT 0x00000000) and post-operation inspection did not observe an empty Recycle Bin.';
    const itContradicted = localizeRuntimeText('it', enContradicted);
    assert.notEqual(itContradicted, enContradicted);
    assert.match(itContradicted, /HRESULT Shell 0x00000000/);
  });
});
