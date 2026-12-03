import type { AppLanguage } from '../types/telemetry';

export interface DocumentLangTarget {
  documentElement?: {
    lang: string;
  } | null;
}

export interface FocusableElementLike {
  focus: () => void;
  disabled?: boolean;
  tabIndex?: number;
  getAttribute?: (name: string) => string | null;
  hasAttribute?: (name: string) => boolean;
  isConnected?: boolean;
}

export interface ModalContainerLike extends FocusableElementLike {
  querySelectorAll(selector: string): Iterable<FocusableElementLike> | ArrayLike<FocusableElementLike>;
  contains?(node: unknown): boolean;
}

export interface ModalKeyboardEventLike {
  key: string;
  shiftKey?: boolean;
  preventDefault: () => void;
  stopPropagation?: () => void;
}

export const FOCUSABLE_ELEMENT_SELECTOR = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled]):not([type="hidden"])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])'
].join(', ');

export function resolveHtmlLang(language: AppLanguage): 'en' | 'it' {
  return language === 'it' ? 'it' : 'en';
}

export function syncDocumentLanguage(
  language: AppLanguage,
  doc: DocumentLangTarget | null | undefined = typeof document !== 'undefined' ? document : null
): 'en' | 'it' {
  const htmlLang = resolveHtmlLang(language);
  if (doc?.documentElement) {
    doc.documentElement.lang = htmlLang;
  }
  return htmlLang;
}

export function isElementDisabled(el: FocusableElementLike): boolean {
  return Boolean(el.disabled) || Boolean(el.hasAttribute?.('disabled')) || el.getAttribute?.('aria-disabled') === 'true';
}

export function isDestructiveActionElement(el: FocusableElementLike): boolean {
  return el.getAttribute?.('data-modal-destructive') === 'true';
}

export function getModalFocusableElements(container: ModalContainerLike | null | undefined): FocusableElementLike[] {
  if (!container) {
    return [];
  }
  const raw = Array.from(container.querySelectorAll(FOCUSABLE_ELEMENT_SELECTOR));
  return raw.filter((el) => !isElementDisabled(el) && el.tabIndex !== -1);
}

/**
 * Selects the safe initial focus target when opening a modal dialog:
 * 1. Explicit non-destructive `[data-modal-initial-focus="true"]` element (e.g. Cancel button or search input).
 * 2. First non-destructive focusable element inside the dialog.
 * 3. Dialog container itself (never auto-focuses a destructive confirmation button).
 */
export function selectInitialModalFocusTarget(
  container: ModalContainerLike | null | undefined
): FocusableElementLike | null {
  if (!container) {
    return null;
  }
  const focusables = getModalFocusableElements(container);
  const explicit = focusables.find(
    (el) => el.getAttribute?.('data-modal-initial-focus') === 'true' && !isDestructiveActionElement(el)
  );
  if (explicit) {
    return explicit;
  }
  const firstSafe = focusables.find((el) => !isDestructiveActionElement(el));
  if (firstSafe) {
    return firstSafe;
  }
  return container;
}

export interface HandleModalKeyDownOptions {
  container: ModalContainerLike | null | undefined;
  activeElement: FocusableElementLike | null | undefined;
  onCancel: () => void;
  disableDismiss?: boolean;
}

/**
 * Handles Escape cancellation and Tab / Shift+Tab focus trapping inside an active modal dialog.
 * Returns the element that received focus (if focus was moved), or null.
 */
export function handleModalKeyDown(
  event: ModalKeyboardEventLike,
  options: HandleModalKeyDownOptions
): FocusableElementLike | null {
  const { container, activeElement, onCancel, disableDismiss = false } = options;

  if (event.key === 'Escape') {
    event.preventDefault();
    event.stopPropagation?.();
    if (!disableDismiss) {
      onCancel();
    }
    return null;
  }

  if (event.key !== 'Tab' || !container) {
    return null;
  }

  const focusables = getModalFocusableElements(container);
  if (focusables.length === 0) {
    event.preventDefault();
    container.focus();
    return container;
  }

  const first = focusables[0];
  const last = focusables[focusables.length - 1];
  const currentIndex = activeElement ? focusables.indexOf(activeElement) : -1;
  const insideContainer =
    currentIndex >= 0 ||
    activeElement === container ||
    Boolean(activeElement && container.contains?.(activeElement));

  if (event.shiftKey) {
    if (!insideContainer || currentIndex <= 0) {
      event.preventDefault();
      last.focus();
      return last;
    }
    return null;
  }

  if (!insideContainer || currentIndex === focusables.length - 1) {
    event.preventDefault();
    first.focus();
    return first;
  }

  return null;
}

export function restoreModalReturnFocus(previousElement: FocusableElementLike | null | undefined): boolean {
  if (!previousElement || typeof previousElement.focus !== 'function') {
    return false;
  }
  if (previousElement.isConnected === false || isElementDisabled(previousElement)) {
    return false;
  }
  previousElement.focus();
  return true;
}

export interface ModalFocusLifecycle {
  open: (activeElement: FocusableElementLike | null | undefined, container: ModalContainerLike | null | undefined) => FocusableElementLike | null;
  setDisableDismiss: (disableDismiss: boolean) => void;
  getDisableDismiss: () => boolean;
  getOriginalTrigger: () => FocusableElementLike | null;
  handleKeyDown: (
    event: ModalKeyboardEventLike,
    container: ModalContainerLike | null | undefined,
    activeElement: FocusableElementLike | null | undefined,
    onCancel: () => void
  ) => FocusableElementLike | null;
  handleFocusIn: (
    target: unknown,
    container: ModalContainerLike | null | undefined
  ) => FocusableElementLike | null;
  close: () => boolean;
}

/**
 * Manages modal open/close focus lifecycle independently from transient state such as
 * `disableDismiss` (busy state), so changing busy state while the dialog remains open
 * never re-initializes focus or overwrites the captured original trigger reference.
 */
export function createModalFocusLifecycle(initialDisableDismiss = false): ModalFocusLifecycle {
  let isOpen = false;
  let originalTrigger: FocusableElementLike | null = null;
  let disableDismiss = initialDisableDismiss;

  return {
    open(activeElement, container) {
      if (isOpen) {
        return null;
      }
      isOpen = true;
      originalTrigger = activeElement ?? null;
      const initialTarget = selectInitialModalFocusTarget(container);
      initialTarget?.focus();
      return initialTarget;
    },
    setDisableDismiss(value) {
      disableDismiss = value;
    },
    getDisableDismiss() {
      return disableDismiss;
    },
    getOriginalTrigger() {
      return originalTrigger;
    },
    handleKeyDown(event, container, activeElement, onCancel) {
      return handleModalKeyDown(event, {
        container,
        activeElement,
        onCancel,
        disableDismiss
      });
    },
    handleFocusIn(target, container) {
      if (!container || !target) {
        return null;
      }
      if (!container.contains?.(target)) {
        const fallback = selectInitialModalFocusTarget(container);
        fallback?.focus();
        return fallback;
      }
      return null;
    },
    close() {
      if (!isOpen) {
        return false;
      }
      isOpen = false;
      const triggerToRestore = originalTrigger;
      originalTrigger = null;
      return restoreModalReturnFocus(triggerToRestore);
    }
  };
}
