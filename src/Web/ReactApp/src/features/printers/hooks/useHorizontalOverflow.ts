import { useLayoutEffect, useState, type RefObject } from 'react';

/**
 * Reports whether an element's content is wider than its box, so a scroll region can join the tab
 * order only while keyboard users actually need it to scroll. Re-measures when the element resizes
 * or `contentKey` changes.
 */
export function useHorizontalOverflow(ref: RefObject<HTMLElement | null>, contentKey: unknown) {
  const [overflowing, setOverflowing] = useState(false);
  useLayoutEffect(() => {
    const element = ref.current;
    const measure = () => setOverflowing(!!element && element.scrollWidth > element.clientWidth);
    measure();
    if (!element) return;
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    return () => observer.disconnect();
  }, [ref, contentKey]);
  return overflowing;
}
