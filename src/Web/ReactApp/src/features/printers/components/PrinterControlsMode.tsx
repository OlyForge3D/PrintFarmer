import { InfoTooltip } from '@/common/components/ui';
import { usePrinterControlsMode } from '@/features/printers/hooks/use-printer-controls-mode';
import { PrinterBackend, type PrinterMovementSupportStatus } from '@/types/api';

export const MOTION_HELP_TEXT = 'Jog moves by the selected step in mm. Home finds the axis reference. Keep the motion area clear; check the printer before repeating an uncertain move.';

/** Guided-mode motion help affordance. Mode is chosen only in User Settings; Expert shows no help. */
export function PrinterMotionHelpTip() {
  const { mode } = usePrinterControlsMode();
  if (mode !== 'guided') return null;
  return <InfoTooltip label="Motion controls help" content={MOTION_HELP_TEXT} className="w-56 max-w-[calc(100vw-2rem)]" />;
}

/** Remote-motion support state; cards omit the confirmed-unsupported notice. */
export function PrinterMotionHelp({
  movementSupportStatus,
  movementUnavailable = false,
  backend,
  showUnsupported = true,
}: {
  movementSupportStatus?: PrinterMovementSupportStatus;
  movementUnavailable?: boolean;
  backend?: PrinterBackend;
  showUnsupported?: boolean;
}) {
  let supportStatus = movementSupportStatus;
  if (supportStatus === undefined && movementUnavailable) {
    supportStatus = backend === PrinterBackend.PrusaLink ? 'Unknown' : 'Unsupported';
  }
  if (supportStatus === 'Unknown') return (
    <div className="mt-2 flex items-start gap-1 text-xs text-pf-text-secondary">
      <InfoTooltip label="Why remote motion is unavailable"
        content="PrintFarmer could not confirm remote Home and jog support." />
      <p role="status">Remote motion unavailable. Check the printer connection and credentials, or use the printer&apos;s physical controls.</p>
    </div>
  );
  if (supportStatus === 'Unsupported' && showUnsupported) return (
    <p role="status" className="mt-2 text-xs text-pf-text-secondary">
      Remote Home and jog controls are not supported by this printer&apos;s API. Use the printer&apos;s physical controls.
    </p>
  );
  return null;
}
