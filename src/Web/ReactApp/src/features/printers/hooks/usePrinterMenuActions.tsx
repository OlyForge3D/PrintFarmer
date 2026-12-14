import { useCallback, useState, type ReactNode } from 'react';
import { useAuth } from '@/features/auth/hooks/useAuth';
import { PrinterHistoryModal } from '@/features/printers/components/PrinterHistoryModal';
import { PrinterFilesModal } from '@/features/printers/components/PrinterFilesModal';
import { PrinterCatalogUpdateReview } from '@/features/printers/components/PrinterCatalogUpdateReview';
import type { PrinterMenuItem } from '@/features/printers/components/PrinterOverflowMenu';
import { usePrinterTagsFromFleet } from '@/features/printers/hooks/usePrinterTagsFleet';
import {
  backendSupportsHistory,
  canOpenFiles,
  canOpenHistory,
  getPrinterSupport,
} from '@/features/printers/utils/printerSupport';
import { TaggingModal } from '@/components/TaggingModal';
import { isBrowserReachableUrl, isSafeHttpUrl, toSafeHref } from '@/common/utils/validation';
import type { Printer, PrinterBackendCapabilitiesDto } from '@/types/api';

type PrinterDialog = 'files' | 'history' | 'tags' | 'catalog';

interface UsePrinterMenuActionsOptions {
  printer: Printer;
  backendCapabilities?: PrinterBackendCapabilitiesDto;
  onEdit?: (printer: Printer) => void;
  onToggleEnabled?: (printer: Printer) => void | Promise<void>;
}

export interface PrinterMenuActions {
  items: PrinterMenuItem[];
  /** Dialogs opened from the menu; render once beside the menu. */
  dialogs: ReactNode;
  servicePending: boolean;
  /** Undefined when the user cannot change service status. */
  toggleService?: () => Promise<void>;
}

function unavailableReason(isEnabled: boolean, isOnline: boolean): string {
  if (!isEnabled) return 'Unavailable while the printer is out of service';
  if (!isOnline) return 'Unavailable while the printer is offline';
  return 'Not supported by this printer';
}

/**
 * The ⋯ menu contents shared by the compact card and Focus: Files, History, Edit
 * printer, Tags, Open printer web UI, the service-status toggle and, for admins
 * with a pending update only, Review catalog update.
 */
export function usePrinterMenuActions({
  printer,
  backendCapabilities,
  onEdit,
  onToggleEnabled,
}: UsePrinterMenuActionsOptions): PrinterMenuActions {
  const { hasPermission } = useAuth();
  const [dialog, setDialog] = useState<PrinterDialog | null>(null);
  const [servicePending, setServicePending] = useState(false);
  const { data: printerTags = [], isPending: printerTagsLoading } = usePrinterTagsFromFleet(printer.id);
  const closeDialog = useCallback(() => setDialog(null), []);

  const isOnline = printer.isOnline ?? false;
  const isEnabled = printer.isEnabled !== false;
  const support = getPrinterSupport(backendCapabilities, {
    supportsHistory: backendSupportsHistory(printer.backend),
  });
  const canOpenFilesNow = canOpenFiles({ isOnline, isEnabled, support });
  const canOpenHistoryNow = canOpenHistory({ isOnline, isEnabled, support });
  const browserUrl = printer.frontendUrl && isBrowserReachableUrl(printer.frontendUrl)
    ? toSafeHref(printer.frontendUrl)
    : undefined;
  const isInternalOnlyBrowserUrl = !!printer.frontendUrl
    && isSafeHttpUrl(printer.frontendUrl)
    && !isBrowserReachableUrl(printer.frontendUrl);

  const toggleService = onToggleEnabled
    ? async () => {
        setServicePending(true);
        try {
          await onToggleEnabled(printer);
        } finally {
          setServicePending(false);
        }
      }
    : undefined;

  const items: PrinterMenuItem[] = [
    {
      id: 'files',
      label: 'Files',
      onSelect: () => setDialog('files'),
      disabled: !canOpenFilesNow,
      disabledReason: unavailableReason(isEnabled, isOnline),
    },
    ...(support.supportsHistory
      ? [{
          id: 'history',
          label: 'History',
          onSelect: () => setDialog('history'),
          disabled: !canOpenHistoryNow,
          disabledReason: unavailableReason(isEnabled, isOnline),
        }]
      : []),
    ...(onEdit && hasPermission('printers', 'update') ? [{ id: 'edit', label: 'Edit printer', onSelect: () => onEdit(printer) }] : []),
    { id: 'tags', label: 'Tags', onSelect: () => setDialog('tags') },
    {
      id: 'web-ui',
      label: 'Open printer web UI',
      href: browserUrl,
      disabled: !browserUrl,
      disabledReason: isInternalOnlyBrowserUrl
        ? 'Not available for simulated test printers'
        : 'Printer browser URL is unavailable',
    },
    ...(toggleService
      ? [{
          id: 'service',
          label: isEnabled ? 'Take out of service' : 'Return to service',
          onSelect: () => void toggleService(),
          disabled: servicePending,
          disabledReason: 'Updating service status',
        }]
      : []),
    ...(hasPermission('printers', 'admin') && printer.hasCatalogUpdate
      ? [{ id: 'catalog', label: 'Review catalog update', onSelect: () => setDialog('catalog') }]
      : []),
  ];

  const dialogs = (
    <>
      <PrinterHistoryModal isOpen={dialog === 'history'} onClose={closeDialog} printer={printer} />
      <PrinterFilesModal isOpen={dialog === 'files'} onClose={closeDialog} printer={printer} />
      <TaggingModal
        objectId={printer.id}
        objectType="Printer"
        initialTags={printerTags}
        isOpen={dialog === 'tags'}
        onClose={closeDialog}
        tagsLoading={printerTagsLoading}
      />
      {dialog === 'catalog' && hasPermission('printers', 'admin') && printer.hasCatalogUpdate && (
        <PrinterCatalogUpdateReview
          printerId={printer.id}
          printerName={printer.name}
          open
          onOpenChange={(open) => {
            if (!open) closeDialog();
          }}
        />
      )}
    </>
  );

  return { items, dialogs, servicePending, toggleService };
}
