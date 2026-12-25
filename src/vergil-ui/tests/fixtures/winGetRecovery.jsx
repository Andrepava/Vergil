import { createRoot } from 'react-dom/client';
import { flushSync } from 'react-dom';
import { SecurityPage } from '../../src/pages/SecurityPage';
import { I18nProvider } from '../../src/i18n/I18nContext';
import { translateMessage } from '../../src/i18n/translations';

const transport = new EventTarget();
window.chrome ??= {};
window.chrome.webview = transport;
let state, requests, verified;
transport.postMessage = raw => {
  const { action, requestId, operationInstanceId, confirmed } = JSON.parse(raw);
  const reply = payload => transport.dispatchEvent(new MessageEvent('message', {
    data: JSON.stringify({ action, requestId, ok: !!payload, payload })
  }));
  if (action === 'security:getState') reply(state);
  else if (action === 'updates:reconcile' && operationInstanceId) {
    requests.push(operationInstanceId);
    reply({ attempted: true, remainingUnresolvedCount: 0, targetVersionVerified: verified });
  } else if (action === 'updates:installSelected') {
    requests.push(JSON.parse(raw));
    reply({ started: false, message: 'Fixture' });
  } else if (action === 'updates:reconcile') reply({ attempted: true, remainingUnresolvedCount: 1 });
  else if (action === 'updates:recoverInterrupted') {
    requests.push({ operationInstanceId, confirmed });
    reply({ cleared: false, cancelledByUser: true });
  } else throw new Error('Unexpected request ' + action);
};

async function exercise(language) {
  const container = document.getElementById('root');
  const root = createRoot(container);
  const t = key => translateMessage(language, 'security.winget.' + key);
  const button = key => [...document.querySelectorAll('button')].find(el => el.textContent === t(key));
  const check = (condition, label) => {
    if (!condition) throw new Error(language + ' ' + label);
  };
  const settle = async () => {
    // Wait for React to commit the bridge response, including the end of busyAction.
    const deadline = performance.now() + 3000;
    while (!button('reconcileButton') || button('reconcileButton').disabled) {
      check(performance.now() < deadline, 'waiting for recovery controls');
      await new Promise(resolve => setTimeout(resolve, 10));
    }
  };
  const click = async key => {
    flushSync(() => button(key).click());
    await settle();
  };
  const op = { operationInstanceId: 'fixture1', packageName: 'Fixture', packageId: 'Test.One',
    targetVersion: '2', reason: 'STALE PROCESS DIAGNOSTIC' };
  const snapshot = { unresolvedWinGetOperations: [op], winGetCapability: { isAvailable: true },
    progress: { isRunning: false }, recentResults: [] };
  state = snapshot;
  requests = [];
  flushSync(() => root.render(
    <I18nProvider language={language} unitSystem="binary">
      <SecurityPage hostAvailable defenderStatus={null} onRefreshDefender={() => {}} />
    </I18nProvider>
  ));
  await settle();
  check(button('recoverAction')?.disabled, 'missing eligibility');
  op.recoveryEligible = true;
  await click('reconcileButton');
  await click('recoverAction');
  check(button('recoverAction').getAttribute('aria-expanded') === 'true', 'expanded control');
  check(!button('recoverConfirmNativeButton').disabled, 'eligible');
  op.recoveryEligible = false;
  await click('reconcileButton');
  check(button('recoverAction').disabled && button('recoverConfirmNativeButton').disabled, 'revoked without reason');
  await click('recoverConfirmNativeButton');
  check(!requests.length, 'no recovery while blocked');
  Object.assign(op, { recoveryReason: 'RebootRequired', rebootEvidenceRequired: true,
    processTreeObservationIncomplete: true, recoveryBlockedReason: 'RAW BACKEND ERROR' });
  await click('reconcileButton');
  const alert = document.querySelector('[role=alert]')?.textContent;
  check(alert === t('RebootRequired') && alert.includes(language === 'it' ? 'riavvio di Windows' : 'Windows restart'), 'reboot alert');
  const diagnostics = container.querySelector('details');
  check(container.textContent.includes(t('recoverHistory')) && diagnostics && !diagnostics.open, 'history');
  check(diagnostics.textContent.includes('STALE PROCESS') && diagnostics.textContent.includes('RAW BACKEND'), 'technical record');
  Object.assign(op, { recoveryReason: 'InstallerActive', rebootEvidenceEstablished: true });
  await click('reconcileButton');
  check(container.textContent.includes(t('InstallerActive')) && button('recoverConfirmNativeButton').disabled, 'active');
  Object.assign(op, { recoveryEligible: true, recoveryReason: null, recoveryBlockedReason: null });
  await click('reconcileButton');
  check(container.textContent.includes(t('recoverRebootVerifiedBadge')), 'verified reboot');
  state = null;
  await click('reconcileButton');
  check(button('recoverConfirmNativeButton').disabled, 'unavailable snapshot fails closed');
  state = snapshot;
  await click('reconcileButton');
  await click('recoverConfirmNativeButton');
  check(requests.length === 1 && requests[0].confirmed && requests[0].operationInstanceId === op.operationInstanceId, 'native request');
  check(container.textContent.includes(t('recoverCancelled')), 'cancellation feedback');
  root.unmount();
}

async function exerciseRestartGuidance(language) {
  const container = document.getElementById('root');
  const t = (key, params) => translateMessage(language, key, params);
  const check = (condition, label) => { if (!condition) throw new Error(language + ' ' + label); };
  const deferred = { operationInstanceId: 'earlier', packageId: 'Test.Earlier', targetVersion: '2',
    disposition: 'Deferred', rebootVerified: false };
  const later = { operationInstanceId: 'later', packageId: 'Test.Later', packageName: 'Later', targetVersion: '2' };
  for (const kind of ['Prerequisite', 'Initiated', 'RebootRequired', 'InstallerActive']) {
    const active = kind === 'InstallerActive';
    const historical = kind === 'RebootRequired';
    const stopped = active || historical;
    const root = createRoot(container);
    state = { winGetCapability: { isAvailable: true }, progress: { isRunning: false, totalCount: 3,
      batchSummary: { verified: '1', failed: '0', skipped: '0', pending: stopped ? '1' : '0',
        withheldCount: '1', inconclusive: '0', halted: '1', deferred: deferred.packageId } },
      recentResults: [], winGetRestartNotices: stopped ? [deferred] : [deferred, { ...later, disposition: kind, rebootVerified: false }],
      unresolvedWinGetOperations: stopped ? [{ ...later, recoveryReason: kind, recoveryEligible: false,
        descendantProcesses: [{ processId: 101, creationTime100ns: 500, executableName: 'fixture.exe' }],
        processTreeObservationIncomplete: historical, rebootEvidenceRequired: historical, rebootEvidenceEstablished: false }] : [] };
    requests = [];
    flushSync(() => root.render(<I18nProvider language={language} unitSystem="binary">
      <SecurityPage hostAvailable defenderStatus={null} onRefreshDefender={() => {}} />
    </I18nProvider>));
    const deadline = performance.now() + 3000;
    let panel;
    while (!(panel = [...container.querySelectorAll('[role=status]')].find(el => el.textContent.includes(deferred.packageId)))) {
      check(performance.now() < deadline, kind + ' missing earlier restart requirement');
      await new Promise(resolve => setTimeout(resolve, 10));
    }
    const text = panel.textContent;
    const manual = historical || kind === 'Prerequisite';
    check(container.textContent.includes(t('security.winget.howRestart')) === manual, kind + ' manual Start menu guidance');
    check(text.includes(t('notif.winget.deferred', { deferred: deferred.packageId })) === manual, kind + ' manual restart verb');
    if (active) check(text.includes(t('security.winget.InstallerActive')) &&
      text.includes(t('notif.winget.restartPending', { deferred: deferred.packageId })), 'wait and verify with deferral visible');
    if (historical) check(container.textContent.includes(t('security.winget.RebootRequired')), 'historical recovery');
    if (!stopped) check(text.includes(later.packageId), kind + ' stop notice');
    check(!requests.length, 'no mutation');
    root.unmount();
  }
}

async function exerciseBatch(language) {
  const container = document.getElementById('root');
  const t = (key, params) => translateMessage(language, key, params);
  const text = () => container.textContent;
  const button = (key, params) => [...container.querySelectorAll('button')].find(el => el.textContent === t(key, params));
  const check = (condition, label) => { if (!condition) throw new Error(language + ' ' + label); };
  const until = async (condition, label) => {
    const end = performance.now() + 3000;
    while (!condition()) {
      check(performance.now() < end, label);
      await new Promise(resolve => setTimeout(resolve, 10));
    }
  };
  const row = { name: 'Fixture', packageId: 'Test.App', source: 'winget', installedVersion: '1', availableVersion: '2' };
  const id = 'op-' + language;
  const notice = { packageId: row.packageId, targetVersion: '2', operationInstanceId: id,
    disposition: 'Deferred', rebootVerified: false };
  state = { winGetCapability: { isAvailable: true }, progress: { isRunning: true, totalCount: 2, completedCount: 1 },
    recentResults: [{ operationKind: 'WinGetPackageUpdate', targetId: row.packageId, displayName: row.name,
      status: 'Failed', winGetReason: 'Integrity', exitCode: 0x8A150011 | 0, durationMs: 42, summary: 'RAW SUMMARY',
      details: ['RAW DETAIL'], rawOutputExcerpt: 'RAW OUTPUT' }],
    latestWinGetDiscovery: { succeeded: true, summary: 'RAW DISCOVERY', updates: [
      { ...row, selectionReason: 'Integrity', selectable: false, retryOperationId: 'retry1' },
      { ...row, packageId: 'Test.File', selectionReason: 'InUse', selectable: true },
      { ...row, packageId: 'Test.Unknown', isAmbiguous: true }
    ] }, winGetRestartNotices: [] };
  requests = [];
  let root = createRoot(container);
  const render = () => flushSync(() => root.render(<I18nProvider language={language} unitSystem="binary">
    <SecurityPage hostAvailable defenderStatus={null} onRefreshDefender={() => {}} onOperationCompleted={() => {}} />
  </I18nProvider>));
  render();
  await until(() => button('security.winget.retry'), 'catalog');
  check(!button('security.winget.later') && !text().includes('RAW'), 'no premature restart or raw record');
  state.progress = { isRunning: false, totalCount: 2, batchSummary: { verified: '1', failed: '1', skipped: '0',
    pending: '0', withheldCount: '0', inconclusive: '0', deferred: row.packageId } };
  state.winGetRestartNotices = [notice];
  render();
  await until(() => button('security.winget.later'), 'terminal restart notice');
  check(text().split(t('security.winget.howRestart')).length === 2, 'one manual restart instruction');
  flushSync(() => button('security.winget.later').click());
  check(button('security.winget.pendingRestart') && !requests.length, 'postpone');
  flushSync(() => button('common.inspect').click());
  for (const value of ['0x8A150011', 'RAW SUMMARY', 'RAW DETAIL', 'RAW OUTPUT']) check(text().includes(value), value);
  const boxes = () => [...container.querySelectorAll('input[type=checkbox]')];
  const all = [...container.querySelectorAll('button')].find(el => el.textContent === t('common.all') + ' (1)');
  flushSync(() => all.click());
  check(boxes().length === 3 && boxes()[1].checked && boxes()[0].disabled && boxes()[2].disabled, 'bulk');
  flushSync(() => button('security.winget.retry').click());
  const submit = () => button('security.updateSelected', { count: 1 });
  check(submit().disabled && text().includes(t('security.winget.retryReview')) && !requests.length, 'retry review');
  flushSync(() => boxes()[0].click());
  flushSync(() => submit().click());
  await until(() => requests.length === 1 && submit()?.disabled === false, 'confirmed retry');
  check(requests[0].confirmed && requests[0].packages.length === 1 && requests[0].packages[0].retryOperationId === 'retry1',
    'single confirmed retry');
  root.unmount();
  root = createRoot(container);
  render();
  await until(() => button('security.winget.later'), 'outstanding after reopen');
  notice.rebootVerified = true;
  render();
  await until(() => text().includes(t('security.winget.rebooted')), 'boot evidence');
  check(!button('security.winget.later') && !text().includes(t('security.winget.checkedAfter')), 'no invented success');
  for (verified of [false, true]) {
    flushSync(() => button('security.winget.reconcileButton').click());
    await until(() => text().includes(t(verified ? 'security.winget.checkedAfter' : 'security.winget.checkFailed'))
      && !button('security.winget.retry').disabled, 'version check');
    check(requests.at(-1) === id, 'scoped read-only verification');
  }
  flushSync(() => button('security.winget.dismiss').click());
  root.unmount();
  root = createRoot(container);
  render();
  await until(() => button('common.inspect'), 'reopened');
  check(!text().includes(t('security.winget.rebooted')), 'acknowledgement retained');
  root.unmount();
}

(async () => {
  for (const language of ['en', 'it']) {
    await exercise(language);
    await exerciseBatch(language);
    await exerciseRestartGuidance(language);
  }
  return 'PASS';
})().catch(error => error.message + '\n' + error.stack).then(result =>
  fetch(location.href, { method: 'POST', body: result }));
