import { afterEach, beforeEach, describe, expect, test, vi } from "vite-plus/test";
import { render, cleanup, waitFor, within, fireEvent, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import WorkItemModalV2 from "./WorkItemModalV2";
import { WorkItem, WorkItemStatus, type Repository, type WorkItemPermissions } from "../../types";
import * as signalRHook from "../../hooks/useSignalR";
import * as authServices from "../../services/auth";
import { fakeHub, routeEveryHub, stubRunChecks } from "../../test-support";
import { WorkItemHubProvider } from "../../hooks/useWorkItemHub";

beforeEach(stubRunChecks);

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
  localStorage.clear();
});

const defaults: WorkItemPermissions = {
  openPr: "allow",
  merge: "ask",
  prComments: "allow",
  issueComments: "ask",
  edit: "ask",
};

function makeWorkItem(permissions: WorkItemPermissions): WorkItem {
  return {
    id: "wi-1",
    title: "Item",
    description: "",
    status: WorkItemStatus.Running,
    priority: 0,
    tags: [],
    loopTemplateId: "tmpl-1",
    loopTemplateVersion: "v1",
    repositoryId: "repo-1",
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
    attachments: [],
    permissions,
  };
}

function mockServices() {
  routeEveryHub(signalRHook, fakeHub());
  vi.spyOn(authServices.repositoryService, "getAll").mockResolvedValue([
    {
      id: "repo-1",
      name: "alpha",
      defaultWorkItemPermissions: defaults,
    } as unknown as Repository,
  ]);
  vi.spyOn(authServices.loopTemplateService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.aiProviderService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getRuns").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getDependencies").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getAll").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "getTurnVariables").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "listEditProposals").mockResolvedValue([]);
  vi.spyOn(authServices.workItemService, "listRequestedEditProposals").mockResolvedValue([]);
}

function renderModal(workItem: WorkItem, onSave = vi.fn()) {
  render(
    <MemoryRouter>
      <WorkItemModalV2 workItem={workItem} onClose={vi.fn()} onSave={onSave} />
    </MemoryRouter>,
    { wrapper: WorkItemHubProvider },
  );
  fireEvent.click(screen.getByRole("tab", { name: /^Overview/ }));
  return onSave;
}

const group = (name: string) => screen.getByRole("radiogroup", { name });

describe("the Permissions panel in the work item dialog", () => {
  test("shows the item's permissions and marks a value that differs from the repository's", async () => {
    mockServices();
    renderModal(makeWorkItem({ ...defaults, merge: "allow" }));

    await waitFor(() =>
      expect(
        screen.getByText("differs from repository default (Ask)", { selector: "span" }),
      ).toBeTruthy(),
    );
    expect(
      (within(group("Merge")).getByRole("radio", { name: "Allow" }) as HTMLInputElement).checked,
    ).toBe(true);
  });

  test("a change sends all five values while a run is going, then reads the item again", async () => {
    mockServices();
    const set = vi
      .spyOn(authServices.workItemService, "setPermissions")
      .mockResolvedValue({ ...defaults, edit: "allow" });
    const reread = vi
      .spyOn(authServices.workItemService, "getById")
      .mockResolvedValue(makeWorkItem({ ...defaults, edit: "allow" }));
    const onSave = renderModal(makeWorkItem(defaults));

    fireEvent.click(within(group("Edit")).getByRole("radio", { name: "Allow" }));

    await waitFor(() => expect(onSave).toHaveBeenCalled());
    expect(set).toHaveBeenCalledWith("wi-1", { ...defaults, edit: "allow" });
    expect(reread).toHaveBeenCalledWith("wi-1");
  });

  test("Reset sends the repository's value back", async () => {
    mockServices();
    const set = vi
      .spyOn(authServices.workItemService, "setPermissions")
      .mockResolvedValue(defaults);
    vi.spyOn(authServices.workItemService, "getById").mockResolvedValue(makeWorkItem(defaults));
    renderModal(makeWorkItem({ ...defaults, merge: "allow" }));

    fireEvent.click(await screen.findByRole("button", { name: "Reset Merge to Ask" }));

    await waitFor(() => expect(set).toHaveBeenCalledWith("wi-1", defaults));
  });

  test("a 409 says the permissions changed meanwhile and reads them again", async () => {
    mockServices();
    vi.spyOn(authServices.workItemService, "setPermissions").mockRejectedValue({
      status: 409,
      message: "The work item's permissions changed meanwhile. Read them again.",
    });
    const reread = vi
      .spyOn(authServices.workItemService, "getById")
      .mockResolvedValue(makeWorkItem({ ...defaults, merge: "allow" }));
    renderModal(makeWorkItem(defaults));

    fireEvent.click(within(group("Merge")).getByRole("radio", { name: "Allow" }));

    const alert = await screen.findByText(/permissions changed meanwhile/);
    expect(alert.getAttribute("role")).toBe("alert");
    expect(reread).toHaveBeenCalledWith("wi-1");
  });
});
