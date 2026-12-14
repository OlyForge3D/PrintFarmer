import { Fragment, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react';
import type { KeyboardEvent as ReactKeyboardEvent, MouseEvent as ReactMouseEvent, ReactNode } from 'react';
import { createPortal } from 'react-dom';
import clsx from 'clsx';
import { Button } from '@/common/components/ui/Button';
import { InfoTooltip } from '@/common/components/ui/InfoTooltip';
import { useModalOpenBodyClass } from '@/common/components/modals/modalBodyClass';
import {
  getActiveModalRoot,
  lockBodyScroll,
  registerModalRoot,
  trapTabWithinModal,
  unlockBodyScroll,
  unregisterModalRoot,
} from '@/common/components/modals/modalStack';
import type { PrintJobObjectDto, PrintJobPointDto } from '@/types/api';
import {
  computePlateLayout,
  formatAreaSize,
  hasPlatePositions,
  hitTestPlate,
  isOnPlate,
  PILL_HEIGHT,
  PILL_WIDTH,
  PLATE_SIZE,
  pillPlacement,
  plateGridLines,
  plateScaleBar,
  plateTicks,
  splitObjectName,
  toPlateArea,
  toPlateObjects,
  toPlateShapes,
  type PlateLayout,
  type PlateShape,
} from '../../utils/plateGeometry';
import './SkipObjectDialog.css';

export interface SkipObjectDialogProps {
  printerId: string;
  printerName: string;
  confirmationBlocked?: string;
  fileName?: string | null;
  /** Objects of the current print, in the order the printer reports them. */
  objects: readonly PrintJobObjectDto[];
  /** Trusted printable area outline; absent fits the map to the objects. */
  printableArea?: readonly PrintJobPointDto[] | null;
  /** The live feed is connected, so "Printing now" is current. */
  live: boolean;
  /** The print is paused: the current object is where it paused. */
  paused?: boolean;
  onClose: () => void;
  /** Called with the chosen object's name. Nothing is sent before this. */
  onConfirm: (name: string) => void;
}

const FITTED_TIP = 'No printable area is set for this printer, so the map is fitted to the objects. Positions are accurate; the plate edge is not shown.';
const NAMES_ONLY_TIP = 'This file has no object positions, so there is nothing to draw. Choose from the names.';
const LIVE_TIP = 'Updates as the print head moves between objects';
const LOST_TIP = 'The live feed from the printer was interrupted. The last known position may be out of date until it reconnects.';
const CURRENT_LINE = 'It is printing now. It will stop where it is and stay unfinished on the plate.';
const PAUSED_LINE = 'Printing is paused here. If skipped, it will stay unfinished on the plate.';
const LOST_LINE = 'Live updates are paused. This object may already be printing.';

function Icon({ children, className }: { children: ReactNode; className?: string }) {
  return (
    <svg className={clsx('pf-skip-icon', className)} viewBox="0 0 24 24" aria-hidden="true" focusable="false">
      {children}
    </svg>
  );
}

const SkipIcon = () => (
  <Icon><rect x="3.5" y="3.5" width="17" height="17" rx="3" strokeDasharray="3 3" /><path d="M9 9l6 6M15 9l-6 6" /></Icon>
);
const CloseIcon = () => <Icon><path d="M6 6l12 12M18 6L6 18" /></Icon>;
const ZoomIcon = () => <Icon><circle cx="10.5" cy="10.5" r="6.5" /><path d="M15.5 15.5L21 21M8 10.5h5M10.5 8v5" /></Icon>;
const InfoIcon = () => <Icon><circle cx="12" cy="12" r="9" /><path d="M12 11v5M12 8h.01" /></Icon>;
const WarnIcon = () => <Icon><path d="M12 3.5l9.5 16.5h-19z" /><path d="M12 10v4.5M12 17.5h.01" /></Icon>;
const PlayIcon = () => <Icon><path d="M7 4l13 8-13 8z" fill="currentColor" /></Icon>;
const PauseIcon = () => <Icon><path d="M8 5v14M16 5v14" strokeWidth={4} /></Icon>;
const ClockIcon = () => <Icon><circle cx="12" cy="12" r="9" /><path d="M12 7v5l4 2" /></Icon>;

/** Lets long slicer names wrap after `_`, `.` and `-` instead of mid-token. */
function withBreaks(name: string): ReactNode[] {
  return name.split(/(?<=[_.-])/).map((part, index) => (
    <Fragment key={index}>{index > 0 && <wbr />}{part}</Fragment>
  ));
}

const stateClass = { remaining: 'rem', current: 'cur', skipped: 'skp' } as const;

interface PlateProps {
  uid: string;
  layout: PlateLayout;
  shapes: readonly PlateShape[];
  selected: string | null;
  hovered: number | null;
  focused: number | null;
  pillLabel: string;
  stale: boolean;
  onHover: (n: number | null) => void;
  onChoose: (n: number) => void;
}

function PlateMap({ uid, layout, shapes, selected, hovered, focused, pillLabel, stale, onHover, onChoose }: PlateProps) {
  const { ml, mt, iw, ih, width, height } = layout;
  const clip = `url(#${uid}-clip)`;
  const grid = plateGridLines(layout);
  const ticks = plateTicks(layout);
  const bar = plateScaleBar(layout);
  const areaPath = layout.outline
    ? `${layout.outline.map((p, i) => `${i ? 'L' : 'M'}${p.x.toFixed(1)} ${p.y.toFixed(1)}`).join(' ')} Z`
    : null;
  const current = shapes.find(shape => shape.object.state === 'current');
  const pill = current && isOnPlate(layout, current.center.x, current.center.y) ? pillPlacement(current, layout) : null;
  const ox = ml + 12;
  const oy = mt + ih - 12;
  const axis = 44;

  function hitAt(event: ReactMouseEvent<SVGSVGElement>): number | null {
    const rect = event.currentTarget.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) return null;
    const x = (event.clientX - rect.left) * (width / rect.width);
    const y = (event.clientY - rect.top) * (height / rect.height);
    return hitTestPlate(shapes, layout, x, y);
  }

  return (
    <svg
      className={clsx('pf-skip-plate', hovered !== null && 'pf-skip-plate--hit')}
      width={width}
      height={height}
      viewBox={`0 0 ${width} ${height}`}
      aria-hidden="true"
      focusable="false"
      data-testid="skip-object-plate"
      onPointerMove={event => {
        if (event.pointerType === 'touch') return;
        const hit = hitAt(event);
        if (hit !== hovered) onHover(hit);
      }}
      onPointerLeave={() => onHover(null)}
      onClick={event => {
        const hit = hitAt(event);
        if (hit !== null) onChoose(hit);
      }}
    >
      <defs>
        <clipPath id={`${uid}-clip`}><rect x={ml} y={mt} width={iw} height={ih} rx={2} /></clipPath>
        {areaPath && <clipPath id={`${uid}-outline`}><path d={areaPath} clipRule="evenodd" /></clipPath>}
        <pattern id={`${uid}-hatch`} width={7} height={7} patternUnits="userSpaceOnUse" patternTransform="rotate(45)">
          <line className="pl-hatch" x1={0} y1={0} x2={0} y2={7} />
        </pattern>
      </defs>
      <rect className="pl-bg" x={ml} y={mt} width={iw} height={ih} rx={2} />
      <g clipPath={clip}>
        {areaPath ? <path className="pl-bed" d={areaPath} /> : <rect className="pl-bed" x={ml} y={mt} width={iw} height={ih} />}
        {grid.xs.map(x => <line key={`gx${x}`} className="pl-grid" x1={layout.toX(x)} x2={layout.toX(x)} y1={mt} y2={mt + ih} />)}
        {grid.ys.map(y => <line key={`gy${y}`} className="pl-grid" x1={ml} x2={ml + iw} y1={layout.toY(y)} y2={layout.toY(y)} />)}
      </g>
      {areaPath
        ? <g clipPath={clip}><path className="pl-frame" d={areaPath} /></g>
        : <rect className="pl-frame pl-frame--dash" x={ml} y={mt} width={iw} height={ih} rx={2} />}
      {ticks.x.map(tick => (
        <text key={`tx${tick.value}`} className="pl-tick" x={tick.px} y={height - 6} textAnchor="middle">{tick.value}</text>
      ))}
      {ticks.y.map(tick => (
        <text key={`ty${tick.value}`} className="pl-tick" x={ml - 6} y={tick.px + 3} textAnchor="end">{tick.value}</text>
      ))}
      <g>
        <path
          className="pl-axis"
          d={`M${ox} ${oy} H${ox + axis} M${ox + axis - 6} ${oy - 4} L${ox + axis} ${oy} L${ox + axis - 6} ${oy + 4} M${ox} ${oy} V${oy - axis} M${ox - 4} ${oy - axis + 6} L${ox} ${oy - axis} L${ox + 4} ${oy - axis + 6}`}
        />
        <text className="pl-axis-label" x={ox + axis + 5} y={oy + 4}>X</text>
        <text className="pl-axis-label" x={ox - 4} y={oy - axis - 6}>Y</text>
      </g>
      {bar && (() => {
        const sx = ml + iw - 14 - bar.lengthPx;
        const sy = mt + ih - 22;
        return (
          <g data-testid="skip-object-scale-bar">
            <path className="pl-scale" d={`M${sx} ${sy - 4} V${sy + 4} M${sx} ${sy} H${sx + bar.lengthPx} M${sx + bar.lengthPx} ${sy - 4} V${sy + 4}`} />
            <text className="pl-scale-label" x={sx + bar.lengthPx / 2} y={sy + 17} textAnchor="middle">{bar.mm} mm</text>
          </g>
        );
      })()}
      <g clipPath={clip}>
        <g clipPath={areaPath ? `url(#${uid}-outline)` : undefined}>
        {shapes.map(shape => {
          const { object, center } = shape;
          const skipped = object.state === 'skipped';
          const className = clsx('ob', stateClass[object.state], {
            sel: object.name === selected,
            hov: hovered === object.n,
            foc: focused === object.n,
            small: shape.small,
            tiny: shape.tiny,
            dot: shape.dot,
            nobadge: shape.noBadge,
          });
          const cx = center.x.toFixed(1);
          const cy = center.y.toFixed(1);
          const label = skipped ? '✕' : object.n;
          if (!shape.path) {
            return (
              <g key={object.n} className={className} data-object={object.n}>
                <title>{object.name}</title>
                <circle className="focring" cx={cx} cy={cy} r={16} />
                <circle className="selring" cx={cx} cy={cy} r={15} />
                <circle className="shp" cx={cx} cy={cy} r={10} />
                <text className="bt" x={cx} y={(center.y + 0.5).toFixed(1)}>{label}</text>
              </g>
            );
          }

          const w = shape.bounds.x1 - shape.bounds.x0;
          const h = shape.bounds.y1 - shape.bounds.y0;
          const tagX = center.x + 18;
          const tagY = center.y - 20;
          return (
            <g key={object.n} className={className} data-object={object.n}>
              <title>{object.name}</title>
              <path className="focring" d={shape.path} />
              <path className="selring" d={shape.path} />
              <path className="shp" d={shape.path} />
              {skipped && <path d={shape.path} fill={`url(#${uid}-hatch)`} stroke="none" pointerEvents="none" />}
              {!shape.noBadge && (
                <>
                  <circle className="bg" cx={cx} cy={cy} r={shape.minSide < 24 ? 7.5 : 9} />
                  <text className="bt" x={cx} y={(center.y + 0.5).toFixed(1)}>{label}</text>
                </>
              )}
              {shape.small && <circle className="tring" cx={cx} cy={cy} r={Math.max(18, Math.max(w, h) / 2 + 8).toFixed(1)} />}
              {shape.noBadge && (
                <g className="tagn">
                  <rect x={(tagX - 11).toFixed(1)} y={(tagY - 10).toFixed(1)} width={22} height={20} rx={10} />
                  <text x={tagX.toFixed(1)} y={(tagY + 0.5).toFixed(1)}>{object.n}</text>
                </g>
              )}
            </g>
          );
        })}
        </g>
      </g>
      {pill && (
        <g
          className={clsx('pill', stale && 'pill--stale')}
          style={{ transform: `translate(${pill.x}px, ${pill.y}px)` }}
          data-testid="skip-object-pill"
        >
          <line x1={pill.lineX - pill.x} x2={pill.lineX - pill.x} y1={pill.lineY1 - pill.y} y2={pill.lineY2 - pill.y} />
          <rect width={PILL_WIDTH} height={PILL_HEIGHT} rx={PILL_HEIGHT / 2} />
          <text x={12} y={PILL_HEIGHT / 2 + 0.5}>{pillLabel}</text>
        </g>
      )}
    </svg>
  );
}

/**
 * Skip object dialog: a plate map and an object list that choose the same object, and a footer that
 * names it before anything is sent. "Printing now" follows the printer; the choice never moves.
 * Mount it only while open — every open starts with nothing chosen.
 */
export function SkipObjectDialog({
  printerId,
  printerName,
  confirmationBlocked,
  fileName,
  objects,
  printableArea,
  live,
  paused = false,
  onClose,
  onConfirm,
}: SkipObjectDialogProps) {
  const rootRef = useRef<HTMLDivElement>(null);
  const listRef = useRef<HTMLUListElement>(null);
  const plateBoxRef = useRef<HTMLDivElement>(null);
  const onCloseRef = useRef(onClose);
  const uid = `pf-skip-${useId().replace(/[^a-zA-Z0-9_-]/g, '')}`;
  const titleId = `${uid}-title`;
  const subtitleId = `${uid}-subtitle`;
  const confirmationId = `${uid}-confirmation`;

  const plateObjects = useMemo(() => toPlateObjects(objects), [objects]);
  const area = useMemo(() => toPlateArea(printableArea), [printableArea]);
  const namesOnly = !hasPlatePositions(plateObjects);
  const currentName = objects.find(object => object.isCurrent && !object.isExcluded)?.name ?? null;

  const [selected, setSelected] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [zoomed, setZoomed] = useState(false);
  const [hovered, setHovered] = useState<number | null>(null);
  const [active, setActive] = useState(() => Math.max(0, objects.findIndex(object => !object.isExcluded)));
  const [keyboardFocus, setKeyboardFocus] = useState(false);
  const [plateSize, setPlateSize] = useState(PLATE_SIZE);
  const [headChange, setHeadChange] = useState<'arrived' | 'left' | null>(null);
  const [tracked, setTracked] = useState<{ current: string | null; selected: string | null }>({ current: currentName, selected: null });

  const selectedObject = selected === null ? undefined : objects.find(object => object.name === selected);
  if (selected !== null && (!selectedObject || selectedObject.isExcluded)) {
    // The choice was skipped elsewhere (or left the job): drop it and say nothing was sent.
    setSelected(null);
    setNotice(selectedObject ? `“${selected}” was already skipped.` : `“${selected}” is no longer available.`);
  } else if (tracked.current !== currentName || tracked.selected !== selected) {
    if (tracked.selected !== selected) {
      setHeadChange(null);
    } else if (selected !== null && currentName === selected) {
      setHeadChange('arrived');
    } else if (selected !== null && tracked.current === selected) {
      setHeadChange('left');
    }
    setTracked({ current: currentName, selected });
  }

  const activeIndex = Math.min(active, Math.max(0, objects.length - 1));
  const layout = useMemo(
    () => (namesOnly ? null : computePlateLayout({ objects: plateObjects, area, zoomed, size: plateSize })),
    [namesOnly, plateObjects, area, zoomed, plateSize],
  );
  const shapes = useMemo(() => (layout ? toPlateShapes(plateObjects, layout) : []), [layout, plateObjects]);

  useEffect(() => {
    onCloseRef.current = onClose;
  }, [onClose]);

  useEffect(() => {
    const root = rootRef.current;
    if (!root) return undefined;

    const previouslyFocused = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    registerModalRoot(root);
    lockBodyScroll();
    const frame = window.requestAnimationFrame(() => {
      if (document.activeElement instanceof HTMLElement && root.contains(document.activeElement)) return;
      const row = listRef.current?.querySelector<HTMLElement>('[role="option"][tabindex="0"]');
      (row ?? root).focus();
    });

    const handleKeyDown = (event: KeyboardEvent) => {
      trapTabWithinModal(event, root);
      if (event.key === 'Escape' && root === getActiveModalRoot() && !root.querySelector('[popovertarget][aria-expanded="true"]')) {
        event.preventDefault();
        event.stopPropagation();
        onCloseRef.current();
      }
    };
    document.addEventListener('keydown', handleKeyDown);

    return () => {
      window.cancelAnimationFrame(frame);
      document.removeEventListener('keydown', handleKeyDown);
      unregisterModalRoot(root);
      unlockBodyScroll();
      if (previouslyFocused?.isConnected && previouslyFocused !== document.body) {
        window.requestAnimationFrame(() => {
          const current = document.activeElement;
          const activeModal = getActiveModalRoot();
          if ((!current || current === document.body || root.contains(current))
            && (!activeModal || activeModal.contains(previouslyFocused))
            && previouslyFocused.isConnected) {
            previouslyFocused.focus();
          }
        });
      }
    };
  }, []);

  useModalOpenBodyClass(true);

  // The plate is square and as wide as its column allows (448 px on desktop, full width on phones).
  useLayoutEffect(() => {
    const box = plateBoxRef.current;
    if (!box || typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(() => {
      const width = Math.floor(box.clientWidth);
      if (width > 0) setPlateSize(Math.min(PLATE_SIZE, width));
    });
    observer.observe(box);
    return () => observer.disconnect();
  }, [namesOnly]);

  // Scroll only the list, never its ancestors: on a phone the plate must stay under the finger.
  useLayoutEffect(() => {
    const list = listRef.current;
    const row = list?.querySelector<HTMLElement>('[aria-selected="true"]');
    if (!list || !row) return undefined;
    function reveal(container: HTMLElement, option: HTMLElement) {
      const bounds = container.getBoundingClientRect();
      const target = option.getBoundingClientRect();
      if (target.top < bounds.top) container.scrollTop += target.top - bounds.top;
      else if (target.bottom > bounds.bottom) container.scrollTop += target.bottom - bounds.bottom;
    }
    reveal(list, row);
    if (typeof ResizeObserver === 'undefined') return undefined;
    const observer = new ResizeObserver(() => reveal(list, row));
    observer.observe(list);
    return () => observer.disconnect();
  }, [selected, namesOnly]);

  function choose(index: number) {
    const object = objects[index];
    if (!object || object.isExcluded) return;
    setSelected(object.name);
    setNotice(null);
  }

  function focusRow(index: number) {
    setActive(index);
    listRef.current?.querySelectorAll<HTMLElement>('[role="option"]')[index]?.focus();
  }

  function handleRowKeyDown(event: ReactKeyboardEvent<HTMLLIElement>, index: number) {
    const last = objects.length - 1;
    const next = {
      ArrowDown: Math.min(last, index + 1),
      ArrowRight: Math.min(last, index + 1),
      ArrowUp: Math.max(0, index - 1),
      ArrowLeft: Math.max(0, index - 1),
      Home: 0,
      End: last,
    }[event.key];
    if (next !== undefined) {
      event.preventDefault();
      setKeyboardFocus(true);
      focusRow(next);
    } else if (event.key === ' ' || event.key === 'Enter') {
      event.preventDefault();
      setKeyboardFocus(true);
      choose(index);
    }
  }

  const skippedCount = objects.filter(object => object.isExcluded).length;
  const counts = `${objects.length} ${objects.length === 1 ? 'object' : 'objects'}${skippedCount ? ` · ${skippedCount} skipped` : ''}`;
  const currentLabel = !live ? 'Last known' : paused ? 'Paused here' : 'Printing now';
  const marker = !live ? '◷' : paused ? 'Ⅱ' : '▶';
  const CurrentIcon = !live ? ClockIcon : paused ? PauseIcon : PlayIcon;
  const selectedIsCurrent = !!selectedObject && selectedObject.name === currentName;
  const remaining = objects.filter(object => !object.isExcluded && object.name !== selected).length;
  const focusedObject = keyboardFocus ? activeIndex + 1 : null;
  const warning = !live ? LOST_LINE : selectedIsCurrent ? paused ? PAUSED_LINE : CURRENT_LINE : null;
  const remainingLine = paused || !live
    ? remaining === 1 ? '1 other object remains unskipped.' : `${remaining} other objects remain unskipped.`
    : remaining === 1 ? 'The remaining object keeps printing.' : `The remaining ${remaining} objects keep printing.`;
  const announcement = notice ? `${notice} Nothing was sent. Choose another object.`
    : selectedObject ? [
      live && !paused && headChange
        ? `${selectedObject.name} is ${headChange === 'arrived' ? 'now' : 'no longer'} printing.`
        : `Selected “${selectedObject.name}”.`,
      warning,
      confirmationBlocked ?? 'Skip object available.',
    ].filter(Boolean).join(' ') : '';

  const liveIndicator = (
    <span className={clsx('pf-skip-live', !live && 'pf-skip-live--lost')}>
      <i aria-hidden="true" /><span>{live ? 'Live' : 'Reconnecting…'}</span>
      <InfoTooltip activation="press" label="About live updates" content={live ? LIVE_TIP : LOST_TIP} />
    </span>
  );

  return createPortal(
    <div ref={rootRef} className="pf-skip-backdrop" role="dialog" aria-modal="true" aria-labelledby={titleId}
      data-pf-card-overlay="" data-printer-id={printerId} tabIndex={-1}>
      <div
        className={clsx('pf-skip', namesOnly && 'pf-skip--names')}
        data-testid="skip-object-dialog"
      >
        <div className="pf-skip-header">
          <SkipIcon />
          <div className="pf-skip-title">
            <h2 id={titleId}>Skip object</h2>
            <div className="pf-skip-subtitle" id={subtitleId} title={fileName ? `${printerName} · ${fileName}` : printerName}>
              <b>{printerName}</b>{fileName ? ` · ${fileName}` : ''}
            </div>
          </div>
          <Button type="button" variant="unstyled" className="pf-skip-iconbtn" aria-label="Close" onClick={onClose} iconCenter={<CloseIcon />} />
        </div>

        <div className="pf-skip-body">
          {layout && (
            <div className="pf-skip-platecol">
              <div className="pf-skip-sectionhead">
                <h3>Plate</h3>
                <div className="pf-skip-meta">
                  {area
                    ? <span>{formatAreaSize(area)}</span>
                    : <span className="pf-skip-fitted"><InfoTooltip activation="press" label="About fitted view" content={FITTED_TIP} /> Fitted to objects</span>}
                  {area && (
                    <Button
                      type="button"
                      variant="unstyled"
                      className="pf-skip-iconbtn"
                      aria-pressed={zoomed}
                      aria-label="Zoom to objects"
                      title="Zoom to objects"
                      onClick={() => setZoomed(value => !value)}
                      iconCenter={<ZoomIcon />}
                    />
                  )}
                </div>
              </div>
              <div ref={plateBoxRef} className="pf-skip-platebox">
                <PlateMap
                  uid={uid}
                  layout={layout}
                  shapes={shapes}
                  selected={selected}
                  hovered={hovered}
                  focused={focusedObject}
                  pillLabel={`${marker} ${currentLabel}`}
                  stale={!live}
                  onHover={setHovered}
                  onChoose={n => {
                    setKeyboardFocus(false);
                    setActive(n - 1);
                    choose(n - 1);
                  }}
                />
              </div>
              <div className="pf-skip-legend" aria-hidden="true">
                <span><i className="cur">{marker}</i>{currentLabel}</span>
                <span><i className="sel">1</i>Selected</span>
                <span><i className="skp">✕</i>Skipped</span>
              </div>
            </div>
          )}

          <div className="pf-skip-listcol">
            <div className="pf-skip-sectionhead">
              <h3>Objects</h3>
              <div className="pf-skip-meta">
                {namesOnly
                  ? <span className="pf-skip-chipnote"><InfoTooltip activation="press" label="About missing positions" content={NAMES_ONLY_TIP} /> No positions in this file</span>
                  : <span>{counts}</span>}
                {liveIndicator}
              </div>
            </div>
            <ul
              ref={listRef}
              className={clsx('pf-skip-list', !live && 'pf-skip-list--stale')}
              role="listbox"
              aria-label={`Objects on ${printerName}`}
              aria-describedby={subtitleId}
              onPointerDown={() => setKeyboardFocus(false)}
              onBlur={event => {
                if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setKeyboardFocus(false);
              }}
            >
              {plateObjects.map((object, index) => {
                const skipped = object.state === 'skipped';
                const current = object.state === 'current';
                const isSelected = object.name === selected;
                const [head, tail] = splitObjectName(object.name);
                const status = current ? `, ${currentLabel.toLowerCase()}` : skipped ? ', already skipped' : '';
                return (
                  <li
                    key={`${index}-${object.name}`}
                    id={`${uid}-option-${object.n}`}
                    role="option"
                    aria-selected={isSelected}
                    aria-disabled={skipped || undefined}
                    aria-label={`${object.n}, ${object.name}${status}`}
                    tabIndex={index === activeIndex ? 0 : -1}
                    title={skipped ? 'Already skipped' : object.name}
                    onFocus={event => setKeyboardFocus(event.currentTarget.matches(':focus-visible'))}
                    className={clsx('pf-skip-row', {
                      'pf-skip-row--current': current,
                      'pf-skip-row--skipped': skipped,
                      'pf-skip-row--selected': isSelected,
                      'pf-skip-row--hover': hovered === object.n,
                    })}
                    onClick={() => {
                      setActive(index);
                      choose(index);
                    }}
                    onKeyDown={event => handleRowKeyDown(event, index)}
                    onMouseEnter={() => setHovered(object.n)}
                    onMouseLeave={() => setHovered(null)}
                  >
                    <span className="pf-skip-radio" aria-hidden="true" />
                    <span className="pf-skip-num" aria-hidden="true">{skipped ? '✕' : object.n}</span>
                    <span className="pf-skip-name">
                      <span className="pf-skip-name-head">{head}</span>
                      {tail && <span className="pf-skip-name-tail">{tail}</span>}
                    </span>
                    {current ? (
                      <span className="pf-skip-chip"><CurrentIcon /><span className="pf-skip-chip-text">{currentLabel}</span></span>
                    ) : skipped ? (
                      <span className="pf-skip-chip"><span className="pf-skip-chip-text">Skipped</span></span>
                    ) : <span aria-hidden="true" />}
                  </li>
                );
              })}
            </ul>
          </div>
        </div>

        <div className="pf-skip-footer">
          {notice ? (
            <div className="pf-skip-message pf-skip-message--notice">
              <WarnIcon />
              <div>
                <div className="pf-skip-question">{notice}</div>
                <div className="pf-skip-secondary">Nothing was sent. Choose another object.</div>
              </div>
            </div>
          ) : !selectedObject ? (
            <div className="pf-skip-message pf-skip-message--hint"><InfoIcon /><span>Select the object to skip.</span></div>
          ) : (
            <div className="pf-skip-message" id={confirmationId} data-testid="skip-object-confirmation">
              <div className="pf-skip-question">
                Skip “<span className="pf-skip-question-name">{withBreaks(selectedObject.name)}</span>”?
              </div>
              {warning && (
                <div className="pf-skip-warning">
                  <WarnIcon />
                  <span>{warning}</span>
                  {live && headChange === 'arrived' && <span className="pf-skip-chipnote">Just changed</span>}
                </div>
              )}
              {remaining > 0 && <div className="pf-skip-secondary">{remainingLine} This cannot be undone from PrintFarmer.</div>}
              {confirmationBlocked && <div className="pf-skip-warning" role="alert">{confirmationBlocked}</div>}
            </div>
          )}
          <div className="pf-skip-buttons">
            <Button type="button" variant="secondary" onClick={onClose}>Keep printing</Button>
            <Button
              type="button"
              variant="danger"
              disabled={!selectedObject || !!confirmationBlocked}
              explainedDisabled
              aria-describedby={selectedObject ? confirmationId : undefined}
              title={selectedObject ? confirmationBlocked : 'Select an object first'}
              onClick={() => {
                if (selectedObject) onConfirm(selectedObject.name);
              }}
            >
              Skip object
            </Button>
          </div>
        </div>
        <div className="pf-skip-sr" role="status" aria-live="polite" aria-atomic="true" data-testid="skip-object-announcer">{announcement}</div>
      </div>
    </div>,
    document.body,
  );
}
