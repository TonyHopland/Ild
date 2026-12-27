import TerminalView from "./TerminalView";

const API_BASE: string = (import.meta.env?.VITE_API_BASE as string | undefined) ?? "/api/v1";

interface Props {
  loopRunId: string;
  title: string;
  /** Render inline inside a tab panel instead of as a centered modal overlay. */
  embedded?: boolean;
  onClose: () => void;
}

export function runSocketUrl(
  loopRunId: string,
  path: "terminal" | "agent-terminal",
  cols: number,
  rows: number,
): URL {
  const apiBase = API_BASE.startsWith("http") ? API_BASE : `${window.location.origin}${API_BASE}`;
  const url = new URL(`${apiBase}/loopruns/${loopRunId}/${path}`);
  url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
  url.searchParams.set("cols", String(cols));
  url.searchParams.set("rows", String(rows));
  const token = localStorage.getItem("auth_token");
  if (token) url.searchParams.set("access_token", token);
  return url;
}

export default function LoopRunTerminal({ loopRunId, title, embedded, onClose }: Props) {
  return (
    <TerminalView
      connectionKey={loopRunId}
      buildWsUrl={(cols, rows) => runSocketUrl(loopRunId, "terminal", cols, rows).toString()}
      title={title}
      errorHint="Connection error. The worktree may have been cleaned up."
      ariaLabel={`Worktree terminal for ${title}`}
      embedded={embedded}
      onClose={onClose}
    />
  );
}
