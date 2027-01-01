import { useCallback, useEffect, useRef, useState } from "react";
import { useLocation } from "react-router";
import ConfirmModal from "../../../components/ConfirmModal";
import { managedAgentService } from "../../../services/auth";
import type { ApiError, ManagedAgentStatus, StoreInventoryItem } from "../../../types";
import { formatBytes } from "../../../utils/attachments";
import { formatRelativeTime } from "../../../utils/relativeTime";

const POLL_MS = 3000;

type Busy = "update" | "rollback";

interface ActionError {
  message: string;
  /** For a failed update, the version it was to replace: another one there means it got through after all. */
  replacing?: string | null;
}

export const storedSize = (bytes: number | null) =>
  bytes === null ? "size not measured yet" : formatBytes(bytes);

/** A date without its year, unless that is another one than this. */
const day = (time: number) => {
  const date = new Date(time);
  return date.toLocaleDateString(undefined, {
    day: "numeric",
    month: "short",
    year: date.getFullYear() === new Date().getFullYear() ? undefined : "numeric",
  });
};

/**
 * When ILD removes the row by itself and from when Clean up now can, or null for a row in use: one
 * nothing has replaced and that a clean-up by hand still keeps.
 */
function removal({ replaced, removedAt, cleanUpFrom }: StoreInventoryItem): string | null {
  if (!cleanUpFrom) return null;
  const now = Date.now();
  const manual = Date.parse(cleanUpFrom);
  const cleanable = manual <= now;
  if (!replaced && !cleanable) return null;
  if (!removedAt) {
    return `Removed only with Clean up now${cleanable ? "" : `, from ${day(manual)}`}.`;
  }
  const automatic = Date.parse(removedAt);
  const when = automatic <= now ? "at the next daily clean-up" : `about ${day(automatic)}`;
  const sooner = manual < automatic || automatic <= now;
  const byHand = !sooner
    ? ""
    : cleanable
      ? ", or now with Clean up now"
      : `, or with Clean up now from ${day(manual)}`;
  return `Removed by itself ${when}${byHand}.`;
}

/** One thing the store holds: its version, the space it takes, when it was last used and when it goes. */
export function StoredItem({
  item,
  name = item.name,
  children,
}: {
  item: StoreInventoryItem;
  name?: string;
  children?: React.ReactNode;
}) {
  const goes = removal(item);
  return (
    <li className="tool-item">
      <div className="tool-head">
        <span className="tool-name">{name}</span>
        <span className="tool-version">{item.version}</span>
      </div>
      {children}
      <div className="tool-detail">
        {storedSize(item.bytes)}
        {!goes && item.askedAt && ` · last used ${formatRelativeTime(item.askedAt, Date.now())}`}
      </div>
      {goes && (
        <div className="tool-detail">
          {item.askedAt ? `Last used ${day(Date.parse(item.askedAt))}.` : "Replaced."} {goes}
        </div>
      )}
    </li>
  );
}

const storedKey = (item: StoreInventoryItem) => `${item.name} ${item.version} ${item.askedAt}`;

const isInstalled = (agent: ManagedAgentStatus) => agent.installedVersion != null;

const formatDate = (iso: string) => new Date(iso).toLocaleDateString();

/** The lines under an installed agent's name saying where it stands. */
function statusLines(agent: ManagedAgentStatus): string[] {
  if (!isInstalled(agent)) return [];
  const lines: string[] = [];
  if (agent.heldVersion) {
    lines.push(
      `Held at ${agent.installedVersion} after rollback; skipping ${agent.heldVersion} until a newer version`,
    );
  }
  if (agent.autoInstallVersion && agent.autoInstallAfter) {
    lines.push(
      new Date(agent.autoInstallAfter).getTime() > Date.now()
        ? `${agent.autoInstallVersion} will install automatically after ${formatDate(agent.autoInstallAfter)}`
        : `${agent.autoInstallVersion} will install automatically at the next check`,
    );
  }
  // Without a latest version there is nothing to compare with, so nothing is claimed.
  if (lines.length === 0 && agent.latestVersion) {
    lines.push(agent.updateAvailable ? `${agent.latestVersion} is available` : "Up to date");
  }
  return lines;
}

interface AgentVersionsProps {
  /** What the toolchain store holds of the agents and of what runs them. */
  stored: StoreInventoryItem[];
  /** Whether the page above has its height, so that a link here lands where it should. */
  settled: boolean;
  /** The agents' settings, shown above the list. */
  children?: React.ReactNode;
}

/**
 * The coding agents ILD installs: what is installed, what happens to it next, and the two things
 * a person can do about it.
 */
export default function AgentVersions({ stored, settled, children }: AgentVersionsProps) {
  const [agents, setAgents] = useState<ManagedAgentStatus[] | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [reads, setReads] = useState(0);
  // Keyed by agent key: each action owns its own entry, so several can run at once.
  const [busy, setBusy] = useState<Record<string, Busy>>({});
  const [errors, setErrors] = useState<Record<string, ActionError>>({});
  const [confirming, setConfirming] = useState<ManagedAgentStatus | null>(null);
  // Only the newest read counts, and it does not overwrite the row of an agent whose action is
  // running, or finished after the read began and so already holds the action's result.
  const readSeq = useRef(0);
  const clock = useRef(0);
  const acting = useRef(new Set<string>());
  const actionDoneAt = useRef<Record<string, number>>({});
  const card = useRef<HTMLElement>(null);
  const movedOn = useRef(false);
  const { hash } = useLocation();

  const load = useCallback(async () => {
    const seq = ++readSeq.current;
    const startedAt = ++clock.current;
    try {
      const result = await managedAgentService.getAll();
      if (seq !== readSeq.current) return;
      setAgents((prev) =>
        (result ?? []).map((fresh) =>
          acting.current.has(fresh.key) || (actionDoneAt.current[fresh.key] ?? 0) > startedAt
            ? (prev?.find((a) => a.key === fresh.key) ?? fresh)
            : fresh,
        ),
      );
      setLoadError(null);
      setErrors((prev) => {
        const next = { ...prev };
        for (const fresh of result ?? []) {
          const replacing = next[fresh.key]?.replacing;
          if (replacing === undefined) continue;
          if (fresh.installedVersion != null && fresh.installedVersion !== replacing)
            delete next[fresh.key];
        }
        return next;
      });
    } catch (error) {
      console.error("Failed to load coding agents:", error);
      if (seq !== readSeq.current) return;
      setLoadError("Could not load the agent versions.");
    }
    setReads((n) => n + 1);
  }, []);

  useEffect(() => {
    void load();
  }, [load]);

  // Counted from the end of the last read: an interval would overtake a slow one every time.
  const installing = agents?.some((agent) => agent.installing) ?? false;
  useEffect(() => {
    if (!installing) return;
    const timer = setTimeout(() => void load(), POLL_MS);
    return () => clearTimeout(timer);
  }, [installing, reads, load]);

  useEffect(() => {
    if (hash !== "#agents") return;
    movedOn.current = false;
    const note = () => {
      movedOn.current = true;
    };
    const signs = ["wheel", "touchstart", "pointerdown", "keydown"];
    for (const sign of signs) window.addEventListener(sign, note, { passive: true });
    return () => {
      for (const sign of signs) window.removeEventListener(sign, note);
    };
  }, [hash]);

  // Again once the agents are in, as until then the page may be too short to scroll this far; never
  // once the person has moved on by themselves.
  const answered = agents !== null;
  useEffect(() => {
    if (settled && hash === "#agents" && !movedOn.current)
      card.current?.scrollIntoView?.({ block: "start" });
  }, [settled, answered, hash]);

  const run = async (
    agent: ManagedAgentStatus,
    kind: Busy,
    action: (key: string) => Promise<ManagedAgentStatus>,
    failure: string,
  ) => {
    acting.current.add(agent.key);
    setBusy((prev) => ({ ...prev, [agent.key]: kind }));
    setErrors((prev) => {
      const next = { ...prev };
      delete next[agent.key];
      return next;
    });
    try {
      const updated = await action(agent.key);
      actionDoneAt.current[agent.key] = ++clock.current;
      setAgents((prev) => (prev ?? []).map((a) => (a.key === updated.key ? updated : a)));
    } catch (error) {
      const failed: ActionError = {
        message: (error as ApiError)?.message ?? failure,
        replacing: kind === "update" ? agent.installedVersion : undefined,
      };
      setErrors((prev) => ({ ...prev, [agent.key]: failed }));
      // What the action was based on may be out of date; show what is there now.
      acting.current.delete(agent.key);
      void load();
    } finally {
      acting.current.delete(agent.key);
      setBusy((prev) => {
        const next = { ...prev };
        delete next[agent.key];
        return next;
      });
    }
  };

  const storedOf = (name: string) => stored.filter((item) => item.name === name);
  const others = stored.filter((item) => !agents?.some((a) => a.displayName === item.name));

  const renderAgent = (agent: ManagedAgentStatus) => {
    const working = busy[agent.key];
    const notInstalled = !agent.fromRunnerImage && !isInstalled(agent);
    const canUpdate = agent.updateAvailable;
    const installingNow = working === "update" || agent.installing;
    const locked = working !== undefined || agent.installing;
    const previous = agent.previousVersion ?? null;
    const held = storedOf(agent.displayName);
    const error = installingNow ? null : (errors[agent.key]?.message ?? agent.installError);
    const updateLabel = notInstalled
      ? canUpdate
        ? `Install ${agent.latestVersion}`
        : "Unavailable"
      : `Update to ${agent.latestVersion}`;
    const rollbackLabel = `Roll back to ${previous}`;
    return (
      <li key={agent.key} className="tool-item agent-item">
        <div className="tool-head">
          <span className="tool-name">{agent.displayName}</span>
          <span className="tool-version">
            {agent.fromRunnerImage
              ? "From the runner image"
              : notInstalled
                ? "Not installed"
                : `v${agent.installedVersion}`}
          </span>
        </div>
        {statusLines(agent).map((line) => (
          <div key={line} className="tool-detail">
            {line}
          </div>
        ))}
        {agent.error && <div className="tool-detail agent-warn">{agent.error}</div>}
        {held.length > 0 && (
          <ul
            className="tool-list agent-stored"
            aria-label={`${agent.displayName} in the toolchain store`}
          >
            {held.map((item) => (
              <StoredItem key={storedKey(item)} item={item} name="In the toolchain store" />
            ))}
          </ul>
        )}
        <div className="tool-actions">
          {(canUpdate || notInstalled || installingNow) && (
            <button
              type="button"
              className="btn btn-primary agent-action"
              data-idle={updateLabel}
              disabled={!canUpdate || locked}
              aria-busy={installingNow}
              onClick={() =>
                void run(agent, "update", managedAgentService.update, "Update failed.")
              }
            >
              {installingNow ? (notInstalled ? "Installing…" : "Updating…") : updateLabel}
            </button>
          )}
          {previous && (
            <button
              type="button"
              className="btn btn-secondary agent-action"
              data-idle={rollbackLabel}
              disabled={locked}
              aria-busy={working === "rollback"}
              onClick={() => setConfirming(agent)}
            >
              {working === "rollback" ? "Rolling back…" : rollbackLabel}
            </button>
          )}
        </div>
        {error && <div className="settings-error tool-error">{error}</div>}
      </li>
    );
  };

  return (
    <section className="settings-card agent-versions" id="agents" aria-label="Agents" ref={card}>
      <div className="settings-card-header">
        <h3 className="settings-card-title">Agents</h3>
      </div>
      <p className="settings-card-note">
        The coding agents behind your AI providers. Every run and chat gets all that are installed.
        Antigravity is only updated by hand.
      </p>
      {agents?.some((agent) => agent.fromRunnerImage) && (
        <p className="settings-card-note">
          The toolchain store is off (ILD_RUN_TOOLCHAINS), so runs use the agents in the runner
          image. There is nothing to install or update here.
        </p>
      )}
      {children}
      {loadError && <div className="settings-error">{loadError}</div>}
      {agents === null && !loadError && <p className="tool-detail">Loading…</p>}
      <ul className="tool-list" aria-label="Agents">
        {agents?.map(renderAgent)}
        {others.map((item) => (
          <StoredItem key={storedKey(item)} item={item} />
        ))}
      </ul>
      <ConfirmModal
        isOpen={confirming !== null}
        title={`Roll back ${confirming?.displayName ?? ""}?`}
        message={
          confirming
            ? `Switches to ${confirming.previousVersion} now, even while in use; runs already going keep their version. Automatic updates then skip ${confirming.installedVersion} and older until you update by hand or a newer version is out.`
            : ""
        }
        confirmText="Roll back"
        onCancel={() => setConfirming(null)}
        onConfirm={() => {
          const agent = confirming;
          setConfirming(null);
          if (agent)
            void run(
              agent,
              "rollback",
              (key) => managedAgentService.rollback(key, agent.previousVersion ?? ""),
              "Rollback failed.",
            );
        }}
      />
    </section>
  );
}
