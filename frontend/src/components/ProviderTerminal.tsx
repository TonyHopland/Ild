import TerminalView from "./TerminalView";

const API_BASE: string = (import.meta.env?.VITE_API_BASE as string | undefined) ?? "/api/v1";

interface Props {
  providerId: string;
  providerName: string;
  onClose: () => void;
}

/** The address of a terminal the API serves at `path`, with the token a WebSocket cannot send as a header. */
export function terminalSocketUrl(path: string, cols: number, rows: number): string {
  const apiBase = API_BASE.startsWith("http") ? API_BASE : `${window.location.origin}${API_BASE}`;
  const url = new URL(`${apiBase}${path}`);
  url.protocol = url.protocol === "https:" ? "wss:" : "ws:";
  url.searchParams.set("cols", String(cols));
  url.searchParams.set("rows", String(rows));
  const token = localStorage.getItem("auth_token");
  if (token) url.searchParams.set("access_token", token);
  return url.toString();
}

export default function ProviderTerminal({ providerId, providerName, onClose }: Props) {
  return (
    <TerminalView
      connectionKey={providerId}
      buildWsUrl={(cols, rows) =>
        terminalSocketUrl(`/aiproviders/${providerId}/interactive`, cols, rows)
      }
      title={`Sign in to ${providerName}`}
      errorHint="Connection error. Check that the provider binary is installed and on PATH."
      ariaLabel={`Sign in to ${providerName}`}
      onClose={onClose}
    />
  );
}
