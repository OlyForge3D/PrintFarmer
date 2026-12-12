import { useState, type ReactNode } from "react";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { Alert } from "@/common/components/ui/Alert";
import { Badge } from "@/common/components/ui/Badge";
import { Toolbar, RefreshButton, Pagination } from "@/common/components/ui/toolbar";
import { Spinner } from "@/common/components/ui/Spinner";
import { Button } from "@/common/components/ui/Button";
import { Select } from "@/common/components/ui/Select";
import { TableHeaderCell, SortIndicator } from "@/common/components/ui/Table";
import { nextTableSort, type SortState } from "@/common/hooks/useTableSort";
import { apiClient } from "@/services/api";

const PAGE_SIZE = 25;
type SortColumn = "time" | "job" | "printer" | "action" | "score";
const SORT_COLUMNS = { time: "Time", job: "Job", printer: "Printer", action: "Action", score: "Score" } as const;

function actionBadgeVariant(action: string): "success" | "default" | "warning" | "error" {
  switch (action) {
    case "Dispatched": return "success";
    case "Suggested": return "default";
    case "Rejected": return "warning";
    case "Failed": return "error";
    default: return "default";
  }
}

function formatTimestamp(iso: string): string {
  const d = new Date(iso);
  return d.toLocaleString(undefined, {
    month: "short",
    day: "numeric",
    hour: "2-digit",
    minute: "2-digit",
  });
}

export default function DispatchLogTab({ dateFrom, dateTo, dateControls }: {
  dateFrom: Date | null;
  dateTo: Date | null;
  dateControls?: ReactNode;
}) {
  const rangeKey = `${dateFrom?.toISOString() ?? ""}:${dateTo?.toISOString() ?? ""}`;
  const [pagination, setPagination] = useState({ page: 1, rangeKey });
  const page = pagination.rangeKey === rangeKey ? pagination.page : 1;
  const [sortState, setSortState] = useState<SortState<SortColumn>>({ column: null, direction: null });
  const sortBy = sortState.column ?? "time";
  const sortDirection = sortState.direction ?? "desc";
  const { data, isFetching: loading, error, refetch } = useQuery({
    queryKey: ["dispatch-history", rangeKey, page, sortBy, sortDirection],
    queryFn: () => apiClient.getDispatchHistory(
      page, PAGE_SIZE, dateFrom ?? undefined, dateTo ?? undefined, sortBy, sortDirection,
    ),
    placeholderData: keepPreviousData,
  });
  const items = data?.items ?? [];
  const totalCount = data?.totalCount ?? 0;
  const totalPages = Math.max(1, Math.ceil(totalCount / PAGE_SIZE));
  const handleSort = (column: string) => {
    if (!["time", "job", "printer", "action", "score"].includes(column)) return;
    const next = nextTableSort(sortState, column as SortColumn);
    setSortState(next);
    setPagination({ page: 1, rangeKey });
  };

  return (
    <div className="flex flex-col h-full" aria-busy={loading}>
      <Toolbar aria-label="Dispatch log controls" className="shrink-0 mb-0! px-3 py-2 border-b border-pf-border">
        {dateControls}
        <div className="flex items-center gap-1 sm:hidden">
          <Select aria-label="Sort dispatch events" value={sortBy}
            containerClassName="w-auto!" className="pf-control w-auto! py-0"
            onChange={event => {
              const column = event.target.value as SortColumn;
              setSortState({ column, direction: column === "time" ? "desc" : "asc" });
              setPagination({ page: 1, rangeKey });
            }}>
            {Object.entries(SORT_COLUMNS).map(([column, label]) => <option key={column} value={column}>{label}</option>)}
          </Select>
          <Button variant="secondary" control className="pf-control--icon"
            aria-label={sortDirection === "asc" ? "Sort descending" : "Sort ascending"}
            title={`${SORT_COLUMNS[sortBy]}: ${sortDirection === "asc" ? "ascending" : "descending"}`}
            onClick={() => {
              setSortState({ column: sortBy, direction: sortDirection === "asc" ? "desc" : "asc" });
              setPagination({ page: 1, rangeKey });
            }}
            iconCenter={<SortIndicator direction={sortDirection} />}
          />
        </div>
        <Toolbar.Spacer />
        <RefreshButton onClick={() => void refetch()} busy={loading} />
      </Toolbar>
      <div className="flex items-center gap-2 px-3 py-2 border-b border-pf-border">
        <span className="text-sm text-pf-text-secondary">
          {totalCount} dispatch event{totalCount !== 1 ? "s" : ""}
        </span>
        {loading && data && <Spinner size="sm" role="status" aria-label="Loading dispatch log" />}
      </div>

      {error ? (
        <Alert variant="error" title="Error loading dispatch log">
          {error.message}
        </Alert>
      ) : loading && !data ? (
        <div className="flex justify-center items-center p-12"><Spinner size="lg" /></div>
      ) : totalCount === 0 ? (
        <div className="p-8 text-center text-pf-text-secondary">
          No dispatch history yet. Jobs will appear here when auto-dispatch sends files to printers.
        </div>
      ) : (
      <>
      <div role="list" aria-label="Dispatch events" className="divide-y divide-pf-border sm:hidden">
        {items.map(row => (
          <article role="listitem" key={row.id} className="px-3 py-3 space-y-2">
            <div className="flex items-center justify-between gap-2">
              <Badge variant={actionBadgeVariant(row.action)} size="sm">{row.action}</Badge>
              <time dateTime={row.createdAtUtc} className="text-xs text-pf-text-secondary">{formatTimestamp(row.createdAtUtc)}</time>
            </div>
            <h3 className="text-sm font-medium text-pf-text-primary break-all">{row.jobName ?? "—"}</h3>
            <div className="flex flex-wrap gap-x-4 text-xs text-pf-text-secondary">
              <span>{row.printerName ?? "—"}</span>
              <span>Score {row.score != null ? row.score.toFixed(1) : "—"}</span>
            </div>
            <p className="text-xs text-pf-text-secondary break-words">{row.reason ?? "—"}</p>
          </article>
        ))}
      </div>
      <div className="hidden sm:block flex-1 overflow-auto">
        <table className="w-full text-sm">
          <thead className="sticky top-0 bg-pf-bg-2 border-b border-pf-border">
            <tr>
              {(Object.keys(SORT_COLUMNS) as SortColumn[]).map(column => (
                <TableHeaderCell
                  key={column}
                  sortable
                  sortKey={column}
                  sortDirection={sortBy === column ? sortDirection : null}
                  onSort={handleSort}
                  className={`px-4 py-2 normal-case! tracking-normal! text-sm! ${column === "score" ? "text-right" : "text-left"}`}
                >
                  {SORT_COLUMNS[column]}
                </TableHeaderCell>
              ))}
              <th className="text-left px-4 py-2 font-medium text-pf-text-secondary">Reason</th>
            </tr>
          </thead>
          <tbody>
            {items.map((row) => (
              <tr key={row.id} className="border-b border-pf-border/50 hover:bg-pf-bg-2/50">
                <td className="px-4 py-2 whitespace-nowrap text-pf-text-secondary">
                  {formatTimestamp(row.createdAtUtc)}
                </td>
                <td className="px-4 py-2 text-pf-text-primary truncate max-w-[200px]" title={row.jobName ?? ""}>
                  {row.jobName ?? "—"}
                </td>
                <td className="px-4 py-2 text-pf-text-primary truncate max-w-[160px]" title={row.printerName ?? ""}>
                  {row.printerName ?? "—"}
                </td>
                <td className="px-4 py-2">
                  <Badge variant={actionBadgeVariant(row.action)} size="sm">
                    {row.action}
                  </Badge>
                </td>
                <td className="px-4 py-2 text-right tabular-nums text-pf-text-secondary">
                  {row.score != null ? row.score.toFixed(1) : "—"}
                </td>
                <td className="px-4 py-2 text-pf-text-secondary truncate max-w-[240px]" title={row.reason ?? ""}>
                  {row.reason ?? "—"}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      </>
      )}

      {/* Pagination */}
      {totalPages > 1 && (
        <div className="shrink-0 p-3 border-t border-pf-border bg-pf-bg-1">
          <Pagination page={page} totalPages={totalPages} onPageChange={next => setPagination({ page: next, rangeKey })} />
        </div>
      )}
    </div>
  );
}
