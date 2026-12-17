/**
 * Shared bookkeeping for `aria-modal` surfaces: the stack of open modal roots, hiding the rest of the
 * page from assistive technology and from focus, locking body scroll, and trapping Tab.
 *
 * `Modal` uses it, and so does any other dialog that has to behave the same way (the maximized
 * printer camera and the command palette), so there is one definition of "the page behind a modal is inert".
 */

const FOCUSABLE_SELECTOR = [
  'button:not([disabled])',
  '[href]',
  'input:not([disabled]):not([type="hidden"])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[contenteditable="true"]',
  'summary',
  '[tabindex]:not([tabindex="-1"])',
].join(', ');
const MODAL_OWNED_SELECTOR = '[data-sonner-toaster], [data-modal-keep-live], [data-modal-portal]';

interface ManagedSiblingState {
  inert: string | null;
  ariaHidden: string | null;
}

const modalStack: HTMLElement[] = [];
const modalStackListeners = new Set<() => void>();
const managedSiblingState = new Map<HTMLElement, ManagedSiblingState>();
let bodyScrollLockCount = 0;
let previousBodyOverflow: string | null = null;

function isElementRendered(element: HTMLElement) {
  const style = window.getComputedStyle(element);

  if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse') {
    return false;
  }

  const clientRects = Array.from(element.getClientRects());
  const hasRenderedSize = element.offsetWidth > 0
    || element.offsetHeight > 0
    || clientRects.some((rect) => rect.width > 0 || rect.height > 0);

  if (!hasRenderedSize) {
    return clientRects.length === 0;
  }

  return style.position === 'fixed' || element.offsetParent !== null;
}

export function getFocusableElements(container: HTMLElement | null): HTMLElement[] {
  if (!container) {
    return [];
  }

  return Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter((element) => {
    if (
      element.hasAttribute('disabled') ||
      element.getAttribute('aria-hidden') === 'true' ||
      element.closest('[hidden], [aria-hidden="true"]') ||
      !isElementRendered(element)
    ) {
      return false;
    }

    return element.tabIndex >= 0;
  });
}

/**
 * Whether `element` can take programmatic focus right now: connected, enabled, not hidden or inert, and rendered.
 * Unless `knownFocusable` (it held focus before), it must also be natively focusable or carry an explicit
 * `tabindex` (including -1, for focus-holder containers).
 */
export function canReceiveFocus(element: HTMLElement, knownFocusable = false) {
  return element.isConnected
    && (knownFocusable || element.matches(FOCUSABLE_SELECTOR) || element.hasAttribute('tabindex'))
    && !element.matches(':disabled')
    && !element.closest('[hidden], [aria-hidden="true"], [inert]')
    && !hasDisplayNoneAncestor(element)
    && isElementRendered(element);
}

function hasDisplayNoneAncestor(element: HTMLElement) {
  for (let ancestor = element.parentElement; ancestor && ancestor !== document.body; ancestor = ancestor.parentElement) {
    if (window.getComputedStyle(ancestor).display === 'none') {
      return true;
    }
  }
  return false;
}

function restoreSiblingState(element: HTMLElement) {
  const previousState = managedSiblingState.get(element);
  if (!previousState) {
    return;
  }

  if (previousState.inert === null) {
    element.removeAttribute('inert');
  } else {
    element.setAttribute('inert', previousState.inert);
  }

  if (previousState.ariaHidden === null) {
    element.removeAttribute('aria-hidden');
  } else {
    element.setAttribute('aria-hidden', previousState.ariaHidden);
  }

  managedSiblingState.delete(element);
}

function hideSiblingFromModal(element: HTMLElement) {
  if (!managedSiblingState.has(element)) {
    managedSiblingState.set(element, {
      inert: element.getAttribute('inert'),
      ariaHidden: element.getAttribute('aria-hidden'),
    });
  }

  element.setAttribute('inert', '');
  element.setAttribute('aria-hidden', 'true');
}

function applyBackgroundInertState() {
  const activeModal = modalStack.at(-1);

  if (!activeModal) {
    for (const element of Array.from(managedSiblingState.keys())) {
      restoreSiblingState(element);
    }
    return;
  }

  const hiddenThisPass = new Set<HTMLElement>();

  const applyToChildren = (container: ParentNode) => {
    for (const child of Array.from(container.children)) {
      if (!(child instanceof HTMLElement)) {
        continue;
      }

      if (child === activeModal || child.matches(MODAL_OWNED_SELECTOR)) {
        restoreSiblingState(child);
        continue;
      }

      if (child.contains(activeModal) || child.querySelector(MODAL_OWNED_SELECTOR)) {
        restoreSiblingState(child);
        applyToChildren(child);
        continue;
      }

      hideSiblingFromModal(child);
      hiddenThisPass.add(child);
    }
  };

  applyToChildren(document.body);

  for (const element of Array.from(managedSiblingState.keys())) {
    if (!element.isConnected) {
      managedSiblingState.delete(element);
    } else if (!hiddenThisPass.has(element)) {
      restoreSiblingState(element);
    }
  }
}

function notifyModalStackListeners() {
  for (const listener of Array.from(modalStackListeners)) {
    listener();
  }
}

export function registerModalRoot(element: HTMLElement) {
  if (!modalStack.includes(element)) {
    modalStack.push(element);
  }

  applyBackgroundInertState();
  notifyModalStackListeners();
}

export function unregisterModalRoot(element: HTMLElement) {
  const index = modalStack.lastIndexOf(element);
  if (index !== -1) {
    modalStack.splice(index, 1);
  }

  restoreSiblingState(element);
  applyBackgroundInertState();
  notifyModalStackListeners();
}

export function getActiveModalRoot() {
  return modalStack.at(-1) ?? null;
}

/**
 * Calls `listener` after every change to the stack (a modal root registered or unregistered), for code
 * that has to wait until the modals above it are gone. Returns the function that unsubscribes it.
 */
export function subscribeToModalStack(listener: () => void) {
  modalStackListeners.add(listener);
  return () => {
    modalStackListeners.delete(listener);
  };
}

export function lockBodyScroll() {
  if (bodyScrollLockCount === 0) {
    previousBodyOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
  }

  bodyScrollLockCount += 1;
}

export function unlockBodyScroll() {
  bodyScrollLockCount = Math.max(0, bodyScrollLockCount - 1);

  if (bodyScrollLockCount === 0) {
    document.body.style.overflow = previousBodyOverflow ?? '';
    previousBodyOverflow = null;
  }
}

/**
 * Keeps Tab and Shift+Tab inside `modalRoot`, wrapping at either end. Does nothing for other keys,
 * or when `modalRoot` is not the topmost registered modal.
 */
export function trapTabWithinModal(event: KeyboardEvent, modalRoot: HTMLElement) {
  if (event.key !== 'Tab' || modalRoot !== getActiveModalRoot()) {
    return;
  }

  const focusableElements = getFocusableElements(modalRoot);
  if (focusableElements.length === 0) {
    event.preventDefault();
    modalRoot.focus();
    return;
  }

  const firstElement = focusableElements[0];
  const lastElement = focusableElements[focusableElements.length - 1];
  const activeElement = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  const containsFocus = activeElement ? modalRoot.contains(activeElement) : false;
  // Body-portaled modal-owned UI (for example dropdowns) manages its own focus movement.
  if (!containsFocus && activeElement?.closest(MODAL_OWNED_SELECTOR)) {
    return;
  }

  if (event.shiftKey) {
    // The root is focusable (tabindex -1), for example after clicking its background. Shift+Tab from it
    // would otherwise leave the dialog, because everything before it in the page is inert.
    if (!containsFocus || activeElement === firstElement || activeElement === modalRoot) {
      event.preventDefault();
      lastElement.focus();
    }
    return;
  }

  if (!containsFocus || activeElement === lastElement) {
    event.preventDefault();
    firstElement.focus();
  }
}
