import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, renderHook } from "@testing-library/react";
import { workItemService } from "../../services/auth";
import type { WorkItem } from "../../types";
import { AnswerDrafts } from "./answerDrafts";
import { useRunAnswer } from "./useRunAnswer";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const item = { id: "1", latestLoopRunId: "run" } as WorkItem;

function view(drafts: AnswerDrafts) {
  return renderHook(() =>
    useRunAnswer(
      item,
      (act) => act(),
      async () => true,
      drafts,
    ),
  );
}

describe("a kept draft", () => {
  test("stays when sending fails", async () => {
    vi.spyOn(workItemService, "humanFeedbackInput").mockRejectedValue({ message: "down" });
    const drafts = new AnswerDrafts();
    const first = view(drafts);
    act(() => first.result.current.setReplyInput("run", "text"));

    await act(() => first.result.current.handleApprove("run"));
    first.unmount();

    expect(view(drafts).result.current.replyFor("run").input).toBe("text");
  });

  test("is dropped when the answer is accepted after its view has gone", async () => {
    let accept = () => {};
    vi.spyOn(workItemService, "humanFeedbackInput").mockReturnValue(
      new Promise<void>((resolve) => (accept = resolve)),
    );
    const drafts = new AnswerDrafts();
    const first = view(drafts);
    act(() => first.result.current.setReplyInput("run", "text"));
    let sending: Promise<void> | undefined;
    act(() => {
      sending = first.result.current.handleApprove("run");
    });
    first.unmount();

    accept();
    await act(async () => {
      await sending;
    });

    expect(drafts.read("run")).toBe("");
  });
});
