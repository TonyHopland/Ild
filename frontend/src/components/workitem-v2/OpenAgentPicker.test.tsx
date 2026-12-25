import { fireEvent, render, screen } from "@testing-library/react";
import { expect, it, vi } from "vite-plus/test";
import { loopRunService } from "../../services/auth";
import OpenAgentPicker from "./OpenAgentPicker";

const session = { kind: "run" as const, updatedAt: null };

it("says which agent a session ran with, and when the picked one is another", async () => {
  vi.spyOn(loopRunService, "getAgentTerminalOptions").mockResolvedValue({
    agents: [
      {
        id: "sonnet",
        name: "Sonnet",
        cli: "Claude Code",
        unavailableReason: null,
        sessions: [
          { ...session, id: "plan", name: "Plan", lastAgent: "Opus" },
          { ...session, id: "code", name: "Code", lastAgent: "Sonnet" },
          { ...session, id: "old", name: "Review", lastAgent: null },
        ],
      },
    ],
    preselectedAgentId: "sonnet",
    unavailableReason: null,
  });
  render(<OpenAgentPicker loopRunId="run-1" onOpen={vi.fn()} onCancel={vi.fn()} />);
  const line = /It continues with Sonnet and its model/;

  fireEvent.click(await screen.findByRole("radio", { name: "Continue Plan · Opus" }));
  expect(screen.getByText(line).textContent).toContain("Last ran with Opus.");
  expect(screen.getByRole<HTMLButtonElement>("button", { name: "Open" }).disabled).toBe(false);

  fireEvent.click(screen.getByRole("radio", { name: "Continue Code · Sonnet" }));
  expect(screen.queryByText(line)).toBeNull();

  fireEvent.click(screen.getByRole("radio", { name: "Continue Review" }));
  expect(screen.queryByText(line)).toBeNull();
});
