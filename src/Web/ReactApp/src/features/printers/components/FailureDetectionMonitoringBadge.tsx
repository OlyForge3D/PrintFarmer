import { useState } from 'react';
import clsx from 'clsx';
import { ShieldIcon } from '@/common/components/icons/MdiIcons';
import { Button } from '@/common/components/ui';
import type { FailureDetectionEvent, FailureDetectionPrinterStatusDto } from '@/types/api';
import {
  getFailureDetectionDisplayState,
  getFailureDetectionIconColorClass,
  getFailureDetectionStateLabel,
} from '@/features/printers/utils/failureDetectionStatus';
import { FailureDetectionStatusModal } from '@/features/printers/components/FailureDetectionStatusModal';

interface FailureDetectionMonitoringBadgeProps {
  enabled: boolean;
  status?: FailureDetectionPrinterStatusDto;
  /** Live printer isPrinting from the printer card (state === 'Printing'). Overrides the
   *  potentially-stale isPrinting field inside the polled FailureDetection DTO. */
  isPrinting?: boolean;
  className?: string;
  printerId?: string;
  printerName?: string;
  recentEvents?: FailureDetectionEvent[];
  /** Keep the shield in place even when detection is off, so card controls never move. */
  alwaysVisible?: boolean;
  /** `touch` renders a 44 px target for compact cards and Focus. */
  size?: 'default' | 'touch';
  /** Controlled details dialog, for opening it from another entry such as Review detection. */
  detailsOpen?: boolean;
  onDetailsOpenChange?: (open: boolean) => void;
}

export function FailureDetectionMonitoringBadge({
  enabled,
  status,
  isPrinting,
  className,
  printerId,
  printerName,
  recentEvents = [],
  alwaysVisible = false,
  size = 'default',
  detailsOpen,
  onDetailsOpenChange,
}: FailureDetectionMonitoringBadgeProps) {
  const [uncontrolledDetailsOpen, setUncontrolledDetailsOpen] = useState(false);
  const isDetailsOpen = detailsOpen ?? uncontrolledDetailsOpen;
  const setIsDetailsOpen = (open: boolean) => {
    if (detailsOpen === undefined) setUncontrolledDetailsOpen(open);
    onDetailsOpenChange?.(open);
  };

  if (!enabled && !status && !alwaysVisible) {
    return null;
  }

  // The DTO's isPrinting is computed by a 30-second backend poll and can lag behind the
  // live printer status (updated via SignalR). Override it with the live value when provided.
  // When the live printer IS printing but the DTO says otherwise, also replace a stale
  // "not printing" reason so operators never see a false "not printing" message.
  const stalePrintingMismatch = isPrinting === true && !!status && !status.isPrinting
    && (status.state === 'idle' || status.state === 'disabled');
  const effectiveStatus = isPrinting !== undefined && status
    ? {
        ...status,
        isPrinting,
        reason: stalePrintingMismatch
          ? 'Waiting for the monitoring service to begin scanning the current print.'
          : status.reason,
      }
    : status;

  const displayState = getFailureDetectionDisplayState(effectiveStatus);
  const label = getFailureDetectionStateLabel(displayState, enabled);
  const resolvedPrinterId = effectiveStatus?.printerId ?? printerId;
  const resolvedPrinterName = effectiveStatus?.printerName ?? printerName;

  const iconColorClass = getFailureDetectionIconColorClass(displayState, enabled);

  return (
    <>
      <Button
        type="button"
        variant="unstyled"
        onClick={() => setIsDetailsOpen(true)}
        className={clsx(
          // p-1 around a 16px icon makes a 24px square: a circular icon button,
          // which DESIGN-LANGUAGE sanctions as fully round.
          size === 'touch' ? 'size-11 p-3.5 rounded-full transition-colors' : 'size-6 p-1 rounded-full transition-colors',
          'focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-pf-accent focus-visible:ring-offset-2',
          'hover:bg-white/10',
          className
        )}
        aria-label={`Open failure detection details${resolvedPrinterName ? ` for ${resolvedPrinterName}` : ''}`}
        aria-haspopup="dialog"
        aria-expanded={isDetailsOpen}
        title={`${label} • click for details`}
      >
        <ShieldIcon
          className={clsx('h-4 w-4', iconColorClass)}
          ariaLabel={`Failure detection ${label.toLowerCase()}`}
        />
      </Button>
      <FailureDetectionStatusModal
        isOpen={isDetailsOpen}
        onClose={() => setIsDetailsOpen(false)}
        enabled={enabled}
        status={effectiveStatus}
        printerId={resolvedPrinterId}
        printerName={resolvedPrinterName}
        recentEvents={recentEvents}
      />
    </>
  );
}
