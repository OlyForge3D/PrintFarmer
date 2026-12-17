import { getAuthEpoch } from '@/common/auth/authEpoch';
import { mutationErrorStatus } from '@/common/utils/mutationError';
import type { HistoryRerunIdentity } from '@/types/api';
import { generateUUID } from '@/utils/uuid';

export type HistoryRerunRequest = HistoryRerunIdentity & { intentId: string; actorId: string };

/** A stored intent; `settledGeneration` orders the server's final answer against confirmations. */
export type StoredRerunIntent = HistoryRerunRequest & { settledGeneration?: number };

/**
 * A settle counter that every tab of this origin reads synchronously, so a confirmation can
 * record, at the moment it starts, which answers had already arrived. It ignores the wall clock.
 */
export type SettleCounter = { read: () => number; next: () => number };

const counterKey = 'printfarmer.historyRerun.settleGeneration';
const localStorageCounter: SettleCounter = {
  read: () => Number(localStorage.getItem(counterKey)) || 0,
  next: () => {
    const value = localStorageCounter.read() + 1;
    localStorage.setItem(counterKey, String(value));
    return value;
  },
};

/** Atomically reads one stored intent and optionally replaces (value) or removes (null) it. */
export type PendingRerunStore = <T>(
  key: string,
  update: (current: StoredRerunIntent | undefined) => { result: T; write?: StoredRerunIntent | null },
) => Promise<T>;

const storeName = 'pending';
export const rerunStorageUnavailable =
  'This browser cannot save the rerun safely. Allow site storage for PrintFarmer and try again.';

const indexedDbStore: PendingRerunStore = async (key, update) => {
  const db = await new Promise<IDBDatabase>((resolve, reject) => {
    const request = indexedDB.open('printfarmer-history-reruns', 1);
    request.onupgradeneeded = () => request.result.createObjectStore(storeName);
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
  try {
    // A readwrite transaction serializes the read and write across tabs.
    return await new Promise((resolve, reject) => {
      const transaction = db.transaction(storeName, 'readwrite');
      const store = transaction.objectStore(storeName);
      let outcome: ReturnType<typeof update>;
      const lookup = store.get(key);
      lookup.onsuccess = () => {
        outcome = update(lookup.result);
        if (outcome.write === null) store.delete(key);
        else if (outcome.write) store.put(outcome.write, key);
      };
      transaction.oncomplete = () => resolve(outcome.result);
      transaction.onabort = () => reject(transaction.error);
    });
  } finally {
    db.close();
  }
};

/** Only these responses settle the intent itself; anything else may still have queued a copy. */
const isAuthoritative = (status: number | undefined) => status === 400 || status === 412;

export function createHistoryRerunSubmitter(store: PendingRerunStore, settles: SettleCounter = localStorageCounter) {
  /** Reuse the outstanding confirmation across reloads and tabs, including its original selection. */
  return async function submitHistoryRerun<T>(
    actorId: string,
    jobId: string,
    reviewed: HistoryRerunIdentity,
    send: (request: HistoryRerunRequest) => Promise<T>,
  ): Promise<T> {
    const epoch = getAuthEpoch();
    const key = JSON.stringify([actorId, jobId]);
    // The read and possible insert must serialize across tabs before either sends its POST.
    let pending: HistoryRerunRequest;
    try {
      const started = settles.read();
      pending = await store(key, current => {
        // A confirmation that began before another tab's answer settled overlapped that request,
        // however long it waited, so it reuses the intent and the server replays the same copy.
        if (current && (current.settledGeneration === undefined || current.settledGeneration > started)) {
          const request: StoredRerunIntent = { ...current };
          delete request.settledGeneration;
          return { result: request };
        }
        const request = { ...reviewed, intentId: generateUUID(), actorId };
        return { result: request, write: request };
      });
    } catch (error) {
      throw new Error(rerunStorageUnavailable, { cause: error });
    }
    // The server also refuses another account's token, which this tab may not have noticed yet.
    if (getAuthEpoch() !== epoch) throw new Error('The active account changed before the History rerun was sent.');
    const clear = async () => {
      try {
        await store(key, current => ({
          result: undefined,
          // If the counter cannot advance, the intent stays unsettled and is recovered, not repeated.
          write: current?.intentId === pending.intentId && current.settledGeneration === undefined
            ? { ...current, settledGeneration: settles.next() }
            : undefined,
        }));
      } catch (error) {
        // The server's answer is final. If the intent survives, the next confirmation recovers this
        // result, and the server marks it so the page can say no new copy was added.
        console.warn('Could not clear the settled History rerun intent.', error);
      }
    };
    let result: T;
    try {
      result = await send(pending);
    } catch (error) {
      if (isAuthoritative(mutationErrorStatus(error))) await clear();
      throw error;
    }
    await clear();
    return result;
  };
}

export const submitHistoryRerun = createHistoryRerunSubmitter(indexedDbStore);
