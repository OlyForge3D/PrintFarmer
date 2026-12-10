import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { RefreshCw } from 'lucide-react';
import { Button, Spinner } from '@/common/components/ui';
import { Modal } from '@/common/components/modals/Modal';
import { apiClient } from '@/services/api';
import type { PrinterModelTemplateDifference, PrinterModelTemplateReview } from '@/types/api';
import { toast } from 'sonner';

type ReviewChoice = 'accept' | 'keep';

function formatValue(value: unknown): string {
  if (value === null || value === undefined) {
    return '—';
  }

  if (Array.isArray(value)) {
    return value.join(', ');
  }

  return String(value);
}

export function PrinterCatalogUpdateReview({ printerId, printerName }: {
  printerId: string;
  printerName: string;
}) {
  const [isOpen, setIsOpen] = useState(false);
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
        reviewQuery.data.modelUpdatedAt
      );
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ['printers'] });
      setIsOpen(false);
      toast.success('Catalog choices saved');
    },
    onError: () => {
      setSelection(null);
      void queryClient.invalidateQueries({ queryKey: ['printers', printerId, 'template-differences'] });
      toast.error('Failed to save catalog choices. Review the current values again.');
    },
  });

  const differences = reviewQuery.data?.differences ?? [];
  const allChoicesMade = differences.length > 0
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
          <div className="break-words text-pf-text-primary">{formatValue(difference.currentValue)}</div>
        </div>
        <div>
          <div className="text-xs text-pf-text-secondary">Template</div>
          <div className="break-words text-pf-text-primary">{formatValue(difference.templateValue)}</div>
        </div>
      </div>
      <div role="group" aria-label={`Choose ${difference.label}`} className="flex gap-2">
        <Button
          type="button"
          size="sm"
          variant={choices[difference.field] === 'accept' ? 'primary' : 'secondary'}
          aria-pressed={choices[difference.field] === 'accept'}
          disabled={saveReview.isPending || reviewQuery.isFetching}
          onClick={() => setChoice(difference.field, 'accept')}
        >
          Use template
        </Button>
        <Button
          type="button"
          size="sm"
          variant={choices[difference.field] === 'keep' ? 'primary' : 'secondary'}
          aria-pressed={choices[difference.field] === 'keep'}
          disabled={saveReview.isPending || reviewQuery.isFetching}
          onClick={() => setChoice(difference.field, 'keep')}
        >
          Keep current
        </Button>
      </div>
    </div>
  );

  return (
    <>
      <Button
        type="button"
        variant="unstyled"
        iconLeft={<RefreshCw className="h-3 w-3" />}
        onClick={openReview}
        title="Review catalog values; choices update PrintFarmer's saved configuration only"
        aria-label={`Review catalog update for ${printerName}`}
        className="inline-flex min-h-6 items-center gap-1 px-2 py-0.5 rounded-xs text-xs font-medium bg-blue-500/20 border border-blue-400/40 text-blue-300 shrink-0 cursor-pointer focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-pf-accent"
      >
        Update
      </Button>
      <Modal
        isOpen={isOpen}
        onClose={() => setIsOpen(false)}
        title="Review catalog update"
        size="lg"
        isDisabled={saveReview.isPending}
        footer={
          <>
            <Button type="button" variant="secondary" disabled={saveReview.isPending} onClick={() => setIsOpen(false)}>
              Cancel
            </Button>
            <Button
              type="button"
              variant="primary"
              loading={saveReview.isPending}
              disabled={!allChoicesMade || saveReview.isPending}
              onClick={() => saveReview.mutate()}
            >
              Save choices
            </Button>
          </>
        }
      >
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
