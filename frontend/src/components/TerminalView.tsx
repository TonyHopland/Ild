import { useEffect, useRef, useState } from "react";
import { Terminal } from "@xterm/xterm";
import { FitAddon } from "@xterm/addon-fit";
import "@xterm/xterm/css/xterm.css";
import { createClipboardKeyHandler } from "../utils/terminalClipboard";
import { describeTerminalClose } from "../utils/terminalStatus";
import { followTerminalTheme } from "../theme/terminalTheme";

interface Props {
  /** Stable identity for this connection. Changing it tears down the socket and reconnects. */
  connectionKey: string;
  /** Builds the WebSocket URL given the initial terminal dimensions. */
  buildWsUrl: (cols: number, rows: number) => string;
  /** Title shown in the modal header. */
  title: string;
  /** Optional explanatory message shown when the socket errors out. */
  errorHint?: string;
  /** Optional aria-label override. Defaults to "Interactive terminal for {title}". */
  ariaLabel?: string;
  /**
   * Render inline (filling the parent) instead of as a centered modal overlay.
   * Used when the terminal lives inside a tab panel rather than on top of one.
   */
  embedded?: boolean;
  /**
   * Connect a tick after mounting, so a mount that is undone at once (React's
   * StrictMode) never reaches the server. For a session only one may hold.
   */
  deferConnect?: boolean;
  /** Said under the header, about what to do in this terminal. */
  note?: string;
  /** The server ended the session cleanly, such as when its program exited. */
  onEnded?: () => void;
  onClose: () => void;
}

export default function TerminalView({
  connectionKey,
  buildWsUrl,
  title,
  errorHint,
  ariaLabel,
  embedded = false,
  deferConnect = false,
  note,
  onEnded,
  onClose,
}: Props) {
  const containerRef = useRef<HTMLDivElement | null>(null);
  const termRef = useRef<Terminal | null>(null);
  const wsRef = useRef<WebSocket | null>(null);
  const fitRef = useRef<FitAddon | null>(null);
  // Whether this socket ever reached the "open" state. Lets us tell a genuine
  // failure to connect (never opened) apart from a connection that dropped
  // after working for a while. Kept in a ref so the close handler reads the
  // live value rather than the stale mount-time closure.
  const openedRef = useRef(false);
  const [status, setStatus] = useState<"connecting" | "open" | "closed" | "error">("connecting");
  const [errorText, setErrorText] = useState<string>("");

  useEffect(() => {
    if (!containerRef.current) return;

    const term = new Terminal({
      cursorBlink: true,
      fontFamily: "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace",
      fontSize: 13,
      convertEol: true,
      scrollback: 5000,
    });
    const fit = new FitAddon();
    term.loadAddon(fit);
    term.open(containerRef.current);
    fit.fit();
    const unfollowTheme = followTerminalTheme(term);

    // Map Ctrl/Cmd+C (copy selection) and Ctrl/Cmd+V (paste) onto the system
    // clipboard so the usual keyboard shortcuts work alongside the right-click
    // menu. Ctrl+C without a selection still falls through to the PTY as SIGINT.
    term.attachCustomKeyEventHandler(createClipboardKeyHandler(term));

    termRef.current = term;
    fitRef.current = fit;

    setStatus("connecting");
    setErrorText("");
    openedRef.current = false;
    let socket: WebSocket | null = null;
    const connect = () => {
      const ws = new WebSocket(buildWsUrl(term.cols, term.rows));
      socket = ws;
      ws.binaryType = "arraybuffer";
      wsRef.current = ws;

      ws.onopen = () => {
        openedRef.current = true;
        setStatus("open");
        // Clear any lingering message from a previous connection attempt so a
        // successful (re)connect never leaves a stale error on screen.
        setErrorText("");
        ws.send(JSON.stringify({ type: "resize", cols: term.cols, rows: term.rows }));
      };
      ws.onmessage = (ev) => {
        if (typeof ev.data === "string") {
          term.write(ev.data);
        } else {
          term.write(new Uint8Array(ev.data as ArrayBuffer));
        }
      };
      ws.onerror = () => {
        setStatus("error");
        setErrorText((prev) => prev || errorHint || "Connection error.");
      };
      ws.onclose = (ev) => {
        // A socket this component closed itself has no one left to tell.
        if (ev.code === 1000 && termRef.current === term) onEnded?.();
        setStatus("closed");
        const message = describeTerminalClose(ev.code, openedRef.current, errorHint, ev.reason);
        // The server's own reason replaces whatever onerror guessed; otherwise keep any
        // message onerror already set.
        if (ev.reason?.trim() && message) setErrorText(message);
        else if (message) setErrorText((prev) => prev || message);
      };
    };
    const connectTimer = deferConnect ? setTimeout(connect) : null;
    if (!deferConnect) connect();

    const dataDisposable = term.onData((data) => {
      if (socket?.readyState === WebSocket.OPEN) {
        socket.send(new TextEncoder().encode(data));
      }
    });

    let resizeTimer: ReturnType<typeof setTimeout> | null = null;
    const handleResize = () => {
      if (resizeTimer) clearTimeout(resizeTimer);
      resizeTimer = setTimeout(() => {
        try {
          fit.fit();
          if (socket?.readyState === WebSocket.OPEN) {
            socket.send(JSON.stringify({ type: "resize", cols: term.cols, rows: term.rows }));
          }
        } catch {
          /* ignore fit errors when panel is unmounted */
        }
      }, 100);
    };
    window.addEventListener("resize", handleResize);
    const ro = new ResizeObserver(handleResize);
    ro.observe(containerRef.current);

    term.focus();

    return () => {
      window.removeEventListener("resize", handleResize);
      ro.disconnect();
      dataDisposable.dispose();
      unfollowTheme();
      if (connectTimer !== null) clearTimeout(connectTimer);
      try {
        socket?.close(1000, "client closed");
      } catch {
        /* noop */
      }
      try {
        term.dispose();
      } catch {
        /* noop */
      }
      termRef.current = null;
      wsRef.current = null;
      fitRef.current = null;
    };
    // Only restart the session when the connection identity changes. The
    // builder/hint props are read once at mount; updating them mid-session
    // wouldn't have a defined meaning.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [connectionKey]);

  const inner = (
    <>
      <div className="pt-header">
        <div className="pt-title">
          <span className="pt-name">{title}</span>
          <span className={`pt-status pt-status-${status}`}>
            {status === "connecting"
              ? "Connecting…"
              : status === "open"
                ? "Connected"
                : status === "closed"
                  ? "Closed"
                  : "Error"}
          </span>
        </div>
        <button className="btn btn-secondary btn-small" onClick={onClose}>
          Close
        </button>
      </div>
      {note && <p className="pt-note">{note}</p>}
      <div className="pt-body">
        {/* xterm counts its rows from this element's height, so the padding stays outside it. */}
        <div className="pt-screen" ref={containerRef} />
      </div>
      {errorText && <div className="pt-error">{errorText}</div>}
    </>
  );

  const styles = (
    <style>{`
        .pt-embedded {
          width: 100%;
          height: 100%;
          display: flex;
          flex-direction: column;
          overflow: hidden;
        }
        .pt-modal {
          background-color: var(--terminal-bg);
          border-radius: 0.5rem;
          border: 1px solid var(--border);
          width: 90vw;
          height: 80vh;
          display: flex;
          flex-direction: column;
          overflow: hidden;
        }
        .pt-header {
          display: flex;
          justify-content: space-between;
          align-items: center;
          padding: 0.5rem 0.75rem;
          border-bottom: 1px solid var(--border);
          background-color: var(--surface);
        }
        .pt-title {
          display: flex;
          align-items: center;
          gap: 0.5rem;
          color: var(--text);
          font-size: 0.85rem;
        }
        .pt-name { font-weight: 600; }
        .pt-note {
          margin: 0;
          padding: 0.375rem 0.75rem;
          font-size: 0.75rem;
          line-height: 1.4;
          color: var(--text-2);
          border-bottom: 1px solid var(--border);
        }
        .pt-status {
          font-size: 0.7rem;
          padding: 0.125rem 0.375rem;
          border-radius: 0.25rem;
          background-color: var(--surface-3);
          color: var(--text-2);
        }
        .pt-status-open { background-color: var(--success-soft); color: var(--success-text); }
        .pt-status-error, .pt-status-closed { background-color: var(--danger-soft); color: var(--danger-text); }
        .pt-body {
          flex: 1;
          min-height: 0;
          display: flex;
          flex-direction: column;
          padding: 0.5rem;
          overflow: hidden;
        }
        .pt-screen {
          flex: 1;
          min-height: 0;
          overflow: hidden;
        }
        .pt-body .xterm,
        .pt-body .xterm-viewport,
        .pt-body .xterm-screen {
          width: 100% !important;
          height: 100% !important;
        }
        /* xterm paints it black, which would show in what is left below the last whole row. */
        .pt-body .xterm .xterm-viewport { background-color: var(--terminal-bg); }
        .pt-error {
          padding: 0.5rem 0.75rem;
          background-color: var(--danger-soft);
          color: var(--danger-text);
          font-size: 0.75rem;
          border-top: 1px solid var(--danger-border);
        }
      `}</style>
  );

  if (embedded) {
    return (
      <div
        className="pt-embedded"
        role="group"
        aria-label={ariaLabel ?? `Interactive terminal for ${title}`}
      >
        {inner}
        {styles}
      </div>
    );
  }

  return (
    <div className="modal-overlay" onMouseDown={onClose}>
      <div
        className="pt-modal"
        onMouseDown={(e) => e.stopPropagation()}
        role="dialog"
        aria-modal="true"
        aria-label={ariaLabel ?? `Interactive terminal for ${title}`}
      >
        {inner}
      </div>
      {styles}
    </div>
  );
}
