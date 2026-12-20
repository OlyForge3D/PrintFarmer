import { Link } from 'react-router';
import { Badge, Button, InfoTooltip } from '@/common/components/ui';
import { describeDeviceStatus } from '@/features/prusa-connect-local/utils/deviceStatus';
import type { PrusaConnectLocalDevice } from '@/types/api';

interface DeviceStatusCellProps {
  device: PrusaConnectLocalDevice;
  onRetry: (device: PrusaConnectLocalDevice) => void;
  isRetrying: boolean;
}

export function DeviceStatusCell({ device, onRetry, isRetrying }: DeviceStatusCellProps) {
  const status = describeDeviceStatus(device);
  const deviceName = device.name ?? 'device';
  return (
    <div className="flex flex-col items-start gap-1">
      <span className="inline-flex items-center gap-1">
        <Badge variant={status.variant}>{status.label}</Badge>
        {status.help && <InfoTooltip activation="press" content={status.help} label={`${status.label}: ${status.help}`} />}
      </span>
      {status.subtext && <span className="text-xs text-pf-text-secondary">{status.subtext}</span>}
      {status.canRetry && (
        <Button
          variant="link"
          size="sm"
          onClick={() => onRetry(device)}
          loading={isRetrying}
          aria-label={`Retry ${deviceName} on the next sync`}
        >
          Retry
        </Button>
      )}
    </div>
  );
}

export function DevicePrinterLink({ device }: { device: PrusaConnectLocalDevice }) {
  const printerId = device.printerId ?? device.conflictPrinterId;
  if (!printerId) {
    return (
      <>
        <span aria-hidden="true">&mdash;</span>
        <span className="sr-only">No printer</span>
      </>
    );
  }

  const name = (device.printerId ? device.printerName : device.conflictPrinterName) ?? 'Printer';
  return (
    <Link
      to={`/printers/${printerId}`}
      className="font-semibold text-pf-accent underline underline-offset-2"
    >
      {name}
      <span aria-hidden="true"> &#8599;</span>
    </Link>
  );
}
