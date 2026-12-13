import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import RequestCard from "./RequestCard";
import { requestService } from "../services/requests";
import { makeRequest } from "../test-support.requests";
import type { AiRequest } from "../types";

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

function renderCard(request: AiRequest, onSettled = vi.fn()) {
  render(
    <MemoryRouter>
      <RequestCard request={request} onSettled={onSettled} />
    </MemoryRouter>,
  );
  return onSettled;
}

const card = () => screen.getByTestId("request-card");
const buttons = () =>
  within(card())
    .queryAllByRole("button")
    .map((b) => b.textContent);

describe("a pending request", () => {
  test("says what is asked, who asked by name and where, and when, and offers Approve and Reject", () => {
    renderCard(
      makeRequest({
        kind: "workItemEdit",
        payload: { title: "A sharper title", rationale: "The old title is vague." },
      }),
    );

    expect(within(card()).getByText("Edit a work item")).toBeTruthy();
    expect(within(card()).getByText("Pending")).toBeTruthy();
    expect(screen.getByTestId("request-source").textContent).toContain("Asked by Run on #wi-1");
    expect(within(card()).getByRole("link", { name: "Run on #wi-1" }).getAttribute("href")).toBe(
      "/taskboard/wi-1",
    );
    expect(within(card()).getByText("The old title is vague.")).toBeTruthy();
    expect(within(card()).getByText("A sharper title")).toBeTruthy();
    expect(buttons()).toEqual(["Approve", "Reject"]);
  });

  test("names a chat or a grant, and does not link what the reader cannot open", () => {
    const base = makeRequest();
    renderCard({
      ...base,
      requester: {
        ...base.requester,
        kind: "chat",
        id: "c-1",
        detail: "Planning",
        ownerName: "ada",
        linkable: false,
      },
    });
    expect(screen.getByTestId("request-source").textContent).toContain("Another user's chat");
    expect(within(card()).queryByRole("link", { name: /chat/i })).toBeNull();
    cleanup();

    renderCard({
      ...base,
      requester: {
        ...base.requester,
        kind: "grant",
        id: "g-1",
        grantName: "Codex",
        linkable: false,
      },
    });
    expect(screen.getByTestId("request-source").textContent).toContain("External agent “Codex”");
  });

  test("Approve decides through the requests API and tells the owner", async () => {
    const approve = vi.spyOn(requestService, "approve").mockResolvedValue(makeRequest());
    const onSettled = renderCard(makeRequest());

    fireEvent.click(screen.getByRole("button", { name: "Approve" }));

    await waitFor(() => expect(onSettled).toHaveBeenCalledWith(null, true));
    expect(approve).toHaveBeenCalledWith("r-1");
  });

  test("Reject asks to be confirmed, with an optional reason", async () => {
    const reject = vi.spyOn(requestService, "reject").mockResolvedValue(makeRequest());
    const onSettled = renderCard(makeRequest());

    fireEvent.click(screen.getByRole("button", { name: "Reject" }));
    expect(reject).not.toHaveBeenCalled();
    const confirm = screen.getByRole("dialog", { name: "Confirm Reject" });
    fireEvent.change(within(confirm).getByLabelText("Rejection reason (optional)"), {
      target: { value: "  Not now  " },
    });
    fireEvent.click(within(confirm).getByRole("button", { name: "Reject" }));

    await waitFor(() => expect(onSettled).toHaveBeenCalledWith(null, true));
    expect(reject).toHaveBeenCalledWith("r-1", "Not now");
  });

  test("one still pending after a failed gate keeps its buttons and shows why", async () => {
    vi.spyOn(requestService, "approve").mockRejectedValue({
      status: 409,
      message: "Not done yet: the checks have not passed.",
    });
    const onSettled = renderCard(
      makeRequest({ kind: "merge", payload: { prUrl: "https://x/pr/1" } }),
    );

    fireEvent.click(screen.getByRole("button", { name: "Approve" }));

    expect((await screen.findByRole("alert")).textContent).toBe(
      "Not done yet: the checks have not passed.",
    );
    expect(onSettled).toHaveBeenCalledWith("Not done yet: the checks have not passed.", false);
    expect(buttons()).toEqual(["Approve", "Reject"]);
  });
});

describe("a request that is no longer pending", () => {
  test("approved shows who decided and offers nothing to press", () => {
    renderCard(
      makeRequest({
        state: "approved",
        decidedBy: { kind: "human", name: "ada" },
        decidedAt: "2026-09-26T10:05:00Z",
      }),
    );

    expect(within(card()).getByText("Approved", { selector: ".proposal-status" })).toBeTruthy();
    expect(card().textContent).toContain("Approved by ada");
    expect(buttons()).toEqual([]);
  });

  test("rejected shows who rejected it and why", () => {
    renderCard(
      makeRequest({
        state: "rejected",
        decidedBy: { kind: "human", name: "ada" },
        reason: "Not this sprint",
      }),
    );

    expect(card().textContent).toContain("Rejected by ada: Not this sprint");
    expect(buttons()).toEqual([]);
  });

  test("stale shows why it was not done", () => {
    renderCard(
      makeRequest({ state: "stale", failureMessage: "The work item changed since it was asked." }),
    );

    expect(card().textContent).toContain("Not done. The work item changed since it was asked.");
    expect(buttons()).toEqual([]);
  });

  test("withdrawn says the requester took it back", () => {
    renderCard(makeRequest({ state: "withdrawn" }));

    expect(within(card()).getByText("Withdrawn", { selector: ".proposal-status" })).toBeTruthy();
    expect(card().textContent).toContain("Withdrawn by whoever asked");
  });

  test("superseded says a newer request replaced it", () => {
    renderCard(
      makeRequest({ state: "stale", superseded: true, reason: "Superseded by a newer request." }),
    );

    expect(within(card()).getByText("Superseded", { selector: ".proposal-status" })).toBeTruthy();
    expect(card().textContent).toContain("A newer request from the same source replaced this one");
  });
});

describe("what each kind puts in the card", () => {
  test("a global variable shows its name and the value against the current one", () => {
    renderCard(
      makeRequest({
        kind: "globalVariable",
        workItemId: null,
        payload: { name: "STYLE", value: "Keep reviews short.", rationale: "Too long." },
        snapshot: { exists: true, value: "Keep reviews long." },
      }),
    );

    expect(within(card()).getByText("Change a global variable")).toBeTruthy();
    expect(within(card()).getByText("STYLE")).toBeTruthy();
    expect(within(card()).getByText("Keep reviews short.")).toBeTruthy();
    expect(within(card()).getByText("Keep reviews long.")).toBeTruthy();
  });

  test("an answer shows its output by its button's label and its text", () => {
    renderCard(
      makeRequest({
        kind: "answerRun",
        payload: {
          output: "OnSuccess",
          text: "Looks right to me.",
          rationale: "Checks are green.",
        },
      }),
    );

    expect(within(card()).getByText("Approve", { selector: "strong" })).toBeTruthy();
    expect(within(card()).getByText("Looks right to me.")).toBeTruthy();
  });

  test("an issue comment shows the text, the issue, and where it was posted", () => {
    renderCard(
      makeRequest({
        kind: "issueComment",
        state: "approved",
        decidedBy: { kind: "human", name: "ada" },
        outcome: "https://tracker.test/o/r/issues/7#c1",
        payload: { issueUrl: "https://tracker.test/o/r/issues/7", body: "It works now." },
      }),
    );

    expect(within(card()).getByText("It works now.")).toBeTruthy();
    expect(card().textContent).toContain("Posted: https://tracker.test/o/r/issues/7#c1");
  });

  test("an open pull request shows its branches, title and description", () => {
    renderCard(
      makeRequest({
        kind: "openPr",
        payload: { branch: "feature/x", target: "main", title: "Add x", body: "Adds the x." },
      }),
    );

    expect(within(card()).getByText("Open the pull request")).toBeTruthy();
    expect(within(card()).getByText("feature/x")).toBeTruthy();
    expect(within(card()).getByText("Add x")).toBeTruthy();
    expect(within(card()).getByText("Adds the x.")).toBeTruthy();
  });

  test("a merge shows the pull request and the commit it is pinned to", () => {
    renderCard(
      makeRequest({
        kind: "merge",
        payload: {
          prUrl: "https://forge.test/o/r/pull/3",
          headSha: "abcdef0123456789",
          deleteBranch: true,
        },
      }),
    );

    expect(within(card()).getByText("https://forge.test/o/r/pull/3")).toBeTruthy();
    expect(card().textContent).toContain("abcdef012345");
  });

  test("a pull request write shows what it does and its text", () => {
    renderCard(
      makeRequest({
        kind: "prComment",
        payload: {
          runId: "run-1",
          writeId: "w1",
          kind: "reply",
          target: "t-9",
          body: "Fixed in abc.",
        },
      }),
    );

    expect(card().textContent).toContain("Reply to a review comment");
    expect(within(card()).getByText("Fixed in abc.")).toBeTruthy();
  });

  test("a loop template says Approve and save and offers Review", () => {
    renderCard(
      makeRequest({
        kind: "loopTemplate",
        workItemId: null,
        payload: { loopTemplateId: "t-1", baseVersion: 3, rationale: "Faster." },
        details: { templateName: "Default", templateExists: true, changes: null },
      }),
    );

    expect(buttons()).toEqual(["Approve and save", "Reject"]);
    expect(within(card()).getByRole("link", { name: "Review" }).getAttribute("href")).toBe(
      "/loop-editor/t-1?proposal=r-1",
    );
  });

  test("a kind without a view of its own still shows its plain fields", () => {
    renderCard(
      makeRequest({ kind: "controlRun", payload: { action: "halt", rationale: "It loops." } }),
    );

    expect(within(card()).getByText("Control a run")).toBeTruthy();
    expect(within(card()).getByText("It loops.")).toBeTruthy();
    expect(within(card()).getByText("halt")).toBeTruthy();
  });
});
