import { afterEach, expect, test, vi } from "vite-plus/test";
import { cleanup, render, screen } from "@testing-library/react";
import { MemoryRouter } from "react-router";
import { ChatStart } from "./ChatStart";

afterEach(cleanup);

const props = {
  settings: null,
  agents: [],
  agentsLoaded: false,
  providerId: "",
  onProviderChange: vi.fn(),
  error: null,
  starting: false,
  onStart: vi.fn(async () => true),
  onSendError: vi.fn(),
};

test("the message box starts with the draft it was given", () => {
  render(
    <MemoryRouter>
      <ChatStart {...props} initialDraft="About #92 Proposal: " />
    </MemoryRouter>,
  );

  expect((screen.getByRole("textbox", { name: "Chat message" }) as HTMLTextAreaElement).value).toBe(
    "About #92 Proposal: ",
  );
});

test("the message box starts empty without one", () => {
  render(
    <MemoryRouter>
      <ChatStart {...props} />
    </MemoryRouter>,
  );

  expect((screen.getByRole("textbox", { name: "Chat message" }) as HTMLTextAreaElement).value).toBe(
    "",
  );
});
