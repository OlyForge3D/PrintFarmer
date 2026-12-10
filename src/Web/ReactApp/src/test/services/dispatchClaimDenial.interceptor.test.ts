import { AxiosError } from 'axios';
import { afterEach, expect, it } from 'vitest';
import { apiClient } from '@/services/api';
import { client } from '@/services/api/httpClient';

const originalAdapter = client.defaults.adapter;
afterEach(() => { client.defaults.adapter = originalAdapter; });

function refuse(status: number, data: unknown) {
  client.defaults.adapter = async config => {
    throw new AxiosError('Dispatch refused', 'ERR_BAD_REQUEST', config, undefined, {
      status, statusText: 'Dispatch refused', headers: {}, data, config,
    });
  };
}

for (const [name, start] of [
  ['assigned printer', () => apiClient.dispatchPrintQueueJob('job-1', 'reviewed-etag')],
  ['specific printer', () => apiClient.dispatchJobToPrinter('job-1', 'printer-1', 'reviewed-etag')],
] as const) {
  it(`preserves the typed HTTP 400 denial after interception for ${name}`, async () => {
    const body = {
      errorCode: 'printer_busy_telemetry',
      detail: "Printer printer-1 is not idle (observed 'Complete').",
      observedPrinterState: 'Complete',
    };
    refuse(400, body);
    await expect(start()).resolves.toEqual({ kind: 'conflict', httpStatus: 400, ...body });
  });

  it.each([
    [400, { error: 'Job has no assigned printer' }],
    [403, { errorCode: 'printer_busy_telemetry', detail: 'Operator role required' }],
  ] as const)(`rejects unrelated HTTP %i with its normalized body for ${name}`, async (status, data) => {
    refuse(status, data);
    await expect(start()).rejects.toMatchObject({ statusCode: status, data });
  });
}
