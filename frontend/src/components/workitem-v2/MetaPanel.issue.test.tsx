import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { render, screen, cleanup, fireEvent, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { MetaPanel } from "./panels";
import { WorkItemStatus, type WorkItem } from "../../types";

afterEach(cleanup);

function item(overrides: Partial<WorkItem> = {}): WorkItem {
  return {
    id: "wi-1",
    title: "T",
    description: "",
    status: WorkItemStatus.Backlog,
    priority: 0,
    tags: [],
    loopTemplateId: "",
    loopTemplateVersion: "",
    repositoryId: "repo-a",
    prUrl: null,
    pullRequestBranch: null,
    humanFeedbackReason: null,
    humanFeedbackActions: null,
    createdAt: "2025-01-01T00:00:00Z",
    startedAt: null,
    completedAt: null,
    currentLoopRunId: null,
    dependencyIds: [],
    dependentIds: [],
    ...overrides,
  };
}

const detail = {
  allWorkItems: [],
  currentRun: null,
  dependencies: [],
  editAttachments: { staged: [] },
  repositories: [],
  repositoriesLoaded: true,
  templates: [],
} as unknown as Parameters<typeof MetaPanel>[0]["detail"];

describe("MetaPanel linked issue", () => {
  test("a linked issue is an external link, and an unlinked item says so", () => {
    const { rerender } = render(
      <MemoryRouter>
        <MetaPanel
          workItem={item({ issueUrl: "https://github.example.test/o/r/issues/7" })}
          detail={detail}
        />
      </MemoryRouter>,
    );
    const link = screen.getByRole("link", { name: /issues\/7/ });
    expect(link.getAttribute("href")).toBe("https://github.example.test/o/r/issues/7");
    expect(link.getAttribute("target")).toBe("_blank");
    expect(link.getAttribute("rel")).toContain("noopener");

    rerender(
      <MemoryRouter>
        <MetaPanel workItem={item()} detail={detail} />
      </MemoryRouter>,
    );
    expect(screen.getByText("No issue linked")).toBeTruthy();
    expect(screen.getByRole("button", { name: /Link issue/ })).toBeTruthy();
  });

  function withHandler(handleLinkIssue: (url: string) => Promise<void>, issueUrl?: string) {
    const d = { ...detail, handleLinkIssue } as unknown as typeof detail;
    render(
      <MemoryRouter>
        <MetaPanel workItem={item({ issueUrl })} detail={d} />
      </MemoryRouter>,
    );
  }

  test("submitting the form links the trimmed address", async () => {
    const link = vi.fn().mockResolvedValue(undefined);
    withHandler(link);
    fireEvent.click(screen.getByRole("button", { name: /Link issue/ }));
    fireEvent.change(screen.getByLabelText("Issue URL"), {
      target: { value: "  https://github.example.test/o/r/issues/9 " },
    });
    fireEvent.click(screen.getByRole("button", { name: "Link" }));
    await waitFor(() =>
      expect(link).toHaveBeenCalledWith("https://github.example.test/o/r/issues/9"),
    );
    await waitFor(() => expect(screen.queryByLabelText("Issue URL")).toBeNull());
  });

  test("a refusal is shown and the form stays open", async () => {
    withHandler(vi.fn().mockRejectedValue({ message: "Wrong provider" }));
    fireEvent.click(screen.getByRole("button", { name: /Link issue/ }));
    fireEvent.change(screen.getByLabelText("Issue URL"), {
      target: { value: "https://other.example.test/i/1" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Link" }));
    expect((await screen.findByRole("alert")).textContent).toBe("Wrong provider");
    expect(screen.getByLabelText("Issue URL")).toBeTruthy();
  });

  test("Unlink links an empty address", async () => {
    const link = vi.fn().mockResolvedValue(undefined);
    withHandler(link, "https://github.example.test/o/r/issues/7");
    fireEvent.click(screen.getByRole("button", { name: "Unlink" }));
    await waitFor(() => expect(link).toHaveBeenCalledWith(""));
  });
});
