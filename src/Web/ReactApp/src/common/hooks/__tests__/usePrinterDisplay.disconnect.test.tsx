import { renderHook } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { usePrinterDisplay, usePrinterDisplays } from '@/common/hooks/usePrinterDisplay';
import { PrinterBackend, type Printer, type PrinterStatusUpdate } from '@/types/api';

const state = vi.hoisted(() => ({ statuses: new Map<string, PrinterStatusUpdate>() }));
vi.mock('@/common/hooks/useSignalR', () => ({
  usePrinterStatusUpdates: () => ({ printerStatuses: state.statuses }),
}));

const priorOutage = '2026-03-10T07:21:30Z';
const currentOutage = '2026-03-12T08:03:00Z';

function renderDisplays(isOnline: boolean, lastDisconnectedUtc: string | null) {
  const printer: Printer = { id: 'p1', name: 'Printer', backend: PrinterBackend.Moonraker, isOnline, lastDisconnectedUtc };
  const fleet = [printer];
  return renderHook(() => [usePrinterDisplay(printer), usePrinterDisplays(fleet)[0]]);
}

describe('disconnect time on Compact and Focus display snapshots', () => {
  beforeEach(() => { state.statuses = new Map(); });

  it.each([priorOutage, null])('supersedes the online list timestamp (%s) with the actual new live outage', prior => {
    const { result, rerender } = renderDisplays(true, prior);
    expect(result.current.map(p => p.lastDisconnectedUtc)).toEqual([prior, prior]);
    state.statuses = new Map([['p1', { id: 'p1', isOnline: false, lastDisconnectedUtc: currentOutage }]]);
    rerender();
    for (const display of result.current) {
      expect(display.isOnline).toBe(false);
      expect(display.lastDisconnectedUtc).toBe(currentOutage);
    }
  });

  it('keeps a list-only offline time, but never assigns it to a new outage without evidence', () => {
    const { result, rerender } = renderDisplays(false, priorOutage);
    expect(result.current.map(p => p.lastDisconnectedUtc)).toEqual([priorOutage, priorOutage]);
    state.statuses = new Map([['p1', { id: 'p1', isOnline: true }]]);
    rerender();
    expect(result.current.every(p => p.isOnline)).toBe(true);
    state.statuses = new Map([['p1', { id: 'p1', isOnline: false }]]);
    rerender();
    for (const display of result.current) {
      expect(display.isOnline).toBe(false);
      expect(display.lastDisconnectedUtc).toBeNull();
    }
  });
});
