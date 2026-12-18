import { getAuthEpoch } from '@/common/auth/authEpoch';
import { mutationErrorStatus } from '@/common/utils/mutationError';
import type { HistoryRerunIdentity } from '@/types/api';
import { generateUUID } from '@/utils/uuid';

export type HistoryRerunRequest = HistoryRerunIdentity & { intentId: string; actorId: string };

/** A stored intent; `settled` marks one whose final answer has arrived. */
export type StoredRerunIntent = HistoryRerunRequest & { settled?: true };

/**
 * Atomically reads one stored intent and optionally replaces (value) or removes (null) it.
 * `ordered` is true when this call created its readwrite transaction synchronously. IndexedDB
 * runs such transactions in creation order across tabs, so the read reflects every settlement
 * that happened before this call and none that happened after it.
 */
export type PendingRerunStore = <T>(
  key: string,
  update: (current: StoredRerunIntent | undefined, ordered: boolean) => { result: T; write?: StoredRerunIntent | null },
) => Promise<T>;

const storeName = 'pending';
export const rerunStorageUnavailable =
  'This browser cannot save the rerun safely. Allow site storage for PrintFarmer and try again.';

// Keep one connection open so a confirmation can create its transaction the moment it starts.
let connection: IDBDatabase | undefined;
let opening: Promise<IDBDatabase> | undefined;
const forget = (db?: IDBDatabase) => {
  if (db && db !== connection) return;
  connection = undefined;
  opening = undefined;
};
const openConnection = () => opening ??= new Promise<IDBDatabase>((resolve, reject) => {
  const request = indexedDB.open('printfarmer-history-reruns', 1);
  request.onupgradeneeded = () => request.result.createObjectStore(storeName);
  request.onsuccess = () => {
    const db = request.result;
    db.onversionchange = () => { db.close(); forget(db); };
    db.onclose = () => forget(db);
    connection = db;
    resolve(db);
  };
  request.onerror = () => reject(request.error);
}).catch(error => {
  forget();
  throw error;
});

const runTransaction = <T>(
  db: IDBDatabase,
  key: string,
  update: Parameters<PendingRerunStore>[1],
  ordered: boolean,
) => {
  // Created synchronously: this call's place in the cross-tab order is fixed here.
  const transaction = db.transaction(storeName, 'readwrite');
  const store = transaction.objectStore(storeName);
  let outcome: { result: unknown; write?: StoredRerunIntent | null };
  const lookup = store.get(key);
  lookup.onsuccess = () => {
    outcome = update(lookup.result, ordered);
    if (outcome.write === null) store.delete(key);
    else if (outcome.write) store.put(outcome.write, key);
  };
  return new Promise<T>((resolve, reject) => {
    transaction.oncomplete = () => resolve(outcome.result as T);
    transaction.onabort = () => reject(transaction.error);
  });
};

const indexedDbStore: PendingRerunStore = <T>(key: string, update: Parameters<PendingRerunStore>[1]) => {
  if (connection) {
    try {
      return runTransaction<T>(connection, key, update, true);
    } catch {
      // The connection is closing; fall back to a new one, whose order is then unknown.
      forget(connection);
    }
  }
  return openConnection().then(db => runTransaction<T>(db, key, update, false));
};

if (typeof indexedDB !== 'undefined') void openConnection().catch(() => undefined);
/** Only these responses settle the intent itself; anything else may still have queued a copy. */
const isAuthoritative = (status: number | undefined) => status === 400 || status === 412;

export function createHistoryRerunSubmitter(store: PendingRerunStore) {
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
      pending = await store(key, (current, ordered) => {
        // An unsettled intent may still queue its copy, so every confirmation reuses it. A settled
        // one settled before this confirmation began only when the read is ordered; otherwise treat
        // it as overlapping and let the server replay it. The next ordered confirmation is new.
        if (current && (!current.settled || !ordered)) {
          const request: StoredRerunIntent = { ...current };
          delete request.settled;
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
          write: current?.intentId === pending.intentId && !current.settled
            ? { ...current, settled: true }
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
