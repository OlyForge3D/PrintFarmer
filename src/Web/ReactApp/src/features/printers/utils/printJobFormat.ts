export interface ReportedLayers {
  current: number;
  total: number;
}

/** Layer counts appear only when the backend reports a coherent pair. */
export function getReportedLayers(
  currentLayer: number | null | undefined,
  totalLayers: number | null | undefined,
): ReportedLayers | null {
  if (typeof currentLayer !== 'number' || typeof totalLayers !== 'number') return null;
  if (!Number.isInteger(currentLayer) || !Number.isInteger(totalLayers)) return null;
  if (totalLayers <= 0 || currentLayer < 0 || currentLayer > totalLayers) return null;
  return { current: currentLayer, total: totalLayers };
}

export function getProgressPercent(progress: number | null | undefined): number | null {
  if (typeof progress !== 'number' || !Number.isFinite(progress)) return null;
  return Math.max(0, Math.min(100, progress));
}

export function getBedClearJobProgress(state: string | null | undefined, progress: number | null | undefined): number | null {
  return getProgressPercent(progress) ?? (/^completed?$/i.test(state ?? '') ? 100 : null);
}

/** Remaining seconds from the backend, else from the reported completion time. */
export function getSecondsLeft(
  printTimeLeftSeconds: number | null | undefined,
  estimatedCompletionTimeUtc: string | null | undefined,
  now = Date.now(),
): number | null {
  if (typeof printTimeLeftSeconds === 'number' && Number.isFinite(printTimeLeftSeconds) && printTimeLeftSeconds >= 0) {
    return printTimeLeftSeconds;
  }
  if (!estimatedCompletionTimeUtc) return null;
  const completion = Date.parse(estimatedCompletionTimeUtc);
  if (!Number.isFinite(completion)) return null;
  return Math.max(0, Math.round((completion - now) / 1_000));
}

export function formatTimeLeft(seconds: number): string {
  if (seconds < 60) return '<1m left';
  const totalMinutes = Math.round(seconds / 60);
  const hours = Math.floor(totalMinutes / 60);
  const minutes = totalMinutes % 60;
  return hours > 0 ? `${hours}h ${minutes}m left` : `${minutes}m left`;
}

/** `ETA - 7:41 PM`, with the weekday when the print finishes on another day. */
export function formatEta(
  estimatedCompletionTimeUtc: string | null | undefined,
  secondsLeft: number | null,
  now = Date.now(),
): string | null {
  const parsed = estimatedCompletionTimeUtc ? Date.parse(estimatedCompletionTimeUtc) : Number.NaN;
  const completion = Number.isFinite(parsed)
    ? parsed
    : secondsLeft !== null
      ? now + secondsLeft * 1_000
      : Number.NaN;
  if (!Number.isFinite(completion)) return null;

  const completionDate = new Date(completion);
  const time = completionDate.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
  const sameDay = completionDate.toDateString() === new Date(now).toDateString();
  return sameDay
    ? `ETA - ${time}`
    : `ETA - ${completionDate.toLocaleDateString([], { weekday: 'short' })} ${time}`;
}

export function formatClockTime(timestampUtc: string | null | undefined, now = Date.now()): string | null {
  const parsed = timestampUtc ? Date.parse(timestampUtc) : Number.NaN;
  if (!Number.isFinite(parsed)) return null;
  const date = new Date(parsed);
  const time = date.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
  if (date.toDateString() === new Date(now).toDateString()) return time;
  return `${date.toLocaleDateString([], { month: 'short', day: 'numeric' })}, ${time}`;
}
