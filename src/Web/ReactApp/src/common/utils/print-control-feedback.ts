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

export function printControlWarning(action: PrintControl, name: string, result: CommandResult): string | undefined {
  if (!result.success || result.warningCode !== 'start_in_progress' || (action !== 'cancel' && action !== 'abort')) {
    return undefined;
  }
  // Only this structured acknowledgement carries an operator-facing warning.
  return result.message?.trim() || `${name} accepted ${labels[action]}, but a print may still start. Check the printer.`;
}

// Never echo transport details: these can contain IDs or describe an obsolete queue receipt.
export function printControlFailure(action: PrintControl, name: string, error: unknown): string {
  const status = mutationErrorStatus(error);
  if (status === 404) {
    return `${labels[action]} unavailable for ${name}. Refresh and check the printer before retrying.`;
  }
  const declined = typeof error === 'object' && error !== null && 'success' in error && error.success === false;
  if (status === 502 || (!status && declined) || (status && status >= 400 && status < 500 && status !== 408)) {
    return `${labels[action]} request rejected for ${name}. Check the printer before retrying.`;
  }
  const operation = action === 'cancel' ? 'cancellation' : labels[action].toLowerCase();
  return `Couldn’t confirm ${operation} on ${name}. Check the printer before retrying.`;
}
