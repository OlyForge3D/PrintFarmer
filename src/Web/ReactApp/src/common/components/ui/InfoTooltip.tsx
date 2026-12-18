import React, { useEffect, useId, useRef, useState } from 'react';
import clsx from 'clsx';
import { Button } from '@/common/components/ui/Button';
import { InfoIcon } from '@/common/components/icons/MdiIcons';

export interface InfoTooltipProps {
  /** The descriptive content shown when the tooltip is open */
  content: React.ReactNode;
  /** Accessible name for the trigger button (announced to screen readers) */
  label?: string;
  /** Optional id override for the tooltip content element */
  id?: string;
  /** Additional className applied to the tooltip content panel */
  className?: string;
  /** Press-open help uses a native popover for light dismissal and Escape, even inside a clipped card. */
  activation?: 'hover-focus' | 'press';
  /** Enlarge the coarse-pointer trigger and keep its focused help open through synthetic mouseleave. */
  touchTarget?: boolean;
}

/**
 * A small, focusable "i" affordance that reveals supplemental help text on
 * demand instead of rendering it permanently inline. Opens on hover or
 * keyboard focus; a click or tap pins it open until a second click/tap, a
 * press outside, blur, or `Escape`. It is dismissible with `Escape` while the trigger has focus
 * (per the WAI-ARIA APG tooltip pattern — Escape only affects a
 * currently-focused disclosure, never a global/document-level listener that
 * could steal Escape from an enclosing modal or other surface), and wires
 * the trigger to the tooltip content via `aria-describedby` so screen
 * readers announce it.
 */
export const InfoTooltip: React.FC<InfoTooltipProps> = ({
  content,
  label = 'More information',
  id,
  className,
  activation = 'hover-focus',
  touchTarget = false,
}) => {
  const generatedId = useId();
  const tooltipId = id ?? `info-tooltip-${generatedId}`;
  const [isVisible, setIsVisible] = useState(false);
  const [isPinned, setIsPinned] = useState(false);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const wrapperRef = useRef<HTMLSpanElement>(null);
  const press = activation === 'press';
  const Panel = press ? 'span' : 'div';

  const show = () => setIsVisible(true);
  const hide = () => {
    setIsVisible(false);
    setIsPinned(false);
  };

  // A pinned tooltip ignores mouseleave (touch browsers emulate it right after a tap),
  // so close it on a press anywhere else; iOS does not focus a tapped button, so blur alone is not enough.
  useEffect(() => {
    if (!isPinned) return;
    const handlePointerDown = (event: PointerEvent) => {
      if (!wrapperRef.current?.contains(event.target as Node)) {
        setIsVisible(false);
        setIsPinned(false);
      }
    };
    document.addEventListener('pointerdown', handlePointerDown);
    return () => document.removeEventListener('pointerdown', handlePointerDown);
  }, [isPinned]);

  const handleClick = () => {
    if (isPinned) {
      hide();
    } else {
      setIsPinned(true);
      show();
    }
  };

  const handleMouseLeave = () => {
    if (isPinned) return;
    if (touchTarget && window.matchMedia('(any-pointer: coarse)').matches && document.activeElement === buttonRef.current) {
      return;
    }
    hide();
  };

  const handleKeyDown = (event: React.KeyboardEvent<HTMLButtonElement>) => {
    if (event.key === 'Escape' && isVisible) {
      // Scoped to this trigger only: stop the key from reaching an
      // enclosing surface (e.g. a Modal's own Escape handler) so dismissing
      // this tooltip doesn't also close its container. The trigger already
      // has focus at this point, so no explicit re-focus is needed.
      event.stopPropagation();
      hide();
    }
  };

  return (
    <span ref={wrapperRef} className="relative inline-flex" onMouseEnter={press ? undefined : show} onMouseLeave={press ? undefined : handleMouseLeave}>
      <Button
        ref={buttonRef}
        type="button"
        variant="ghost"
        popoverTarget={press ? tooltipId : undefined}
        aria-describedby={!press || isVisible ? tooltipId : undefined}
        aria-expanded={isVisible}
        onClick={press ? undefined : handleClick}
        onFocus={press ? undefined : show}
        onBlur={press ? event => {
          const panel = event.currentTarget.popoverTargetElement;
          if (panel instanceof HTMLElement) panel.hidePopover();
        } : hide}
        onKeyDown={press ? undefined : handleKeyDown}
        className={clsx('aspect-square w-5 h-5 rounded-full p-0 text-pf-text-muted hover:text-pf-text-primary',
          (press || touchTarget)
            ? 'any-pointer-coarse:min-h-11 any-pointer-coarse:min-w-11'
            // p-0! beats Button's size padding, which otherwise stretched the trigger into a pill;
            // the invisible ::before widens the hit area to 24px (44px on touch) without moving the icon.
            : "relative p-0! before:absolute before:-inset-0.5 before:content-[''] any-pointer-coarse:before:-inset-3")}
      >
        <span aria-hidden="true">
          <InfoIcon className="w-3.5 h-3.5" ariaLabel="" />
        </span>
        <span className="sr-only">{label}</span>
      </Button>
      <Panel
        id={tooltipId}
        role="tooltip"
        popover={press ? 'auto' : undefined}
        onToggle={press ? event => setIsVisible(event.newState === 'open') : undefined}
        className={clsx(
          'w-64 px-2.5 py-2 text-xs leading-snug rounded-md shadow-lg',
          'bg-pf-bg-2 text-pf-text-primary border border-pf-border',
          press
            ? 'fixed max-w-[calc(100vw-2rem)] [position-area:bottom] [position-try-fallbacks:flip-block] supports-[position-area:bottom]:inset-auto supports-[position-area:bottom]:mx-0 supports-[position-area:bottom]:my-1'
            : clsx('absolute z-50 left-0 top-full mt-1.5', isVisible ? 'block' : 'hidden'),
          className
        )}
      >
        {content}
      </Panel>
    </span>
  );
};

export default InfoTooltip;
