import { createRoot } from 'react-dom/client';
import { flushSync } from 'react-dom';
import { AppShell } from '../../src/components/AppShell';
import { SettingsPage } from '../../src/pages/SettingsPage';
import { I18nProvider } from '../../src/i18n/I18nContext';
import { translateMessage } from '../../src/i18n/translations';

const noop = () => {};
const tick = () => new Promise(resolve => setTimeout(resolve, 10));
const modal = () => document.querySelector('[aria-modal="true"]');
function check(condition, message) {
  if (!condition) throw new Error(message);
}
function key(key, modifiers = {}) {
  flushSync(() => document.activeElement.dispatchEvent(new KeyboardEvent('keydown', {
    key, bubbles: true, cancelable: true, ...modifiers
  })));
}
function click(element) {
  element.focus();
  flushSync(() => element.click());
}

// Only the desktop message transport is simulated. The clear request remains pending until explicitly answered.
const transport = new EventTarget();
let completeClear;
transport.postMessage = raw => {
  const { action, requestId } = JSON.parse(raw);
  const reply = payload => transport.dispatchEvent(new MessageEvent('message', {
    data: JSON.stringify({ action, requestId, ok: true, payload })
  }));
  if (action === 'storage:getStats') reply({ isHealthy: true, databaseSizeBytes: 0 });
  else if (action === 'storage:clearData') completeClear = () => reply(null);
  else throw new Error('Unexpected fixture request ' + action);
};
window.chrome ??= {};
window.chrome.webview = transport;

async function exercise(language) {
  const root = createRoot(document.getElementById('root'));
  const t = id => translateMessage(language, id);
  const metadata = { productName: 'VERGIL', sections: [], subsystems: [] };
  const settingsState = { settings: { language, unitSystem: 'binary', notifications: {} }, startupStatus: {} };
  flushSync(() => root.render(
    <I18nProvider language={language} unitSystem="binary">
      <AppShell activeSection="settings" metadata={metadata} hostAvailable notifications={{ unreadCount: 0, items: [] }}
        notificationsOpen={false} onSetNotificationsOpen={noop}>
        <SettingsPage metadata={metadata} modeStatus={null} hostAvailable settingsState={settingsState}
          modeBusy={false} settingsBusy={false} settingsError={null} />
      </AppShell>
    </I18nProvider>
  ));
  const search = document.querySelector('.vergil-search-trigger');
  search.focus();
  key('k', { ctrlKey: true });
  check(modal()?.getAttribute('aria-label') === t('shell.quickJump') && document.activeElement.tagName === 'INPUT', 'Quick Jump opening focus');
  key('k', { ctrlKey: true });
  check(!modal() && document.activeElement === search, 'Quick Jump close shortcut and focus return');
  const button = text => [...document.querySelectorAll('button')].find(el => el.textContent === text);
  click(button(t('settings.tab.storage')));
  await tick();
  const trigger = button(t('settings.storage.clearTelemetry'));
  click(trigger);
  const dialog = modal();
  const cancel = button(t('common.cancel'));
  const confirm = button(t('common.confirm'));
  check(document.activeElement === cancel, 'Cancel-first focus');
  check(document.getElementById(dialog.getAttribute('aria-labelledby')).textContent === t('settings.storage.clearTelemetry'), 'translated title');
  check(document.getElementById(dialog.getAttribute('aria-describedby')).textContent === t('settings.storage.confirmClearTelemetry'), 'translated description');
  key('k', { ctrlKey: true });
  check(document.querySelectorAll('[aria-modal="true"]').length === 1 && document.activeElement === cancel, 'Settings retains shortcut ownership');
  key('Tab', { shiftKey: true });
  check(document.activeElement === confirm, 'reverse Tab containment');
  key('Tab');
  check(document.activeElement === cancel, 'forward Tab containment');
  key('Escape');
  check(!modal() && document.activeElement === trigger, 'Settings Escape and focus return');
  click(trigger);
  click(button(t('common.confirm')));
  const busy = modal();
  check(busy && busy.querySelector('button').disabled && completeClear, 'busy clear confirmation');
  key('k', { ctrlKey: true });
  key('Escape');
  check(modal() === busy && document.querySelectorAll('[aria-modal="true"]').length === 1, 'busy modal ownership and dismissal');
  check(busy.contains(document.activeElement), 'busy modal retains focus');
  completeClear();
  await tick();
  check(!modal() && document.activeElement === trigger, 'busy completion restores trigger');
  key('k', { ctrlKey: true });
  check(modal()?.getAttribute('aria-label') === t('shell.quickJump'), 'Quick Jump available after confirmation');
  key('Escape');
  check(!modal() && document.activeElement === trigger, 'Quick Jump Escape and focus return');
  root.unmount();
}

(async () => {
  for (const language of ['en', 'it']) await exercise(language);
  return 'PASS';
})().catch(error => error.message + '\n' + error.stack).then(result => {
  document.body.textContent = result;
  if (location.protocol === 'http:') return fetch(location.href, { method: 'POST', body: result });
});
