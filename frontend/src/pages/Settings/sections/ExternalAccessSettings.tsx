import { useCallback, useEffect, useRef, useState } from "react";
import { Link } from "react-router";
import { ROUTES } from "../../../utils/constants";
import { externalGrantService } from "../../../services/externalGrants";
import { workItemService } from "../../../services/auth";
import ConfirmModal from "../../../components/ConfirmModal";
import ActorPermissionsPanel from "../../../components/permissions/ActorPermissionsPanel";
import { addedItem } from "../../../components/permissions/WorkItemPicker";
import {
  actorDetails,
  actorSummary,
  changedActorParts,
  GRANT_PERMISSIONS,
  GRANT_PRESETS,
  mergedListChange,
  sameActorPermissions,
  saveErrorText,
  withSaveError,
  type ListChange,
  type SaveErrors,
} from "../../../utils/actorPermissions";
import type {
  ActorPermissions,
  ActorPermissionsView,
  ChatListedItem,
  ExternalAgentGrant,
  ExternalAgentGrantDetail,
  ExternalGrantRequest,
  IssuedExternalAgentGrant,
  WorkItem,
} from "../../../types";
import { errorMessage } from "../../../utils/errorMessage";
import {
  agentApiUrl,
  buildAccessInstructions,
  discoveryUrl,
  formatTimeLeft,
  mcpUrl,
} from "../../../utils/externalAccess";
import { formatRelativeTime } from "../../../utils/relativeTime";
import { SettingRow } from "../controls";

const LIFETIMES = [
  { minutes: 60, label: "1 hour" },
  { minutes: 480, label: "8 hours" },
  { minutes: 1440, label: "24 hours" },
  { minutes: 10080, label: "7 days" },
] as const;

const REFRESH_MS = 15_000;

/** Where a human decides what the grant proposed; null when the kind or its target is not known. */
function requestLink(proposal: ExternalGrantRequest): string | null {
  if (proposal.kind === "globalVariable") return ROUTES.GLOBAL_VARIABLES;
  if (!proposal.target) return null;
  switch (proposal.kind) {
    case "workItemEdit":
    case "workItemDelete":
    case "answerRun":
    case "issueComment":
    case "merge":
    case "openPr":
    case "prComment":
    case "controlRun":
      return `/taskboard/${encodeURIComponent(proposal.target)}`;
    case "loopTemplate":
      return `/loop-editor/${encodeURIComponent(proposal.target)}`;
    default:
      return null;
  }
}

function CopyButton({ text, label }: { text: string; label: string }) {
  const [copied, setCopied] = useState(false);
  const copy = async () => {
    await navigator.clipboard.writeText(text);
    setCopied(true);
    window.setTimeout(() => setCopied(false), 2000);
  };
  return (
    <button
      type="button"
      className="btn btn-sm btn-secondary"
      onClick={() => void copy()}
      aria-label={`Copy ${label}`}
    >
      {copied ? "Copied" : "Copy"}
    </button>
  );
}

function AccessField({ label, value }: { label: string; value: string }) {
  return (
    <SettingRow label={label}>
      <code className="external-access-value">{value}</code>
      <CopyButton text={value} label={label} />
    </SettingRow>
  );
}

/** Shown once, right after creation or renewal: the only time the token exists in readable form. */
function IssuedAccess({
  issued,
  baseUrl,
  onDone,
}: {
  issued: IssuedExternalAgentGrant;
  baseUrl: string;
  onDone: () => void;
}) {
  const { grant, token } = issued;
  const instructions = buildAccessInstructions({
    baseUrl,
    token,
    expiresAt: grant.expiresAt,
    permissions: grant.permissions,
  });
  return (
    <section className="settings-card" aria-label="New access">
      <div className="settings-card-header">
        <h3 className="settings-card-title">Access for {grant.name}</h3>
        <button type="button" className="btn btn-sm btn-ghost" onClick={onDone}>
          Done
        </button>
      </div>
      <p className="settings-card-note">
        Copy this now: the token is shown once and cannot be read again. Paste it into the AI
        session you are sharing access with.
      </p>
      <AccessField label="Base URL" value={baseUrl} />
      <AccessField label="Token" value={token} />
      <AccessField label="MCP endpoint" value={mcpUrl(baseUrl)} />
      <AccessField label="REST API" value={agentApiUrl(baseUrl)} />
      <AccessField label="Docs (no token needed)" value={discoveryUrl(baseUrl)} />
      <SettingRow label="Instructions for the AI">
        <textarea
          className="settings-input external-access-instructions"
          readOnly
          rows={9}
          value={instructions}
          aria-label="Instructions for the AI"
        />
      </SettingRow>
      <div className="external-access-actions">
        <CopyButton text={instructions} label="everything" />
      </div>
    </section>
  );
}

/** The panel a grant is created, renewed or edited with, with the presets that fill it in. */
function GrantPermissionsForm({
  value,
  onChange,
  disabled,
  items,
  onAddItem,
  onRemoveItem,
  selectedNote,
}: {
  value: ActorPermissions;
  onChange: (value: ActorPermissions) => void;
  disabled?: boolean;
  items?: ChatListedItem[];
  onAddItem?: (item: WorkItem) => void;
  onRemoveItem?: (workItemId: string) => void;
  selectedNote?: string;
}) {
  return (
    <div>
      <div className="external-grant-presets" role="group" aria-label="Presets">
        <span className="external-grant-presets-label">
          Start from a preset. It fills in the switches below.
        </span>
        {GRANT_PRESETS.map((preset) => (
          <button
            key={preset.label}
            type="button"
            className="btn btn-sm btn-secondary"
            disabled={disabled}
            onClick={() => onChange(preset.permissions)}
          >
            {preset.label}
          </button>
        ))}
      </div>
      <ActorPermissionsPanel
        value={value}
        onChange={onChange}
        disabled={disabled}
        items={items}
        onAddItem={onAddItem}
        onRemoveItem={onRemoveItem}
        selectedNote={selectedNote}
      />
    </div>
  );
}

function RequestSummary({ request }: { request: ExternalGrantRequest }) {
  const to = requestLink(request);
  return to ? <Link to={to}>{request.summary}</Link> : <span>{request.summary}</span>;
}

function GrantDetail({ detail, now }: { detail: ExternalAgentGrantDetail; now: number }) {
  return (
    <div className="external-grant-detail">
      <h4>Pending requests</h4>
      {detail.pendingRequests.length === 0 ? (
        <p className="settings-row-help">None waiting for a decision.</p>
      ) : (
        <ul className="external-grant-list">
          {detail.pendingRequests.map((p) => (
            <li key={`${p.kind}-${p.id}`}>
              <RequestSummary request={p} />
              {p.rationale && <div className="settings-row-help">{p.rationale}</div>}
              <div className="settings-row-help">{formatRelativeTime(p.createdAt, now)}</div>
            </li>
          ))}
        </ul>
      )}
      <h4>Recent activity</h4>
      {detail.activity.length === 0 ? (
        <p className="settings-row-help">Nothing yet.</p>
      ) : (
        <ul className="external-grant-list">
          {detail.activity.map((a) => (
            <li key={`${a.at}-${a.method}-${a.path}`}>
              <code>
                {a.method} {a.path}
              </code>{" "}
              <span className={a.statusCode >= 400 ? "external-grant-bad" : undefined}>
                {a.statusCode}
              </span>
              <span className="settings-row-help">
                {" "}
                {formatRelativeTime(a.at, now)}
                {a.from ? ` · ${a.from}` : ""}
              </span>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

/** Asks for the new lifetime and permissions; the grant keeps its name, items and history. */
function RenewDialog({
  grant,
  busy,
  onConfirm,
  onCancel,
}: {
  grant: ExternalAgentGrant;
  busy: boolean;
  onConfirm: (lifetimeMinutes: number, permissions: ActorPermissions) => void;
  onCancel: () => void;
}) {
  const [lifetime, setLifetime] = useState<number>(LIFETIMES[1].minutes);
  const [permissions, setPermissions] = useState<ActorPermissions>(grant.permissions);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onCancel();
    };
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [onCancel]);

  return (
    <div className="modal-overlay" onMouseDown={onCancel}>
      <div
        className="modal-content confirm-modal-content"
        onMouseDown={(e) => e.stopPropagation()}
        role="dialog"
        aria-modal="true"
        aria-label={`Renew ${grant.name}`}
      >
        <div className="modal-header">
          <h2>Renew {grant.name}</h2>
        </div>
        <div className="modal-body">
          <p>
            This issues a new token. The previous token stops working immediately. The name and the
            work items this access created stay linked to it.
          </p>
          <SettingRow label="Lasts" htmlFor="external-grant-renew-lifetime">
            <select
              id="external-grant-renew-lifetime"
              className="settings-input"
              value={lifetime}
              onChange={(e) => setLifetime(Number(e.target.value))}
            >
              {LIFETIMES.map((l) => (
                <option key={l.minutes} value={l.minutes}>
                  {l.label}
                </option>
              ))}
            </select>
          </SettingRow>
          <GrantPermissionsForm
            value={permissions}
            onChange={setPermissions}
            selectedNote="Change the selected list in the grant's details."
          />
        </div>
        <div className="modal-footer">
          <button type="button" className="btn btn-secondary" onClick={onCancel}>
            Cancel
          </button>
          <button
            type="button"
            className="btn btn-primary"
            disabled={busy}
            onClick={() => onConfirm(lifetime, permissions)}
          >
            Renew and show new token
          </button>
        </div>
      </div>
    </div>
  );
}

type Held = { permissions: ActorPermissions; items: ChatListedItem[] };

/** The held list with one item's details filled in. */
function listed(
  held: Held | undefined,
  workItemId: string,
  details: Partial<ChatListedItem>,
): Held | undefined {
  return (
    held && {
      ...held,
      items: held.items.map((i) => (i.workItemId === workItemId ? { ...i, ...details } : i)),
    }
  );
}

/** One save of a grant's permissions: the parts that changed and the ids added to or taken off its list. */
interface GrantChange extends ListChange {
  permissions: Partial<ActorPermissions>;
}

/** Two changes made one after the other as one: the later choice wins, an id added then removed is not sent. */
function mergedChange(first: GrantChange | null, next: GrantChange): GrantChange {
  if (!first) return next;
  return {
    permissions: { ...first.permissions, ...next.permissions },
    ...mergedListChange(first, next),
  };
}

/** The switches a change touches: each permission it names, and "selected" for the selected list. */
function keysOfChange(change: GrantChange): string[] {
  const keys = Object.keys(change.permissions);
  if (change.add.length > 0 || change.remove.length > 0) keys.push("selected");
  return keys;
}

function GrantRow({
  grant,
  now,
  onRevoke,
  onRenew,
  onChanged,
}: {
  grant: ExternalAgentGrant;
  now: number;
  onRevoke: (grant: ExternalAgentGrant) => void;
  onRenew: (grant: ExternalAgentGrant) => void;
  onChanged: () => void;
}) {
  const [open, setOpen] = useState(false);
  const [detail, setDetail] = useState<ExternalAgentGrantDetail | null>(null);
  // Why loading failed: the poll clears it when a load succeeds.
  const [error, setError] = useState<string | null>(null);
  // Why a save failed: kept until dismissed or the same switch is saved, so the poll and a save of another switch leave
  // it. A list change that was already waiting when a list save failed leaves it too.
  const [saveErrors, setSaveErrors] = useState<SaveErrors>({});
  const [held, setHeld] = useState<Held>();

  /** Reads what the grant holds; the items keep what is known of them and the rest are looked up. */
  const readHeld = useCallback((view: ActorPermissionsView) => {
    confirmed.current = view;
    setHeld((prev) => ({
      permissions: view.permissions,
      items: view.selectedWorkItemIds.map(
        (workItemId) =>
          prev?.items.find((i) => i.workItemId === workItemId) ?? {
            workItemId,
            title: null,
            status: null,
            gone: false,
          },
      ),
    }));
    for (const workItemId of view.selectedWorkItemIds) {
      workItemService.getById(workItemId).then(
        (item) =>
          setHeld((prev) => listed(prev, workItemId, { title: item.title, status: item.status })),
        (err: { status?: number }) => {
          if (err?.status === 404) {
            setHeld(
              (prev) =>
                prev && { ...prev, items: prev.items.filter((i) => i.workItemId !== workItemId) },
            );
          }
        },
      );
    }
  }, []);

  // What the grant held when last read, which a save that fails and cannot be read back falls back to.
  const confirmed = useRef<ActorPermissionsView | undefined>(undefined);

  // A change made while a save is in flight waits here, and is sent when that one returns.
  const inFlight = useRef(false);
  const queued = useRef<GrantChange | null>(null);

  const change = async (next: GrantChange) => {
    if (inFlight.current) {
      queued.current = mergedChange(queued.current, next);
      return;
    }
    inFlight.current = true;
    // The switches of the save that failed while the current change was waiting.
    let failedAhead = new Set<string>();
    for (let current: GrantChange | null = next; current; current = queued.current) {
      queued.current = null;
      const ahead = failedAhead;
      failedAhead = new Set();
      try {
        const view = await externalGrantService.setPermissions(
          grant.id,
          current.permissions,
          current.add,
          current.remove,
        );
        confirmed.current = view;
        if (!queued.current) readHeld(view);
        const saved = keysOfChange(current).filter(
          (key) => !(key === "selected" && ahead.has(key)),
        );
        setSaveErrors((held) => {
          const next = { ...held };
          for (const key of saved) delete next[key];
          return next;
        });
        onChanged();
      } catch (err) {
        const keys = keysOfChange(current);
        const failed = errorMessage(err, "Failed to change the grant's permissions.");
        setSaveErrors((held) => withSaveError(held, keys, failed, ahead));
        // A waiting change is still sent; what the server holds is shown once it has ended.
        if (queued.current) {
          failedAhead = new Set(keys);
          continue;
        }
        try {
          readHeld(await externalGrantService.getPermissions(grant.id));
        } catch {
          if (confirmed.current) readHeld(confirmed.current);
          const message = `${failed} The grant could not be read back, so the last saved settings are shown.`;
          setSaveErrors((held) => {
            const next = { ...held };
            for (const key of keys)
              next[key] = [...(held[key] ?? []).filter((m) => m !== failed), message];
            return next;
          });
        }
      }
    }
    inFlight.current = false;
  };

  useEffect(() => {
    if (!open) return;
    externalGrantService
      .getPermissions(grant.id)
      .then(readHeld)
      .catch((err) => setError(errorMessage(err, "Failed to load the grant's permissions.")));
  }, [open, grant.id, grant.expiresAt, readHeld]);

  const load = useCallback(async () => {
    try {
      setDetail(await externalGrantService.get(grant.id));
      setError(null);
    } catch (err) {
      setError(errorMessage(err, "Failed to load the grant's details."));
    }
  }, [grant.id]);

  useEffect(() => {
    if (!open) return;
    void load();
    const timer = window.setInterval(() => void load(), REFRESH_MS);
    return () => window.clearInterval(timer);
  }, [open, load]);

  const live = grant.status === "active";
  return (
    <li className="external-grant">
      <div className="external-grant-head">
        <div>
          <span className="settings-row-label">{grant.name}</span>
          <span className={`settings-badge external-grant-${grant.status}`}>{grant.status}</span>
          <span className="settings-badge" title={actorDetails(grant.permissions)}>
            {actorSummary(grant.permissions)}
          </span>
          <div className="settings-row-help">
            {live
              ? formatTimeLeft(grant.expiresAt, now)
              : grant.status === "revoked"
                ? `Revoked ${formatRelativeTime(grant.revokedAt ?? grant.expiresAt, now)}`
                : `Expired ${formatRelativeTime(grant.expiresAt, now)}`}
            {" · "}
            {grant.lastUsedAt
              ? `last used ${formatRelativeTime(grant.lastUsedAt, now)}${grant.lastUsedFrom ? ` from ${grant.lastUsedFrom}` : ""}`
              : "never used"}
          </div>
        </div>
        <div className="external-grant-buttons">
          <button
            type="button"
            className="btn btn-sm btn-ghost"
            aria-expanded={open}
            onClick={() => setOpen((v) => !v)}
          >
            {open ? "Hide details" : "Details"}
          </button>
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            onClick={() => onRenew(grant)}
            aria-label={`Renew ${grant.name}`}
          >
            Renew / new token
          </button>
          {live && (
            <button
              type="button"
              className="btn btn-sm btn-secondary"
              onClick={() => onRevoke(grant)}
              aria-label={`Revoke ${grant.name}`}
            >
              Revoke
            </button>
          )}
        </div>
      </div>
      {open && error && <div className="settings-error">{error}</div>}
      {open && Object.keys(saveErrors).length > 0 && (
        <div className="settings-error" role="alert">
          {saveErrorText(saveErrors)}{" "}
          <button type="button" className="btn btn-sm btn-ghost" onClick={() => setSaveErrors({})}>
            Dismiss
          </button>
        </div>
      )}
      {open && held && (
        <div className="external-grant-detail">
          <h4>Permissions</h4>
          <GrantPermissionsForm
            value={held.permissions}
            disabled={!live}
            onChange={(next) => {
              const permissions = changedActorParts(held.permissions, next);
              setHeld({ ...held, permissions: next });
              void change({ permissions, add: [], remove: [] });
            }}
            items={held.items}
            onAddItem={(item) => {
              setHeld({ permissions: held.permissions, items: addedItem(held.items, item) });
              void change({ permissions: {}, add: [item.id], remove: [] });
            }}
            onRemoveItem={(id) => void change({ permissions: {}, add: [], remove: [id] })}
          />
        </div>
      )}
      {open && detail && <GrantDetail detail={detail} now={now} />}
    </li>
  );
}

/** Where the operator hands an AI session outside ILD temporary access to the agent API and MCP. */
export default function ExternalAccessSettings() {
  const [name, setName] = useState("");
  const [lifetime, setLifetime] = useState<number>(LIFETIMES[1].minutes);
  const [permissions, setPermissions] = useState<ActorPermissions>(GRANT_PERMISSIONS);
  const [selectedItems, setSelectedItems] = useState<ChatListedItem[]>([]);
  const [revoking, setRevoking] = useState<ExternalAgentGrant | null>(null);
  const [grants, setGrants] = useState<ExternalAgentGrant[]>([]);
  const [issued, setIssued] = useState<IssuedExternalAgentGrant | null>(null);
  // Why loading failed: the poll clears it when a load succeeds.
  const [loadError, setLoadError] = useState<string | null>(null);
  // Why an action failed: kept until the next action or until dismissed.
  const [actionError, setActionError] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);
  const [renewing, setRenewing] = useState<ExternalAgentGrant | null>(null);
  const [renewBusy, setRenewBusy] = useState(false);
  const [now, setNow] = useState(() => Date.now());
  const baseUrl = window.location.origin;

  const refresh = useCallback(async () => {
    try {
      setGrants(await externalGrantService.list());
      setLoadError(null);
    } catch (err) {
      setLoadError(errorMessage(err, "Failed to load the access grants."));
    }
  }, []);

  useEffect(() => {
    void refresh();
    const timer = window.setInterval(() => {
      setNow(Date.now());
      void refresh();
    }, REFRESH_MS);
    return () => window.clearInterval(timer);
  }, [refresh]);

  const create = async () => {
    setCreating(true);
    setActionError(null);
    try {
      const created = await externalGrantService.create(name.trim(), lifetime, permissions);
      setIssued(created);
      setName("");
      await refresh();
      if (permissions.scope === "selected" && selectedItems.length > 0) {
        try {
          await externalGrantService.setPermissions(
            created.grant.id,
            {},
            selectedItems.map((i) => i.workItemId),
          );
        } catch (err) {
          setActionError(
            `The access was created, but its selected list was not saved (${errorMessage(err, "unknown error")}). Add the items in the grant's details.`,
          );
        }
      }
      setPermissions(GRANT_PERMISSIONS);
      setSelectedItems([]);
    } catch (err) {
      setActionError(errorMessage(err, "Failed to create the access."));
    } finally {
      setCreating(false);
    }
  };

  const renew = async (lifetimeMinutes: number, newPermissions: ActorPermissions) => {
    if (!renewing) return;
    setRenewBusy(true);
    setActionError(null);
    try {
      setIssued(
        await externalGrantService.renew(renewing.id, {
          lifetimeMinutes,
          permissions: sameActorPermissions(newPermissions, renewing.permissions)
            ? undefined
            : newPermissions,
        }),
      );
      setRenewing(null);
      await refresh();
    } catch (err) {
      setRenewing(null);
      setActionError(errorMessage(err, "Failed to renew the access."));
    } finally {
      setRenewBusy(false);
    }
  };

  const revoke = async (grant: ExternalAgentGrant) => {
    setRevoking(null);
    setActionError(null);
    try {
      await externalGrantService.revoke(grant.id);
      await refresh();
    } catch (err) {
      setActionError(errorMessage(err, "Failed to revoke the access."));
    }
  };

  const revokeAll = async () => {
    setActionError(null);
    try {
      await externalGrantService.revokeAll();
      await refresh();
    } catch (err) {
      setActionError(errorMessage(err, "Failed to revoke the access."));
    }
  };

  const anyLive = grants.some((g) => g.status === "active");

  return (
    <>
      <div className="settings-pane-header">
        <h2>Share access with an AI</h2>
        <p>
          Give an AI session running somewhere else temporary access to ILD&apos;s agent API and
          MCP. What it may do is set per permission: Allow, Ask (you approve or reject each request)
          or Off, on the work items you choose.
        </p>
      </div>

      {loadError && <div className="settings-error">{loadError}</div>}
      {actionError && (
        <div className="settings-error" role="alert">
          {actionError}{" "}
          <button
            type="button"
            className="btn btn-sm btn-ghost"
            onClick={() => setActionError(null)}
          >
            Dismiss
          </button>
        </div>
      )}

      {issued && <IssuedAccess issued={issued} baseUrl={baseUrl} onDone={() => setIssued(null)} />}

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">New access</h3>
        </div>
        <SettingRow label="Name" help="Which AI session this is for." htmlFor="external-grant-name">
          <input
            id="external-grant-name"
            className="settings-input"
            type="text"
            value={name}
            maxLength={200}
            placeholder="e.g. Claude Code on my laptop"
            onChange={(e) => setName(e.target.value)}
          />
        </SettingRow>
        <SettingRow
          label="Lasts"
          help="Then it stops working on its own. No access lasts longer than 7 days."
          htmlFor="external-grant-lifetime"
        >
          <select
            id="external-grant-lifetime"
            className="settings-input"
            value={lifetime}
            onChange={(e) => setLifetime(Number(e.target.value))}
          >
            {LIFETIMES.map((l) => (
              <option key={l.minutes} value={l.minutes}>
                {l.label}
              </option>
            ))}
          </select>
        </SettingRow>
        <SettingRow
          label="Permissions"
          help="What the AI may do. Everything is off until you pick."
        >
          <GrantPermissionsForm
            value={permissions}
            onChange={setPermissions}
            disabled={creating}
            items={selectedItems}
            onAddItem={(item) => setSelectedItems((prev) => addedItem(prev, item))}
            onRemoveItem={(id) =>
              setSelectedItems((prev) => prev.filter((i) => i.workItemId !== id))
            }
          />
        </SettingRow>
        <div className="external-access-actions">
          <button
            type="button"
            className="btn btn-primary"
            disabled={creating || name.trim() === ""}
            onClick={() => void create()}
          >
            Create access
          </button>
        </div>
      </section>

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Access you have shared</h3>
          <button
            type="button"
            className="btn btn-sm btn-secondary"
            disabled={!anyLive}
            onClick={() => void revokeAll()}
          >
            Revoke all
          </button>
        </div>
        {grants.length === 0 ? (
          <p className="settings-card-note">Nothing shared right now.</p>
        ) : (
          <ul className="external-grant-list">
            {grants.map((g) => (
              <GrantRow
                key={g.id}
                grant={g}
                now={now}
                onRevoke={setRevoking}
                onRenew={setRenewing}
                onChanged={() => void refresh()}
              />
            ))}
          </ul>
        )}
      </section>

      <ConfirmModal
        isOpen={revoking !== null}
        title={`Revoke ${revoking?.name ?? ""}`}
        message="Its token stops working at once. The work items it created stay, and its pending requests stay decidable. You can renew it within 7 days."
        confirmText="Revoke"
        onConfirm={() => revoking && void revoke(revoking)}
        onCancel={() => setRevoking(null)}
      />

      {renewing && (
        <RenewDialog
          grant={renewing}
          busy={renewBusy}
          onConfirm={(minutes, next) => void renew(minutes, next)}
          onCancel={() => setRenewing(null)}
        />
      )}
    </>
  );
}
