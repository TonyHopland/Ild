import { describe, expect, test } from "vite-plus/test";
import { item } from "../../test-fixtures/needsYou";
import { makeRequest } from "../../test-support.requests";
import type { WorkItem, WorkItemPrStatus } from "../../types";
import { needsYouEntries } from "../../utils/needsYou";
import { freeReasonOf, kindOf, summaryOf } from "./inboxEntry";

const prStatus = (mergeRefusal: string | null): WorkItemPrStatus => ({
  state: "open",
  merged: false,
  mergeable: true,
  mergeableState: "clean",
  ci: mergeRefusal ? "None" : "Passed",
  approved: false,
  changesRequested: false,
  mergeRefusal,
});

const parked = (overrides: Partial<WorkItem>) => needsYouEntries([], [item("1", overrides)])[0];

const awaiting = (status: WorkItemPrStatus | null) => ({
  humanFeedbackReason: "PR Awaiting Merge",
  prStatus: status,
});

describe("a pull request waiting for merge", () => {
  test.each([
    ["nothing stands in the way", prStatus(null), "PR ready to merge"],
    ["the merge would be refused", prStatus("No CI."), "PR waiting for merge"],
    ["its state is not known", null, "PR waiting for merge"],
  ])("is labelled by whether %s", (_, status, label) => {
    expect(kindOf(parked(awaiting(status))).label).toBe(label);

    const merge = makeRequest({ id: "m", kind: "merge", workItemId: "1" });
    const [entry, ...rest] = needsYouEntries([merge], [item("1", awaiting(status))]);
    expect(rest).toEqual([]);
    expect(kindOf(entry).label).toBe(label);
  });

  test("with no state known says nothing more than its label", () => {
    expect(summaryOf(parked(awaiting(null)), null)).toBeNull();
  });
});

describe("the reason an item waits", () => {
  test("free text gets a short label and is given whole", () => {
    const reason = "The agent gave up.\nSee the log for why.";
    const entry = parked({ humanFeedbackReason: null, statusReason: reason });

    expect(kindOf(entry).label).toBe("Waiting for you");
    expect(summaryOf(entry, "A prompt")).toBe(reason);
  });

  test.each([
    "Human Input Needed",
    "PR Awaiting Approval",
    "Checks Failing Unchanged",
    "Checks Without Result",
    "Node Failed",
    "Dead End",
    "Recovery requires review",
    "Run Cancelled",
    "manual",
    "AI Provider Throttled",
    "Run Crashed",
    "Run Halted",
    "Max AI Steps Reached",
    "Global Variable Missing",
    "Out of Memory",
  ])("%s, which the engine writes, names itself", (humanFeedbackReason) => {
    const entry = parked({ humanFeedbackReason });

    expect(kindOf(entry).label).not.toBe("Waiting for you");
    expect(freeReasonOf(entry)).toBeNull();
  });

  test.each(["Checks Failing Unchanged", "Dead End", "Node Failed"])(
    "%s is said once",
    (humanFeedbackReason) => {
      expect(summaryOf(parked({ humanFeedbackReason }), null)).toBeNull();
    },
  );
});
