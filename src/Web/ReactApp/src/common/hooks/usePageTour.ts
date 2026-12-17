import { useEffect, useMemo, useRef, useCallback } from 'react';
import { driver, type DriveStep, type Driver, type Config } from 'driver.js';
import { apiClient } from '@/services/api';
import { useUserSettings } from '@/features/settings/hooks/useUserSettings';
import { getAuthEpoch } from '@/common/auth/authEpoch';

export interface TourStepDefinition {
  element: string;
  popover: {
    title: string;
    description: string;
  };
}

/** Page tours the server accepts claims for; keep in sync with SettingsController. */
export type PageTourId = 'dashboard' | 'printers' | 'print-queue' | 'settings';

interface UsePageTourOptions {
  tourId: PageTourId;
  steps: TourStepDefinition[];
  autoStart?: boolean;
}

interface UsePageTourReturn {
  startTour: () => void;
  /** End the running tour without changing first-visit claim or replay behavior. */
  stopTour: () => void;
}

interface PageTourClaimResponse {
  tourId: string;
  claimed: boolean;
}

const AUTO_START_DELAY_MS = 500;
// Targets can render after the page shell (lazy data, skeletons); wait up to ~10s for them.
const TARGET_RETRY_INTERVAL_MS = 500;
const TARGET_RETRY_LIMIT = 20;

// Account+tour pairs this SPA session already resolved, so remounting a page does not
// repeat the claim round trip. A full reload starts empty and asks the server again.
const resolvedClaims = new Set<string>();

/** Test-only reset for the per-session claim cache. */
export function __resetPageTourClaimCacheForTests(): void {
  resolvedClaims.clear();
}

// Pre-#4016 builds recorded tours as seen per browser. Honour that read-only so
// existing users are not re-toured; the account claim is now the source of truth.
const LEGACY_STORAGE_PREFIX = 'pf-tour-seen-';

function hasLegacyTourSeen(tourId: string): boolean {
  try {
    return localStorage.getItem(`${LEGACY_STORAGE_PREFIX}${tourId}`) === 'true';
  } catch {
    return false;
  }
}

async function claimPageTour(tourId: PageTourId): Promise<boolean> {
  const res = await apiClient.post<PageTourClaimResponse>(
    `/settings/user/tours/${encodeURIComponent(tourId)}/claim`,
  );
  return res.data?.claimed === true;
}

/**
 * Page tour with account-level first-visit behaviour.
 *
 * Guided accounts auto-open each tour at most once per account: the tour opens only
 * when the server confirms this request created the claim, so concurrent first visits
 * open it once and an interrupted tour still counts as presented. The claim is only made
 * once at least one tour target is visible and only if the user has not yet clicked or
 * typed on the page, so a late-loading tour never steals focus mid-task; skipped visits
 * leave the tour unclaimed for a later visit. A click or key press while the claim is in
 * flight also suppresses the auto-open, but the claim already counts the tour as shown,
 * so it is not auto-opened again (replay still works). Expert accounts never auto-open. Any
 * loading or failure state fails closed (no auto-open). `startTour` always replays the
 * tour on demand, in either mode.
 */
export function usePageTour({
  tourId,
  steps,
  autoStart = true,
}: UsePageTourOptions): UsePageTourReturn {
  const driverRef = useRef<Driver | null>(null);
  const claimedTourRef = useRef<PageTourId | null>(null);
  const interactedRef = useRef(false);

  const legacySeen = useMemo(() => hasLegacyTourSeen(tourId), [tourId]);
  const autoStartCandidate = autoStart && !legacySeen;
  const settings = useUserSettings({ enabled: autoStartCandidate });
  const shouldAutoStart = autoStartCandidate
    && settings.data !== undefined
    && settings.data.printerControlMode !== 'Expert';
  const accountId = settings.data?.userId;

  const buildDriverSteps = useCallback((): DriveStep[] => {
    return steps
      .filter((step) => {
        const el = document.querySelector(step.element);
        if (!el) return false;
        const rect = el.getBoundingClientRect();
        return rect.width > 0 && rect.height > 0;
      })
      .map((step) => ({
        element: step.element,
        popover: {
          title: step.popover.title,
          description: step.popover.description,
        },
      }));
  }, [steps]);

  const stopTour = useCallback(() => {
    driverRef.current?.destroy();
    driverRef.current = null;
  }, []);

  const startTour = useCallback(() => {
    stopTour();
    const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    const targetsWithoutExpanded = new WeakSet<Element>();

    const config: Config = {
      showProgress: true,
      animate: !reducedMotion,
      overlayColor: 'rgba(13, 17, 23, 0.85)',
      stagePadding: 8,
      stageRadius: 8,
      popoverClass: 'pf-tour-popover',
      steps: buildDriverSteps(),
      onHighlightStarted: (element) => {
        if (element && !element.hasAttribute('aria-expanded')) {
          targetsWithoutExpanded.add(element);
        }
      },
      onHighlighted: (element) => {
        if (element && targetsWithoutExpanded.has(element)) {
          element.removeAttribute('aria-expanded');
        }
      },
    };

    driverRef.current = driver(config);
    driverRef.current.drive();
  }, [buildDriverSteps, stopTour]);

  // An explicit replay supersedes any pending first-visit auto-open, even without a
  // pointer or key event (e.g. a programmatic call), so a late claim cannot restart it.
  const replayTour = useCallback(() => {
    interactedRef.current = true;
    startTour();
  }, [startTour]);

  const startTourRef = useRef(startTour);
  const buildDriverStepsRef = useRef(buildDriverSteps);
  useEffect(() => {
    startTourRef.current = startTour;
    buildDriverStepsRef.current = buildDriverSteps;
  }, [startTour, buildDriverSteps]);

  // Any click, tap or key press on the page means the user has started working; a first-visit
  // tour that has not been claimed yet then waits for a later visit instead of interrupting.
  // `click` also covers assistive technology that activates controls without pointer or key events.
  useEffect(() => {
    const markInteracted = () => {
      interactedRef.current = true;
    };
    document.addEventListener('pointerdown', markInteracted, true);
    document.addEventListener('keydown', markInteracted, true);
    document.addEventListener('click', markInteracted, true);
    return () => {
      document.removeEventListener('pointerdown', markInteracted, true);
      document.removeEventListener('keydown', markInteracted, true);
      document.removeEventListener('click', markInteracted, true);
    };
  }, []);

  // Claim, then auto-start on the account's first visit. React to `autoStart` flips
  // too so a same-page deep-link that adds `?field=` after mount can still cancel a
  // pending first-visit timer before it steals focus from the targeted control. The
  // claim is recorded inside the timer so a StrictMode effect replay cannot claim twice.
  useEffect(() => {
    if (!shouldAutoStart || claimedTourRef.current === tourId) return;
    const claimKey = `${accountId ?? ''}:${tourId}`;
    if (resolvedClaims.has(claimKey)) return;

    let active = true;
    let attempts = 0;
    let timer: ReturnType<typeof setTimeout> | undefined;

    const tryClaim = () => {
      if (!active || claimedTourRef.current === tourId || interactedRef.current) return;
      // Never record a tour as presented while none of its targets is visible.
      if (buildDriverStepsRef.current().length === 0) {
        attempts += 1;
        if (attempts < TARGET_RETRY_LIMIT) {
          timer = setTimeout(tryClaim, TARGET_RETRY_INTERVAL_MS);
        }
        return;
      }

      claimedTourRef.current = tourId;
      const epochAtClaim = getAuthEpoch();
      claimPageTour(tourId).then(
        (claimed) => {
          // A response that outlived a logout/login belongs to the previous identity.
          if (getAuthEpoch() !== epochAtClaim) return;
          resolvedClaims.add(claimKey);
          // A click or key press while the claim was in flight means the user started working.
          if (claimed && active && !interactedRef.current) startTourRef.current();
        },
        () => {
          // Fail closed: without a confirmed claim the tour stays available via replay.
        },
      );
    };

    // Delay slightly to ensure DOM elements are rendered
    timer = setTimeout(tryClaim, AUTO_START_DELAY_MS);

    return () => {
      active = false;
      clearTimeout(timer);
    };
  }, [shouldAutoStart, tourId, accountId]);

  // Cleanup on unmount
  useEffect(() => stopTour, [stopTour]);

  return { startTour: replayTour, stopTour };
}
