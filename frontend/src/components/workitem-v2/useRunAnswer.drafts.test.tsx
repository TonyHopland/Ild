import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, renderHook } from "@testing-library/react";
import { workItemService } from "../../services/auth";
import type { WorkItem } from "../../types";
import { AnswerDrafts, notDelivered } from "./answerDrafts";
import { useRunAnswer } from "./useRunAnswer";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

const item = { id: "1", latestLoopRunId: "run" } as WorkItem;

function view(drafts: AnswerDrafts, refetch = async () => true) {
  return renderHook(() => useRunAnswer(item, (act) => act(), refetch, drafts));
}

/** Types an answer in one view, sends it, and leaves while it is on its way. */
function sendAndLeave(drafts: AnswerDrafts) {
  let accept = () => {};
  let refuse: (error: unknown) => void = () => {};
  const send = vi.spyOn(workItemService, "humanFeedbackInput").mockReturnValue(
    new Promise<void>((resolve, reject) => {
      accept = resolve;
      refuse = reject;
    }),
  );
  const first = view(drafts);
  act(() => first.result.current.setReplyInput("run", "text"));
  let sending: Promise<void> | undefined;
  act(() => {
    sending = first.result.current.handleApprove("run");
  });
  first.unmount();
  const settle = (outcome: () => void) =>
    act(async () => {
      outcome();
      await sending;
    });
  return {
    send,
    accept: () => settle(accept),
    refuse: (error: unknown) => settle(() => refuse(error)),
  };
}

describe("a kept reply", () => {
  test("is held in the view come back to while it is sent, and stays held, emptied, once accepted", async () => {
    const drafts = new AnswerDrafts();
    const { send, accept } = sendAndLeave(drafts);
    const back = view(drafts);

    expect(back.result.current.replyFor("run").loading).toBe(true);
    await act(() => back.result.current.handleApprove("run"));
    expect(send).toHaveBeenCalledTimes(1);

    await accept();

    expect(back.result.current.replyFor("run")).toMatchObject({ input: "", loading: true });
  });

  test("stays, with the reason, when sending fails", async () => {
    const drafts = new AnswerDrafts();
    const { refuse } = sendAndLeave(drafts);
    const back = view(drafts);

    await refuse({ message: "down" });

    expect(back.result.current.replyFor("run")).toMatchObject({ input: "text", error: "down" });
  });

  test("leaves the next question answerable, with its visit sent, after an accepted one", async () => {
    const send = vi.spyOn(workItemService, "humanFeedbackInput").mockResolvedValue();
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first", "1");
    const open = view(drafts);
    await act(() => open.result.current.handleApprove("run", "first"));
    await act(() => open.result.current.handleApprove("run", "first"));
    expect(send).toHaveBeenCalledTimes(1);

    drafts.waitsAt("run", "second", "1");
    await act(() => open.result.current.handleApprove("run", "second"));

    expect(send).toHaveBeenLastCalledWith("1", "run", "", "second");
  });

  test("leaves the next question answerable after one whose item could not be read back", async () => {
    const send = vi.spyOn(workItemService, "humanFeedbackInput").mockResolvedValue();
    const drafts = new AnswerDrafts();
    drafts.waitsAt("run", "first", "1");
    const open = view(drafts, async () => false);
    await act(() => open.result.current.handleApprove("run"));
    expect(open.result.current.replyFor("run").loading).toBe(true);

    drafts.waitsAt("run", "second", "1");
    await act(() => open.result.current.handleApprove("run"));

    expect(send).toHaveBeenCalledTimes(2);
  });

  test("keeps a reply refused for an open agent terminal, to be sent once it is closed", async () => {
    const send = vi
      .spyOn(workItemService, "humanFeedbackInput")
      .mockRejectedValueOnce({ status: 409, code: "agent-terminal-open", message: "Close it" })
      .mockResolvedValue();
    const open = view(new AnswerDrafts());
    act(() => open.result.current.setReplyInput("run", "text"));

    await act(() => open.result.current.handleApprove("run"));
    expect(open.result.current.replyFor("run")).toMatchObject({
      input: "text",
      error: "Close it",
      loading: false,
    });

    await act(() => open.result.current.handleApprove("run"));
    expect(send).toHaveBeenLastCalledWith("1", "run", "text", undefined);
    expect(open.result.current.replyFor("run")).toMatchObject({ input: "" });
  });

  test("is handed to the page when the run has moved on", async () => {
    const drafts = new AnswerDrafts();
    const { refuse } = sendAndLeave(drafts);

    await refuse({ status: 409 });

    expect(drafts.movedOn()).toEqual([{ workItemId: "1", text: "text" }]);
    expect(drafts.read("run").input).toBe("");
  });

  test("is handed to the page with the ILD that took the item", async () => {
    const drafts = new AnswerDrafts();
    const { refuse } = sendAndLeave(drafts);

    await refuse({ status: 409, claimedBy: "Gaming PC" });

    expect(drafts.movedOn().map(notDelivered)).toEqual([
      "Claimed by Gaming PC. Your feedback was not delivered.",
    ]);
  });
});
