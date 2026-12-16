import { useEffect, useEffectEvent, useState } from 'react';
import { StartCheckStatus } from '@/features/queue/components/StartCheckStatus';
import { apiClient, type QueueJobRevisions } from '@/services/api';
import { manualStartDeadline, startPrinterName } from '@/services/api/manualStart';

interface EnqueueRequestCheckProps {
  requestId: string;
  fileName: string;
  printerName?: string;
  onFound: (job: QueueJobRevisions) => void;
}

/**
 * Reads back the one job a create request made, by its exact request ID. Read-only: a missing,
 * late, or unreadable job never retries the create or starts anything.
 */
export function EnqueueRequestCheck({ requestId, fileName, printerName, onFound }: EnqueueRequestCheckProps) {
  const found = useEffectEvent(onFound);
  const [check, setCheck] = useState(0);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    let current = true;
    const read = async () => {
      try {
        const saved = await manualStartDeadline()(() => apiClient.getQueueJobByRequestId(requestId));
        if (!current) return;
        if (!saved?.id || !saved.status || !saved.rowVersion) {
          setFailed(true);
          return;
        }
        found(saved);
      } catch {
        if (current) setFailed(true);
      }
    };
    queueMicrotask(() => { if (current) void read(); });
    return () => { current = false; };
  }, [requestId, check]);

  // The uncertainty is whether the file was queued, not the printer's state.
  return <StartCheckStatus printerName={startPrinterName(printerName)} failed={failed} autoFocus
    checkingText={`Checking whether ${fileName} was queued…`}
    failedText={`Can’t confirm whether ${fileName} was queued. Check the queue before queueing it again.`}
    checkLabel={`Check again whether ${fileName} was queued`}
    onCheck={() => { setFailed(false); setCheck(value => value + 1); }} />;
}
