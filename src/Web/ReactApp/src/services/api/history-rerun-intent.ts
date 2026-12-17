import { getAuthEpoch } from '@/common/auth/authEpoch';
import { mutationErrorStatus } from '@/common/utils/mutationError';
import type { HistoryRerunIdentity } from '@/types/api';
import { generateUUID } from '@/utils/uuid';

type HistoryRerunRequest = HistoryRerunIdentity & { intentId: string };
const storeName = 'pending';

async function updatePending<T>(
  key: string,
  update: (store: IDBObjectStore, current: HistoryRerunRequest | undefined) => T,
): Promise<T> {
  const db = await new Promise<IDBDatabase>((resolve, reject) => {
    const request = indexedDB.open('printfarmer-history-reruns', 1);
    request.onupgradeneeded = () => request.result.createObjectStore(storeName);
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  });
  try {
    return await new Promise<T>((resolve, reject) => {
      const transaction = db.transaction(storeName, 'readwrite');
      const store = transaction.objectStore(storeName);
      let updated: T;
      const lookup = store.get(key);
      lookup.onsuccess = () => { updated = update(store, lookup.result); };
      transaction.oncomplete = () => resolve(updated);
      transaction.onabort = () => reject(transaction.error);
    });
  } finally {
    db.close();
  }
}

/** Reuse the outstanding confirmation across reloads and tabs, including its original selection. */
export async function submitHistoryRerun<T>(
  actorId: string,
  jobId: string,
  reviewed: HistoryRerunIdentity,
  send: (request: HistoryRerunRequest) => Promise<T>,
): Promise<T> {
  const epoch = getAuthEpoch();
  const key = JSON.stringify([actorId, jobId]);
  // The read and possible insert must serialize across tabs before either sends its POST.
  const pending = await updatePending(key, (store, current) => {
    if (current) return current;
    const request = { ...reviewed, intentId: generateUUID() };
    store.add(request, key);
    return request;
  });
  const clear = () => updatePending(key, (store, current) => {
    if (current?.intentId === pending.intentId) store.delete(key);
  });
  if (getAuthEpoch() !== epoch) throw new Error('The active account changed before the History rerun was sent.');
  let result: T;
  try {
    result = await send(pending);
  } catch (error) {
    const status = mutationErrorStatus(error);
    if (status === 400 || status === 412) await clear();
    throw error;
  }
  await clear();
  return result;
}
