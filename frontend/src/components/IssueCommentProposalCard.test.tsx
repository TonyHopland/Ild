import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup } from "@testing-library/react";
import IssueCommentProposalCard from "./IssueCommentProposalCard";
import type { IssueCommentProposal } from "../types";

afterEach(cleanup);

function makeProposal(overrides: Partial<IssueCommentProposal> = {}): IssueCommentProposal {
  return {
    id: "ic-1",
    workItemId: "wi-1",
    issueUrl: "https://github.example.test/o/r/issues/7",
    body: "Reproduced on main.",
    status: "Pending",
    rejectionReason: null,
    failureMessage: null,
    decidedBy: null,
    postedCommentUrl: null,
    createdAt: "2026-10-01T10:00:00Z",
    decidedAt: null,
    createdByLoopRunId: "run-9",
    createdByChatSessionId: null,
    ...overrides,
  };
}

describe("IssueCommentProposalCard", () => {
  test("a pending comment shows its text, the issue and Approve and Reject, and says nothing is posted yet", () => {
    const { container } = render(
      <IssueCommentProposalCard proposal={makeProposal()} onSettled={vi.fn()} />,
    );

    expect(container.textContent).toContain("Reproduced on main.");
    expect(container.textContent).toContain("a loop run");
    expect(container.textContent).toContain("Nothing is posted until you approve it.");
    expect(screen.getByRole("link", { name: /issues\/7/ }).getAttribute("href")).toBe(
      "https://github.example.test/o/r/issues/7",
    );
    expect(screen.getByRole("button", { name: "Approve" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Reject" })).toBeTruthy();
  });

  test("an approved comment shows who posted it and links the posted comment, with no buttons", () => {
    render(
      <IssueCommentProposalCard
        proposal={makeProposal({
          status: "Approved",
          decidedBy: "ada",
          postedCommentUrl: "https://github.example.test/o/r/issues/7#issuecomment-1",
        })}
        onSettled={vi.fn()}
      />,
    );

    expect(screen.getByText(/Posted by ada/)).toBeTruthy();
    expect(screen.getByRole("link", { name: /issuecomment-1/ })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
  });

  test("a stale comment shows why it was not posted", () => {
    const { container } = render(
      <IssueCommentProposalCard
        proposal={makeProposal({ status: "Stale", failureMessage: "The provider request failed." })}
        onSettled={vi.fn()}
      />,
    );

    expect(container.textContent).toContain("Not posted. The provider request failed.");
  });

  test("a superseded comment says a newer one replaced it and offers no decision", () => {
    const { container } = render(
      <IssueCommentProposalCard
        proposal={makeProposal({ status: "Superseded" })}
        onSettled={vi.fn()}
      />,
    );

    expect(container.textContent).toContain(
      "A newer suggestion from the same source replaced this one.",
    );
    expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
  });
});
