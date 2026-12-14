import { renderHook } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { usePrinterDisconnects } from '../usePrinterDisconnects';

const first = '2026-01-05T11:30:00Z';
const second = '2026-01-05T11:40:00Z';

describe('usePrinterDisconnects', () => {
  it('accumulates the disconnects one printer reports while it is open', () => {
    const { result, rerender } = renderHook(({ at }) => usePrinterDisconnects('a', at), { initialProps: { at: first as string | null } });
    expect(result.current).toEqual([Date.parse(first)]);
    rerender({ at: second });
    rerender({ at: null });
    expect(result.current).toEqual([Date.parse(first), Date.parse(second)]);
  });

  it('does not carry one printer’s disconnects over to another', () => {
    const { result, rerender } = renderHook(({ id, at }) => usePrinterDisconnects(id, at), {
      initialProps: { id: 'a', at: first as string | null },
    });
    expect(result.current).toEqual([Date.parse(first)]);
    rerender({ id: 'b', at: null });
    expect(result.current).toEqual([]);
    rerender({ id: 'b', at: second });
    expect(result.current).toEqual([Date.parse(second)]);
  });
});
