import { afterEach, describe, expect, test } from "vite-plus/test";
import { render, screen, cleanup } from "@testing-library/react";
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
  test("a linked issue is an external link, and an unlinked item has no Issue row", () => {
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
    expect(screen.queryByText("Issue")).toBeNull();
  });
});
