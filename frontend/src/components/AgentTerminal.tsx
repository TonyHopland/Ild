import { runSocketUrl } from "./LoopRunTerminal";
import TerminalView from "./TerminalView";

interface Props {
  loopRunId: string;
  agentId: string;
  /** The session to continue; null for a new one. */
  sessionId: string | null;
  title: string;
  onClose: () => void;
}

/** An agent's own CLI, in a terminal of the run's worktree. */
export default function AgentTerminal({ loopRunId, agentId, sessionId, title, onClose }: Props) {
  return (
    <TerminalView
      connectionKey={`${loopRunId}/${agentId}/${sessionId ?? "new"}`}
      buildWsUrl={(cols, rows) => {
        const url = runSocketUrl(loopRunId, "agent-terminal", cols, rows);
        url.searchParams.set("agentId", agentId);
        if (sessionId) url.searchParams.set("sessionId", sessionId);
        return url.toString();
      }}
      title={title}
      errorHint="Connection error. The agent could not be opened."
      ariaLabel={`Agent terminal for ${title}`}
      embedded
      deferConnect
      onClose={onClose}
    />
  );
}
