import { useEffect, useRef, type CSSProperties, type ReactNode } from 'react';
import {
  createModalFocusLifecycle,
  type ModalFocusLifecycle
} from '../utils/modalAccessibility';

interface AccessibleModalDialogProps {
  isOpen: boolean;
  onClose: () => void;
  labelledBy?: string;
  describedBy?: string;
  ariaLabel?: string;
  disableDismiss?: boolean;
  dialogStyle?: CSSProperties;
  children: ReactNode;
}

export function AccessibleModalDialog({
  isOpen,
  onClose,
  labelledBy,
  describedBy,
  ariaLabel,
  disableDismiss = false,
  dialogStyle,
  children
}: AccessibleModalDialogProps) {
  const dialogRef = useRef<HTMLDivElement | null>(null);
  const lifecycleRef = useRef<ModalFocusLifecycle | null>(null);
  if (!lifecycleRef.current) {
    lifecycleRef.current = createModalFocusLifecycle(disableDismiss);
  }
  const onCloseRef = useRef(onClose);
  onCloseRef.current = onClose;

  // Keep dismissal restriction synchronized with latest busy/disableDismiss prop
  // WITHOUT resetting the open/close focus lifecycle or original trigger reference.
  lifecycleRef.current.setDisableDismiss(disableDismiss);

  useEffect(() => {
    if (!isOpen || typeof document === 'undefined') {
      return;
    }

    const lifecycle = lifecycleRef.current!;
    lifecycle.open(document.activeElement as HTMLElement | null, dialogRef.current);

    const onKeyDown = (event: KeyboardEvent) => {
      lifecycle.handleKeyDown(
        event,
        dialogRef.current,
        document.activeElement as HTMLElement | null,
        () => onCloseRef.current()
      );
    };

    const onFocusIn = (event: FocusEvent) => {
      lifecycle.handleFocusIn(event.target, dialogRef.current);
    };

    document.addEventListener('keydown', onKeyDown, true);
    document.addEventListener('focusin', onFocusIn, true);

    return () => {
      document.removeEventListener('keydown', onKeyDown, true);
      document.removeEventListener('focusin', onFocusIn, true);
      lifecycle.close();
    };
  }, [isOpen]);

  if (!isOpen) {
    return null;
  }

  return (
    <div
      className="vergil-modal-backdrop"
      onClick={() => {
        if (!disableDismiss) {
          onClose();
        }
      }}
    >
      <div
        ref={dialogRef}
        className="vergil-modal"
        role="dialog"
        aria-modal="true"
        aria-labelledby={labelledBy}
        aria-describedby={describedBy}
        aria-label={!labelledBy ? ariaLabel : undefined}
        tabIndex={-1}
        style={dialogStyle}
        onClick={(e) => e.stopPropagation()}
      >
        {children}
      </div>
    </div>
  );
}
