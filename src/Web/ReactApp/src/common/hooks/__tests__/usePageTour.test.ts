import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { createElement, StrictMode, type ReactElement, type ReactNode } from 'react';
import { renderHook, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { usePageTour } from '@/common/hooks/usePageTour';
import type { PageTourId, TourStepDefinition } from '@/common/hooks/usePageTour';
import { USER_SETTINGS_KEY } from '@/features/settings/hooks/useUserSettings';

const { mockDrive, mockDestroy, mockGet, mockPost } = vi.hoisted(() => ({
  mockDrive: vi.fn(),
  mockDestroy: vi.fn(),
  mockGet: vi.fn(),
  mockPost: vi.fn(),
}));

vi.mock('driver.js', () => ({
  driver: vi.fn(() => ({ drive: mockDrive, destroy: mockDestroy })),
}));

vi.mock('@/services/api', () => ({
  apiClient: { get: mockGet, post: mockPost },
}));

const sampleSteps: TourStepDefinition[] = [
  {
    element: '[data-tour="widget-a"]',
    popover: { title: 'Widget A', description: 'This is widget A.' },
  },
];

const CLAIM_URL = '/settings/user/tours/printers/claim';

function claimResponse(claimed: boolean) {
  return { data: { tourId: 'printers', claimed } };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

let queryClient: QueryClient;

function seedMode(mode: 'Guided' | 'Expert' | undefined) {
  queryClient.setQueryData(USER_SETTINGS_KEY, { printerControlMode: mode });
}

function wrapper({ children }: { children: ReactNode }) {
  return createElement(QueryClientProvider, { client: queryClient }, children);
}

function strictWrapper({ children }: { children: ReactNode }) {
  return createElement(StrictMode, null, wrapper({ children }));
}

function renderTour(
  options: { tourId?: PageTourId; autoStart?: boolean } = {},
  renderWrapper: (props: { children: ReactNode }) => ReactElement = wrapper,
) {
  return renderHook(
    () => usePageTour({ tourId: options.tourId ?? 'printers', steps: sampleSteps, autoStart: options.autoStart }),
    { wrapper: renderWrapper },
  );
}

async function advance(ms: number) {
  await act(async () => {
    await vi.advanceTimersByTimeAsync(ms);
  });
}

describe('usePageTour', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.useFakeTimers();
    localStorage.clear();
    queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  });

  afterEach(() => {
    queryClient.clear();
    vi.useRealTimers();
    localStorage.clear();
  });

  it('auto-opens in Guided mode only after the account claim succeeds', async () => {
    seedMode('Guided');
    mockPost.mockResolvedValue(claimResponse(true));

    renderTour();
    await advance(499);
    expect(mockPost).not.toHaveBeenCalled();

    await advance(1);
    expect(mockPost).toHaveBeenCalledTimes(1);
    expect(mockPost).toHaveBeenCalledWith(CLAIM_URL);
    expect(mockDrive).toHaveBeenCalledTimes(1);
  });

  it('treats an unset control mode as Guided', async () => {
    seedMode(undefined);
    mockPost.mockResolvedValue(claimResponse(true));

    renderTour();
    await advance(500);

    expect(mockDrive).toHaveBeenCalledTimes(1);
  });

  it('does not open when the account has already claimed the tour elsewhere', async () => {
    seedMode('Guided');
    mockPost.mockResolvedValue(claimResponse(false));

    renderTour();
    await advance(500);

    expect(mockPost).toHaveBeenCalledTimes(1);
    expect(mockDrive).not.toHaveBeenCalled();
  });

  it('opens once when concurrent first visits race for the claim', async () => {
    seedMode('Guided');
    mockPost
      .mockResolvedValueOnce(claimResponse(true))
      .mockResolvedValueOnce(claimResponse(false));

    renderTour();
    renderTour();
    await advance(500);

    expect(mockPost).toHaveBeenCalledTimes(2);
    expect(mockDrive).toHaveBeenCalledTimes(1);
  });

  it('never claims or auto-opens in Expert mode', async () => {
    seedMode('Expert');

    renderTour();
    await advance(1000);

    expect(mockPost).not.toHaveBeenCalled();
    expect(mockDrive).not.toHaveBeenCalled();
  });

  it('fails closed while user settings are still loading', async () => {
    mockGet.mockReturnValue(new Promise(() => {}));

    renderTour();
    await advance(1000);

    expect(mockGet).toHaveBeenCalledWith('/settings/user');
    expect(mockPost).not.toHaveBeenCalled();
    expect(mockDrive).not.toHaveBeenCalled();
  });

  it('fails closed when user settings cannot be loaded', async () => {
    mockGet.mockRejectedValue(new Error('offline'));

    renderTour();
    await advance(1000);

    expect(mockPost).not.toHaveBeenCalled();
    expect(mockDrive).not.toHaveBeenCalled();
  });

  it('fails closed when the claim request fails', async () => {
    seedMode('Guided');
    mockPost.mockRejectedValue(new Error('server error'));

    renderTour();
    await advance(500);

    expect(mockPost).toHaveBeenCalledTimes(1);
    expect(mockDrive).not.toHaveBeenCalled();
  });

  it('keeps an interrupted auto tour claimed and does not open it after unmount', async () => {
    seedMode('Guided');
    const claim = deferred<ReturnType<typeof claimResponse>>();
    mockPost.mockReturnValue(claim.promise);

    const { unmount } = renderTour();
    await advance(500);
    expect(mockPost).toHaveBeenCalledTimes(1);

    unmount();
    await act(async () => {
      claim.resolve(claimResponse(true));
      await claim.promise;
    });

    expect(mockDrive).not.toHaveBeenCalled();
  });

  it('claims once under StrictMode effect replay and later re-renders', async () => {
    seedMode('Guided');
    mockPost.mockResolvedValue(claimResponse(true));

    const { rerender } = renderTour({}, strictWrapper);
    await advance(500);
    rerender();
    await act(async () => {
      queryClient.setQueryData(USER_SETTINGS_KEY, { printerControlMode: 'Guided', timeZone: 'UTC' });
    });
    await advance(1000);

    expect(mockPost).toHaveBeenCalledTimes(1);
    expect(mockDrive).toHaveBeenCalledTimes(1);
  });

  it('suppresses auto-open without network calls when the legacy browser flag is set', async () => {
    localStorage.setItem('pf-tour-seen-printers', 'true');

    renderTour();
    await advance(1000);

    expect(mockGet).not.toHaveBeenCalled();
    expect(mockPost).not.toHaveBeenCalled();
    expect(mockDrive).not.toHaveBeenCalled();
    expect(localStorage.getItem('pf-tour-seen-printers')).toBe('true');
  });

  it('does not load settings or claim when autoStart is false', async () => {
    renderTour({ autoStart: false });
    await advance(1000);

    expect(mockGet).not.toHaveBeenCalled();
    expect(mockPost).not.toHaveBeenCalled();
    expect(mockDrive).not.toHaveBeenCalled();
  });

  it('replays on demand in Expert mode without recording a claim', () => {
    seedMode('Expert');

    const { result } = renderTour();
    act(() => {
      result.current.startTour();
    });

    expect(mockDrive).toHaveBeenCalledTimes(1);
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('replays on demand after the tour was already presented', async () => {
    seedMode('Guided');
    mockPost.mockResolvedValue(claimResponse(false));

    const { result } = renderTour();
    await advance(500);
    act(() => {
      result.current.startTour();
    });

    expect(mockDrive).toHaveBeenCalledTimes(1);
    expect(mockPost).toHaveBeenCalledTimes(1);
  });

  it('destroys the driver instance on unmount', () => {
    seedMode('Guided');

    const { result, unmount } = renderTour({ autoStart: false });
    act(() => {
      result.current.startTour();
    });
    unmount();

    expect(mockDestroy).toHaveBeenCalled();
  });
});