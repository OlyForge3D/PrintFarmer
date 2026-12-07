import type { SettingMetadata, SettingPropertyMetadata, SettingValue } from '@/common/components/SettingsPagelet';
import { SettingInputType } from '@/types/SettingInputType';

export const PRINT_GUARD_KEY = 'PrintGuard';
const TOKEN_MASK = '********';
const REPLACE_OR_CLEAR = 'Replace or clear the API token when changing the PrintGuard service URL.';

// Only these fixed validation literals are safe to publish to the shared save bar.
const VALIDATION_MESSAGES = [
  REPLACE_OR_CLEAR,
  'The PrintGuard API token cannot contain whitespace or non-printable characters.',
  'Enter an absolute HTTP or HTTPS service URL without credentials, a query, or a fragment.',
  'PrintGuard request and capture timeouts must be between 1 and 60 seconds.',
] as const;

export function printGuardValidationMessage(body: unknown): string {
  const message = body && typeof body === 'object' && 'message' in body ? body.message : undefined;
  return VALIDATION_MESSAGES.find(literal => literal === message)
    ?? 'PrintGuard rejected these settings. Check the service URL, token, and timeouts.';
}

function timeout(name: string, label: string, operation: string): SettingPropertyMetadata {
  return {
    name, type: 'Int32', attributes: [],
    display: {
      name: label, inputType: SettingInputType.Number, unit: 'seconds', minValue: 1, maxValue: 60,
      description: `How long to wait for ${operation} (1–60 seconds; default 5).`,
    },
  };
}

// The encrypted persistence model is intentionally not a generic settings schema.
export const printGuardMetadata: SettingMetadata = {
  key: PRINT_GUARD_KEY, className: 'PrintGuard', displayName: 'PrintGuard', group: 'Monitoring',
  properties: [
    {
      name: 'enabled', type: 'Boolean', attributes: [],
      display: {
        name: 'Enable PrintGuard', inputType: SettingInputType.Boolean,
        description: 'PrintGuard is advisory only: it never automatically pauses or cancels a print. Enable detection on each printer separately.',
      },
    },
    {
      name: 'apiUrl', type: 'String', attributes: [],
      display: {
        name: 'Service URL', inputType: SettingInputType.Url, required: true, requiredWhen: 'enabled',
        description: 'HTTP or HTTPS base URL of your PrintGuard service, without credentials, a query, or a fragment.',
      },
    },
    {
      name: 'apiToken', type: 'String', attributes: [],
      display: {
        name: 'Read-scoped API token', inputType: SettingInputType.Password,
        description: 'Use a read-scoped PrintGuard token. Leave the mask to keep it, or empty the field to clear it. Replace or clear it when changing the service URL.',
      },
    },
    timeout('requestTimeoutSeconds', 'Request timeout', 'an analysis response'),
    timeout('captureTimeoutSeconds', 'Capture timeout', 'a snapshot'),
  ],
};

/** Allowlist both GET and POST responses. Never put an unexpected secret in the draft/baseline. */
export function readPrintGuardSettings(response: Record<string, unknown>) {
  const { enabled, apiUrl, apiToken, requestTimeoutSeconds, captureTimeoutSeconds, rowVersion } = response;
  if (typeof enabled !== 'boolean' || typeof apiUrl !== 'string' || (apiToken !== '' && apiToken !== TOKEN_MASK)
    || typeof requestTimeoutSeconds !== 'number' || typeof captureTimeoutSeconds !== 'number'
    || typeof rowVersion !== 'string' || !rowVersion.trim()) {
    throw new Error('Invalid PrintGuard settings response.');
  }
  return { enabled, apiUrl, apiToken, requestTimeoutSeconds, captureTimeoutSeconds, rowVersion };
}

export function validatePrintGuardDraft(values: Record<string, SettingValue>, originalUrl: SettingValue) {
  const errors: Record<string, string> = {};
  // Match the service's destination check, including insignificant trailing slashes.
  if (typeof originalUrl === 'string' && typeof values.apiUrl === 'string' && values.apiToken === TOKEN_MASK
    && originalUrl.replace(/\/+$/, '') !== values.apiUrl.trim().replace(/\/+$/, '')) {
    errors.apiToken = REPLACE_OR_CLEAR;
  }
  for (const key of ['requestTimeoutSeconds', 'captureTimeoutSeconds']) {
    if (!Number.isInteger(values[key])) errors[key] = 'Enter a whole number from 1 to 60.';
  }
  return errors;
}
