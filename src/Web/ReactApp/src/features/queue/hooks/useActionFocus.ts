import { useCallback, useLayoutEffect, useRef } from 'react';

/** Marks a stable ancestor that takes focus when a check holding focus ends. */
export const START_CHECK_FOCUS_ATTR = 'data-start-check-focus';

export function focusLost() {
  const active = document.activeElement;
  return !active || active === document.body || active.matches(':disabled');
}

/**
 * Keeps keyboard focus inside a group of actions that swap or disable as a request runs.
 * A focused action that leaves, or is disabled, hands focus to the group's first enabled
 * button, else the group itself. When the whole group leaves while holding focus, the nearest
 * `data-start-check-focus` ancestor takes it.
 */
export function useActionFocus<T extends HTMLElement>() {
  const group = useRef<T | null>(null);
  const actionHadFocus = useRef(false);

  const holder = useCallback((node: T | null) => {
    group.current = node;
    if (!node) return;
    const scope = node.parentElement?.closest<HTMLElement>(`[${START_CHECK_FOCUS_ATTR}]`);
    return () => {
      if (group.current === node) group.current = null;
      if (!node.contains(document.activeElement)) return;
      // After the commit, unless something else already took focus.
      queueMicrotask(() => {
        if (scope?.isConnected && focusLost()) scope.focus({ preventScroll: true });
      });
    };
  }, []);

  const action = useCallback((node: HTMLElement | null) => {
    if (!node) return;
    return () => {
      if (document.activeElement === node) actionHadFocus.current = true;
    };
  }, []);

  // The group holds focus only while it waits for an action to return.
  const parked = useRef(false);

  useLayoutEffect(() => {
    const node = group.current;
    const hadFocus = actionHadFocus.current;
    actionHadFocus.current = false;
    if (!node) return;
    const active = document.activeElement;
    const waiting = parked.current && active === node;
    parked.current = false;
    const disabledInside = active instanceof HTMLElement && active !== node && node.contains(active) && active.matches(':disabled');
    if (!(hadFocus && focusLost()) && !disabledInside && !waiting) return;
    const next = node.querySelector<HTMLElement>('button:not(:disabled)');
    if (next) {
      next.focus({ preventScroll: true });
    } else {
      if (active !== node) node.focus({ preventScroll: true });
      parked.current = true;
    }
  });

  return { holder, action };
}
