import { useEffect, useRef, useState } from "react";
import JumpToBottomButton from "./JumpToBottomButton";
import { SettingsOpenContext } from "./settingsOpen";

/**
 * The frame of the transcript, with the chat's settings behind a toggle at its top. Open, the settings lie
 * over the transcript and stay inside the frame (see `.chat-panel-stage` in ChatBubble.css).
 */
export function ChatPanelStage({
  settings,
  children,
  onJumpToBottom,
}: {
  settings: React.ReactNode;
  children: React.ReactNode;
  /** Set while the transcript has content below the view: shows the button that jumps to it. */
  onJumpToBottom?: () => void;
}) {
  const settingsRef = useRef<HTMLDetailsElement>(null);
  const [settingsOpen, setSettingsOpen] = useState(false);

  // The open settings lie over the transcript, so a press anywhere else folds them away.
  useEffect(() => {
    const onPointerDown = (e: PointerEvent) => {
      const details = settingsRef.current;
      if (details?.open && !details.contains(e.target as Node)) details.open = false;
    };
    document.addEventListener("pointerdown", onPointerDown);
    return () => document.removeEventListener("pointerdown", onPointerDown);
  }, []);

  return (
    <div className="chat-panel-stage">
      <details
        className="chat-settings"
        ref={settingsRef}
        onToggle={(e) => setSettingsOpen(e.currentTarget.open)}
        onKeyDown={(e) => {
          if (e.key !== "Escape" || !e.currentTarget.open) return;
          e.stopPropagation();
          e.currentTarget.open = false;
          e.currentTarget.querySelector("summary")?.focus();
        }}
      >
        <summary>Chat settings</summary>
        <SettingsOpenContext.Provider value={settingsOpen}>{settings}</SettingsOpenContext.Provider>
      </details>
      {children}
      {onJumpToBottom && (
        <JumpToBottomButton className="chat-jump-bottom" onClick={onJumpToBottom} />
      )}
    </div>
  );
}
