import { createRoot } from 'react-dom/client';
import { flushSync } from 'react-dom';
import { SecurityPage } from '../../src/pages/SecurityPage';
import { I18nProvider } from '../../src/i18n/I18nContext';
import { translateMessage } from '../../src/i18n/translations';

const transport = new EventTarget();
window.chrome ??= {};
window.chrome.webview = transport;
let state, requests;
transport.postMessage = raw => {
  const { action, requestId, operationInstanceId, confirmed } = JSON.parse(raw);
  const reply = payload => transport.dispatchEvent(new MessageEvent('message', {
    data: JSON.stringify({ action, requestId, ok: !!payload, payload })
  }));
  if (action === 'security:getState') reply(state);
  else if (action === 'updates:reconcile') reply({ attempted: true, remainingUnresolvedCount: 1 });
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

(async () => {
  for (const language of ['en', 'it']) await exercise(language);
  return 'PASS';
})().catch(error => error.message + '\n' + error.stack).then(result =>
  fetch(location.href, { method: 'POST', body: result }));
