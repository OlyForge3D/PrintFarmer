import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { bumpAuthEpoch } from '@/common/auth/authEpoch';
import {
  createHistoryRerunSubmitter,
  type HistoryRerunRequest,
  type PendingRerunStore,
  rerunStorageUnavailable,
  type StoredRerunIntent,
  submitHistoryRerun,
} from '@/services/api/history-rerun-intent';

const selection = { fileVersion: 'file-v1', printerVersion: 'printer-v1' };
const refreshed = { fileVersion: 'file-v1', printerVersion: 'printer-v2' };
const httpError = (status: number) => Object.assign(new Error(`HTTP ${status}`), { response: { status } });

function memoryStore() {
  const entries = new Map<string, StoredRerunIntent>();
  let queue = Promise.resolve();
  const store: PendingRerunStore = (key, update) => {
    // Serialize like a readwrite IndexedDB transaction.
    const run = queue.then(() => {
      const outcome = update(entries.get(key));
      if (outcome.write === null) entries.delete(key);
      else if (outcome.write) entries.set(key, outcome.write);
      return outcome.result;
    });
    queue = run.then(() => undefined, () => undefined);
    return run;
  };
  return { entries, store };
}

const allSettled = (entries: Map<string, StoredRerunIntent>) =>
  entries.size > 0 && [...entries.values()].every(entry => entry.settledGeneration !== undefined);

describe('submitHistoryRerun intent lifecycle', () => {
  beforeEach(() => {
    localStorage.clear();
    vi.spyOn(Date, 'now').mockReturnValue(Date.UTC(2026, 11, 17));
  });
  afterEach(() => vi.restoreAllMocks());

  it('sends the confirming actor and clears the intent after success', async () => {
    const { entries, store } = memoryStore();
    const submit = createHistoryRerunSubmitter(store);
    const send = vi.fn(async (request: HistoryRerunRequest) => request.intentId);

    const first = await submit('actor-a', 'job-1', selection, send);
    const second = await submit('actor-a', 'job-1', selection, send);

    expect(send.mock.calls[0][0]).toEqual({ ...selection, actorId: 'actor-a', intentId: first });
    expect(second).not.toBe(first);
    expect(allSettled(entries)).toBe(true);
  });

  it.each([
    ['network failure', new Error('Network Error')],
    ['409 conflict', httpError(409)],
    ['500 server error', httpError(500)],
    ['403 forbidden', httpError(403)],
  ])('keeps the exact intent and original selection after %s', async (_name, failure) => {
    const { entries, store } = memoryStore();
    const submit = createHistoryRerunSubmitter(store);
    const send = vi.fn<(request: HistoryRerunRequest) => Promise<string>>()
      .mockRejectedValueOnce(failure)
      .mockImplementation(async request => request.intentId);

    await expect(submit('actor-a', 'job-1', selection, send)).rejects.toBe(failure);
    expect(entries.size).toBe(1);
    expect(allSettled(entries)).toBe(false);
    await submit('actor-a', 'job-1', refreshed, send);

    expect(send.mock.calls[1][0]).toEqual(send.mock.calls[0][0]);
    expect(send.mock.calls[1][0]).toMatchObject(selection);
    expect(allSettled(entries)).toBe(true);
  });

  it.each([400, 412])('retires the intent after an authoritative %s so the next confirmation is new', async status => {
    const { entries, store } = memoryStore();
    const submit = createHistoryRerunSubmitter(store);
    const send = vi.fn<(request: HistoryRerunRequest) => Promise<string>>()
      .mockRejectedValueOnce(httpError(status))
      .mockImplementation(async request => request.intentId);

    await expect(submit('actor-a', 'job-1', selection, send)).rejects.toMatchObject({ response: { status } });
    expect(allSettled(entries)).toBe(true);
    await submit('actor-a', 'job-1', refreshed, send);

    expect(send.mock.calls[1][0].intentId).not.toBe(send.mock.calls[0][0].intentId);
    expect(send.mock.calls[1][0]).toMatchObject(refreshed);
  });

  it('submits one intent from concurrent callers for the same actor and job', async () => {
    const { store } = memoryStore();
    const submit = createHistoryRerunSubmitter(store);
    let release!: () => void;
    const gate = new Promise<void>(resolve => { release = resolve; });
    const send = vi.fn(async (request: HistoryRerunRequest) => { await gate; return request.intentId; });

    const results = Promise.all([
      submit('actor-a', 'job-1', selection, send),
      submit('actor-a', 'job-1', refreshed, send),
      submit('actor-b', 'job-1', selection, send),
    ]);
    await vi.waitFor(() => expect(send).toHaveBeenCalledTimes(3));
    release();
    const [first, second, other] = await results;

    expect(second).toBe(first);
    expect(send.mock.calls[1][0]).toEqual(send.mock.calls[0][0]);
    expect(other).not.toBe(first);
    expect(send.mock.calls[2][0].actorId).toBe('actor-b');
  });

  it.each([
    ['five minutes forwards', 5 * 60_000],
    ['an hour backwards', -60 * 60_000],
  ])('reuses the intent when a confirmation began before another tab settled it, clock moved %s', async (_name, shift) => {
    const { entries, store } = memoryStore();
    let holdNext: Promise<void> | undefined;
    const delayed: PendingRerunStore = async (key, update) => {
      const hold = holdNext;
      holdNext = undefined;
      if (hold) await hold;
      return store(key, update);
    };
    const submit = createHistoryRerunSubmitter(delayed);
    let releaseFirst!: () => void;
    const firstGate = new Promise<void>(resolve => { releaseFirst = resolve; });
    const send = vi.fn<(request: HistoryRerunRequest) => Promise<string>>()
      .mockImplementationOnce(async request => { await firstGate; return request.intentId; })
      .mockImplementation(async request => request.intentId);

    const first = submit('actor-a', 'job-1', selection, send);
    await vi.waitFor(() => expect(send).toHaveBeenCalledTimes(1));
    // The overlapping confirmation reaches storage only after the first answer settles the intent,
    // and the wall clock moves meanwhile; neither may make it a new rerun.
    let releaseOverlap!: () => void;
    holdNext = new Promise<void>(resolve => { releaseOverlap = resolve; });
    const overlapping = submit('actor-a', 'job-1', refreshed, send);
    vi.mocked(Date.now).mockReturnValue(Date.UTC(2026, 11, 17) + shift);
    releaseFirst();
    const firstId = await first;
    expect(allSettled(entries)).toBe(true);
    releaseOverlap();

    expect(await overlapping).toBe(firstId);
    expect(send.mock.calls[1][0]).toEqual(send.mock.calls[0][0]);
    // A confirmation that begins after the answer is a new rerun, whatever the clock did.
    const later = await submit('actor-a', 'job-1', refreshed, send);
    expect(later).not.toBe(firstId);
    expect(send.mock.calls[2][0]).toMatchObject(refreshed);
  });
  it('recovers the same intent when the settle counter cannot advance', async () => {
    const { entries, store } = memoryStore();
    vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const counter = { read: () => 0, next: () => { throw new DOMException('full', 'QuotaExceededError'); } };
    const submit = createHistoryRerunSubmitter(store, counter);
    const send = vi.fn(async (request: HistoryRerunRequest) => request.intentId);

    const first = await submit('actor-a', 'job-1', selection, send);

    expect(allSettled(entries)).toBe(false);
    expect(await submit('actor-a', 'job-1', refreshed, send)).toBe(first);
  });

  it('keeps the server answer when clearing the settled intent fails', async () => {
    const { store } = memoryStore();
    let writes = 0;
    const failingClear: PendingRerunStore = (key, update) => (++writes > 1
      ? Promise.reject(new Error('QuotaExceededError'))
      : store(key, update));
    vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const submit = createHistoryRerunSubmitter(failingClear);

    await expect(submit('actor-a', 'job-1', selection, async () => 'queued')).resolves.toBe('queued');
    writes = 0;
    const rejection = httpError(400);
    await expect(submit('actor-a', 'job-2', selection, () => Promise.reject(rejection))).rejects.toBe(rejection);
  });

  it('recovers, rather than repeats, a settled rerun whose intent could not be retired', async () => {
    const { entries, store } = memoryStore();
    let failClear = true;
    const flaky: PendingRerunStore = (key, update) => (failClear && entries.has(key)
      ? Promise.reject(new Error('AbortError'))
      : store(key, update));
    vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    const send = vi.fn<(request: HistoryRerunRequest) => Promise<{ intentId: string; replayedExistingCopy?: boolean }>>()
      .mockImplementationOnce(async request => ({ intentId: request.intentId }))
      .mockImplementationOnce(async request => ({ intentId: request.intentId, replayedExistingCopy: true }));

    const first = await createHistoryRerunSubmitter(flaky)('actor-a', 'job-1', selection, send);
    failClear = false;
    // A reload starts a fresh submitter over the same storage.
    const later = await createHistoryRerunSubmitter(flaky)('actor-a', 'job-1', refreshed, send);

    expect(later.intentId).toBe(first.intentId);
    expect(later.replayedExistingCopy).toBe(true);
    expect(allSettled(entries)).toBe(true);
  });

  it('explains, without sending, when saving the confirmation fails after storage opens', async () => {
    const send = vi.fn();
    const failing: PendingRerunStore = () => Promise.reject(new DOMException('full', 'QuotaExceededError'));

    await expect(createHistoryRerunSubmitter(failing)('actor-a', 'job-1', selection, send))
      .rejects.toThrow(rerunStorageUnavailable);
    expect(send).not.toHaveBeenCalled();
  });

  it('explains, without sending, when browser storage is unavailable', async () => {
    const send = vi.fn();
    await expect(submitHistoryRerun('actor-a', 'job-1', selection, send)).rejects.toThrow(rerunStorageUnavailable);
    expect(send).not.toHaveBeenCalled();
  });

  it('does not send after the account changes while the intent is being stored', async () => {
    const { store } = memoryStore();
    const switching: PendingRerunStore = async (key, update) => {
      const result = await store(key, update);
      bumpAuthEpoch();
      return result;
    };
    const send = vi.fn();

    await expect(createHistoryRerunSubmitter(switching)('actor-a', 'job-1', selection, send))
      .rejects.toThrow('The active account changed');
    expect(send).not.toHaveBeenCalled();
  });
});
