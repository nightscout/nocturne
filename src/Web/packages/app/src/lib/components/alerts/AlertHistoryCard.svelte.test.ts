import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import {
  AlertConditionType,
  type AlertHistoryResponse,
  type HistoryExcursionResponse,
} from "@nocturne/api-client";
import AlertHistoryCard from "./AlertHistoryCard.svelte";

function excursion(over: Partial<HistoryExcursionResponse> = {}): HistoryExcursionResponse {
  return {
    id: "1",
    ruleName: "Test",
    conditionType: AlertConditionType.Threshold,
    startedAt: "2025-01-01T10:00:00Z",
    endedAt: "2025-01-01T10:30:00Z",
    ...over,
  };
}

function history(over: Partial<AlertHistoryResponse> = {}): AlertHistoryResponse {
  return {
    items: [excursion()],
    totalCount: 1,
    totalPages: 1,
    page: 1,
    ...over,
  };
}

describe("AlertHistoryCard", () => {
  it("renders the card title and description", async () => {
    await render(AlertHistoryCard, {
      history: null,
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByText("Alert history", { exact: true })).toBeVisible();
    await expect
      .element(page.getByText("Past alert excursions and their resolution"))
      .toBeVisible();
  });

  it("shows empty state when no history", async () => {
    await render(AlertHistoryCard, {
      history: null,
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByText("No alert history")).toBeVisible();
    await expect.element(page.getByText("Resolved alerts will appear here")).toBeVisible();
  });

  it("shows empty state with empty items array", async () => {
    await render(AlertHistoryCard, {
      history: history({ items: [], totalCount: 0, totalPages: 0 }),
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByText("No alert history")).toBeVisible();
  });

  it("renders history items in a table", async () => {
    await render(AlertHistoryCard, {
      history: history({
        items: [
          excursion({
            ruleName: "Low Alert",
            acknowledgedAt: "2025-01-01T10:05:00Z",
            acknowledgedBy: "admin",
          }),
        ],
      }),
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByText("Low Alert")).toBeVisible();
    await expect.element(page.getByText("Glucose threshold")).toBeVisible();
    await expect.element(page.getByText(/admin/)).toBeVisible();
  });

  it("renders table headers", async () => {
    await render(AlertHistoryCard, {
      history: history(),
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByText("Rule")).toBeVisible();
    await expect.element(page.getByText("Type")).toBeVisible();
    await expect.element(page.getByText("Started")).toBeVisible();
    await expect.element(page.getByText("Duration")).toBeVisible();
    await expect.element(page.getByText("Acknowledged")).toBeVisible();
  });

  it("does not show pagination for single page", async () => {
    await render(AlertHistoryCard, {
      history: history(),
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByRole("button", { name: /Previous/i })).not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: /Next/i })).not.toBeInTheDocument();
  });

  it("shows pagination when multiple pages exist", async () => {
    await render(AlertHistoryCard, {
      history: history({ totalCount: 25, totalPages: 3, page: 2 }),
      page: 2,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByRole("button", { name: /Previous/i })).toBeVisible();
    await expect.element(page.getByRole("button", { name: /Next/i })).toBeVisible();
    await expect.element(page.getByText(/Page 2 of 3/)).toBeVisible();
  });

  it("disables Previous button on first page", async () => {
    await render(AlertHistoryCard, {
      history: history({ totalCount: 20, totalPages: 2, page: 1 }),
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByRole("button", { name: /Previous/i })).toBeDisabled();
  });

  it("disables Next button on last page", async () => {
    await render(AlertHistoryCard, {
      history: history({ totalCount: 20, totalPages: 2, page: 2 }),
      page: 2,
      loading: false,
      onLoadPage: () => {},
    });

    await expect.element(page.getByRole("button", { name: /Next/i })).toBeDisabled();
  });

  it("states that an alert closed because it had no usable data for 24 hours", async () => {
    await render(AlertHistoryCard, {
      history: history({
        items: [
          excursion({ resolutionReason: "hold-bound" }),
          excursion({ id: "2", resolutionReason: "hysteresis" }),
        ],
      }),
      page: 1,
      loading: false,
      onLoadPage: () => {},
    });

    await expect
      .element(page.getByText("Closed because it had no usable data for 24 hours."))
      .toBeVisible();
    expect(page.getByTestId("history-hold-close").elements()).toHaveLength(1);
  });
});
