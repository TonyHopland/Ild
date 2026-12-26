import { describe, expect, test } from "vite-plus/test";
import { LoopRunStatus, WorkItemStatus } from "../../types";
import type { LoopRun, WorkItem } from "../../types";
import { heldBy } from "../../test-fixtures/claims";
import {
  asksForManualMerge,
  asksWhichRepository,
  providerMayStillMerge,
  repositoryHoldOf,
  startOfferOf,
  waitsToMerge,
} from "./offers";

const hold = { inProgress: 1, limit: 1 };

describe("repositoryHoldOf: the repository limit holding a Ready item back", () => {
  test("a Ready item carries the hold its repository's limit puts on it", () => {
    expect(
      repositoryHoldOf({ status: WorkItemStatus.Ready, repositoryParallelismHold: hold }),
    ).toEqual(hold);
  });

  test.each<[string, Pick<WorkItem, "status" | "repositoryParallelismHold">]>([
    ["Ready with a null hold", { status: WorkItemStatus.Ready, repositoryParallelismHold: null }],
    ["Ready with no hold", { status: WorkItemStatus.Ready }],
    ["Backlog", { status: WorkItemStatus.Backlog, repositoryParallelismHold: hold }],
    ["WorkQueue", { status: WorkItemStatus.WorkQueue, repositoryParallelismHold: hold }],
    ["Running", { status: WorkItemStatus.Running, repositoryParallelismHold: hold }],
    ["HumanFeedback", { status: WorkItemStatus.HumanFeedback, repositoryParallelismHold: hold }],
  ])("%s has no hold", (_, item) => {
    expect(repositoryHoldOf(item)).toBeNull();
  });
});

describe("asksWhichRepository: whether a person is asked for the item's repository", () => {
  const startBlock = { kind: "noRepositoryAddress" as const, reason: "" };

  test.each<[string, Pick<WorkItem, "status" | "startBlock" | "claim">, boolean]>([
    ["in the Backlog, which has no bullet", { status: WorkItemStatus.Backlog, startBlock }, true],
    ["when Done", { status: WorkItemStatus.Done, startBlock }, false],
    [
      "held by another ILD",
      { status: WorkItemStatus.Running, startBlock, claim: heldBy("Gaming PC") },
      false,
    ],
    [
      "with an address no repository here has",
      { status: WorkItemStatus.Ready, startBlock: { kind: "missingRepository", reason: "" } },
      false,
    ],
  ])("%s", (_, item, asked) => {
    expect(asksWhichRepository(item)).toBe(asked);
  });
});

describe("startOfferOf: which start the footer offers", () => {
  test.each<
    [
      string,
      Pick<WorkItem, "status" | "repositoryParallelismHold" | "startBlock">,
      boolean | undefined,
      string | null,
    ]
  >([
    [
      "a held Ready item, scheduler running",
      { status: WorkItemStatus.Ready, repositoryParallelismHold: hold },
      false,
      "anyway",
    ],
    [
      "a held Ready item, scheduler paused",
      { status: WorkItemStatus.Ready, repositoryParallelismHold: hold },
      true,
      "anyway",
    ],
    [
      "a held Ready item, scheduler unknown",
      { status: WorkItemStatus.Ready, repositoryParallelismHold: hold },
      undefined,
      "anyway",
    ],
    [
      "a held Ready item this ILD cannot start, scheduler paused",
      {
        status: WorkItemStatus.Ready,
        repositoryParallelismHold: hold,
        startBlock: { kind: "missingRepository", reason: "" },
      },
      true,
      null,
    ],
    ["an unheld Ready item, scheduler paused", { status: WorkItemStatus.Ready }, true, "now"],
    ["an unheld Ready item, scheduler running", { status: WorkItemStatus.Ready }, false, null],
    ["an unheld Ready item, scheduler unknown", { status: WorkItemStatus.Ready }, undefined, null],
    ["a Backlog item, scheduler paused", { status: WorkItemStatus.Backlog }, true, null],
    ["a WorkQueue item, scheduler paused", { status: WorkItemStatus.WorkQueue }, true, null],
    ["a Running item, scheduler paused", { status: WorkItemStatus.Running }, true, null],
    [
      "a HumanFeedback item, scheduler paused",
      { status: WorkItemStatus.HumanFeedback },
      true,
      null,
    ],
    ["a Done item, scheduler paused", { status: WorkItemStatus.Done }, true, null],
  ])("%s offers %s", (_, item, schedulerPaused, offer) => {
    expect(startOfferOf(item, schedulerPaused)).toBe(offer);
  });
});

describe("asksForManualMerge: ILD could not merge the pull request", () => {
  type MergeRun = Pick<LoopRun, "status" | "prAutoMerge" | "prSnapshot" | "prMergeOnNewHead">;
  const open = { state: "open", merged: false } as LoopRun["prSnapshot"];
  const failed: MergeRun = {
    status: LoopRunStatus.WaitingHuman,
    prAutoMerge: "IldFailed",
    prSnapshot: open,
  };

  test("a run waiting on a person after ILD failed to merge an open pull request asks", () => {
    expect(asksForManualMerge(failed)).toBe(true);
  });

  test("a run with no snapshot yet still asks", () => {
    expect(asksForManualMerge({ ...failed, prSnapshot: null })).toBe(true);
  });

  test.each<[string, Partial<MergeRun>]>([
    [
      "the pull request has since been merged",
      { prSnapshot: { state: "closed", merged: true } as LoopRun["prSnapshot"] },
    ],
    [
      "the pull request has since been closed",
      { prSnapshot: { state: "closed", merged: false } as LoopRun["prSnapshot"] },
    ],
    ["ILD has not tried yet", { prAutoMerge: null }],
    ["ILD merged it", { prAutoMerge: "IldMerged" }],
    ["the run has moved on", { status: LoopRunStatus.Running }],
    ["the failure was on an earlier head", { prMergeOnNewHead: true }],
  ])("asks for no manual merge when %s", (_, change) => {
    expect(asksForManualMerge({ ...failed, ...change })).toBe(false);
  });
});

describe("providerMayStillMerge: an earlier version's auto-merge at the provider", () => {
  test.each<[LoopRun["prAutoMerge"], boolean]>([
    ["Native", true],
    ["IldPendingUnconfirmed", true],
    ["Disarming", true],
    ["Disarmed", false],
    ["IldPending", false],
    ["IldFailed", false],
    [null, false],
  ])("%s: %s", (prAutoMerge, may) => {
    expect(providerMayStillMerge({ prAutoMerge })).toBe(may);
  });
});

describe("waitsToMerge: why ILD has not merged on Allow", () => {
  type WaitRun = Pick<
    LoopRun,
    "status" | "prAutoMerge" | "prSnapshot" | "prMergeRefusal" | "prMergeOnNewHead"
  >;
  const noCi = "The pull request has no CI checks, so there is no green CI to merge on.";
  const waiting: WaitRun = {
    status: LoopRunStatus.WaitingHuman,
    prAutoMerge: null,
    prSnapshot: { state: "open", merged: false } as LoopRun["prSnapshot"],
    prMergeRefusal: noCi,
  };

  test("an open pull request ILD may not merge yet says why", () => {
    expect(waitsToMerge(waiting, "allow")).toBe(noCi);
    expect(waitsToMerge({ ...waiting, prAutoMerge: "Disarmed" }, "allow")).toBe(noCi);
  });

  test("a new head after a failed merge says why ILD has not tried it yet", () => {
    expect(
      waitsToMerge({ ...waiting, prAutoMerge: "IldFailed", prMergeOnNewHead: true }, "allow"),
    ).toBe(noCi);
  });

  test.each<[string, Partial<WaitRun>, "ask" | "allow"]>([
    ["Merge is Ask", {}, "ask"],
    ["nothing stands in the way", { prMergeRefusal: null }, "allow"],
    ["ILD has tried this head", { prAutoMerge: "IldFailed" }, "allow"],
    ["the provider may still merge it", { prAutoMerge: "Native" }, "allow"],
    [
      "the pull request is merged",
      { prSnapshot: { state: "closed", merged: true } as LoopRun["prSnapshot"] },
      "allow",
    ],
    ["the run has moved on", { status: LoopRunStatus.Running }, "allow"],
  ])("says nothing when %s", (_, change, merge) => {
    expect(waitsToMerge({ ...waiting, ...change }, merge)).toBeNull();
  });
});
