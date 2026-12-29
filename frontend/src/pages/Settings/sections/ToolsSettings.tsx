import { useCallback, useEffect, useId, useRef, useState } from "react";
import { Link } from "react-router";
import ConfirmModal from "../../../components/ConfirmModal";
import { storeToolService } from "../../../services/auth";
import type { StoreInventoryItem, StoreTool, StoreToolKind, StoreToolList } from "../../../types";
import { formatBytes } from "../../../utils/attachments";
import { formatRelativeTime } from "../../../utils/relativeTime";
import { Segmented, SettingRow } from "../controls";

const POLL_MS = 3000;

function describeError(err: unknown, fallback: string): string {
  const message = (err as { message?: unknown } | null)?.message;
  return typeof message === "string" && message ? message : fallback;
}

const size = (bytes: number | null) =>
  bytes === null ? "size not measured yet" : formatBytes(bytes);

function stillKept({ count, bytes }: NonNullable<StoreTool["older"]>) {
  const space = bytes === null ? "" : ` (${formatBytes(bytes)})`;
  return count === 1
    ? `An older version is still in the store${space}. It goes once no run or chat uses it.`
    : `${count} older versions are still in the store${space}. They go once no run or chat uses them.`;
}

const isInstalling = (tool: StoreTool) => tool.state === "Queued" || tool.state === "Installing";

interface ToolFormProps {
  tool: StoreTool | null;
  onSaved: () => Promise<void>;
  onCancel: () => void;
}

/** Adds a tool, or edits one, whose kind and name stay: they name where it is mounted. */
function ToolForm({ tool, onSaved, onCancel }: ToolFormProps) {
  const field = useId();
  const [kind, setKind] = useState<StoreToolKind>(tool?.kind ?? "ByName");
  const [spec, setSpec] = useState(tool?.spec ?? "");
  const [name, setName] = useState(tool?.name ?? "");
  const [script, setScript] = useState(tool?.script ?? "");
  const [binFolder, setBinFolder] = useState(tool?.binFolder ?? "");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const form = useRef<HTMLElement>(null);

  // Focus also scrolls the form into view. Only as it opens: a change of kind leaves focus where it is.
  useEffect(() => {
    form.current?.querySelector<HTMLElement>("input:not(:disabled), textarea")?.focus();
  }, []);

  const save = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    const definition =
      kind === "ByName" ? { kind, spec } : { kind, name, script, binFolder: binFolder };
    try {
      if (tool) await storeToolService.update(tool.id, definition);
      else await storeToolService.create(definition);
      await onSaved();
    } catch (err) {
      setError(describeError(err, "Failed to save the tool."));
      setBusy(false);
    }
  };

  return (
    <section ref={form}>
      <div className="settings-card-header">
        <h3 className="settings-card-title">{tool ? `Edit ${tool.name}` : "New tool"}</h3>
      </div>
      {error && <div className="settings-error">{error}</div>}
      {!tool && (
        <SettingRow label="Kind">
          <Segmented
            label="Kind"
            value={kind}
            options={[
              { value: "ByName", label: "By name" },
              { value: "ByScript", label: "By script" },
            ]}
            onChange={setKind}
          />
        </SettingRow>
      )}
      {kind === "ByName" ? (
        <SettingRow
          label="Tool"
          htmlFor={`${field}-spec`}
          help="As mise.toml names it: terraform, android-sdk, npm:prettier@3."
        >
          <input
            id={`${field}-spec`}
            className="settings-input"
            value={spec}
            onChange={(e) => setSpec(e.target.value)}
            placeholder="terraform"
          />
        </SettingRow>
      ) : (
        <>
          <SettingRow
            label="Name"
            htmlFor={`${field}-name`}
            help="Names the folder the tool is mounted at."
          >
            <input
              id={`${field}-name`}
              className="settings-input"
              value={name}
              disabled={tool !== null}
              onChange={(e) => setName(e.target.value)}
              placeholder="chrome"
            />
          </SettingRow>
          <SettingRow
            label="Folder of the programs"
            htmlFor={`${field}-bin`}
            help="Inside the tool's folder; it goes on PATH. Empty for the folder itself."
          >
            <input
              id={`${field}-bin`}
              className="settings-input"
              value={binFolder}
              onChange={(e) => setBinFolder(e.target.value)}
              placeholder="bin"
            />
          </SettingRow>
          <label className="settings-row-label" htmlFor={`${field}-script`}>
            Install script
          </label>
          <p className="settings-row-help">
            Bash, run as a user without root. Install into $ILD_TOOL_DIR. Write the version to
            $ILD_TOOL_VERSION_FILE, and exit 200 when nothing is newer than
            $ILD_TOOL_INSTALLED_VERSION.
          </p>
          <textarea
            id={`${field}-script`}
            className="settings-input tool-script"
            rows={10}
            spellCheck={false}
            value={script}
            onChange={(e) => setScript(e.target.value)}
          />
        </>
      )}
      <div className="tool-actions">
        <button type="button" className="btn btn-secondary" onClick={onCancel}>
          Cancel
        </button>
        <button
          type="button"
          className="btn btn-primary"
          onClick={() => void save()}
          disabled={busy}
        >
          Save
        </button>
      </div>
    </section>
  );
}

interface ToolItemProps {
  tool: StoreTool;
  storeOn: boolean;
  /** One form at a time, so that opening another does not discard what was typed. */
  formOpen: boolean;
  onEdit: () => void;
  onInstall: () => Promise<void>;
  onRemove: () => Promise<void>;
}

function ToolItem({ tool, storeOn, formOpen, onEdit, onInstall, onRemove }: ToolItemProps) {
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const act = async (action: () => Promise<void>, fallback: string) => {
    setBusy(true);
    setError(null);
    try {
      await action();
    } catch (err) {
      setError(describeError(err, fallback));
    }
    setBusy(false);
  };

  const installing = isInstalling(tool);
  // With the store off nothing installs, so what waits for an install does not show as on its way.
  const state = !installing ? tool.state : storeOn ? "Installing" : "Not installed";

  return (
    <li className="tool-item">
      <div className="tool-head">
        <span className="tool-name">{tool.name}</span>
        <span className={`settings-badge tool-state-${state.toLowerCase().replace(" ", "-")}`}>
          {state}
        </span>
        {tool.version && <span className="tool-version">{tool.version}</span>}
      </div>
      <div className="tool-detail">
        {tool.spec ?? "Install script"} · <code>{tool.path}</code>
        {tool.installed && ` · ${size(tool.bytes)}`}
      </div>
      {storeOn && tool.installed && state !== "Installed" && (
        <div className="tool-detail">
          {tool.version ? `Version ${tool.version}` : "The installed version"} stays in use.
        </div>
      )}
      {storeOn && tool.older && <div className="tool-detail">{stillKept(tool.older)}</div>}
      {tool.state === "Failed" && tool.error && (
        <div className="settings-error tool-error">{tool.error}</div>
      )}
      {tool.state === "Failed" && tool.log && (
        <details className="tool-log">
          <summary>End of the install log</summary>
          <pre>{tool.log}</pre>
        </details>
      )}
      {error && <div className="settings-error">{error}</div>}
      <div className="tool-actions">
        <button
          type="button"
          className="btn btn-secondary"
          disabled={busy || installing || !storeOn}
          onClick={() => void act(onInstall, "Failed to start the install.")}
        >
          {tool.state === "Failed" ? "Retry" : "Update now"}
        </button>
        <button type="button" className="btn btn-secondary" disabled={formOpen} onClick={onEdit}>
          Edit
        </button>
        <button
          type="button"
          className="btn btn-secondary"
          disabled={busy}
          onClick={() => setConfirming(true)}
        >
          Remove
        </button>
      </div>
      <ConfirmModal
        isOpen={confirming}
        title={`Remove ${tool.name}?`}
        message="Runs and chats started from now on do not get it. Its files are removed within about two hours, once no run or chat uses them."
        confirmText="Remove"
        onCancel={() => setConfirming(false)}
        onConfirm={() => {
          setConfirming(false);
          void act(onRemove, "Failed to remove the tool.");
        }}
      />
    </li>
  );
}

interface InstalledGroupProps {
  title: string;
  items: StoreInventoryItem[];
  /** Says which repository asked for each. */
  byRepository?: boolean;
  children?: React.ReactNode;
}

function InstalledGroup({ title, items, byRepository, children }: InstalledGroupProps) {
  const heading = useId();
  const now = Date.now();
  return (
    <div className="installed-group">
      <h4 className="installed-title" id={heading}>
        {title}
      </h4>
      {children}
      {items.length === 0 ? (
        <p className="tool-detail">None.</p>
      ) : (
        <ul className="tool-list" aria-labelledby={heading}>
          {items.map((item) => (
            <li
              key={`${item.name} ${item.version} ${item.repository} ${item.askedAt}`}
              className="tool-item"
            >
              <div className="tool-head">
                <span className="tool-name">{item.name}</span>
                <span className="tool-version">{item.version}</span>
                {item.kept && <span className="settings-badge">Until clean-up</span>}
              </div>
              {byRepository && (
                <div className="tool-detail">
                  {item.repository ?? "Another ILD's repository, or one removed here"}
                </div>
              )}
              <div className="tool-detail">
                {size(item.bytes)}
                {item.askedAt && ` · last asked for ${formatRelativeTime(item.askedAt, now)}`}
              </div>
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

const SHOWN_NAMES = 5;

function removedList(names: string[]) {
  if (names.length === 0) return "";
  const more = names.length - SHOWN_NAMES;
  return `: ${names.slice(0, SHOWN_NAMES).join(", ")}${more > 0 ? `, and ${more} more` : ""}`;
}

function CleanUpResult({ cleanUp }: { cleanUp: NonNullable<StoreToolList["cleanUp"]> }) {
  const { finishedAt, removed, freedBytes, removedNames, error } = cleanUp;
  const when = finishedAt && new Date(finishedAt).toLocaleString();
  return (
    <>
      {(removed > 0 || !error) && (
        <p className="settings-card-note clean-up-result" role="status">
          Cleaned up {when}:{" "}
          {removed > 0
            ? `freed ${formatBytes(freedBytes)}${removedList(removedNames)}.`
            : "there was nothing to remove."}
        </p>
      )}
      {error && (
        <div className="settings-error clean-up-error" role="alert">
          {removed > 0 ? "Not everything could be cleaned up" : `Clean-up failed ${when}`}: {error}
        </div>
      )}
    </>
  );
}

function CleanUp({
  cleanUp,
  onCleanUp,
}: {
  cleanUp: StoreToolList["cleanUp"];
  onCleanUp: () => Promise<void>;
}) {
  const [starting, setStarting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const running = starting || cleanUp?.running === true;

  const start = async () => {
    setStarting(true);
    setError(null);
    try {
      await onCleanUp();
    } catch (err) {
      setError(describeError(err, "Failed to start the clean-up."));
    }
    setStarting(false);
  };

  return (
    <div className="clean-up">
      <p className="settings-card-note">
        Removes what has not been used for two days. What is needed again is downloaded again.
      </p>
      <button
        type="button"
        className="btn btn-secondary"
        disabled={running}
        onClick={() => void start()}
      >
        {running ? "Cleaning up…" : "Clean up now"}
      </button>
      {error && <div className="settings-error">{error}</div>}
      {!running && cleanUp && <CleanUpResult cleanUp={cleanUp} />}
    </div>
  );
}

/** What the store holds that nobody listed, as ILD last saved it, and the clean-up of the whole store. */
function InstalledByIld({
  list,
  onCleanUp,
}: {
  list: StoreToolList;
  onCleanUp: () => Promise<void>;
}) {
  return (
    <section className="settings-card installed-by-ild" aria-label="Installed by ILD">
      <div className="settings-card-header">
        <h3 className="settings-card-title">Installed by ILD</h3>
      </div>
      {list.enabled && <CleanUp cleanUp={list.cleanUp} onCleanUp={onCleanUp} />}
      {!list.enabled ? (
        <p className="settings-card-note">
          The toolchain store is off, so ILD installs no languages, repository tools or agents.
        </p>
      ) : !list.readAt ? (
        <p className="settings-card-note">
          Nothing read yet. The list is filled when ILD next installs into the store or cleans it
          up.
        </p>
      ) : (
        <>
          <p className="settings-card-note">
            Repositories choose the languages and their tools, and what goes unused is removed by
            itself.
          </p>
          <p className="installed-total">
            The store takes {formatBytes(list.totalBytes)}
            {list.totalIncomplete && ", not counting what is not measured yet"}.
          </p>
          <p className="tool-detail">Last read {new Date(list.readAt).toLocaleString()}</p>
          <InstalledGroup title="Languages" items={list.languages} />
          <InstalledGroup title="Repository tools" items={list.repositoryTools} byRepository />
          <InstalledGroup title="Agents" items={list.agents}>
            <p className="tool-detail">
              Managed under <Link to="/settings/ai-providers">Settings → AI Providers</Link>.
            </p>
          </InstalledGroup>
          <p className="tool-detail installed-image">
            Other tools, such as git and Python, come with the runner image and change only with it.
          </p>
        </>
      )}
    </section>
  );
}

export default function ToolsSettings() {
  const [list, setList] = useState<StoreToolList | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  // Which form is open: a new tool's, or an entry's as it was opened, so it stays that entry's if another tab removes it.
  // The key remounts it for every opening.
  const [editing, setEditing] = useState<{ tool: StoreTool | null; key: number } | null>(null);
  const openings = useRef(0);
  const latestLoad = useRef(0);

  const refresh = useCallback(async () => {
    const load = ++latestLoad.current;
    try {
      const loaded = await storeToolService.list();
      if (load !== latestLoad.current) return;
      setList(loaded);
      setLoadError(null);
    } catch (err) {
      if (load === latestLoad.current)
        setLoadError(describeError(err, "Failed to load the tools."));
    }
  }, []);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const busy =
    list?.enabled === true && (list.tools.some(isInstalling) || list.cleanUp?.running === true);
  useEffect(() => {
    if (!busy) return;
    const timer = setInterval(() => void refresh(), POLL_MS);
    return () => clearInterval(timer);
  }, [busy, refresh]);

  const open = (tool: StoreTool | null) => setEditing({ tool, key: ++openings.current });
  const editedInList = list?.tools.some((t) => t.id === editing?.tool?.id) ?? false;
  const form = editing && (
    <ToolForm
      key={editing.key}
      tool={editing.tool}
      onCancel={() => setEditing(null)}
      onSaved={async () => {
        await refresh();
        setEditing((current) => (current === editing ? null : current));
      }}
    />
  );

  return (
    <>
      <div className="settings-pane-header">
        <h2>Tools</h2>
        <p>
          Tools every run and chat gets, read-only and on PATH. ILD downloads each from whoever
          makes it and keeps it up to date. A repository&apos;s own version of a tool wins.
        </p>
      </div>

      {list && !list.enabled && (
        <div className="settings-card settings-error" role="status">
          The toolchain store is off, so these tools are not installed and no run or chat gets them.
        </div>
      )}

      <section className="settings-card">
        <div className="settings-card-header">
          <h3 className="settings-card-title">Tools</h3>
          <button
            type="button"
            className="btn btn-primary"
            disabled={editing !== null}
            onClick={() => open(null)}
          >
            Add tool
          </button>
        </div>
        {loadError && <div className="settings-error">{loadError}</div>}
        {/* A new tool's form, or that of an entry another tab removed while it was edited. */}
        {!editedInList && form}
        {list && list.tools.length === 0 && !editing && (
          <p className="settings-card-note">No tools yet.</p>
        )}
        {list && list.tools.length > 0 && (
          <ul className="tool-list" aria-label="Tools">
            {list.tools.map((tool) =>
              editing?.tool?.id === tool.id ? (
                <li key={tool.id} className="tool-item">
                  {form}
                </li>
              ) : (
                <ToolItem
                  key={tool.id}
                  tool={tool}
                  storeOn={list.enabled}
                  formOpen={editing !== null}
                  onEdit={() => open(tool)}
                  onInstall={async () => {
                    await storeToolService.install(tool.id);
                    await refresh();
                  }}
                  onRemove={async () => {
                    await storeToolService.remove(tool.id);
                    await refresh();
                  }}
                />
              ),
            )}
          </ul>
        )}
      </section>

      {list && (
        <InstalledByIld
          list={list}
          onCleanUp={async () => {
            await storeToolService.cleanUp();
            await refresh();
          }}
        />
      )}
    </>
  );
}
