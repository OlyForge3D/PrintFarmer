import { describe, expect, it } from 'vitest';
import type { PrintJobObjectDto } from '@/types/api';
import {
  computePlateLayout,
  formatAreaSize,
  hitTestPlate,
  pillPlacement,
  plateGridLines,
  plateScaleBar,
  plateTicks,
  splitObjectName,
  toPlateArea,
  toPlateObjects,
  toPlateShapes,
} from '../plateGeometry';

const square = (x0: number, y0: number, x1: number, y1: number) => [
  { x: x0, y: y0 }, { x: x1, y: y0 }, { x: x1, y: y1 }, { x: x0, y: y1 },
];

const bed = square(0, 0, 300, 300);

function dto(name: string, polygon: { x: number; y: number }[] | null, extra: Partial<PrintJobObjectDto> = {}): PrintJobObjectDto {
  return { name, isExcluded: false, isCurrent: false, polygon, ...extra };
}

describe('toPlateObjects', () => {
  it('numbers objects in list order and maps states', () => {
    const objects = toPlateObjects([
      dto('a', square(10, 10, 20, 20), { isCurrent: true }),
      dto('b', null, { isExcluded: true, center: { x: 5, y: 5 } }),
      dto('c', null),
    ]);

    expect(objects.map(o => [o.n, o.state])).toEqual([[1, 'current'], [2, 'skipped'], [3, 'remaining']]);
    expect(objects[0].center).toEqual({ x: 15, y: 15 });
    expect(objects[1].polygon).toBeNull();
    expect(objects[2].center).toBeNull();
  });

  it('drops non-finite or degenerate polygons instead of drawing them', () => {
    const [object] = toPlateObjects([dto('bad', [{ x: 0, y: 0 }, { x: Number.NaN, y: 1 }, { x: 2, y: 2 }])]);
    expect(object.polygon).toBeNull();
    expect(object.center).toBeNull();
  });
});

describe('plate area', () => {
  it('rejects missing, short or zero-size outlines', () => {
    expect(toPlateArea(null)).toBeNull();
    expect(toPlateArea([{ x: 0, y: 0 }, { x: 1, y: 1 }])).toBeNull();
    expect(toPlateArea([{ x: 0, y: 0 }, { x: 10, y: 0 }, { x: 20, y: 0 }])).toBeNull();
    expect(formatAreaSize(toPlateArea(bed)!)).toBe('300 × 300 mm');
  });
});

describe('computePlateLayout', () => {
  const objects = toPlateObjects([dto('a', square(100, 100, 140, 120))]);

  it('maps the whole plate into the inner rectangle with Y up', () => {
    const layout = computePlateLayout({ objects, area: bed });
    expect(layout.showArea).toBe(true);
    expect([layout.ml, layout.mb]).toEqual([30, 24]);
    expect(layout.toX(0)).toBeCloseTo(layout.ml + (layout.iw - 300 * layout.scale) / 2);
    expect(layout.toY(0)).toBeGreaterThan(layout.toY(300));
    expect(layout.scale).toBeCloseTo(Math.min(410 / 300, 416 / 300));
  });

  it('fits to the objects with padding and a maximum zoom when no area is known or zoomed', () => {
    const fitted = computePlateLayout({ objects, area: null });
    expect(fitted.showArea).toBe(false);
    expect([fitted.ml, fitted.mb]).toEqual([8, 8]);
    // 40 mm wide object: pad = max(14, 8) on each side → 68 mm window, capped at 7 px/mm.
    expect(fitted.scale).toBeCloseTo(Math.min(432 / 68, 7));
    expect(computePlateLayout({ objects, area: bed, zoomed: true }).showArea).toBe(false);

    const tiny = computePlateLayout({ objects: toPlateObjects([dto('t', square(0, 0, 2, 2))]), area: null });
    expect(tiny.scale).toBe(7);
  });

  it('draws 50 mm grid and ticks on the whole plate and drops the bottom Y label', () => {
    const layout = computePlateLayout({ objects, area: bed });
    expect(plateGridLines(layout).xs).toEqual([0, 50, 100, 150, 200, 250, 300]);
    const ticks = plateTicks(layout);
    expect(ticks.x.map(t => t.value)).toEqual([0, 50, 100, 150, 200, 250, 300]);
    expect(ticks.y.map(t => t.value)).toEqual([50, 100, 150, 200, 250, 300]);
    expect(plateScaleBar(layout)).toBeNull();
  });

  it('uses multiples of the grid step for offset beds', () => {
    const layout = computePlateLayout({ objects, area: square(-5, -10, 295, 290) });
    expect(plateGridLines(layout).xs[0]).toBe(0);
    expect(plateGridLines(layout).ys[0]).toBe(0);
  });

  it('shows a 48-130 px scale bar and a readable grid when fitted', () => {
    const layout = computePlateLayout({ objects, area: null });
    const bar = plateScaleBar(layout)!;
    expect(bar.lengthPx).toBeGreaterThanOrEqual(48);
    expect(bar.lengthPx).toBeLessThanOrEqual(130);
    expect(plateGridLines(layout).step * layout.scale).toBeGreaterThanOrEqual(36);
    expect(plateTicks(layout)).toEqual({ x: [], y: [] });
  });
});

describe('toPlateShapes and hitTestPlate', () => {
  const objects = toPlateObjects([
    dto('big', square(50, 50, 250, 250)),
    dto('pin', square(140, 140, 144, 144)),
    dto('gone', square(10, 10, 40, 40), { isExcluded: true }),
    dto('dot', null, { center: { x: 280, y: 20 } }),
  ]);
  const layout = computePlateLayout({ objects, area: bed });
  const shapes = toPlateShapes(objects, layout);
  const at = (mmX: number, mmY: number) => hitTestPlate(shapes, layout, layout.toX(mmX), layout.toY(mmY));

  it('renders largest first and flags small targets', () => {
    expect(shapes.map(s => s.object.name)).toEqual(['big', 'gone', 'pin', 'dot']);
    const pin = shapes.find(s => s.object.name === 'pin')!;
    expect(pin.tiny && pin.small && pin.noBadge).toBe(true);
  });

  it('prefers the smallest object and inflates tiny targets to 44 px', () => {
    expect(at(142, 142)).toBe(2);
    // ~10 mm (≈14 px) from the 4 mm pin: still inside its inflated 44 px target.
    expect(at(152, 142)).toBe(2);
    expect(at(100, 100)).toBe(1);
  });

  it('never matches skipped objects or points outside the drawing area', () => {
    expect(at(25, 25)).toBeNull();
    expect(hitTestPlate(shapes, layout, 2, 2)).toBeNull();
  });

  it('hits centre-only dots within 22 px', () => {
    expect(at(280, 20)).toBe(4);
    expect(hitTestPlate(shapes, layout, layout.toX(280) + 30, layout.toY(20))).toBeNull();
  });

  it.each([false, true])('never picks parts clipped by a non-rectangular bed (zoomed: %s)', zoomed => {
    const area = [{ x: 0, y: 0 }, { x: 300, y: 0 }, { x: 0, y: 300 }];
    const view = computePlateLayout({ objects, area, zoomed });
    const parts = toPlateShapes(objects, view);
    expect(hitTestPlate(parts, view, view.toX(200), view.toY(200))).toBeNull();
    expect(hitTestPlate(parts, view, view.toX(80), view.toY(80))).toBe(1);
  });

  it('places the pill above the shape, or below when it would leave the plate', () => {
    const big = shapes[0];
    const above = pillPlacement(big, layout);
    expect(above.below).toBe(false);
    expect(above.y + above.height).toBeLessThan(big.bounds.y0);

    const top = toPlateShapes(toPlateObjects([dto('top', square(100, 280, 140, 300))]), layout)[0];
    const below = pillPlacement(top, layout);
    expect(below.below).toBe(true);
    expect(below.y).toBeGreaterThan(top.bounds.y1);
    expect(below.x).toBeGreaterThanOrEqual(layout.ml + 4);
  });
});

describe('splitObjectName', () => {
  it('keeps the last 12 characters of long names whole', () => {
    expect(splitObjectName('short_name.stl')).toEqual(['short_name.stl', '']);
    expect(splitObjectName('NEW_BOLT_X_84.STL_ID_7_COPY_0')).toEqual(['NEW_BOLT_X_84.STL', '_ID_7_COPY_0']);
  });
});
