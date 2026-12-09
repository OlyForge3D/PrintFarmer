import '@testing-library/jest-dom';
import { createElement, type ReactNode } from 'react';
import { act, renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { __resetPageTourClaimCacheForTests, usePageTour } from '@/common/hooks/usePageTour';
import { USER_SETTINGS_KEY } from '@/features/settings/hooks/useUserSettings';

const { driveMock, driverMock, postMock } = vi.hoisted(() => {
  const destroyMock = vi.fn();
  const driveMock = vi.fn();
  const driverMock = vi.fn(() => ({
    drive: driveMock,
    destroy: destroyMock,
  }));
  return { driveMock, driverMock, postMock: vi.fn() };
});

vi.mock('driver.js', () => ({
  driver: driverMock,
}));

vi.mock('@/services/api', () => ({
  apiClient: { get: vi.fn(), post: postMock },
}));

describe('usePageTour autoStart flips (SettingsPage ?field= deep links)', () => {
  let queryClient: QueryClient;
  let accountSeq = 0;

  function renderSettingsTour(autoStart: boolean) {
    return renderHook(
      ({ autoStart }) => usePageTour({
        tourId: 'settings',
        steps: [{ element: 'body', popover: { title: 'Tour', description: 'Desc' } }],
        autoStart,
      }),
      {
        initialProps: { autoStart },
        wrapper: ({ children }: { children: ReactNode }) =>
          createElement(QueryClientProvider, { client: queryClient }, children),
      },
    );
  }

  beforeEach(() => {
    vi.useFakeTimers();
    vi.clearAllMocks();
    window.localStorage.clear();
    __resetPageTourClaimCacheForTests();
    queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    accountSeq += 1;
    queryClient.setQueryData(USER_SETTINGS_KEY, { printerControlMode: 'Guided', userId: `flip-${accountSeq}` });
    // jsdom has no layout; give the tour target a real box so the hook may claim it.
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue({ width: 100, height: 40 } as DOMRect);
    Object.defineProperty(window, 'matchMedia', {
      writable: true,
      value: vi.fn().mockImplementation(() => ({
        matches: false,
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      })),
    });
  });

  afterEach(() => {
    queryClient.clear();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('cancels a pending auto-start without claiming when autoStart flips false before the timer fires', async () => {
    const { rerender } = renderSettingsTour(true);

    await act(async () => {
      await vi.advanceTimersByTimeAsync(300);
    });

    rerender({ autoStart: false });

    await act(async () => {
      await vi.advanceTimersByTimeAsync(300);
    });

    expect(postMock).not.toHaveBeenCalled();
    expect(driverMock).not.toHaveBeenCalled();
    expect(driveMock).not.toHaveBeenCalled();
  });

  it('does not open a claimed tour when autoStart flips false while the claim is in flight', async () => {
    let resolveClaim!: (value: unknown) => void;
    postMock.mockReturnValue(new Promise((resolve) => {
      resolveClaim = resolve;
    }));
    const { rerender } = renderSettingsTour(true);

    await act(async () => {
      await vi.advanceTimersByTimeAsync(500);
    });
    expect(postMock).toHaveBeenCalledWith('/settings/user/tours/settings/claim');

    rerender({ autoStart: false });
    await act(async () => {
      resolveClaim({ data: { tourId: 'settings', claimed: true } });
      await vi.advanceTimersByTimeAsync(0);
    });

    expect(driveMock).not.toHaveBeenCalled();
  });
});
