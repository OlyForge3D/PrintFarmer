function mutationErrorValue(error: unknown) {
  return typeof error === 'object' && error
    ? (error as {
        message?: string;
        details?: string;
        statusCode?: number;
        response?: { status?: number };
        data?: { detail?: string; errorCode?: string };
      })
    : undefined;
}

/** Server code for a command the printer proved it refused; nothing was applied. */
export const BACKEND_CONTROL_REJECTED = 'backend_control_rejected';

export function mutationErrorCode(error: unknown): string | undefined {
  const code = mutationErrorValue(error)?.data?.errorCode;
  return typeof code === 'string' ? code : undefined;
}

export function mutationErrorStatus(error: unknown): number | undefined {
  const value = mutationErrorValue(error);
  return value?.statusCode ?? value?.response?.status;
}

export function mutationErrorMessage(error: unknown, fallback: string): string {
  const value = mutationErrorValue(error);
  const status = mutationErrorStatus(error);
  const detail = value?.data?.detail ?? value?.details;

  if (status === 412) {
    return detail
      ? `This item changed after you reviewed it: ${detail}`
      : 'This item changed after you reviewed it. Refresh and review before confirming again.';
  }
  if (status === 428) {
    return detail
      ? `A reviewed revision is required: ${detail}`
      : 'A reviewed revision is required. Refresh and review before confirming again.';
  }

  return value?.message || detail || (error instanceof Error ? error.message : fallback);
}
