import { afterEach, describe, expect, test, vi } from "vite-plus/test";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import type { ComponentProps } from "react";
import { ChatConversation } from "./ChatConversation";
import { WorkItemHubProvider } from "../hooks/useWorkItemHub";
import * as signalRHook from "../hooks/useSignalR";
import { fakeHub, reply, routeHubs, stubFetch } from "../test-support";
import type { ChatMessage } from "../types";

const markdown = vi.hoisted(() => ({ renders: 0 }));
vi.mock("./MarkdownRenderer", () => ({
  default: ({ content }: { content: string }) => {
    markdown.renders++;
    return <div>{content}</div>;
  },
}));

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const messages: ChatMessage[] = ["user", "assistant"].map((role, i) => ({
  id: `m${i}`,
  role: role as ChatMessage["role"],
  content: `message ${i}`,
  interrupted: false,
  sequence: i,
  createdAt: "2026-10-01T10:00:00Z",
}));

const props: ComponentProps<typeof ChatConversation> = {
  chatSessionId: "c1",
  covered: false,
  messages,
  streaming: "",
  retry: null,
  revealGlobalProposalId: null,
  requestReveal: null,
  onRequestShown: () => {},
  scrollToCard: () => {},
  busy: false,
  stopping: false,
  preparing: false,
  preparationError: null,
  settingChanges: [],
  settings: null,
  settingsError: null,
  onDismissSettingsError: () => {},
  scrollRef: { current: null },
  contentRef: { current: null },
  showJump: false,
  onJumpToBottom: () => {},
  onSend: () => {},
  onStop: () => {},
  onSendError: () => {},
  missingAgent: null,
};

describe("ChatConversation", () => {
  test("typing in the message box does not render the messages again", async () => {
    routeHubs(signalRHook, { "/hubs/work-item": fakeHub() });
    stubFetch(() => reply(200, []));
    render(<ChatConversation {...props} />, { wrapper: WorkItemHubProvider });
    // Lets the requests read land, which renders the transcript once more.
    await act(() => new Promise((resolve) => setTimeout(resolve)));
    const rendered = markdown.renders;

    const box = screen.getByRole<HTMLTextAreaElement>("textbox", { name: "Chat message" });
    fireEvent.change(box, { target: { value: "hello" } });

    expect(box.value).toBe("hello");
    expect(markdown.renders).toBe(rendered);
  });
});
