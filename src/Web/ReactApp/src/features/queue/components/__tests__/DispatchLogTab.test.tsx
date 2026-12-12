import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiClient } from "@/services/api";
import DispatchLogTab from "../DispatchLogTab";

vi.mock("@/services/api", () => ({
  apiClient: { getDispatchHistory: vi.fn() },
}));

const request = vi.mocked(apiClient.getDispatchHistory);
const from = new Date("2026-01-01T00:00:00Z");
const to = new Date("2026-01-31T00:00:00Z");
const response = {
  items: ["Zulu", "Alpha"].map((jobName, index) => ({
    id: `event-${index}`, printJobId: `job-${index}`, jobName, printerId: "printer",
    printerName: "Printer", action: "Dispatched", score: 85,
    createdAtUtc: "2026-01-02T00:00:00Z",
  })),
  totalCount: 51, page: 1, pageSize: 25,
};

function renderLog(dateFrom = from) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(<DispatchLogTab dateFrom={dateFrom} dateTo={to} />, {
    wrapper: ({ children }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
  });
}

beforeEach(() => {
  vi.clearAllMocks();
  request.mockResolvedValue(response);
});

describe("Dispatch server sorting", () => {
  it.each(["Time", "Job", "Printer", "Action", "Score"])(
    "sorts %s with shared header controls, resets paging and returns to newest first",
    async label => {
      const user = userEvent.setup();
      renderLog();
      await screen.findByRole("table");
      expect(request).toHaveBeenLastCalledWith(1, 25, from, to, "time", "desc");
      expect(screen.getByRole("columnheader", { name: "Time" })).toHaveAttribute("aria-sort", "descending");
      expect(screen.getByRole("columnheader", { name: "Reason" })).not.toHaveAttribute("aria-sort");
      await user.click(screen.getByRole("button", { name: "Next" }));
      await waitFor(() => expect(request).toHaveBeenLastCalledWith(2, 25, from, to, "time", "desc"));
      await screen.findByRole("table");

      for (const [column, direction] of [
        [label.toLowerCase(), "asc"], [label.toLowerCase(), "desc"], ["time", "desc"],
      ]) {
        await user.click(within(screen.getByRole("columnheader", { name: label })).getByRole("button"));
        await waitFor(() => expect(request).toHaveBeenLastCalledWith(1, 25, from, to, column, direction));
        await screen.findByRole("table");
        expect(within(screen.getByRole("table")).getAllByRole("row").slice(1)
          .map(row => within(row).getAllByRole("cell")[1].textContent)).toEqual(["Zulu", "Alpha"]);
      }
      expect(screen.getByText("51 dispatch events")).toBeInTheDocument();
    },
  );

  it("keeps refresh reachable after an error and recovers without remounting", async () => {
    const user = userEvent.setup();
    request.mockRejectedValueOnce(new Error("History unavailable"));
    renderLog();
    expect(await screen.findByRole("alert")).toHaveTextContent("History unavailable");
    await user.click(screen.getByRole("button", { name: "Refresh" }));
    expect(await screen.findByRole("table")).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  });

  it("keeps pagination mounted and focused while the next page loads", async () => {
    const user = userEvent.setup();
    renderLog();
    await screen.findByRole("table");
    let resolvePage!: (value: typeof response) => void;
    request.mockImplementationOnce(() => new Promise(resolve => { resolvePage = resolve; }));
    const next = screen.getByRole("button", { name: "Next" });
    next.focus();
    await user.keyboard("{Enter}");

    expect(next).toHaveFocus();
    expect(screen.getByRole("button", { name: "Next" })).toBe(next);
    expect(screen.getByText("51 dispatch events")).toBeInTheDocument();
    expect(screen.getByRole("status", { name: "Loading dispatch log" })).toBeInTheDocument();
    resolvePage({ ...response, page: 2 });
    await waitFor(() => expect(screen.queryByRole("status", { name: "Loading dispatch log" })).not.toBeInTheDocument());
    expect(next).toHaveFocus();
  });

  it("retains header focus through delayed keyboard sort cycles and marks the old rows busy", async () => {
    const user = userEvent.setup();
    renderLog();
    await screen.findByRole("table");
    const header = within(screen.getByRole("columnheader", { name: "Job" })).getByRole("button");
    header.focus();
    for (const [key, direction] of [["{Enter}", "asc"], [" ", "desc"]]) {
      let resolveSort!: (value: typeof response) => void;
      request.mockImplementationOnce(() => new Promise(resolve => { resolveSort = resolve; }));
      await user.keyboard(key);
      await waitFor(() => expect(request).toHaveBeenLastCalledWith(1, 25, from, to, "job", direction));
      expect(header).toHaveFocus();
      expect(header.closest('[aria-busy="true"]')).not.toBeNull();
      expect(within(screen.getByRole("table")).getByText("Zulu")).toBeInTheDocument();
      expect(screen.getByRole("status", { name: "Loading dispatch log" })).toBeInTheDocument();
      resolveSort(response);
      await waitFor(() => expect(screen.queryByRole("status", { name: "Loading dispatch log" })).not.toBeInTheDocument());
      expect(header).toHaveFocus();
      expect(screen.getByRole("columnheader", { name: "Job" }))
        .toHaveAttribute("aria-sort", direction === "asc" ? "ascending" : "descending");
    }
  });

  it("supports keyboard sorting and prevents an old sorted response replacing the current one", async () => {
    const user = userEvent.setup();
    const { rerender } = renderLog();
    await screen.findByRole("table");
    let resolveOld!: (value: typeof response) => void;
    request.mockImplementationOnce(() => new Promise(resolve => { resolveOld = resolve; }));
    within(screen.getByRole("columnheader", { name: "Job" })).getByRole("button").focus();
    await user.keyboard("{Enter}");
    await waitFor(() => expect(request).toHaveBeenLastCalledWith(1, 25, from, to, "job", "asc"));
    const later = new Date("2026-01-15T00:00:00Z");
    rerender(<DispatchLogTab dateFrom={later} dateTo={to} />);
    await waitFor(() => expect(request).toHaveBeenLastCalledWith(1, 25, later, to, "job", "asc"));
    await screen.findByRole("table");
    resolveOld({ ...response, items: [], totalCount: 0 });
    await waitFor(() => expect(within(screen.getByRole("table")).getByText("Zulu")).toBeInTheDocument());
    expect(screen.getByRole("columnheader", { name: "Job" })).toHaveAttribute("aria-sort", "ascending");
  });

  it("uses the same server ordering from the phone controls and preserves the event details", async () => {
    const user = userEvent.setup();
    renderLog();
    await screen.findByRole("table");
    await user.selectOptions(screen.getByRole("combobox", { name: "Sort dispatch events" }), "score");
    await waitFor(() => expect(request).toHaveBeenLastCalledWith(1, 25, from, to, "score", "asc"));
    await screen.findByRole("list", { name: "Dispatch events" });
    await user.click(screen.getByRole("button", { name: "Sort descending" }));
    await waitFor(() => expect(request).toHaveBeenLastCalledWith(1, 25, from, to, "score", "desc"));
    const rows = within(await screen.findByRole("list", { name: "Dispatch events" })).getAllByRole("listitem");
    expect(rows[0]).toHaveTextContent("Zulu");
    expect(rows[0]).toHaveTextContent("Dispatched");
    expect(rows[0]).toHaveTextContent("Printer");
    expect(rows[0]).toHaveTextContent("Score 85.0");
    await user.selectOptions(screen.getByRole("combobox", { name: "Sort dispatch events" }), "time");
    await waitFor(() => expect(request).toHaveBeenLastCalledWith(1, 25, from, to, "time", "desc"));
  });
});
