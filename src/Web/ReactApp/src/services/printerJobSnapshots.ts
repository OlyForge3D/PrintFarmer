import { isPrinterOccupyingState } from '@/common/utils/printerStateDisplay';
import type { Printer, PrinterStatusUpdate } from '@/types/api';

type JobFrame = Pick<PrinterStatusUpdate, 'state' | 'jobName' | 'fileName' | 'progress' | 'currentJobThumbnailUrl'>;
const frames = new WeakMap<PrinterStatusUpdate, JobFrame & { revision: number }>();
let revision = 0;

/** Capture before a list/detail request, not when its possibly late response arrives. */
export function getPrinterJobReadRevision() { return revision; }

export async function readPrinterFleet(fetchPrinters: () => Promise<Printer[]>) {
  const clientJobReadRevision = getPrinterJobReadRevision();
  const printers = await fetchPrinters();
  return printers.map(printer => ({ ...printer, clientJobReadRevision }));
}

export function recordPrinterJobFrame(status: PrinterStatusUpdate, previous: PrinterStatusUpdate | undefined) {
  const prior = previous && frames.get(previous);
  const state = status.state?.trim().toLowerCase() || prior?.state;
  const active = isPrinterOccupyingState(state);
  const starting = state === 'starting' && prior?.state !== 'starting';
  const changed = (a?: string, b?: string) => !!a && !!b && a !== b;
  const boundary = starting || (prior && active && (
    (!!prior.state && !isPrinterOccupyingState(prior.state)) ||
    changed(status.fileName, prior.fileName) || changed(status.jobName, prior.jobName) ||
    changed(status.currentJobThumbnailUrl, prior.currentJobThumbnailUrl) ||
    (status.progress != null && prior.progress != null && status.progress < prior.progress)
  ));
  const sameRun = boundary ? undefined : prior;
  frames.set(status, {
    revision: boundary ? ++revision : prior?.revision ?? 0,
    state, jobName: status.jobName ?? sameRun?.jobName, fileName: status.fileName ?? sameRun?.fileName,
    currentJobThumbnailUrl: status.currentJobThumbnailUrl ?? sameRun?.currentJobThumbnailUrl,
    progress: status.progress ?? sameRun?.progress,
  });
}

export function listPredatesPrinterRun(status: PrinterStatusUpdate | undefined, readRevision = 0) {
  return !!status && (frames.get(status)?.revision ?? 0) > readRevision;
}
