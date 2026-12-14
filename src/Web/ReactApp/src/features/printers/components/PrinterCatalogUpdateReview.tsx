import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { RefreshCw } from 'lucide-react';
import { Button, InfoTooltip, Spinner, Tooltip } from '@/common/components/ui';
import { Modal } from '@/common/components/modals/Modal';
import { isApiError } from '@/common/utils/apiErrors';
import { useAuth } from '@/features/auth/hooks/useAuth';
import { apiClient } from '@/services/api';
import type { PrinterModelTemplateDifference, PrinterModelTemplateReview } from '@/types/api';
import { toast } from 'sonner';

type ReviewChoice = 'accept' | 'keep';
const reviewExplanation = "Choices update PrintFarmer's saved configuration only, not the physical printer or firmware.";
const permissionExplanation = 'Printer administration permission and printer-group Manage access are required to save choices.';

function formatValue(value: unknown): string {
  if (value === null || value === undefined) {
    return '—';
  }

  if (Array.isArray(value)) {
    return value.join(', ');
  }

  return String(value);
}

export function PrinterCatalogUpdateReview({ printerId, printerName, open, onOpenChange }: {
  printerId: string;
  printerName: string;
  /** Controlled dialog for callers with their own entry point (the ⋯ menu); hides the Update chip. */
  open?: boolean;
  onOpenChange?: (open: boolean) => void;
}) {
  const { hasPermission } = useAuth();
  const [uncontrolledOpen, setUncontrolledOpen] = useState(false);
  const isControlled = open !== undefined;
  const isOpen = open ?? uncontrolledOpen;
  const setIsOpen = (next: boolean) => {
    if (!isControlled) setUncontrolledOpen(next);
    onOpenChange?.(next);
  };
  const [selection, setSelection] = useState<{
    review: PrinterModelTemplateReview;
    choices: Record<string, ReviewChoice>;
  } | null>(null);
  const queryClient = useQueryClient();
  const reviewQuery = useQuery({
    queryKey: ['printers', printerId, 'template-differences'],
    queryFn: () => apiClient.getPrinterModelTemplateReview(printerId),
    enabled: isOpen,
  });
  const canSave = hasPermission('printers', 'admin') && reviewQuery.data?.canManage === true;
  // Refetches must not carry consent from an older set of values to a newer one.
  const choices = selection?.review === reviewQuery.data ? selection?.choices ?? {} : {};
  const saveReview = useMutation({
    mutationFn: () => {
      const acceptedFields = Object.entries(choices)
        .filter(([, choice]) => choice === 'accept')
        .map(([field]) => field);
      const keptFields = Object.entries(choices)
        .filter(([, choice]) => choice === 'keep')
        .map(([field]) => field);
      if (!reviewQuery.data) {
        throw new Error('Review data is no longer available.');
      }

      return apiClient.applyModelTemplateReview(
        printerId,
        acceptedFields,
        keptFields,
        reviewQuery.data.rowVersion,
        reviewQuery.data.modelUpdatedAt,
        reviewQuery.data.reviewFingerprint
      );
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['printers'] });
      void queryClient.invalidateQueries({ queryKey: ['notifications'] });
      setIsOpen(false);
      toast.success('Catalog choices saved');
    },
    onError: (error) => {
      if (isApiError(error) && error.statusCode === 403) {
        toast.error('You do not have permission to change this printer.');
      } else if (isApiError(error) && error.statusCode === 404) {
        setIsOpen(false);
        setSelection(null);
        void queryClient.invalidateQueries({ queryKey: ['printers'] });
        toast.error('This printer is no longer available or you no longer have permission to change it.');
      } else if (isApiError(error) && error.statusCode === 409) {
        setSelection(null);
        void queryClient.invalidateQueries({ queryKey: ['printers', printerId, 'template-differences'] });
        toast.error('Printer or catalog values changed. Review the current values again.');
      } else {
        toast.error('Failed to save catalog choices. Please try again.');
      }
    },
  });

  const differences = reviewQuery.data?.differences ?? [];
  const allChoicesMade = canSave && differences.length > 0
    && !reviewQuery.isFetching && !reviewQuery.isError
    && differences.every(difference => choices[difference.field] !== undefined);

  const openReview = () => {
    setSelection(null);
    setIsOpen(true);
  };

  const setChoice = (field: string, choice: ReviewChoice) => {
    if (!reviewQuery.data) return;
    setSelection({ review: reviewQuery.data, choices: { ...choices, [field]: choice } });
  };

  const renderDifference = (difference: PrinterModelTemplateDifference) => (
    <div key={difference.field} className="grid gap-3 border-b border-pf-border py-3 last:border-b-0 sm:grid-cols-[minmax(8rem,1fr)_minmax(0,1.5fr)_auto] sm:items-center">
      <span className="font-medium text-pf-text-primary">{difference.label}</span>
      <div className="grid grid-cols-2 gap-3 text-sm">
        <div>
          <div className="text-xs text-pf-text-secondary">Current</div>
          <div className="break-words text-pf-text-primary">{difference.currentDisplayValue ?? formatValue(difference.currentValue)}</div>
        </div>
        <div>
          <div className="text-xs text-pf-text-secondary">Template</div>
          <div className="break-words text-pf-text-primary">{difference.templateDisplayValue ?? formatValue(difference.templateValue)}</div>
        </div>
      </div>
      <div role="group" aria-label={`Choose ${difference.label}`} className="flex gap-2">
        <Button
          type="button"
          size="sm"
          className="min-h-11 min-w-11"
          variant={choices[difference.field] === 'accept' ? 'primary' : 'secondary'}
          aria-pressed={choices[difference.field] === 'accept'}
          disabled={!canSave || saveReview.isPending || reviewQuery.isFetching}
          onClick={() => setChoice(difference.field, 'accept')}
        >
          Use template
        </Button>
        <Button
          type="button"
          size="sm"
          className="min-h-11 min-w-11"
          variant={choices[difference.field] === 'keep' ? 'primary' : 'secondary'}
          aria-pressed={choices[difference.field] === 'keep'}
          disabled={!canSave || saveReview.isPending || reviewQuery.isFetching}
          onClick={() => setChoice(difference.field, 'keep')}
        >
          Keep current
        </Button>
      </div>
    </div>
  );

  return (
    <>
      {!isControlled && (
        <Tooltip
          content={reviewExplanation}
          position="bottom"
          className="w-64 whitespace-normal!"
          wrapperClassName="shrink-0"
        >
          <Button
            type="button"
            variant="unstyled"
            iconLeft={<RefreshCw className="h-3 w-3" />}
            onClick={openReview}
            aria-label={`Review catalog update for ${printerName}`}
            className="inline-flex min-h-11 min-w-11 items-center gap-1 px-2 py-0.5 rounded-xs text-xs font-medium bg-blue-500/20 border border-blue-400/40 text-blue-300 shrink-0 cursor-pointer focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-pf-accent"
          >
            Update
          </Button>
        </Tooltip>
      )}
      <Modal
        isOpen={isOpen}
        onClose={() => setIsOpen(false)}
        title="Review catalog update"
        width="max-w-3xl"
        isDisabled={saveReview.isPending}
        footer={
          <>
            <Button type="button" variant="secondary" className="min-h-11 min-w-11" disabled={saveReview.isPending} onClick={() => setIsOpen(false)}>
              Cancel
            </Button>
            <Button
              type="button"
              variant="primary"
              className="min-h-11 min-w-11"
              loading={saveReview.isPending}
              disabled={!allChoicesMade || saveReview.isPending}
              explainedDisabled={!canSave}
              aria-label={canSave ? undefined : `Save choices. ${permissionExplanation}`}
              onClick={() => saveReview.mutate()}
            >
              Save choices
            </Button>
          </>
        }
      >
        <div className="flex items-center justify-end gap-2">
          <InfoTooltip
            activation="press"
            touchTarget
            label="About catalog choices"
            content={canSave ? reviewExplanation : `${reviewExplanation} ${permissionExplanation}`}
          />
        </div>
        {reviewQuery.isLoading ? (
          <div className="flex justify-center py-8"><Spinner size="md" /></div>
        ) : reviewQuery.isError ? (
          <div className="py-4 text-sm text-pf-error">Failed to load catalog values.</div>
        ) : differences.length === 0 ? (
          <div className="py-4 text-sm text-pf-text-secondary">No differences.</div>
        ) : (
          <div>{differences.map(renderDifference)}</div>
        )}
      </Modal>
    </>
  );
}
