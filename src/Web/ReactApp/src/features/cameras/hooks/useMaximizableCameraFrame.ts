import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import type { RefObject } from 'react';
import { useModalOpenBodyClass } from '@/common/components/modals/modalBodyClass';

const FOCUSABLE_SELECTOR = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled]):not([type="hidden"])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])',
].join(', ');

export interface MaximizableCameraFrame {
  isMaximized: boolean;
  /**
   * Persistent element that owns the camera frame DOM. Render the frame into it with
   * `createPortal(frame, frameHost)`; this hook moves the whole element between the
   * in-card slot and the full-tab overlay.
   */
  frameHost: HTMLDivElement;
  /** Placeholder rendered in the card; holds the frame while it is not maximized. */
  slotRef: RefObject<HTMLDivElement | null>;
  /** Full-tab dialog rendered (via a body portal) only while maximized. */
  overlayRef: RefObject<HTMLDivElement | null>;
  /** The maximize/restore button; refocused after every toggle because moving it drops focus. */
  toggleRef: RefObject<HTMLButtonElement | null>;
  /** Height to keep reserved in the card while the frame is away, so the page does not shift. */
  slotMinHeight: number | undefined;
  toggleMaximized: () => void;
}

/** True when a dialog was mounted after (and therefore stacks above) the given overlay. */
function hasDialogAbove(overlay: HTMLElement): boolean {
  const dialogs = Array.from(document.querySelectorAll<HTMLElement>('[aria-modal="true"]'));
  const index = dialogs.indexOf(overlay);
  return index !== -1 && index < dialogs.length - 1;
}

function keepTabWithin(event: KeyboardEvent, overlay: HTMLElement) {
  const active = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  // Toasts are portaled above the overlay and manage their own focus.
  if (active && !overlay.contains(active) && active.closest('[data-sonner-toaster]')) {
    return;
  }

  const focusable = Array.from(overlay.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR));
  if (focusable.length === 0) {
    event.preventDefault();
    overlay.focus();
    return;
  }

  const first = focusable[0];
  const last = focusable[focusable.length - 1];
  const containsFocus = active ? overlay.contains(active) : false;

  if (event.shiftKey) {
    if (!containsFocus || active === first || active === overlay) {
      event.preventDefault();
      last.focus();
    }
    return;
  }

  if (!containsFocus || active === last) {
    event.preventDefault();
    first.focus();
  }
}

/**
 * Maximizes a camera frame to fill the browser tab without restarting its media.
 *
 * The frame's DOM is never recreated: its host element is moved with `appendChild` from the
 * card slot into a body-level `position: fixed` overlay and back. Remounting the `<img>`
 * would drop the MJPEG connection and open a second one, and a `position: fixed` child of
 * the card cannot cover the viewport because cards are transformed (`translateZ(0)`).
 * Hook-owned state (rotation, mode, snapshot polling, visibility observers) stays attached
 * to the same nodes throughout.
 *
 * While maximized: Escape restores, Tab stays inside the overlay, and the tour overlay is
 * hidden like it is for modals. After every toggle, focus is placed back on the toggle button:
 * the browser blurs a focused element when its ancestor is moved, and landing on the control the
 * user just activated (now "Restore") keeps keyboard and screen reader users oriented instead of
 * dropping them on the document or the dialog container.
 *
 * @param canMaximize - Whether the frame has media to show; it is restored if this turns false.
 */
export function useMaximizableCameraFrame(canMaximize: boolean): MaximizableCameraFrame {
  const [frameHost] = useState(() => {
    const host = document.createElement('div');
    host.style.display = 'contents';
    return host;
  });
  // null = in the card; otherwise the slot height captured when it was maximized.
  const [maximizedSlotHeight, setMaximizedSlotHeight] = useState<number | null>(null);
  const slotRef = useRef<HTMLDivElement | null>(null);
  const overlayRef = useRef<HTMLDivElement | null>(null);
  const toggleRef = useRef<HTMLButtonElement | null>(null);
  const focusToggleRef = useRef(false);

  if (maximizedSlotHeight !== null && !canMaximize) {
    setMaximizedSlotHeight(null);
  }
  const isMaximized = maximizedSlotHeight !== null && canMaximize;

  const maximize = useCallback(() => {
    focusToggleRef.current = true;
    setMaximizedSlotHeight(slotRef.current?.offsetHeight ?? 0);
  }, []);

  const restore = useCallback(() => {
    focusToggleRef.current = true;
    setMaximizedSlotHeight(null);
  }, []);

  useLayoutEffect(() => {
    const target = isMaximized ? overlayRef.current : slotRef.current;
    if (target && frameHost.parentNode !== target) {
      target.appendChild(frameHost);
    }

    if (focusToggleRef.current) {
      focusToggleRef.current = false;
      toggleRef.current?.focus({ preventScroll: true });
    }
  }, [isMaximized, frameHost]);

  useEffect(() => {
    if (!isMaximized) return;

    const handleKeyDown = (event: KeyboardEvent) => {
      const overlay = overlayRef.current;
      if (!overlay || event.defaultPrevented || hasDialogAbove(overlay)) return;

      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        restore();
      } else if (event.key === 'Tab') {
        keepTabWithin(event, overlay);
      }
    };

    // Capture on window so the overlay sees Escape before page-level handlers do.
    window.addEventListener('keydown', handleKeyDown, true);
    return () => window.removeEventListener('keydown', handleKeyDown, true);
  }, [isMaximized, restore]);

  useModalOpenBodyClass(isMaximized);

  return {
    isMaximized,
    frameHost,
    slotRef,
    overlayRef,
    toggleRef,
    slotMinHeight: isMaximized && maximizedSlotHeight ? maximizedSlotHeight : undefined,
    toggleMaximized: isMaximized ? restore : maximize,
  };
}
