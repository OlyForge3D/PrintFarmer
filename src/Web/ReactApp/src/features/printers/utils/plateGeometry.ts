import type { PrintJobObjectDto, PrintJobPointDto } from '@/types/api';

/**
 * Pure geometry for the skip-object plate map. Printer millimetres (origin front-left, Y up, as
 * Klipper reports them) are mapped to SVG pixels (Y down). Nothing here touches the DOM.
 */

export interface PlatePoint {
  x: number;
  y: number;
}

export interface PlateBounds {
  x0: number;
  y0: number;
  x1: number;
  y1: number;
}

export type PlateObjectState = 'remaining' | 'current' | 'skipped';

export interface PlateObject {
  /** 1-based number shown on the plate badge and list row. */
  n: number;
  name: string;
  state: PlateObjectState;
  polygon: PlatePoint[] | null;
  center: PlatePoint | null;
}

export interface PlateLayout {
  /** SVG width and height in pixels. */
  width: number;
  height: number;
  /** Margins around the inner drawing rectangle. */
  ml: number;
  mt: number;
  mr: number;
  mb: number;
  /** Inner drawing rectangle size. */
  iw: number;
  ih: number;
  /** Pixels per millimetre. */
  scale: number;
  /** The whole printable area is on screen (not zoomed or fitted to the objects). */
  showArea: boolean;
  /** Millimetre window fitted into the inner rectangle. */
  window: PlateBounds;
  /** Millimetres covered by the whole inner rectangle (wider than `window` on one axis). */
  visible: PlateBounds;
  outline: PlatePoint[] | null;
  toX: (mm: number) => number;
  toY: (mm: number) => number;
}

export interface PlateShape {
  object: PlateObject;
  /** Pixel outline, or null for a centre-only dot. */
  points: PlatePoint[] | null;
  /** SVG path for `points`. */
  path: string | null;
  center: PlatePoint;
  bounds: PlateBounds;
  /** Shorter pixel side (polygons) — decides the badge and the inflated hit target. */
  minSide: number;
  /** Pixel area, 0 for dots. */
  area: number;
  /** Shorter side under the 44 px minimum target. */
  tiny: boolean;
  /** Longer side under 44 px: a ring is drawn so the selection stays visible. */
  small: boolean;
  /** Too small for an in-shape badge; a tag is shown on hover, focus or selection instead. */
  noBadge: boolean;
  dot: boolean;
}

export interface PillPlacement {
  x: number;
  y: number;
  width: number;
  height: number;
  /** Leader line from the pill to the shape. */
  lineX: number;
  lineY1: number;
  lineY2: number;
  below: boolean;
}

export const PLATE_SIZE = 448;
export const MIN_TARGET_PX = 44;
export const PILL_WIDTH = 104;
export const PILL_HEIGHT = 24;
const NICE_STEPS = [5, 10, 20, 25, 50, 100];
const AREA_STEPS = [50, 100, 200, 250, 500, 1000];
const MIN_GRID_PX = 36;
const MAX_FIT_SCALE = 7;
const MIN_FIT_PAD_MM = 14;
const NAME_SPLIT_LENGTH = 18;
const NAME_TAIL_LENGTH = 12;

const isFinitePoint = (point: PrintJobPointDto | null | undefined): point is PrintJobPointDto =>
  !!point && Number.isFinite(point.x) && Number.isFinite(point.y);

export function boundsOf(points: readonly PlatePoint[]): PlateBounds {
  return points.reduce<PlateBounds>(
    (b, p) => ({ x0: Math.min(b.x0, p.x), y0: Math.min(b.y0, p.y), x1: Math.max(b.x1, p.x), y1: Math.max(b.y1, p.y) }),
    { x0: Infinity, y0: Infinity, x1: -Infinity, y1: -Infinity },
  );
}

export function polygonArea(points: readonly PlatePoint[]): number {
  let sum = 0;
  points.forEach((p, i) => {
    const q = points[(i + 1) % points.length];
    sum += p.x * q.y - q.x * p.y;
  });
  return Math.abs(sum) / 2;
}

export function polygonCentroid(points: readonly PlatePoint[]): PlatePoint {
  let a = 0;
  let cx = 0;
  let cy = 0;
  points.forEach((p, i) => {
    const q = points[(i + 1) % points.length];
    const f = p.x * q.y - q.x * p.y;
    a += f;
    cx += (p.x + q.x) * f;
    cy += (p.y + q.y) * f;
  });
  if (Math.abs(a) < 1e-9) {
    const b = boundsOf(points);
    return { x: (b.x0 + b.x1) / 2, y: (b.y0 + b.y1) / 2 };
  }

  a /= 2;
  return { x: cx / (6 * a), y: cy / (6 * a) };
}

/** Numbers objects in list order and keeps only finite geometry. */
export function toPlateObjects(objects: readonly PrintJobObjectDto[]): PlateObject[] {
  return objects.map((object, index) => {
    const polygon = object.polygon && object.polygon.length >= 3 && object.polygon.every(isFinitePoint)
      ? object.polygon.map(p => ({ x: p.x, y: p.y }))
      : null;
    const center = isFinitePoint(object.center)
      ? { x: object.center.x, y: object.center.y }
      : polygon ? polygonCentroid(polygon) : null;
    const state: PlateObjectState = object.isExcluded ? 'skipped' : object.isCurrent ? 'current' : 'remaining';
    return { n: index + 1, name: object.name, state, polygon, center };
  });
}

export const hasPlatePositions = (objects: readonly PlateObject[]): boolean =>
  objects.some(object => object.polygon || object.center);

/** Trusted printable area outline, or null when it is missing or degenerate. */
export function toPlateArea(polygon: readonly PrintJobPointDto[] | null | undefined): PlatePoint[] | null {
  if (!polygon || polygon.length < 3 || !polygon.every(isFinitePoint)) {
    return null;
  }

  const points = polygon.map(p => ({ x: p.x, y: p.y }));
  const b = boundsOf(points);
  return b.x1 - b.x0 > 0 && b.y1 - b.y0 > 0 ? points : null;
}

/** "300 × 300 mm" for the printable area's bounding box. */
export function formatAreaSize(area: readonly PlatePoint[]): string {
  const b = boundsOf(area);
  const fmt = (mm: number) => String(Math.round(mm));
  return `${fmt(b.x1 - b.x0)} × ${fmt(b.y1 - b.y0)} mm`;
}

export interface PlateLayoutOptions {
  objects: readonly PlateObject[];
  /** Printable area outline; null fits the map to the objects. */
  area: readonly PlatePoint[] | null;
  /** Zoomed to the objects although the area is known. */
  zoomed?: boolean;
  /** Square plate size in pixels. */
  size?: number;
}

export function computePlateLayout({ objects, area, zoomed = false, size = PLATE_SIZE }: PlateLayoutOptions): PlateLayout {
  const showArea = !!area && !zoomed;
  const ml = showArea ? 30 : 8;
  const mb = showArea ? 24 : 8;
  const mt = 8;
  const mr = 8;
  const iw = Math.max(size - ml - mr, 1);
  const ih = Math.max(size - mt - mb, 1);

  let window: PlateBounds;
  if (showArea && area) {
    window = boundsOf(area);
  } else {
    const points: PlatePoint[] = [];
    objects.forEach(object => {
      if (object.polygon) points.push(...object.polygon);
      else if (object.center) points.push(object.center);
    });
    const b = points.length > 0 ? boundsOf(points) : area ? boundsOf(area) : { x0: 0, y0: 0, x1: 1, y1: 1 };
    const w = Math.max(b.x1 - b.x0, 1);
    const h = Math.max(b.y1 - b.y0, 1);
    const pad = Math.max(MIN_FIT_PAD_MM, Math.max(w, h) * 0.2);
    window = { x0: b.x0 - pad, y0: b.y0 - pad, x1: b.x0 + w + pad, y1: b.y0 + h + pad };
  }

  const ww = window.x1 - window.x0;
  const wh = window.y1 - window.y0;
  let scale = Math.min(iw / ww, ih / wh);
  if (!showArea) {
    scale = Math.min(scale, MAX_FIT_SCALE);
  }

  const offx = (iw - ww * scale) / 2;
  const offy = (ih - wh * scale) / 2;
  const toX = (mm: number) => ml + offx + (mm - window.x0) * scale;
  const toY = (mm: number) => mt + ih - offy - (mm - window.y0) * scale;
  return {
    width: size,
    height: size,
    ml,
    mt,
    mr,
    mb,
    iw,
    ih,
    scale,
    showArea,
    window,
    visible: {
      x0: window.x0 - offx / scale,
      y0: window.y0 - offy / scale,
      x1: window.x0 + (iw - offx) / scale,
      y1: window.y0 + (ih - offy) / scale,
    },
    outline: area ? area.map(p => ({ x: toX(p.x), y: toY(p.y) })) : null,
    toX,
    toY,
  };
}

const firstStep = (steps: readonly number[], scale: number, minPx: number) =>
  steps.find(step => step * scale >= minPx) ?? steps[steps.length - 1];

function multiplesWithin(from: number, to: number, step: number): number[] {
  const out: number[] = [];
  for (let v = Math.ceil(from / step - 1e-9) * step; v <= to + 1e-6; v += step) {
    out.push(Math.round(v * 1000) / 1000 + 0);
  }
  return out;
}

/** Grid lines in millimetres: every 50 mm on the whole plate, a readable step when fitted. */
export function plateGridLines(layout: PlateLayout): { xs: number[]; ys: number[]; step: number } {
  const step = layout.showArea ? firstStep(AREA_STEPS, layout.scale, MIN_GRID_PX) : firstStep(NICE_STEPS, layout.scale, MIN_GRID_PX);
  const { x0, y0, x1, y1 } = layout.showArea ? layout.window : layout.visible;
  return { xs: multiplesWithin(x0, x1, step), ys: multiplesWithin(y0, y1, step), step };
}

export interface PlateTick {
  value: number;
  px: number;
}

/** Axis labels for the whole plate. The Y label at the bottom row is dropped so it does not collide with X. */
export function plateTicks(layout: PlateLayout): { x: PlateTick[]; y: PlateTick[] } {
  if (!layout.showArea) {
    return { x: [], y: [] };
  }

  const { xs, ys } = plateGridLines(layout);
  const bottom = layout.mt + layout.ih;
  return {
    x: xs.map(value => ({ value, px: layout.toX(value) })),
    y: ys.map(value => ({ value, px: layout.toY(value) })).filter(tick => bottom - tick.px >= 12),
  };
}

/** Scale bar shown when the whole plate is not on screen: a nice length between 48 and 130 px. */
export function plateScaleBar(layout: PlateLayout): { mm: number; lengthPx: number } | null {
  if (layout.showArea) {
    return null;
  }

  const fits = NICE_STEPS.filter(mm => mm * layout.scale <= 130);
  const mm = NICE_STEPS.find(n => n * layout.scale >= 48 && n * layout.scale <= 130)
    ?? fits[fits.length - 1]
    ?? NICE_STEPS[0];
  return { mm, lengthPx: mm * layout.scale };
}

const toPath = (points: readonly PlatePoint[]) =>
  `${points.map((p, i) => `${i ? 'L' : 'M'}${p.x.toFixed(1)} ${p.y.toFixed(1)}`).join(' ')} Z`;

/** Pixel shapes, largest first so smaller objects render on top and stay reachable. */
export function toPlateShapes(objects: readonly PlateObject[], layout: PlateLayout): PlateShape[] {
  const shapes: PlateShape[] = [];
  objects.forEach(object => {
    if (object.polygon) {
      const points = object.polygon.map(p => ({ x: layout.toX(p.x), y: layout.toY(p.y) }));
      const bounds = boundsOf(points);
      const w = bounds.x1 - bounds.x0;
      const h = bounds.y1 - bounds.y0;
      const minSide = Math.min(w, h);
      shapes.push({
        object,
        points,
        path: toPath(points),
        center: polygonCentroid(points),
        bounds,
        minSide,
        area: polygonArea(points),
        tiny: minSide < MIN_TARGET_PX,
        small: Math.max(w, h) < MIN_TARGET_PX,
        noBadge: minSide < 18,
        dot: false,
      });
    } else if (object.center) {
      const cx = layout.toX(object.center.x);
      const cy = layout.toY(object.center.y);
      shapes.push({
        object,
        points: null,
        path: null,
        center: { x: cx, y: cy },
        bounds: { x0: cx - 10, y0: cy - 10, x1: cx + 10, y1: cy + 10 },
        minSide: 20,
        area: 0,
        tiny: true,
        small: false,
        noBadge: false,
        dot: true,
      });
    }
  });

  return shapes.sort((a, b) => b.area - a.area);
}

function contains(points: readonly PlatePoint[], x: number, y: number): boolean {
  let inside = false;
  for (let i = 0, j = points.length - 1; i < points.length; j = i++) {
    const a = points[i];
    const b = points[j];
    if ((a.y > y) !== (b.y > y) && x < ((b.x - a.x) * (y - a.y)) / (b.y - a.y) + a.x) inside = !inside;
  }
  return inside;
}

export function isOnPlate(layout: PlateLayout, x: number, y: number): boolean {
  return x >= layout.ml && x <= layout.ml + layout.iw && y >= layout.mt && y <= layout.mt + layout.ih
    && (!layout.outline || contains(layout.outline, x, y));
}

/**
 * Pointer rule (P6): a target under 44 px is inflated to 44 px, skipped objects and points outside
 * the drawing area never match, the smallest object under the pointer wins and ties go to the
 * nearest centre. Returns the object's 1-based number.
 */
export function hitTestPlate(shapes: readonly PlateShape[], layout: PlateLayout, px: number, py: number): number | null {
  if (!isOnPlate(layout, px, py)) {
    return null;
  }

  const candidates: { n: number; area: number; dist: number }[] = [];
  shapes.forEach(shape => {
    if (shape.object.state === 'skipped') {
      return;
    }

    const dist = Math.hypot(px - shape.center.x, py - shape.center.y);
    if (!shape.points) {
      if (dist <= MIN_TARGET_PX / 2) candidates.push({ n: shape.object.n, area: 0, dist });
      return;
    }

    const pts = shape.points;
    if (contains(pts, px, py)) {
      candidates.push({ n: shape.object.n, area: shape.area, dist });
      return;
    }
    if (!shape.tiny) return;
    let edge = Infinity;
    for (let i = 0, j = pts.length - 1; i < pts.length; j = i++) {
      const a = pts[i];
      const b = pts[j];
      const dx = b.x - a.x;
      const dy = b.y - a.y;
      const t = Math.max(0, Math.min(1, ((px - a.x) * dx + (py - a.y) * dy) / (dx * dx + dy * dy || 1)));
      edge = Math.min(edge, Math.hypot(px - (a.x + t * dx), py - (a.y + t * dy)));
    }

    if (edge <= (MIN_TARGET_PX - shape.minSide) / 2) {
      candidates.push({ n: shape.object.n, area: shape.area, dist });
    }
  });

  candidates.sort((a, b) => a.area - b.area || a.dist - b.dist);
  return candidates[0]?.n ?? null;
}

/** "Printing now" pill above the shape, or below it when there is no room. */
export function pillPlacement(shape: PlateShape, layout: PlateLayout): PillPlacement {
  const x = Math.max(layout.ml + 4, Math.min(layout.ml + layout.iw - PILL_WIDTH - 4, shape.center.x - PILL_WIDTH / 2));
  let y = shape.bounds.y0 - 12 - PILL_HEIGHT;
  let lineY1 = shape.bounds.y0 - 12;
  let lineY2 = shape.bounds.y0 - 2;
  let below = false;
  if (y < layout.mt + 4) {
    y = shape.bounds.y1 + 12;
    lineY1 = shape.bounds.y1 + 2;
    lineY2 = shape.bounds.y1 + 12;
    below = true;
  }

  return { x, y, width: PILL_WIDTH, height: PILL_HEIGHT, lineX: shape.center.x, lineY1, lineY2, below };
}

/** Long slicer names keep their distinguishing tail visible: [truncatable head, fixed tail]. */
export function splitObjectName(name: string): [string, string] {
  return name.length <= NAME_SPLIT_LENGTH ? [name, ''] : [name.slice(0, -NAME_TAIL_LENGTH), name.slice(-NAME_TAIL_LENGTH)];
}
