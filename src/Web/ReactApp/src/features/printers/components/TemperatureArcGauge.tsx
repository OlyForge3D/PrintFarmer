import clsx from 'clsx';
import type { TemperatureState, TemperatureTelemetry } from '@/features/printers/utils/printerTemperatureTelemetry';

interface TemperatureArcGaugeProps {
  telemetry: TemperatureTelemetry;
  /** Decimal places for the reading: whole degrees on cards, tenths in Focus. */
  precision?: 0 | 1;
  size?: 'card' | 'dense' | 'chip' | 'focus' | 'mini';
  /** Wording when no value may be shown, e.g. "not monitored" for an out-of-service printer. */
  unavailableLabel?: string;
  now: number;
}

const STATE_LABELS: Record<TemperatureState, string> = {
  heating: 'heating',
  at: 'at temp',
  cooling: 'cooling',
  over: 'over target',
  off: 'off',
  passive: 'passive',
  'unknown-target': 'target unknown',
  'unknown-tool': 'unknown',
  stale: 'stale',
  missing: 'no live data',
};

const STATE_GLYPHS: Record<TemperatureState, string> = {
  heating: '▲',
  at: '●',
  cooling: '▼',
  over: '!',
  off: '○',
  passive: '○',
  'unknown-target': '',
  'unknown-tool': '',
  stale: '◌',
  missing: '',
};

const ARC_COLORS: Record<TemperatureState, string> = {
  heating: 'text-pf-warning',
  at: 'text-pf-success',
  cooling: 'text-pf-accent',
  over: 'text-pf-error',
  off: 'text-pf-text-tertiary',
  passive: 'text-pf-text-tertiary',
  'unknown-target': 'text-pf-text-secondary',
  'unknown-tool': 'text-pf-text-tertiary',
  stale: 'text-pf-text-tertiary',
  missing: 'text-pf-text-tertiary',
};

const STATE_TEXT: Record<TemperatureState, string> = {
  heating: 'text-pf-warning-text',
  at: 'text-pf-success-text',
  cooling: 'text-pf-text-secondary',
  over: 'text-pf-error-text',
  off: 'text-pf-text-secondary',
  passive: 'text-pf-text-secondary',
  'unknown-target': 'text-pf-text-secondary',
  'unknown-tool': 'text-pf-text-secondary',
  stale: 'text-pf-text-secondary',
  missing: 'text-pf-text-secondary',
};

const ARC_PATH = 'M12 50 A38 38 0 0 1 88 50';

function angleFor(value: number, max: number) {
  return Math.PI + Math.max(0, Math.min(1, value / max)) * Math.PI;
}

function polar(angle: number, radius: number) {
  return { x: 50 + Math.cos(angle) * radius, y: 50 + Math.sin(angle) * radius };
}

function formatReadingAge(updatedAt: number | null, now: number): string | null {
  if (updatedAt === null || updatedAt > now) return null;
  const seconds = Math.max(0, Math.floor((now - updatedAt) / 1_000));
  if (seconds < 60) return `${seconds}s ago`;
  const minutes = Math.floor(seconds / 60);
  return minutes < 60 ? `${minutes}m ago` : `${Math.floor(minutes / 60)}h ago`;
}

export function TemperatureArcGauge({
  telemetry,
  precision = 0,
  size = 'card',
  unavailableLabel,
  now,
}: TemperatureArcGaugeProps) {
  const max = telemetry.max > 0 ? telemetry.max : 300;
  const isLive = telemetry.current !== null && telemetry.state !== 'stale' && telemetry.state !== 'missing';
  const showValue = telemetry.current !== null && telemetry.state !== 'missing';
  const value = showValue ? telemetry.current!.toFixed(precision) : null;
  const showTarget = isLive && telemetry.target !== null;
  const needle = isLive ? polar(angleFor(telemetry.current!, max), 27) : null;
  const targetAngle = showTarget && telemetry.target! > 0 ? angleFor(telemetry.target!, max) : null;
  const age = telemetry.state === 'stale' ? formatReadingAge(telemetry.updatedAt, now) : null;
  const label = telemetry.activeTool ? `${telemetry.label} · active` : telemetry.label;
  const stateLabel = telemetry.state === 'missing' && unavailableLabel
    ? unavailableLabel
    : telemetry.state === 'stale'
      ? age ? `stale · ${age}` : STATE_LABELS.stale
      : STATE_LABELS[telemetry.state];
  const description = [
    label,
    value === null ? stateLabel : `${value} degrees Celsius`,
    showTarget ? `target ${telemetry.target!.toFixed(precision)}` : null,
    value === null ? null : stateLabel,
  ].filter(Boolean).join(', ');

  if (size === 'chip') {
    return (
      <li className="shrink-0 rounded-sm bg-pf-bg-2 px-1.5 text-[11px] leading-4 text-pf-text-secondary" title={description}>
        <span className="sr-only">{description}</span>
        <span aria-hidden="true">{telemetry.label} <strong className={clsx('font-medium tabular-nums', telemetry.state === 'stale' && 'italic text-pf-text-secondary')}>{value === null ? '—' : `${value}°`}</strong>
        </span>
      </li>
    );
  }
  const svgClass = size === 'focus' ? 'h-16 w-[7.5rem]' : size === 'mini' ? 'h-7 w-12' : size === 'dense' ? 'h-5 w-12' : 'h-9 w-16';
  const valueClass = size === 'focus' ? 'text-2xl' : size === 'mini' ? 'text-xs' : size === 'dense' ? 'text-sm' : 'text-base';

  return (
    <div
      className="flex min-w-0 flex-col items-center leading-tight"
      data-temperature-state={telemetry.state}
      data-testid={`temperature-gauge-${telemetry.kind.toLowerCase()}`}
      title={telemetry.sensorName === telemetry.label ? description : `${telemetry.sensorName} · ${description}`}
    >
      <span className="sr-only">{description}</span>
      <span aria-hidden="true" className="max-w-full truncate text-[11px] font-medium uppercase tracking-wide text-pf-text-secondary">
        {label}
      </span>
      <svg viewBox="0 0 100 56" className={clsx(svgClass, 'shrink-0')} aria-hidden="true" focusable="false">
        <path
          d={ARC_PATH}
          fill="none"
          stroke="currentColor"
          className="text-pf-border-strong"
          strokeWidth="7"
          strokeLinecap="round"
          strokeDasharray={isLive ? undefined : '3 5'}
        />
        {isLive && (
          <path
            d={ARC_PATH}
            fill="none"
            stroke="currentColor"
            className={ARC_COLORS[telemetry.state]}
            strokeWidth="7"
            strokeLinecap="round"
            pathLength={100}
            strokeDasharray={`${Math.max(0.5, Math.min(100, (telemetry.current! / max) * 100))} 100`}
          />
        )}
        {targetAngle !== null && (
          <line
            {...(() => {
              const inner = polar(targetAngle, 31);
              const outer = polar(targetAngle, 45);
              return { x1: inner.x, y1: inner.y, x2: outer.x, y2: outer.y };
            })()}
            stroke="currentColor"
            className="text-pf-text-primary"
            strokeWidth="3"
            strokeLinecap="round"
          />
        )}
        {needle && (
          <line x1="50" y1="50" x2={needle.x} y2={needle.y} stroke="currentColor" className="text-pf-text-primary" strokeWidth="3" strokeLinecap="round" />
        )}
      </svg>
      <span
        aria-hidden="true"
        className={clsx(
          'font-semibold tabular-nums',
          valueClass,
          telemetry.state === 'stale' ? 'italic text-pf-text-secondary' : 'text-pf-text-primary',
        )}
      >
        {value === null ? '—' : `${value}°`}
        {showTarget && (
          <span className="ml-0.5 text-[0.7em] font-normal text-pf-text-secondary">/{telemetry.target!.toFixed(precision)}</span>
        )}
      </span>
      <span aria-hidden="true" className={clsx('inline-flex max-w-full items-center gap-1 truncate text-[11px]', STATE_TEXT[telemetry.state])}>
        {/* Stale readings show no visible age or staleness text; the italic value and grey arc mark them.
            A non-breaking space keeps the row height so neighbouring gauges stay aligned. */}
        {telemetry.state === 'stale' ? '\u00a0' : <>
          {STATE_GLYPHS[telemetry.state] && value !== null && <span className="text-[0.75em]">{STATE_GLYPHS[telemetry.state]}</span>}
          <span className="truncate">{stateLabel}</span>
        </>}
      </span>
    </div>
  );
}