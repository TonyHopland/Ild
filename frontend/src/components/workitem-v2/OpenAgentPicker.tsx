import { useEffect, useState } from "react";
import { Link } from "react-router";
import { loopRunService } from "../../services/auth";
import type { AgentTerminalAgent, AgentTerminalOptions, AgentTerminalSession } from "../../types";
import { ROUTES } from "../../utils/constants";
import { errorMessage } from "../../utils/errorMessage";
import RelativeTime from "../RelativeTime";

export interface AgentChoice {
  agent: AgentTerminalAgent;
  /** The session to continue; null for a new one. */
  sessionId: string | null;
}

interface Props {
  loopRunId: string;
  onOpen: (choice: AgentChoice) => void;
  onCancel: () => void;
}

function SessionLabel({ session }: { session: AgentTerminalSession }) {
  return (
    <span>
      {session.kind === "run"
        ? `Continue ${session.name ?? "the run's session"}`
        : "Continue a terminal session"}
      {session.lastAgent && ` · ${session.lastAgent}`}
      {session.updatedAt && (
        <>
          {" "}
          (<RelativeTime at={session.updatedAt} />)
        </>
      )}
    </span>
  );
}

/** What Open agent asks: which configured agent, and a new session or one of the run's. */
export default function OpenAgentPicker({ loopRunId, onOpen, onCancel }: Props) {
  const [options, setOptions] = useState<AgentTerminalOptions | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [agentId, setAgentId] = useState<string | null>(null);
  const [sessionId, setSessionId] = useState<string | null>(null);

  useEffect(() => {
    let current = true;
    loopRunService.getAgentTerminalOptions(loopRunId).then(
      (read) => {
        if (!current) return;
        if (read.unavailableReason) {
          setError(read.unavailableReason);
          return;
        }
        setOptions(read);
        setAgentId(read.preselectedAgentId);
      },
      (failure) => {
        if (current) setError(errorMessage(failure, "Could not read the agents."));
      },
    );
    return () => {
      current = false;
    };
  }, [loopRunId]);

  const agent = options?.agents.find((a) => a.id === agentId && !a.unavailableReason);
  const lastAgent = agent?.sessions.find((s) => s.id === sessionId)?.lastAgent;

  return (
    <form
      className="wiv2-agent-picker"
      aria-label="Open agent"
      onSubmit={(event) => {
        event.preventDefault();
        if (agent) onOpen({ agent, sessionId });
      }}
    >
      {error && (
        <p className="wiv2-terminal-error" role="alert">
          {error}
        </p>
      )}
      {!options && !error && <p>Loading agents…</p>}
      {options && options.agents.length === 0 && (
        <p>
          No AI agent is configured. Add one under{" "}
          <Link to={ROUTES.AI_PROVIDERS}>AI Providers</Link>.
        </p>
      )}
      {options && options.agents.length > 0 && (
        <>
          <fieldset>
            <legend>Agent</legend>
            {options.agents.map((a) => (
              <label key={a.id} className="wiv2-agent-option">
                <input
                  type="radio"
                  name="agent"
                  checked={a.id === agent?.id}
                  disabled={Boolean(a.unavailableReason)}
                  onChange={() => {
                    setAgentId(a.id);
                    setSessionId(null);
                  }}
                />
                <span>
                  {a.name} <span className="wiv2-agent-cli">{a.cli}</span>
                  {a.unavailableReason && (
                    <span className="wiv2-agent-unavailable">
                      Not available: {a.unavailableReason}
                    </span>
                  )}
                </span>
              </label>
            ))}
          </fieldset>
          {agent && (
            <fieldset>
              <legend>Session</legend>
              <label className="wiv2-agent-option">
                <input
                  type="radio"
                  name="session"
                  checked={sessionId === null}
                  onChange={() => setSessionId(null)}
                />
                <span>New session</span>
              </label>
              {agent.sessions.map((session) => (
                <label key={session.id} className="wiv2-agent-option">
                  <input
                    type="radio"
                    name="session"
                    checked={sessionId === session.id}
                    onChange={() => setSessionId(session.id)}
                  />
                  <SessionLabel session={session} />
                </label>
              ))}
              {agent.sessions.length === 0 && (
                <p className="wiv2-terminal-hint">
                  The run has no {agent.cli} session to continue.
                </p>
              )}
              {lastAgent && lastAgent !== agent.name && (
                <p className="wiv2-terminal-hint">
                  Last ran with {lastAgent}. It continues with {agent.name} and its model.
                </p>
              )}
            </fieldset>
          )}
        </>
      )}
      <div className="wiv2-agent-actions">
        <button type="submit" className="btn btn-primary" disabled={!agent}>
          Open
        </button>
        <button type="button" className="btn btn-ghost" onClick={onCancel}>
          Cancel
        </button>
      </div>
    </form>
  );
}
