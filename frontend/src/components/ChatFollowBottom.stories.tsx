import { useRef, useState } from "react";
import type { Meta, StoryObj } from "@storybook/react-vite";
import { expect, userEvent, waitFor, within } from "storybook/test";
import { useFollowBottom } from "../hooks/useFollowBottom";
import { ChatPanelStage } from "./ChatPanelStage";
import "./ChatBubble.css";

function LongTranscript() {
  const scrollRef = useRef<HTMLDivElement | null>(null);
  const contentRef = useRef<HTMLDivElement | null>(null);
  const [lines, setLines] = useState(40);
  const { showJump, jumpToBottom } = useFollowBottom(scrollRef, contentRef);
  return (
    <div
      className="chat-panel-content"
      style={{ width: 420, height: 360, border: "1px solid #3d3d5c" }}
    >
      <ChatPanelStage settings={null} onJumpToBottom={showJump ? jumpToBottom : undefined}>
        <div className="chat-panel-body" ref={scrollRef} data-testid="body">
          <div className="chat-panel-transcript" ref={contentRef}>
            {Array.from({ length: lines }, (_, i) => (
              <div key={i} className="chat-msg chat-msg-assistant">
                Transcript line {i + 1}
              </div>
            ))}
          </div>
        </div>
      </ChatPanelStage>
      <button type="button" onClick={() => setLines((n) => n + 1)}>
        Stream a line
      </button>
    </div>
  );
}

const meta = {
  title: "Chat/Following the transcript",
  component: LongTranscript,
} satisfies Meta<typeof LongTranscript>;

export default meta;

/** Scrolled up in a long transcript the view stays put, and the button takes it back to the bottom. */
export const ScrolledUp: StoryObj<typeof meta> = {
  play: async ({ canvasElement }) => {
    const canvas = within(canvasElement);
    const body = canvas.getByTestId("body");
    await waitFor(() =>
      expect(body.scrollHeight - body.scrollTop - body.clientHeight).toBeLessThan(2),
    );
    // The scroll event of that move down arrives with the next frame; the hook must hear it, so it
    // knows where the reader was, before the reader scrolls up.
    const nextFrames = () =>
      new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    await nextFrames();
    body.scrollTop = 0;
    // Likewise it must hear this scroll before the content grows.
    await nextFrames();
    await userEvent.click(canvas.getByRole("button", { name: "Stream a line" }));
    await expect(body.scrollTop).toBeLessThan(2);
    const button = await canvas.findByRole("button", { name: "↓ New messages" });
    const stage = body.parentElement!.getBoundingClientRect();
    const rect = button.getBoundingClientRect();
    await expect(rect.bottom).toBeLessThanOrEqual(stage.bottom);
    await expect(rect.top).toBeGreaterThanOrEqual(stage.top);
    await userEvent.click(button);
    await waitFor(() =>
      expect(body.scrollHeight - body.scrollTop - body.clientHeight).toBeLessThan(2),
    );
    await waitFor(() =>
      expect(canvas.queryByRole("button", { name: "↓ New messages" })).toBeNull(),
    );
  },
};
