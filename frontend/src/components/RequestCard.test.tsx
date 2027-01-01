import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import RequestCard from "./RequestCard";
import { RequestDrafts } from "./requestDrafts";
import { requestService } from "../services/requests";
import { makeRequest } from "../test-support.requests";
import { repositoryService } from "../services/auth";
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
    const when = within(card()).getByText((_, el) => el?.tagName === "TIME");
    expect(when.getAttribute("datetime")).toBe("2026-09-26T10:00:00Z");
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
      requester: { ...base.requester, workItemId: null, onAnotherServer: true },
    });
    expect(screen.getByTestId("request-source").textContent).toContain(
      "A run on another WorkItem Server",
    );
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

  test("a chat the reader owns is linked and named by its title; a grant and a deleted run or chat have no link", () => {
    const base = makeRequest();
    renderCard({
      ...base,
      requester: {
        ...base.requester,
        kind: "chat",
        id: "c-1",
        detail: "Planning",
        ownerName: "ada",
        linkable: true,
      },
    });
    expect(within(card()).getByRole("link", { name: "Chat “Planning”" }).getAttribute("href")).toBe(
      "/chat/c-1",
    );
    cleanup();

    renderCard({
      ...base,
      requester: { ...base.requester, kind: "chat", id: "c-2", ownerName: null, linkable: false },
    });
    expect(screen.getByTestId("request-source").textContent).toContain("A deleted chat");
    cleanup();

    renderCard({ ...base, requester: { ...base.requester, workItemId: null } });
    expect(screen.getByTestId("request-source").textContent).toContain("A deleted run");
    expect(within(screen.getByTestId("request-source")).queryAllByRole("link")).toHaveLength(0);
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
    expect(within(card()).queryByRole("link", { name: /Codex/ })).toBeNull();
  });

  test("a suggested answer for a question the run has left offers nothing to press", () => {
    render(
      <MemoryRouter>
        <RequestCard
          request={makeRequest({
            kind: "answerRun",
            payload: { output: "OnSuccess", text: "Go." },
          })}
          decidable={false}
        />
      </MemoryRouter>,
    );

    expect(buttons()).toEqual([]);
  });

  test("Approve decides through the requests API and tells the owner", async () => {
    const approve = vi.spyOn(requestService, "approve").mockResolvedValue(makeRequest());
    const onSettled = renderCard(makeRequest());

    fireEvent.click(screen.getByRole("button", { name: "Approve" }));

    await waitFor(() => expect(onSettled).toHaveBeenCalledWith(null, true, false));
    expect(approve).toHaveBeenCalledWith("r-1");
  });

  test("Reject of a kind without its own text says it is not done and whoever asked is told", () => {
    renderCard(
      makeRequest({
        kind: "merge",
        payload: { prUrl: "https://example.test/pr/1", deleteBranch: false },
      }),
    );

    fireEvent.click(screen.getByRole("button", { name: "Reject" }));
    const confirm = screen.getByRole("dialog", { name: "Confirm Reject" });
    expect(confirm.textContent).toContain("It is not done, and whoever asked is told.");
    expect(within(confirm).getByPlaceholderText("Why not? (optional)")).toBeTruthy();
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

    await waitFor(() => expect(onSettled).toHaveBeenCalledWith(null, true, false));
    expect(reject).toHaveBeenCalledWith("r-1", "Not now");
  });

  test("one still pending after a failed gate keeps its buttons and shows why", async () => {
    vi.spyOn(requestService, "approve").mockRejectedValue({
      status: 409,
      message: "Not done yet: the checks have not passed.",
      details: { request: { state: "pending" } },
    });
    const onSettled = renderCard(
      makeRequest({ kind: "merge", payload: { prUrl: "https://x/pr/1" } }),
    );

    fireEvent.click(screen.getByRole("button", { name: "Approve" }));

    expect((await screen.findByRole("alert")).textContent).toBe(
      "Not done yet: the checks have not passed.",
    );
    expect(onSettled).toHaveBeenCalledWith(
      "Not done yet: the checks have not passed.",
      false,
      true,
    );
    expect(buttons()).toEqual(["Approve", "Reject"]);
  });
});

describe("a long reason for rejecting", () => {
  const pr = () => makeRequest({ kind: "openPr", payload: { branch: "b", target: "main" } });
  const typeReason = (text: string) => {
    fireEvent.click(screen.getByRole("button", { name: "Reject" }));
    const box = screen.getByLabelText<HTMLTextAreaElement>("Rejection reason (optional)");
    fireEvent.change(box, { target: { value: text } });
    return box;
  };
  const confirm = () => within(screen.getByRole("dialog")).getByRole("button", { name: "Reject" });

  test("over the limit of its kind it stays whole, says so and cannot be sent", () => {
    renderCard(makeRequest());

    const box = typeReason("r".repeat(2000));
    expect(screen.getByRole("status").textContent).toContain("limit is reached");
    expect(confirm().hasAttribute("disabled")).toBe(false);
    fireEvent.change(box, { target: { value: "r".repeat(2001) } });

    expect(box.value).toHaveLength(2001);
    expect(screen.getByRole("alert").textContent).toContain(
      "The reason is 2,001 characters and at most 2,000 are allowed",
    );
    expect(confirm().hasAttribute("disabled")).toBe(true);
  });

  test("a pull request's is sent whole", () => {
    const reject = vi.spyOn(requestService, "reject").mockReturnValue(new Promise(() => {}));
    renderCard(pr());

    typeReason("r".repeat(5000));
    fireEvent.click(confirm());

    expect(reject).toHaveBeenCalledWith("r-1", "r".repeat(5000));
  });

  /** A card over shared drafts, with each rejection it sends left for the test to answer. */
  function renderOverDrafts() {
    const sent: { land: () => void; fail: (error: unknown) => void }[] = [];
    vi.spyOn(requestService, "reject").mockImplementation(
      () =>
        new Promise((resolve, reject) => {
          sent.push({ land: () => resolve({} as AiRequest), fail: reject });
        }),
    );
    const drafts = new RequestDrafts();
    const show = () =>
      render(
        <MemoryRouter>
          <RequestCard request={pr()} drafts={drafts} />
        </MemoryRouter>,
      );
    const lists = (...reads: string[][]) =>
      act(() => reads.forEach((ids) => drafts.keepOnly(new Set(ids))));
    return { sent, drafts, show, lists };
  }

  const refusal = (state: string, message: string) => ({
    status: 409,
    message,
    details: { request: { state } },
  });
  const undelivered = refusal("pending", "The WorkItem Server could not be reached.");

  test.each([
    ["is refused, before a list without it lands", undelivered, ["r-1"]],
    ["is refused, after a list without it landed", undelivered, []],
    ["fails without an answer", { status: 502, message: "Bad gateway" }, ["r-1"]],
  ])("is kept when a rejection %s", async (_, error, listedAtFailure) => {
    const { sent, drafts, show, lists } = renderOverDrafts();
    show();
    typeReason("Not yet");
    fireEvent.click(confirm());

    lists(listedAtFailure);
    await act(async () => sent[0].fail(error));
    lists(["r-1"], [], ["r-1"]);

    expect(drafts.read("r-1")).toMatchObject({ reason: "Not yet", rejectOpen: true });
  });

  test("is kept, with why, when a second rejection is refused while the first is delivered", async () => {
    const { sent, drafts, show, lists } = renderOverDrafts();
    const { unmount } = show();
    typeReason("Not yet");
    fireEvent.click(confirm());
    unmount();
    show();
    fireEvent.click(confirm());

    await act(async () => sent[1].fail(refusal("rejected", "Already rejected.")));
    lists([]);
    await act(async () => sent[0].fail(undelivered));
    lists([]);

    expect(drafts.read("r-1")).toMatchObject({
      reason: "Not yet",
      refusal: "The WorkItem Server could not be reached.",
    });
  });

  test("goes with the request once a rejection lands", async () => {
    const { sent, drafts, show, lists } = renderOverDrafts();
    show();
    typeReason("Not yet");
    fireEvent.click(confirm());

    await act(async () => sent[0].land());
    lists([]);

    expect(drafts.read("r-1").reason).toBe("");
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

  test("rejected by a chat names the chat, not a person", () => {
    renderCard(
      makeRequest({
        kind: "openPr",
        payload: { branch: "f", target: "main", title: "t", body: "" },
        state: "rejected",
        decidedBy: { kind: "chat", name: "Plan 806 (chat)" },
        reason: "Fix the failing test",
      }),
    );

    expect(card().textContent).toContain("Rejected by Plan 806 (chat): Fix the failing test");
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
    expect(buttons()).toEqual([]);
  });

  test("superseded says a newer request replaced it", () => {
    renderCard(
      makeRequest({ state: "stale", superseded: true, reason: "Superseded by a newer request." }),
    );

    expect(within(card()).getByText("Superseded", { selector: ".proposal-status" })).toBeTruthy();
    expect(card().textContent).toContain("A newer request from the same source replaced this one");
    expect(buttons()).toEqual([]);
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

  test("an answer whose output the node does not connect warns that the run would park as failed", () => {
    const request = makeRequest({
      kind: "answerRun",
      payload: { output: "OnFailure", text: "Fix the tests." },
    });
    const { rerender } = render(
      <MemoryRouter>
        <RequestCard request={request} connectedOutputs={["approve", "send_back"]} />
      </MemoryRouter>,
    );

    expect(within(card()).getByRole("alert").textContent).toBe(
      "'OnFailure' isn't connected from this node. Approving will be refused and nothing is sent.",
    );

    rerender(
      <MemoryRouter>
        <RequestCard request={request} connectedOutputs={["OnFailure"]} />
      </MemoryRouter>,
    );
    expect(within(card()).queryByRole("alert")).toBeNull();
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

  test("a report to publish on the pull request is named as one, with its title", () => {
    renderCard(
      makeRequest({
        kind: "prComment",
        payload: {
          runId: "run-1",
          writeId: "w2",
          kind: "artifact",
          target: "Fix proof",
          body: "It works.",
        },
      }),
    );

    expect(card().textContent).toContain("Publish a report on the pull request: Fix proof");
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
      "/loop-editor/t-1?request=r-1",
    );
  });

  test("a work item edit shows each field it changes against the item as it was", () => {
    renderCard(
      makeRequest({
        payload: {
          title: "Sharper",
          description: "New text",
          tags: ["b"],
          branchNameOverride: "feature/x",
          baseBranchOverride: "",
          linkedIssueUrl: "",
          addDependencies: ["wi-5"],
          removeDependencies: ["wi-6"],
          rationale: "Because.",
          // Proposed before an upgrade: approving no longer changes it.
          useExistingBranch: true,
        },
        snapshot: {
          title: "Old",
          description: "Old text",
          tags: ["a"],
          branchNameOverride: null,
          baseBranchOverride: "develop",
          linkedIssueUrl: "https://example.test/i/1",
          dependencies: ["wi-6"],
          useExistingBranch: false,
        },
        details: { dependencyTitles: { "wi-5": "Five", "wi-6": null } },
      }),
    );

    const fields = within(card());
    for (const label of [
      "Title",
      "Description",
      "Tags",
      "Custom branch",
      "Base branch",
      "Linked issue",
      "Dependencies",
    ])
      expect(fields.getByText(label)).toBeTruthy();
    expect(fields.getByText("Old")).toBeTruthy();
    expect(fields.getByText("Sharper")).toBeTruthy();
    expect(fields.getByText("feature/x")).toBeTruthy();
    // A blank base-branch override and a blank issue link clear what was set.
    expect(fields.getAllByText("cleared")).toHaveLength(2);
    expect(fields.getByText("https://example.test/i/1")).toBeTruthy();
    expect(card().textContent).toContain("Five");
    expect(card().textContent).toContain("Add");
    expect(card().textContent).toContain("Remove");
    expect(card().textContent).not.toContain("existing branch");
  });

  test("a global variable that does not exist yet is a new variable", () => {
    const variable = (exists: boolean) =>
      makeRequest({
        kind: "globalVariable",
        workItemId: null,
        payload: { name: "STYLE", value: "Plain." },
        snapshot: { exists, value: exists ? "Wordy." : null },
      });

    renderCard(variable(false));
    expect(within(card()).getByText("New variable")).toBeTruthy();
    cleanup();
    renderCard(variable(true));
    expect(within(card()).queryByText("New variable")).toBeNull();
  });

  test("an approved loop template says which version it became and whether it was edited, with no Review", () => {
    const loopTemplate = (editedBeforeSave: boolean) =>
      makeRequest({
        kind: "loopTemplate",
        workItemId: null,
        state: "approved",
        decidedBy: { kind: "human", name: "ada" },
        payload: { loopTemplateId: "t-1", baseVersion: 3, rationale: "Faster." },
        details: {
          templateName: "Default",
          templateExists: true,
          appliedVersion: 4,
          editedBeforeSave,
        },
      });

    renderCard(loopTemplate(false));
    expect(card().textContent).toContain("Saved as version 4, as is.");
    expect(within(card()).queryByRole("link", { name: "Review" })).toBeNull();
    cleanup();
    renderCard(loopTemplate(true));
    expect(card().textContent).toContain("Saved as version 4, with edits made in the Loop Editor.");
  });

  test("a kind without a view of its own still shows its plain fields", () => {
    renderCard(
      makeRequest({ kind: "somethingNew", payload: { action: "halt", rationale: "It loops." } }),
    );

    expect(within(card()).getByText("somethingNew")).toBeTruthy();
    expect(within(card()).getByText("It loops.")).toBeTruthy();
    expect(within(card()).getByText("halt")).toBeTruthy();
  });
});

describe("a request to create a work item or control a run", () => {
  test("shows the repository by name, the tags, the dependencies and the branch, not raw ids", async () => {
    vi.spyOn(repositoryService, "getEvery").mockResolvedValue([
      { id: "repo-1", name: "ild-core" } as never,
    ]);
    renderCard(
      makeRequest({
        kind: "createWorkItem",
        payload: {
          title: "Add a report",
          description: "Weekly numbers",
          repositoryId: "repo-1",
          tags: ["Backend", "HIL"],
          dependencies: ["wi-4"],
          branchNameOverride: "feature/report",
          baseBranchOverride: "main",
          rationale: "Asked for it.",
        },
      }),
    );

    await within(card()).findByText("In ild-core");
    expect(within(card()).getByText("Add a report")).toBeTruthy();
    expect(within(card()).getByText("Backend")).toBeTruthy();
    expect(within(card()).getByText("HIL")).toBeTruthy();
    expect(within(card()).getByText("#wi-4")).toBeTruthy();
    expect(within(card()).getByText("feature/report")).toBeTruthy();
    expect(card().textContent).not.toContain("repo-1");
    expect(card().textContent).not.toContain("branchNameOverride");
  });

  const renderWithDefaultBranch = (defaultBranch: string, baseBranchOverride: string) =>
    render(
      <MemoryRouter>
        <RequestCard
          request={makeRequest({
            kind: "createWorkItem",
            payload: { title: "Add a report", repositoryId: "repo-1", baseBranchOverride },
          })}
          repositories={{
            repositories: [{ id: "repo-1", name: "ild-core", defaultBranch } as never],
            loaded: true,
            failed: false,
          }}
        />
      </MemoryRouter>,
    );

  test("shows a base branch that is not the default, without a branch name", () => {
    renderWithDefaultBranch("main", "next");
    expect(within(card()).getByText("Base branch")).toBeTruthy();
    expect(within(card()).getByText("next")).toBeTruthy();
    expect(within(card()).queryByText("Branch name")).toBeNull();
  });

  test("says nothing about branches when the base is the repository's default", () => {
    renderWithDefaultBranch("develop", "develop");
    expect(within(card()).queryByText("Base branch")).toBeNull();
    expect(within(card()).queryByText("Branch name")).toBeNull();
  });

  test("says what a run control does in words, and where a reorder puts the item", () => {
    renderCard(makeRequest({ kind: "controlRun", payload: { action: "pause" } }));
    expect(within(card()).getByText("Pause the run")).toBeTruthy();
    cleanup();

    renderCard(
      makeRequest({ kind: "controlRun", payload: { action: "reorder", belowId: "wi-9" } }),
    );
    expect(within(card()).getByText("Move the work item above #wi-9")).toBeTruthy();
  });
});

describe("a request to create a work item when the repositories cannot be read", () => {
  test("says the repository could not be read instead of calling it unknown", async () => {
    const read = vi.spyOn(repositoryService, "getEvery").mockRejectedValue(new Error("down"));
    renderCard(
      makeRequest({
        kind: "createWorkItem",
        payload: { title: "Add a report", description: "", repositoryId: "repo-1" },
      }),
    );

    await waitFor(() => expect(read).toHaveBeenCalled());
    expect(within(card()).getByText("Add a report")).toBeTruthy();
    expect(within(card()).getByText("The repository could not be read.")).toBeTruthy();
    expect(card().textContent).not.toContain("Unknown repository");
    expect(card().textContent).not.toContain("repo-1");
  });
});

describe("a request to create a work item among cards that were handed the repositories", () => {
  test("names the repository from the list it was given and reads nothing itself", () => {
    const read = vi.spyOn(repositoryService, "getEvery");
    render(
      <MemoryRouter>
        <RequestCard
          request={makeRequest({
            kind: "createWorkItem",
            payload: { title: "Add a report", description: "", repositoryId: "repo-1" },
          })}
          repositories={{
            repositories: [{ id: "repo-1", name: "ild-core" } as never],
            loaded: true,
            failed: false,
          }}
        />
      </MemoryRouter>,
    );

    expect(within(card()).getByText("In ild-core")).toBeTruthy();
    expect(read).not.toHaveBeenCalled();
  });
});

describe("a request to open a pull request", () => {
  const openPr = (overrides: Partial<AiRequest> = {}) =>
    makeRequest({
      kind: "openPr",
      payload: {
        branch: "feature/x",
        target: "main",
        title: "Add x",
        body: "Adds the **x**.",
      },
      ...overrides,
    });

  function renderWith(request: AiRequest) {
    const view = render(
      <MemoryRouter>
        <RequestCard request={request} />
      </MemoryRouter>,
    );
    return (next: AiRequest) =>
      view.rerender(
        <MemoryRouter>
          <RequestCard request={next} />
        </MemoryRouter>,
      );
  }

  test("Reject says the run is sent back along OnFailure with the reason as feedback", () => {
    renderWith(openPr());

    fireEvent.click(screen.getByRole("button", { name: "Reject" }));
    const confirm = screen.getByRole("dialog", { name: "Confirm Reject" });
    expect(confirm.textContent).toContain(
      "The pull request is not opened, and the run continues along OnFailure with your reason as feedback.",
    );
    expect(confirm.textContent).not.toContain("whoever asked is told");
    expect(within(confirm).getByPlaceholderText("What should be fixed?")).toBeTruthy();
  });

  test("approving without editing is one click and sends no title or description", async () => {
    const approve = vi.spyOn(requestService, "approve").mockResolvedValue(openPr());
    renderWith(openPr());

    expect(buttons()).toEqual(["Approve", "Reject", "Edit"]);
    fireEvent.click(within(card()).getByRole("button", { name: "Approve" }));

    await waitFor(() => expect(approve).toHaveBeenCalledWith("r-1"));
  });

  test("edits the title and description, previews the markdown, and keeps branch and target read-only", () => {
    renderWith(openPr());

    fireEvent.click(within(card()).getByRole("button", { name: "Edit" }));
    const title = within(card()).getByLabelText("Title") as HTMLInputElement;
    const description = within(card()).getByLabelText("Description") as HTMLTextAreaElement;
    expect([title.value, description.value]).toEqual(["Add x", "Adds the **x**."]);
    expect(within(card()).getByText("feature/x").tagName).toBe("CODE");
    expect(within(card()).getAllByRole("textbox")).toHaveLength(2);

    fireEvent.change(description, { target: { value: "## Why\n\nBecause." } });
    fireEvent.click(within(card()).getByRole("tab", { name: "Preview" }));

    expect(
      within(screen.getByTestId("open-pr-edit-preview")).getByRole("heading", { name: "Why" }),
    ).toBeTruthy();
    fireEvent.click(within(card()).getByRole("tab", { name: "Write" }));
    expect((within(card()).getByLabelText("Description") as HTMLTextAreaElement).value).toBe(
      "## Why\n\nBecause.",
    );
  });

  test("keeps what is typed when the page gets an update of the same request, and approves with it", async () => {
    const approve = vi.spyOn(requestService, "approve").mockResolvedValue(openPr());
    const rerender = renderWith(openPr());
    fireEvent.click(within(card()).getByRole("button", { name: "Edit" }));
    fireEvent.change(within(card()).getByLabelText("Title"), { target: { value: "Better title" } });
    fireEvent.change(within(card()).getByLabelText("Description"), {
      target: { value: "Better body" },
    });

    rerender(openPr({ details: { refreshed: true } }));

    expect((within(card()).getByLabelText("Title") as HTMLInputElement).value).toBe("Better title");
    fireEvent.click(within(card()).getByRole("button", { name: "Approve" }));
    await waitFor(() =>
      expect(approve).toHaveBeenCalledWith("r-1", {
        title: "Better title",
        description: "Better body",
      }),
    );
  });

  test("an edit put back as it was approves as asked, and Discard edits drops the edit", async () => {
    const approve = vi.spyOn(requestService, "approve").mockResolvedValue(openPr());
    renderWith(openPr());
    fireEvent.click(within(card()).getByRole("button", { name: "Edit" }));
    fireEvent.change(within(card()).getByLabelText("Title"), { target: { value: "Other" } });
    fireEvent.click(within(card()).getByRole("button", { name: "Discard edits" }));

    expect(within(card()).queryByTestId("open-pr-edit")).toBeNull();
    expect(within(card()).getByText("Add x")).toBeTruthy();
    fireEvent.click(within(card()).getByRole("button", { name: "Edit" }));
    expect((within(card()).getByLabelText("Title") as HTMLInputElement).value).toBe("Add x");
    fireEvent.click(within(card()).getByRole("button", { name: "Approve" }));

    await waitFor(() => expect(approve).toHaveBeenCalledWith("r-1"));
  });

  test("an edit for one request is not shown on another", () => {
    const rerender = renderWith(openPr());
    fireEvent.click(within(card()).getByRole("button", { name: "Edit" }));
    fireEvent.change(within(card()).getByLabelText("Title"), { target: { value: "Mine" } });

    rerender(openPr({ id: "r-2" }));

    expect(within(card()).queryByTestId("open-pr-edit")).toBeNull();
  });

  test("once approved with edits it shows what was asked and what was approved", () => {
    renderWith(
      openPr({
        state: "approved",
        decidedBy: { kind: "human", name: "ada" },
        decidedAt: "2026-09-26T11:00:00Z",
        approvedPayload: {
          branch: "feature/x",
          target: "main",
          title: "Better title",
          body: "Better body",
        },
      }),
    );

    expect(within(card()).getByText("Add x")).toBeTruthy();
    const approvedAs = screen.getByTestId("open-pr-approved-as");
    expect(within(approvedAs).getByText("Better title")).toBeTruthy();
    expect(within(approvedAs).getByText("Better body")).toBeTruthy();
    expect(buttons()).toEqual([]);
  });

  test("once approved as asked it shows no second text", () => {
    renderWith(openPr({ state: "approved", decidedBy: { kind: "human", name: "ada" } }));

    expect(screen.queryByTestId("open-pr-approved-as")).toBeNull();
  });
});

describe("the subject a card leads with", () => {
  const heading = () => card().querySelector(".proposal-header") as HTMLElement;

  test("a request on a work item leads with its number and title as a link, the type as a smaller label", () => {
    renderCard(
      makeRequest({ kind: "merge", workItemId: "wi-39", workItemTitle: "Polish the cards" }),
    );
    const link = within(heading()).getByRole("link", { name: "#wi-39 Polish the cards" });
    expect(link.getAttribute("href")).toBe("/taskboard/wi-39");
    expect(link.className).toContain("proposal-heading");
    expect(within(heading()).getByText("Merge the pull request").className).toBe("proposal-kind");
    expect(screen.getByTestId("request-source").textContent).not.toContain("wi-39");
  });

  test("a work item without a readable title shows its number alone", () => {
    renderCard(makeRequest({ kind: "merge", workItemId: "wi-39", workItemTitle: null }));
    expect(within(heading()).getByRole("link", { name: "#wi-39" })).toBeTruthy();
  });

  test("a long title wraps in the heading and leaves the status in place", () => {
    const title = "A very long title ".repeat(20).trim();
    renderCard(makeRequest({ kind: "merge", workItemId: "wi-39", workItemTitle: title }));
    expect(within(heading()).getByText(`#wi-39 ${title}`)).toBeTruthy();
    expect(within(heading()).getByText("Pending")).toBeTruthy();
  });

  test("a new work item, a variable and a template are named by what they are, once", () => {
    renderCard(
      makeRequest({
        kind: "createWorkItem",
        workItemId: null,
        payload: { title: "Add dark mode", description: "Because." },
      }),
    );
    expect(within(card()).getAllByText("Add dark mode")).toHaveLength(1);
    expect(within(heading()).getByText("Add dark mode").className).toBe("proposal-heading");
    cleanup();

    renderCard(
      makeRequest({
        kind: "globalVariable",
        workItemId: null,
        payload: { name: "conventions", value: "x" },
        snapshot: { exists: true, value: "y" },
      }),
    );
    expect(within(card()).getAllByText("conventions")).toHaveLength(1);
    expect(within(heading()).getByText("conventions")).toBeTruthy();
    cleanup();

    renderCard(
      makeRequest({
        kind: "loopTemplate",
        workItemId: null,
        payload: { loopTemplateId: "t-1", baseVersion: 3, edits: [] },
        details: { templateName: "Feature loop", templateExists: true },
      }),
    );
    expect(within(card()).getAllByText("Feature loop")).toHaveLength(1);
    expect(card().textContent).toContain("Made against version 3");
  });

  test("on the item's own Action tab the type leads and the item is not named", () => {
    render(
      <MemoryRouter>
        <RequestCard
          request={makeRequest({ kind: "merge", workItemId: "wi-39", workItemTitle: "Polish" })}
          itemKnown
        />
      </MemoryRouter>,
    );
    expect(within(heading()).getByText("Merge the pull request").className).toBe(
      "proposal-heading",
    );
    expect(within(card()).queryByText(/Polish/)).toBeNull();
  });
});

describe("a request to delete a work item", () => {
  const deletion = makeRequest({
    kind: "workItemDelete",
    payload: { rationale: "A duplicate." },
    snapshot: { title: "Old title", status: "Backlog" },
    details: { status: "Done" },
    workItemTitle: "Current title",
  });
  const question = 'Are you sure you want to delete "Current title"?';

  test("shows the item as it is now, and deletes only once confirmed, by click or by key", async () => {
    const approve = vi.spyOn(requestService, "approve").mockResolvedValue(deletion);
    render(
      <MemoryRouter>
        <RequestCard request={deletion} shortcuts />
      </MemoryRouter>,
    );
    expect(
      within(card()).getByRole("link", { name: "#wi-1 Current title" }).getAttribute("href"),
    ).toBe("/taskboard/wi-1");
    expect(within(card()).getByText("Status: Done")).toBeTruthy();
    expect(within(card()).getByText("A duplicate.")).toBeTruthy();

    for (const ask of [
      () => fireEvent.click(within(card()).getByRole("button", { name: /Delete work item/ })),
      () => fireEvent.keyDown(window, { key: "1" }),
    ]) {
      ask();
      expect(within(card()).getByRole("dialog").textContent).toContain(question);
      expect(approve).not.toHaveBeenCalled();
      fireEvent.click(within(card()).getByRole("button", { name: "Cancel" }));
    }

    fireEvent.click(within(card()).getByRole("button", { name: /Delete work item/ }));
    fireEvent.click(within(card()).getByRole("button", { name: "Delete work item" }));
    await waitFor(() => expect(approve).toHaveBeenCalledWith("r-1"));
  });

  test("once the item is gone, still says which it was, without a link", () => {
    renderCard({ ...deletion, state: "approved", workItemTitle: null, details: null });

    expect(within(card()).getByText("#wi-1 Old title")).toBeTruthy();
    expect(within(card()).queryByRole("link", { name: /wi-1 Old title/ })).toBeNull();
  });
});
