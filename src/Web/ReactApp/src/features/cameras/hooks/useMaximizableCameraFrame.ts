import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import type { RefCallback, RefObject } from 'react';
import { useModalOpenBodyClass } from '@/common/components/modals/modalBodyClass';
import {
  getActiveModalRoot,
  lockBodyScroll,
  registerModalRoot,
  subscribeToModalStack,
  trapTabWithinModal,
  unlockBodyScroll,
  unregisterModalRoot,
} from '@/common/components/modals/modalStack';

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
  /**
   * Where focus goes when the frame loses its media while maximized. The toggle disappears with the
   * media, so attach this to the (programmatically focusable) element that replaces it. It is a callback
   * ref because it also has to notice when that element goes away holding focus, or having lent it to a
   * dialog that is still open, which happens when the media comes back and the toggle takes its place.
   */
  fallbackFocusRef: RefCallback<HTMLDivElement>;
  /** Height to keep reserved in the card while the frame is away, so the page does not shift. */
  slotMinHeight: number | undefined;
  toggleMaximized: () => void;
}

/**
 * True when a dialog was mounted after (and therefore stacks above) the given overlay and can still be reached. Every
 * `aria-modal` dialog counts, in the modal stack or not, because key handling has to yield to any of them. One that is
 * hidden from assistive technology or inert does not, because nothing can be typed into it: the command palette hides
 * itself as it starts to close, and it stays mounted for the length of its fade, when Escape and Tab belong to the
 * dialog beneath it again.
 */
function hasDialogAbove(overlay: HTMLElement): boolean {
  const dialogs = Array.from(document.querySelectorAll<HTMLElement>('[aria-modal="true"]'));
  const index = dialogs.indexOf(overlay);
  return index !== -1 && dialogs.slice(index + 1).some((dialog) => dialog.closest('[aria-hidden="true"], [inert]') === null);
}

/**
 * True when focus is on the document itself, where the browser leaves it after its element is removed, or inside
 * something already hidden from assistive technology, like a dialog that has begun to close and is still fading out.
 */
function isFocusLost(): boolean {
  const focused = document.activeElement;
  return focused === null || focused === document.body || focused.closest('[aria-hidden="true"]') !== null;
}

/** True when a modal is open that does not contain `element`, so the page keeps `element` inert and unfocusable. */
function isBehindModal(element: Element | null): boolean {
  const activeModal = getActiveModalRoot();
  return activeModal !== null && !(element && activeModal.contains(element));
}

/**
 * Runs `callback` on the frame after `isBlocked` has stopped holding, once the page is interactive again. It is
 * checked after every change to the modal stack, so a change that blocks again before the frame comes cancels
 * it and the wait starts over. Returns the function that cancels it for good.
 */
function afterUnblocked(isBlocked: () => boolean, callback: () => void): () => void {
  let frame: number | null = null;
  const cancelFrame = () => {
    if (frame !== null) {
      window.cancelAnimationFrame(frame);
      frame = null;
    }
  };
  const unsubscribe = subscribeToModalStack(() => {
    cancelFrame();
    if (isBlocked()) return;

    frame = window.requestAnimationFrame(() => {
      frame = null;
      unsubscribe();
      callback();
    });
  });

  return () => {
    unsubscribe();
    cancelFrame();
  };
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
 * While maximized the overlay is a real modal: it joins the shared modal stack, so the rest of the
 * page is inert and hidden from assistive technology and body scroll is locked, exactly as for
 * `Modal`; Tab stays inside it; Escape restores; and the tour overlay is hidden like it is for
 * modals. After every toggle, focus is placed back on the toggle button: the browser blurs a
 * focused element when its ancestor is moved, and landing on the control the user just activated
 * (now "Restore") keeps keyboard and screen reader users oriented instead of dropping them on the
 * document or the dialog container. If the media disappears while maximized, the toggle is gone too, so
 * focus goes to what replaces it (`fallbackFocusRef`, or the toggle if the media is back by then) instead of
 * falling back to the document: at once, or, when a modal opened above the dialog (a `Modal`, or the command
 * palette) still holds the page, as soon as that modal has closed and the page is interactive again. When the
 * media comes back, focus on that message, or focus that a modal opened from it is holding, goes to the toggle that
 * replaces it, for the same reason.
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
  const fallbackElementRef = useRef<HTMLDivElement | null>(null);
  // Recorded as the message that stood in for the media leaves the page, the one moment to tell where focus was:
  // afterwards the browser has moved it to the document and nothing says where it had been.
  const removedFallbackRef = useRef<HTMLDivElement | null>(null);
  const fallbackHadFocusRef = useRef(false);
  const fallbackLentFocusRef = useRef(false);
  const cancelHandOffRef = useRef<(() => void) | undefined>(undefined);
  const focusToggleRef = useRef(false);
  const wasMaximizedRef = useRef(false);

  // A callback ref, not an object ref, to see the message go. It also notices when focus leaves it for a dialog: the
  // dialog hands focus back as it closes, to an element that is gone if the media has returned by then.
  const fallbackFocusRef = useCallback((element: HTMLDivElement | null) => {
    fallbackElementRef.current = element;
    if (!element) return undefined;

    const handleFocusOut = (event: FocusEvent) => {
      fallbackLentFocusRef.current = event.relatedTarget instanceof Element
        && event.relatedTarget.closest('[aria-modal="true"]') !== null;
    };
    element.addEventListener('focusout', handleFocusOut);

    return () => {
      element.removeEventListener('focusout', handleFocusOut);
      fallbackElementRef.current = null;
      removedFallbackRef.current = element;
      fallbackHadFocusRef.current = document.activeElement === element;
    };
  }, []);

  /**
   * Gives focus to what stands in for the media, unless it has gone somewhere else: the message that replaced the
   * camera, or the toggle if the media is back. A modal that has the page keeps focus until it lets go. It hands
   * focus back to the control it was opened from, which went with the media, so focus would fall to the document;
   * the replacement takes it instead, once the page around it is interactive again, because focusing it any
   * sooner does nothing while the page is inert. A modal that holds the frame itself, so that the replacement is
   * inside it, is not in the way. The replacement is looked up when needed, not now, because it can change while
   * a modal keeps the page. Returns the function that cancels the wait.
   */
  const handOffFocus = useCallback(() => {
    const replacement = () => fallbackElementRef.current ?? toggleRef.current;
    const takeFocusIfLost = () => {
      if (isFocusLost()) {
        replacement()?.focus({ preventScroll: true });
      }
    };

    if (!isBehindModal(replacement())) {
      takeFocusIfLost();
      return undefined;
    }

    return afterUnblocked(() => isBehindModal(replacement()), takeFocusIfLost);
  }, []);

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

    // The toggle took focus back above unless it vanished along with the media, which loses focus to the document.
    // Focus then goes to what replaces the media. Focus anywhere else (a toast, say) stays put.
    let cancelHandOff: (() => void) | undefined;
    if (wasMaximizedRef.current && !isMaximized) {
      cancelHandOff = handOffFocus();
    }
    wasMaximizedRef.current = isMaximized;

    return () => cancelHandOff?.();
  }, [isMaximized, frameHost, handOffFocus]);

  // When the media is back, the preview and the toggle take the place of the message that stood in for it. Focus on
  // that message goes to the document along with it, so it goes to the toggle instead, unless it has moved on by
  // then. So does focus that a dialog opened from the message is holding for it: the dialog keeps it until it
  // closes. It runs after every commit, and so after the hand-off above, because the message can be replaced
  // without the frame being maximized or restored.
  useLayoutEffect(() => {
    const removed = removedFallbackRef.current;
    if (!removed) return;

    removedFallbackRef.current = null;
    const hadFocus = fallbackHadFocusRef.current;
    const lentFocus = fallbackLentFocusRef.current;
    fallbackHadFocusRef.current = false;
    fallbackLentFocusRef.current = false;
    // Strict Mode detaches and attaches a ref on mount without the element going anywhere.
    if (removed.isConnected || !(hadFocus || lentFocus)) return;

    cancelHandOffRef.current?.();
    cancelHandOffRef.current = handOffFocus();
  });

  useEffect(() => () => cancelHandOffRef.current?.(), []);

  // Declared after the effect above on purpose. Maximizing: the toggle takes focus in the overlay first, then
  // the page behind goes inert. Restoring: this cleanup runs before that effect, so the page is interactive
  // again by the time focus returns to it. A passive effect would make that order depend on paint timing.
  useLayoutEffect(() => {
    const overlay = overlayRef.current;
    if (!isMaximized || !overlay) return;

    registerModalRoot(overlay);
    lockBodyScroll();
    return () => {
      unregisterModalRoot(overlay);
      unlockBodyScroll();
    };
  }, [isMaximized]);

  useEffect(() => {
    if (!isMaximized) return;

    const handleKeyDown = (event: KeyboardEvent) => {
      const overlay = overlayRef.current;
      if (!overlay || event.defaultPrevented || hasDialogAbove(overlay)) return;

      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        restore();
      } else {
        trapTabWithinModal(event, overlay);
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
    fallbackFocusRef,
    slotMinHeight: isMaximized && maximizedSlotHeight ? maximizedSlotHeight : undefined,
    toggleMaximized: isMaximized ? restore : maximize,
  };
}
