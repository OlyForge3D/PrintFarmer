import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState, type KeyboardEvent } from 'react';
import { createPortal } from 'react-dom';
import clsx from 'clsx';
import { Ellipsis, RefreshCw } from 'lucide-react';
import { Button } from '@/common/components/ui';

export interface PrinterMenuItem {
  id: string;
  label: string;
  onSelect?: () => void;
  /** Opens a URL in a new tab instead of running a command. */
  href?: string;
  disabled?: boolean;
  /** Why the item is unavailable; announced with the item and shown as its tooltip. */
  disabledReason?: string;
}

interface PrinterOverflowMenuProps {
  printerId: string;
  printerName: string;
  items: PrinterMenuItem[];
  className?: string;
}

const MENU_WIDTH_PX = 224;
const VIEWPORT_MARGIN_PX = 8;

/**
 * The ⋯ menu shared by the compact card and Focus. The panel is portaled to the
 * body because cards are their own stacking and containing blocks (translateZ),
 * which would otherwise clip it or let the next card paint over it.
 */
export function PrinterOverflowMenu({ printerId, printerName, items, className }: PrinterOverflowMenuProps) {
  const [open, setOpen] = useState(false);
  const [position, setPosition] = useState<{ top: number; left: number } | null>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const panelRef = useRef<HTMLDivElement>(null);
  const itemRefs = useRef<(HTMLElement | null)[]>([]);
  const menuId = useId();

  const close = useCallback((restoreFocus: boolean) => {
    setOpen(false);
    if (restoreFocus) triggerRef.current?.focus();
  }, []);

  useLayoutEffect(() => {
    if (!open) return undefined;
    const place = () => {
      const trigger = triggerRef.current?.getBoundingClientRect();
      if (!trigger) return;
      const panelHeight = panelRef.current?.offsetHeight ?? 0;
      const left = Math.min(
        Math.max(VIEWPORT_MARGIN_PX, trigger.right - MENU_WIDTH_PX),
        window.innerWidth - MENU_WIDTH_PX - VIEWPORT_MARGIN_PX,
      );
      const below = trigger.bottom + 4;
      const top = below + panelHeight > window.innerHeight - VIEWPORT_MARGIN_PX && trigger.top - panelHeight - 4 > VIEWPORT_MARGIN_PX
        ? trigger.top - panelHeight - 4
        : below;
      setPosition({ top, left });
    };
    place();
    const frame = requestAnimationFrame(place);
    return () => cancelAnimationFrame(frame);
  }, [open]);

  useEffect(() => {
    if (!open) return undefined;
    itemRefs.current.find((item) => item && item.getAttribute('aria-disabled') !== 'true')?.focus();

    const handlePointerDown = (event: PointerEvent) => {
      const target = event.target as Node;
      if (panelRef.current?.contains(target) || triggerRef.current?.contains(target)) return;
      close(false);
    };
    // The panel is positioned once; moving the page underneath it closes it instead of detaching it.
    const handleScroll = (event: Event) => {
      if (panelRef.current?.contains(event.target as Node)) return;
      close(false);
    };
    const handleResize = () => close(false);
    document.addEventListener('pointerdown', handlePointerDown);
    window.addEventListener('scroll', handleScroll, true);
    window.addEventListener('resize', handleResize);
    return () => {
      document.removeEventListener('pointerdown', handlePointerDown);
      window.removeEventListener('scroll', handleScroll, true);
      window.removeEventListener('resize', handleResize);
    };
  }, [close, open]);

  const handleKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const enabledItems = itemRefs.current.filter((item): item is HTMLElement => !!item);
    const index = enabledItems.indexOf(document.activeElement as HTMLElement);
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      close(true);
    } else if (event.key === 'Tab') {
      close(false);
    } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      const step = event.key === 'ArrowDown' ? 1 : -1;
      enabledItems[(index + step + enabledItems.length) % enabledItems.length]?.focus();
    } else if (event.key === 'Home' || event.key === 'End') {
      event.preventDefault();
      enabledItems[event.key === 'Home' ? 0 : enabledItems.length - 1]?.focus();
    }
  };

  const itemClassName = 'flex min-h-11 w-full items-center px-3 text-left text-sm text-pf-text-primary transition-colors hover:bg-pf-bg-2 focus-visible:bg-pf-bg-2 focus-visible:outline-none aria-disabled:cursor-not-allowed aria-disabled:text-pf-text-tertiary aria-disabled:hover:bg-transparent';
  const catalogReview = items.find(item => item.id === 'catalog');

  return (
    <>
      {catalogReview && (
        <Button type="button" variant="ghost" size="sm" className="size-11 shrink-0 p-0 text-pf-accent"
          title="Catalog update available" aria-label={`Review catalog update for ${printerName}`} aria-haspopup="dialog"
          onClick={catalogReview.onSelect} iconCenter={<RefreshCw className="size-4" aria-hidden="true" />} />
      )}
      <Button
        ref={triggerRef}
        type="button"
        variant="ghost"
        size="sm"
        className={clsx('h-11 w-11 shrink-0 p-0 text-pf-text-secondary enabled:hover:text-pf-text-primary', className)}
        aria-label={`More actions for ${printerName}`}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-controls={open ? menuId : undefined}
        title="More actions"
        onClick={() => (open ? close(false) : setOpen(true))}
        iconCenter={<Ellipsis className="h-5 w-5" aria-hidden="true" />}
      />
      {open && createPortal(
        <div
          ref={panelRef}
          id={menuId}
          role="menu"
          aria-label={`Actions for ${printerName}`}
          data-pf-card-overlay
          data-printer-id={printerId}
          onKeyDown={handleKeyDown}
          className="fixed z-50 rounded-md border border-pf-border bg-pf-bg-0 py-1 shadow-xl"
          style={{
            width: MENU_WIDTH_PX,
            top: position?.top ?? -9999,
            left: position?.left ?? -9999,
          }}
        >
          {items.map((item, index) => {
            const description = item.disabled ? item.disabledReason : undefined;
            const ref = (element: HTMLElement | null) => {
              itemRefs.current[index] = element;
            };
            if (item.href && !item.disabled) {
              return (
                <a
                  key={item.id}
                  ref={ref}
                  role="menuitem"
                  tabIndex={-1}
                  href={item.href}
                  target="_blank"
                  rel="noopener noreferrer"
                  className={itemClassName}
                  onClick={() => close(false)}
                >
                  {item.label}
                  <span className="sr-only"> (opens in a new tab)</span>
                </a>
              );
            }
            return (
              // eslint-disable-next-line local/pf-no-raw-html-controls -- menuitem role requires a native button for correct ARIA semantics
              <button
                key={item.id}
                ref={ref}
                type="button"
                role="menuitem"
                tabIndex={-1}
                aria-disabled={item.disabled || undefined}
                title={description}
                className={itemClassName}
                onClick={() => {
                  if (item.disabled) return;
                  close(true);
                  item.onSelect?.();
                }}
              >
                <span className="min-w-0 flex-1">
                  {item.label}
                  {description && <span className="sr-only">. {description}</span>}
                </span>
              </button>
            );
          })}
        </div>,
        document.body,
      )}
    </>
  );
}
