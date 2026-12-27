import { describe, expect, test } from "vite-plus/test";
import { itemUrlOn, lapseOf, lapseReason } from "../claim";
import { WorkItemStatus } from "../../types";
import { heldBy, lapsedFrom } from "../../test-fixtures/claims";

const parked = { status: WorkItemStatus.HumanFeedback, currentLoopRunId: null };

describe("lapseOf", () => {
  test("this ILD's own lapse is told only when the item waits for a person without its run", () => {
    const claim = lapsedFrom("Laptop", { wasMine: true });
    expect(lapseOf({ ...parked, claim })).toBe(claim.lapsed);
    expect(lapseOf({ ...parked, currentLoopRunId: "run", claim })).toBeNull();
    expect(lapseOf({ ...parked, status: WorkItemStatus.Ready, claim })).toBeNull();
  });
});

describe("lapseReason", () => {
  const lapse = lapsedFrom("Gaming PC").lapsed!;

  test.each([
    [
      "Gaming PC stopped answering. This item has a pull request: https://example.com/pr/1",
      "This item has a pull request: https://example.com/pr/1",
    ],
    ["Human Input Needed", "It waited for you: Human input needed"],
    ["Pick a colour", "Pick a colour"],
    [null, null],
  ])("%s", (statusReason, shown) => {
    expect(lapseReason({ statusReason }, lapse)).toBe(shown);
  });
});

test("only a web address of an ILD becomes a link", () => {
  const holder = heldBy("Gaming PC").holder!;
  expect(itemUrlOn({ ...holder, url: "https://ild.example/" }, "12")).toBe(
    "https://ild.example/taskboard/12",
  );
  expect(itemUrlOn({ ...holder, url: "javascript:alert(1)" }, "12")).toBeNull();
});
