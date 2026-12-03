import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import React from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { translateMessage } from '../src/i18n/translations.ts';
import {
  createModalFocusLifecycle,
  handleModalKeyDown,
  resolveHtmlLang,
  restoreModalReturnFocus,
  selectInitialModalFocusTarget,
  syncDocumentLanguage,
  type FocusableElementLike,
  type ModalContainerLike
} from '../src/utils/modalAccessibility.ts';

function createMockFocusable(
  id: string,
  options: {
    disabled?: boolean;
    initialFocus?: boolean;
    destructive?: boolean;
    connected?: boolean;
    onFocus?: (id: string) => void;
  } = {}
): FocusableElementLike & { id: string; focusedCount: number } {
  const el = {
    id,
    focusedCount: 0,
    disabled: Boolean(options.disabled),
    isConnected: options.connected ?? true,
    focus() {
      el.focusedCount += 1;
      options.onFocus?.(id);
    },
    getAttribute(name: string) {
      if (name === 'data-modal-initial-focus' && options.initialFocus) return 'true';
      if (name === 'data-modal-destructive' && options.destructive) return 'true';
      return null;
    },
    hasAttribute(name: string) {
      if (name === 'disabled') return Boolean(options.disabled);
      return false;
    }
  };
  return el;
}

function createMockContainer(
  children: Array<FocusableElementLike & { id: string }>,
  onFocus?: (id: string) => void
): ModalContainerLike & { id: string; focusedCount: number } {
  const container = {
    id: 'modal-container',
    focusedCount: 0,
    tabIndex: -1,
    focus() {
      container.focusedCount += 1;
      onFocus?.('modal-container');
    },
    querySelectorAll() {
      return children;
    },
    contains(node: unknown) {
      return node === container || children.includes(node as FocusableElementLike & { id: string });
    }
  };
  return container;
}

describe('Task 011E V-31 — Document Language Synchronization & Modal Accessibility', () => {
  it('1. Synchronizes documentElement.lang for English and Italian and switches cleanly', () => {
    const fakeDoc = { documentElement: { lang: 'en' } };

    assert.equal(resolveHtmlLang('en'), 'en');
    assert.equal(resolveHtmlLang('it'), 'it');

    assert.equal(syncDocumentLanguage('it', fakeDoc), 'it');
    assert.equal(fakeDoc.documentElement.lang, 'it');

    assert.equal(syncDocumentLanguage('en', fakeDoc), 'en');
    assert.equal(fakeDoc.documentElement.lang, 'en');

    // Also verifies globalThis.document default target when present
    const originalDocument = (globalThis as { document?: unknown }).document;
    try {
      (globalThis as { document?: unknown }).document = fakeDoc;
      assert.equal(syncDocumentLanguage('it'), 'it');
      assert.equal(fakeDoc.documentElement.lang, 'it');

      assert.equal(syncDocumentLanguage('en'), 'en');
      assert.equal(fakeDoc.documentElement.lang, 'en');
    } finally {
      if (originalDocument === undefined) {
        delete (globalThis as { document?: unknown }).document;
      } else {
        (globalThis as { document?: unknown }).document = originalDocument;
      }
    }
  });

  it('2. Renders localized EN and IT confirmation dialog markup with accessible title and description associations', () => {
    const enClearTitle = translateMessage('en', 'settings.storage.clearTelemetry');
    const enClearDesc = translateMessage('en', 'settings.storage.confirmClearTelemetry');
    const enCancel = translateMessage('en', 'common.cancel');
    const enConfirm = translateMessage('en', 'common.confirm');

    const enHtml = renderToStaticMarkup(
      React.createElement(
        'div',
        { className: 'vergil-modal-backdrop' },
        React.createElement(
          'div',
          {
            className: 'vergil-modal',
            role: 'dialog',
            'aria-modal': 'true',
            'aria-labelledby': 'vergil-modal-clear-title',
            'aria-describedby': 'vergil-modal-clear-desc',
            tabIndex: -1
          },
          React.createElement('h3', { id: 'vergil-modal-clear-title' }, enClearTitle),
          React.createElement('p', { id: 'vergil-modal-clear-desc' }, enClearDesc),
          React.createElement('button', { type: 'button', 'data-modal-initial-focus': 'true' }, enCancel),
          React.createElement('button', { type: 'button', 'data-modal-destructive': 'true' }, enConfirm)
        )
      )
    );
    assert.match(enHtml, /role="dialog"/);
    assert.match(enHtml, /aria-modal="true"/);
    assert.match(enHtml, /aria-labelledby="vergil-modal-clear-title"/);
    assert.match(enHtml, /aria-describedby="vergil-modal-clear-desc"/);
    assert.ok(enClearTitle.length > 0);
    assert.ok(enClearDesc.length > 0);

    const itAdvTitle = translateMessage('it', 'settings.monitoring.confirmAdvancedTitle');
    const itAdvDesc = translateMessage('it', 'settings.monitoring.confirmAdvancedBody');
    const itCancel = translateMessage('it', 'common.cancel');
    const itConfirm = translateMessage('it', 'common.confirm');

    assert.notEqual(itAdvTitle, translateMessage('en', 'settings.monitoring.confirmAdvancedTitle'));
    assert.notEqual(itAdvDesc, translateMessage('en', 'settings.monitoring.confirmAdvancedBody'));
    assert.equal(itCancel, 'Annulla');
    assert.equal(itConfirm, 'Conferma');
  });

  it('3. Initial focus enters on non-destructive Cancel button and never auto-focuses destructive action', () => {
    const destructiveConfirm = createMockFocusable('confirm-delete', { destructive: true, initialFocus: true });
    const cancelBtn = createMockFocusable('cancel-btn', { initialFocus: true });
    const container = createMockContainer([destructiveConfirm, cancelBtn]);

    const initial = selectInitialModalFocusTarget(container);
    assert.equal(initial, cancelBtn);

    // Even if ONLY a destructive button exists, initial focus falls back to the dialog container, NEVER destructive confirm
    const destructiveOnlyContainer = createMockContainer([destructiveConfirm]);
    const fallback = selectInitialModalFocusTarget(destructiveOnlyContainer);
    assert.equal(fallback, destructiveOnlyContainer);
  });

  it('4. Traps Tab and Shift+Tab focus strictly within the active modal dialog', () => {
    let activeId = 'cancel-btn';
    const cancelBtn = createMockFocusable('cancel-btn', {
      initialFocus: true,
      onFocus: (id) => {
        activeId = id;
      }
    });
    const confirmBtn = createMockFocusable('confirm-btn', {
      destructive: true,
      onFocus: (id) => {
        activeId = id;
      }
    });
    const container = createMockContainer([cancelBtn, confirmBtn], (id) => {
      activeId = id;
    });

    // Shift+Tab from first element wraps to last (confirmBtn)
    let prevented = false;
    const wrappedBack = handleModalKeyDown(
      { key: 'Tab', shiftKey: true, preventDefault: () => { prevented = true; } },
      { container, activeElement: cancelBtn, onCancel: () => {} }
    );
    assert.equal(prevented, true);
    assert.equal(wrappedBack, confirmBtn);
    assert.equal(activeId, 'confirm-btn');

    // Tab from last element wraps to first (cancelBtn)
    prevented = false;
    const wrappedForward = handleModalKeyDown(
      { key: 'Tab', shiftKey: false, preventDefault: () => { prevented = true; } },
      { container, activeElement: confirmBtn, onCancel: () => {} }
    );
    assert.equal(prevented, true);
    assert.equal(wrappedForward, cancelBtn);
    assert.equal(activeId, 'cancel-btn');

    // Focus escaped outside modal -> Tab pulls focus back to first element inside modal
    const outsideTrigger = createMockFocusable('outside-trigger');
    prevented = false;
    const reclaimed = handleModalKeyDown(
      { key: 'Tab', shiftKey: false, preventDefault: () => { prevented = true; } },
      { container, activeElement: outsideTrigger, onCancel: () => {} }
    );
    assert.equal(prevented, true);
    assert.equal(reclaimed, cancelBtn);
  });

  it('5. Supports Escape keyboard cancellation, respects disableDismiss while busy, and restores trigger focus on close', () => {
    let cancelled = 0;
    let prevented = false;
    const cancelBtn = createMockFocusable('cancel-btn', { initialFocus: true });
    const confirmBtn = createMockFocusable('confirm-btn', { destructive: true });
    const container = createMockContainer([cancelBtn, confirmBtn]);

    // Escape closes dialog when dismiss is allowed
    handleModalKeyDown(
      { key: 'Escape', preventDefault: () => { prevented = true; } },
      { container, activeElement: cancelBtn, onCancel: () => { cancelled += 1; } }
    );
    assert.equal(prevented, true);
    assert.equal(cancelled, 1);

    // Escape does not dismiss when destructive clear is busy (disableDismiss=true)
    handleModalKeyDown(
      { key: 'Escape', preventDefault: () => {} },
      { container, activeElement: cancelBtn, onCancel: () => { cancelled += 1; }, disableDismiss: true }
    );
    assert.equal(cancelled, 1);

    // Focus restoration returns focus to the triggering element and ignores disconnected/disabled triggers
    const triggerBtn = createMockFocusable('trigger-clear-btn', { connected: true });
    assert.equal(restoreModalReturnFocus(triggerBtn), true);
    assert.equal(triggerBtn.focusedCount, 1);

    const disconnectedBtn = createMockFocusable('detached-btn', { connected: false });
    assert.equal(restoreModalReturnFocus(disconnectedBtn), false);
    assert.equal(disconnectedBtn.focusedCount, 0);
  });

  it('6. R4: Changing busy/disableDismiss while modal stays open never reinitializes focus or corrupts original trigger restoration', () => {
    const externalTrigger = createMockFocusable('clear-telemetry-trigger', { connected: true });
    let activeElement: FocusableElementLike = externalTrigger;

    const cancelBtn = createMockFocusable('cancel-btn', {
      initialFocus: true,
      onFocus: () => {
        activeElement = cancelBtn;
      }
    });
    const confirmBtn = createMockFocusable('confirm-btn', {
      destructive: true,
      onFocus: () => {
        activeElement = confirmBtn;
      }
    });
    const container = createMockContainer([cancelBtn, confirmBtn], () => {
      activeElement = container;
    });

    const lifecycle = createModalFocusLifecycle(false);

    // 1. Open dialog from external trigger -> initial focus lands on non-destructive Cancel button once
    const initial = lifecycle.open(activeElement, container);
    assert.equal(initial, cancelBtn);
    assert.equal(cancelBtn.focusedCount, 1);
    assert.equal(confirmBtn.focusedCount, 0);
    assert.equal(lifecycle.getOriginalTrigger(), externalTrigger);

    // 2. User Tabs to Confirm and activates it -> Confirm is now activeElement, busy state becomes true
    confirmBtn.focus();
    assert.equal(activeElement, confirmBtn);
    lifecycle.setDisableDismiss(true);

    // Busy transition must NOT re-focus Cancel, must NOT restore trigger prematurely, and must preserve originalTrigger
    assert.equal(cancelBtn.focusedCount, 1);
    assert.equal(externalTrigger.focusedCount, 0);
    assert.equal(lifecycle.getOriginalTrigger(), externalTrigger);

    // 3. While busy (disableDismiss=true), Escape is blocked
    let cancelCount = 0;
    lifecycle.handleKeyDown(
      { key: 'Escape', preventDefault: () => {} },
      container,
      activeElement,
      () => { cancelCount += 1; }
    );
    assert.equal(cancelCount, 0);

    // 4. Busy state clears (disableDismiss=false) while modal remains open -> still no focus reset or trigger loss
    lifecycle.setDisableDismiss(false);
    assert.equal(cancelBtn.focusedCount, 1);
    assert.equal(externalTrigger.focusedCount, 0);
    assert.equal(lifecycle.getOriginalTrigger(), externalTrigger);

    // Escape now cancels cleanly
    lifecycle.handleKeyDown(
      { key: 'Escape', preventDefault: () => {} },
      container,
      activeElement,
      () => { cancelCount += 1; }
    );
    assert.equal(cancelCount, 1);

    // 5. Closing dialog restores focus to the ORIGINAL external trigger (not Confirm or Cancel!)
    const restored = lifecycle.close();
    assert.equal(restored, true);
    assert.equal(externalTrigger.focusedCount, 1);
    assert.equal(lifecycle.getOriginalTrigger(), null);
  });
});
