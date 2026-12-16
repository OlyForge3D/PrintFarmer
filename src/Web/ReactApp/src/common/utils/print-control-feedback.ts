import { isApiError } from '@/common/utils/apiErrors';
import { mutationErrorStatus } from '@/common/utils/mutationError';
import type { CommandResult } from '@/types/api';

const labels = {
  pause: 'Pause',
  resume: 'Resume',
  cancel: 'Cancel',
  stop: 'Emergency Stop',
  abort: 'Abort',
};
type PrintControl = keyof typeof labels;

export function controlPrinterName(name?: string, id?: string): string {
  const value = name?.trim();
  return value && value.toLowerCase() !== id?.toLowerCase() ? value : 'the selected printer';
}

// A job can move while its page is open. Only direct controls have a known fallback target.
function respondingPrinterName(body: unknown, fallback: string): string {
  if (!body || typeof body !== 'object' || !('printerName' in body) || typeof body.printerName !== 'string') {
    return fallback;
  }
  const name = body.printerName.trim();
  return name && !/^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(name) ? name : fallback;
}

export function printControlWarning(action: PrintControl, result: CommandResult, directPrinterName?: string): string | undefined {
  if (!result.success || result.warningCode !== 'start_in_progress' || (action !== 'cancel' && action !== 'abort')) {
    return undefined;
  }
  const name = respondingPrinterName(result, directPrinterName ?? 'The printer');
  return `${name} accepted ${labels[action]}, but a print may still start. Check the printer.`;
}

// Never echo transport details: these can contain IDs or describe an obsolete queue receipt.
export function printControlFailure(action: PrintControl, error: unknown, directPrinterName?: string): string {
  const status = mutationErrorStatus(error);
  const declined = typeof error === 'object' && error !== null && 'success' in error && error.success === false;
  const body = isApiError(error) && (status === 502 || status === 503)
    ? error.data
    : !status && declined ? error : undefined;
  const name = respondingPrinterName(body, directPrinterName ?? 'the printer');
  if (status === 404) {
    return `${labels[action]} unavailable for ${name}. Refresh and check the printer before retrying.`;
  }
  if (status === 502 || (!status && declined) || (status && status >= 400 && status < 500 && status !== 408)) {
    return `${labels[action]} request rejected for ${name}. Check the printer before retrying.`;
  }
  const operation = action === 'cancel' ? 'cancellation' : labels[action].toLowerCase();
  return `Couldn’t confirm ${operation} on ${name}. Check the printer before retrying.`;
}
