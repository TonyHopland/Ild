import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { screen, fireEvent } from "@testing-library/react";
import { chatService } from "../services/auth";
import { makeAgent } from "../test-fixtures/aiAgents";
import { settle, signalRHub } from "../test-support";
import { chatSession, openResumedChat, stubChatServices } from "../test-support.chatBubble";

vi.mock("../hooks/useSignalR", async () => (await import("../test-support")).fakeSignalRModule());
vi.mock("../utils/openLoopDocument", () => ({ getOpenLoopDocument: vi.fn() }));
vi.mock("../services/chatSessionStore", () => ({ setCurrentChatSessionId: vi.fn() }));

const spies = stubChatServices();

afterEach(() => {
  signalRHub.reset();
  vi.restoreAllMocks();
  localStorage.clear();
});

const input = () => screen.getByLabelText("Chat message") as HTMLTextAreaElement;
const gone = () => screen.queryByText(/This chat’s agent has been deleted/);

describe("a chat whose agent was deleted", () => {
  test("sends nothing until another agent of its type is picked", async () => {
    spies.aiAgentService.getAll.mockResolvedValue([
      makeAgent({ id: "a2", name: "Sonnet" }),
      makeAgent({ id: "a3", name: "Codex", providerType: "codex" }),
    ]);
    const setAgent = vi.spyOn(chatService, "setAgent").mockResolvedValue();
    await openResumedChat(chatSession({ agentMissing: true, agentReplaceable: true }));
    await settle();

    fireEvent.change(input(), { target: { value: "hello" } });
    expect((screen.getByText("Send") as HTMLButtonElement).disabled).toBe(true);
    const picker = screen.getByLabelText("Carry on with agent");
    expect(picker.textContent).toContain("Sonnet");
    expect(picker.textContent).not.toContain("Codex");

    spies.chatService.getById.mockResolvedValue(chatSession({ aiProviderId: "a2" }));
    fireEvent.change(picker, { target: { value: "a2" } });
    await settle();
    // Picking alone changes nothing.
    expect(setAgent).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Carry on" }));
    await settle();

    expect(setAgent).toHaveBeenCalledWith("s1", "a2");
    expect(gone()).toBeNull();
    expect(input().value).toBe("hello");
  });

  test("says to start a new chat when it cannot continue on another agent", async () => {
    await openResumedChat(chatSession({ agentMissing: true, agentReplaceable: false }));
    await settle();

    expect(gone()?.textContent).toContain("Start a new chat to carry on.");
    expect(screen.queryByLabelText("Carry on with agent")).toBeNull();
  });

  test("puts a refused message back and says why when the agent went while it was open", async () => {
    await openResumedChat(chatSession());
    await settle();
    spies.chatService.sendMessage.mockRejectedValue({
      status: 409,
      code: "agent-missing",
      message: "gone",
    });
    spies.chatService.getById.mockResolvedValue(chatSession({ agentMissing: true }));

    fireEvent.change(input(), { target: { value: "hello" } });
    fireEvent.click(screen.getByText("Send"));
    await settle();

    expect(input().value).toBe("hello");
    expect(gone()).not.toBeNull();
  });

  test("does not put a refused message back again once it has been sent", async () => {
    await openResumedChat(chatSession());
    await settle();
    spies.chatService.sendMessage.mockRejectedValueOnce({
      status: 409,
      code: "agent-missing",
      message: "gone",
    });
    fireEvent.change(input(), { target: { value: "hello" } });
    fireEvent.click(screen.getByText("Send"));
    await settle();

    fireEvent.click(screen.getByText("Send"));
    await settle();
    fireEvent.click(screen.getByRole("button", { name: "Close chat" }));
    await settle();
    fireEvent.click(screen.getByRole("button", { name: "Open chat" }));
    await settle();

    expect(input().value).toBe("");
  });
});
