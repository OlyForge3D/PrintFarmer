import { Box } from 'lucide-react';
import { useCurrentJobThumbnail } from '@/features/printers/hooks/useCurrentJobThumbnail';
import type { Printer } from '@/types/api';

export function PrinterJobThumbnail({ printer, className = 'h-full w-full' }: { printer: Printer; className?: string }) {
  const { thumbnailSrc, thumbnailFailed } = useCurrentJobThumbnail(printer.currentJobThumbnailUrl);
  return thumbnailSrc ? (
    <img className={`${className} object-contain`} src={thumbnailSrc} alt={`Model preview for ${printer.fileName ?? printer.jobName ?? printer.name}`} />
  ) : (
    <div className={`${className} grid place-items-center rounded-md border border-dashed border-pf-border-strong text-pf-text-tertiary`}
      role="img" aria-label={thumbnailFailed ? 'Model preview unavailable' : 'No model preview'}>
      <Box aria-hidden="true" className="h-8 w-8" strokeWidth={1.25} />
    </div>
  );
}
