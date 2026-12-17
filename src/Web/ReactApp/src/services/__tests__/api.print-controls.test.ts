import { afterEach, describe, expect, it, vi } from 'vitest';
import { apiClient } from '@/services/api';
import { client } from '@/services/api/httpClient';

describe('direct print control transport', () => {
  afterEach(() => vi.restoreAllMocks());

  it.each([
    ['pausePrint', 'pause'],
    ['resumePrint', 'resume'],
    ['cancelPrint', 'cancel'],
    ['emergencyStop', 'emergency-stop'],
  ] as const)('%s posts once without auth replay and returns the command result', async (method, path) => {
    const data = { success: true };
    const post = vi.spyOn(client, 'post').mockResolvedValue({ status: 200, data });
    await expect(apiClient[method]('p1')).resolves.toBe(data);
    expect(post).toHaveBeenCalledExactlyOnceWith(`/printers/p1/${path}`, undefined, { allowAuthReplay: false });
  });

  it.each([
    { status: 202, data: { success: true, message: 'queued' } },
    { status: 200, data: {} },
  ])('does not treat a receipt or missing result as backend acceptance ($status)', async response => {
    const post = vi.spyOn(client, 'post').mockResolvedValue(response);
    await expect(apiClient.cancelPrint('p1')).rejects.toThrow('Missing printer command result');
    expect(post).toHaveBeenCalledOnce();
  });

  it.each([
    ['pauseJob', '/job-queue-analytics/jobs/job/pause'],
    ['resumeJob', '/job-queue-analytics/jobs/job/resume'],
    ['cancelActiveJob', '/job-queue/job/cancel'],
    ['abortPrint', '/job-queue/job/abort-print'],
  ] as const)('%s sends no If-Match and never opts into replay', async (method, path) => {
    const data = { success: true, message: 'Accepted', jobId: 'job', status: 'accepted' };
    const post = vi.spyOn(client, 'post').mockResolvedValue({ status: 200, data });
    await expect(apiClient[method]('job')).resolves.toBe(data);
    expect(post).toHaveBeenCalledExactlyOnceWith(path, undefined, { allowAuthReplay: false });
  });

  it.each([
    { success: true, jobId: 'job', status: 'control_command_queued' },
    { success: true, jobId: 'other', status: 'accepted' },
  ])('does not accept mismatched or unconfirmed job responses: $jobId/$status', async data => {
    const post = vi.spyOn(client, 'post').mockResolvedValue({ status: 200, data });
    await expect(apiClient.cancelActiveJob('job')).rejects.toThrow('Missing active job command acknowledgement');
    expect(post).toHaveBeenCalledOnce();
  });

  it.each([
    ['cancelPrint', 'Cancel', '/printers/p1/cancel'],
    ['cancelActiveJob', 'Cancel', '/job-queue/job/cancel'],
    ['abortPrint', 'Abort', '/job-queue/job/abort-print'],
  ] as const)('%s preserves the accepted Start overlap warning without replay', async (method, action, path) => {
    const printer = method === 'cancelPrint';
    const data = {
      success: true, warningCode: 'start_in_progress',
      message: `Workshop accepted ${action}, but a print may still start. Check the printer.`,
      ...(!printer && { jobId: 'job', status: 'accepted', code: 'accepted' }),
    };
    const post = vi.spyOn(client, 'post').mockResolvedValue({ status: 200, data });
    await expect(apiClient[method](printer ? 'p1' : 'job')).resolves.toBe(data);
    expect(post).toHaveBeenCalledExactlyOnceWith(path, undefined, { allowAuthReplay: false });
  });

  it('preserves uncertain responses without resending', async () => {
    const error = { statusCode: 503 };
    const post = vi.spyOn(client, 'post').mockRejectedValue(error);
    await expect(apiClient.abortPrint('job')).rejects.toBe(error);
    expect(post).toHaveBeenCalledOnce();
  });

  it('posts a History selection once without changing ordinary rerun preconditions', async () => {
    const post = vi.spyOn(client, 'post').mockResolvedValue({ status: 200, data: { id: 'copy' } });
    const reviewed = {
      fileVersion: 'file', printerVersion: 'printer',
      intentId: '4bfcecc6-8a15-4f91-bdb4-3c024d3c2498', actorId: '6f1c1f4e-3a52-4c1e-9a43-0d6c3bb0e8a1',
    };
    await apiClient.rerunFromHistory('job', reviewed);
    expect(post).toHaveBeenCalledExactlyOnceWith('/job-queue/job/rerun-from-history', reviewed, {
      timeout: 0,
      allowAuthReplay: false,
    });
    await expect(apiClient.rerunPrintQueueJob('job', '')).rejects.toThrow('ETag');
    await apiClient.rerunPrintQueueJob('job', 'rev');
    expect(post).toHaveBeenLastCalledWith('/job-queue/job/rerun', undefined, {
      headers: { 'If-Match': '"rev"' },
    });
  });

  it('marks a reviewed waiting cancellation as queue-only even if the job starts in transit', async () => {
    const post = vi.spyOn(client, 'post').mockResolvedValue({ status: 204 });
    await expect(apiClient.cancelPrintQueueJob('job', '')).rejects.toThrow('ETag');
    await apiClient.cancelPrintQueueJob('job', 'rev');
    expect(post).toHaveBeenCalledExactlyOnceWith('/job-queue/job/cancel', undefined, {
      allowAuthReplay: false,
      headers: { 'If-Match': '"rev"', 'X-Queue-Only': 'true' },
    });
  });
});
