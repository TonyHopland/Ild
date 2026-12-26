import { useState, useEffect, useRef } from "react";
import { useSearchParams } from "react-router";
import {
  AddressFill,
  ApiError,
  PackageFeed,
  Repository,
  RepositoryInput,
  RemoteProvider,
  WorkItemPermissions,
  WorkItemStatus,
} from "../../types";
import { packageFeedService, repositoryService, remoteProviderService } from "../../services/auth";
import { useStoredPreviewEnv } from "../../hooks/useStoredPreviewEnv";
import ConnectionTest from "../../components/ConnectionTest";
import AddressFillDialog from "./AddressFillDialog";
import AddressMoveDialog from "./AddressMoveDialog";
import { namesAnotherPlace } from "./namesAnotherPlace";
import ProviderDialog from "./ProviderDialog";
import PreviewDataDelete from "../../components/PreviewDataDelete";
import PermissionsPanel from "../../components/workitem-v2/PermissionsPanel";
import { DEFAULT_WORK_ITEM_PERMISSIONS } from "../../utils/permissions";
import { workItemStatusLabel } from "../../utils/labels";
import "../../components/providerCards.css";

const linesOf = (text: string) =>
  text
    .split("\n")
    .map((line) => line.trim())
    .filter(Boolean);

export default function Repositories() {
  const [repositories, setRepositories] = useState<Repository[]>([]);
  const [providers, setProviders] = useState<RemoteProvider[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [retrying, setRetrying] = useState(false);
  const [showModal, setShowModal] = useState(false);
  const [editingRepo, setEditingRepo] = useState<Repository | null>(null);
  const [name, setName] = useState("");
  const [cloneUrl, setCloneUrl] = useState("");
  // One address per line.
  const [otherAddresses, setOtherAddresses] = useState("");
  // Whether a changed clone URL is the same repository at a new address is being asked.
  const [askingMove, setAskingMove] = useState(false);
  const [addressFill, setAddressFill] = useState<AddressFill | null>(null);
  const [showAddressFill, setShowAddressFill] = useState(false);
  const [remoteProviderId, setRemoteProviderId] = useState("");
  const [defaultBranch, setDefaultBranch] = useState("main");
  const [worktreesPath, setWorktreesPath] = useState("");
  const [defaultIntakeStatus, setDefaultIntakeStatus] = useState<WorkItemStatus>(
    WorkItemStatus.Backlog,
  );
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null);
  const [deleteError, setDeleteError] = useState<{ id: string; message: string } | null>(null);
  // The setup checklist links here with ?new=provider to open the new-provider dialog at once.
  // ?new=repository opens the add-repository form once the providers are in, when there is one provider to add under.
  const [searchParams, setSearchParams] = useSearchParams();
  const [providerDialog, setProviderDialog] = useState<{ provider: RemoteProvider | null } | null>(
    searchParams.get("new") === "provider" ? { provider: null } : null,
  );
  const [isInspecting, setIsInspecting] = useState(false);
  // Moves when a lookup starts and when the form is opened or closed, so a late
  // answer is dropped unless it is still the one the form on screen asked for.
  const lookup = useRef(0);
  const branchTyped = useRef(false);
  const [isSaving, setIsSaving] = useState(false);
  const saving = useRef(false);
  const [packageFeeds, setPackageFeeds] = useState<PackageFeed[]>([]);
  const [packageFeedsError, setPackageFeedsError] = useState<string | null>(null);
  const [selectedFeeds, setSelectedFeeds] = useState<string[]>([]);
  const [keepPreviewData, setKeepPreviewData] = useState(false);
  const [parallelism, setParallelism] = useState(0);
  // The defaults the form shows, written with the repository's Save.
  const [defaultPermissions, setDefaultPermissions] = useState<WorkItemPermissions>(
    DEFAULT_WORK_ITEM_PERMISSIONS,
  );
  const [defaultPermissionsChanged, setDefaultPermissionsChanged] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);
  // The .env is masked out of the repository list, so the plaintext is fetched only
  // once an edit is open — never behind the page load — and only for the repository
  // being edited: a response for a previously-edited one is dropped.
  const previewEnv = useStoredPreviewEnv(editingRepo?.id ?? null);

  useEffect(() => {
    void loadData();
  }, []);

  useEffect(() => {
    packageFeedService
      .list()
      .then(setPackageFeeds)
      .catch(() => setPackageFeedsError("Could not load the package feeds."));
  }, []);

  const loadAddressFill = async () => {
    try {
      setAddressFill(await repositoryService.getAddressFill());
    } catch {
      // The work item server may be away; the repositories themselves do not need it.
    }
  };

  const loadData = async () => {
    void loadAddressFill();
    try {
      const [repos, provs] = await Promise.all([
        repositoryService.getEvery(),
        remoteProviderService.getEvery(),
      ]);
      setRepositories(repos);
      setProviders(provs);
      setLoadError(null);
    } catch (error) {
      setLoadError((error as ApiError | Error).message);
    } finally {
      setIsLoading(false);
    }
  };

  useEffect(() => {
    if (isLoading || searchParams.get("new") !== "repository") return;
    if (providers.length === 1) openCreate(providers[0].id);
    setSearchParams({}, { replace: true });
    // Only the load finishing matters: later changes to the providers must not reopen the form.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isLoading]);

  const dropLookup = () => {
    lookup.current++;
    setIsInspecting(false);
  };

  const closeForm = () => {
    if (saving.current) return;
    dropLookup();
    setShowModal(false);
    setEditingRepo(null);
  };

  const openEdit = (repo: Repository) => {
    dropLookup();
    setShowModal(true);
    setEditingRepo(repo);
    setName(repo.name);
    setCloneUrl(repo.cloneUrl);
    setOtherAddresses(repo.otherAddresses?.join("\n") ?? "");
    setRemoteProviderId(repo.remoteProviderId);
    setDefaultBranch(repo.defaultBranch || "main");
    setWorktreesPath(repo.worktreesPath || "");
    setDefaultIntakeStatus(repo.defaultIntakeStatus);
    setSelectedFeeds(repo.packageFeeds?.map((f) => f.name) ?? []);
    setKeepPreviewData(repo.keepPreviewData ?? false);
    setParallelism(repo.parallelism ?? 0);
    setDefaultPermissions(repo.defaultWorkItemPermissions ?? DEFAULT_WORK_ITEM_PERMISSIONS);
    setDefaultPermissionsChanged(false);
    setSaveError(null);
    // Every form field starts from this repository, the .env included: a session
    // that was abandoned rather than saved must not carry into the new one.
    previewEnv.reset();
  };

  const openCreate = (providerId: string) => {
    dropLookup();
    branchTyped.current = false;
    setShowModal(true);
    setEditingRepo(null);
    setName("");
    setCloneUrl("");
    setOtherAddresses("");
    setRemoteProviderId(providerId);
    setDefaultBranch("main");
    setWorktreesPath("");
    setDefaultIntakeStatus(WorkItemStatus.Backlog);
    setSelectedFeeds([]);
    setKeepPreviewData(false);
    setParallelism(0);
    setDefaultPermissions(DEFAULT_WORK_ITEM_PERMISSIONS);
    setDefaultPermissionsChanged(false);
    setSaveError(null);
    previewEnv.reset();
  };

  // When adding a repo, pull the name and default branch from the remote so the
  // user doesn't type them by hand and the stored default branch the diff relies
  // on is correct. Both stay editable; an unfetchable remote is a silent no-op.
  const inspectRemote = async () => {
    if (editingRepo || !cloneUrl.trim()) return;
    const asked = ++lookup.current;
    setIsInspecting(true);
    try {
      const info = await repositoryService.inspectRemote(
        cloneUrl.trim(),
        remoteProviderId || undefined,
      );
      if (asked !== lookup.current) return;
      if (info.name) setName((current) => (current.trim() ? current : info.name!));
      if (info.defaultBranch && !branchTyped.current) setDefaultBranch(info.defaultBranch);
    } catch (error) {
      console.error("Failed to inspect remote:", error);
    } finally {
      if (asked === lookup.current) setIsInspecting(false);
    }
  };

  const requestSave = () => {
    const known = linesOf(otherAddresses);
    if (
      editingRepo?.address &&
      namesAnotherPlace(cloneUrl, editingRepo.cloneUrl, editingRepo.address) &&
      !known.includes(editingRepo.address)
    )
      setAskingMove(true);
    else void handleSave(known);
  };

  const answerMove = (sameRepository: boolean) => {
    setAskingMove(false);
    const known = linesOf(otherAddresses);
    if (sameRepository) {
      known.push(editingRepo!.address!);
      // Shown in the form too, so a refused save does not ask again.
      setOtherAddresses(known.join("\n"));
    }
    void handleSave(known);
  };

  const handleSave = async (others: string[]) => {
    if (saving.current) return;
    const stored = editingRepo?.otherAddresses ?? [];
    const data: RepositoryInput = {
      name,
      cloneUrl,
      ...(others.join("\n") === stored.join("\n") ? {} : { otherAddresses: others }),
      remoteProviderId,
      defaultBranch,
      worktreesPath: worktreesPath || null,
      defaultIntakeStatus,
      packageFeeds: selectedFeeds,
      keepPreviewData,
      parallelism,
      // Saved with the repository, so one failing cannot leave the other done.
      ...(defaultPermissionsChanged ? { defaultWorkItemPermissions: defaultPermissions } : {}),
      // The .env rides along only when the user changed the prefilled text; emptying
      // it removes the stored value instead, which this write cannot express and the
      // commit below does.
      ...previewEnv.pendingWrite,
    };

    saving.current = true;
    setIsSaving(true);
    try {
      setSaveError(null);
      if (editingRepo) {
        await repositoryService.update(editingRepo.id, data);
      } else {
        await repositoryService.create(data);
      }
      await previewEnv.commit();
      await loadData();
      dropLookup();
      setShowModal(false);
      setEditingRepo(null);
    } catch (error) {
      console.error("Failed to save repository:", error);
      setSaveError((error as ApiError | Error).message || "The repository could not be saved.");
    } finally {
      saving.current = false;
      setIsSaving(false);
    }
  };

  const handleDelete = async (id: string) => {
    setDeleteError(null);
    try {
      await repositoryService.delete(id);
      await loadData();
    } catch (error) {
      setDeleteError({
        id,
        message: (error as ApiError | Error).message || "The repository could not be deleted.",
      });
    }
    setConfirmDelete(null);
  };

  const providerIds = new Set(providers.map((p) => p.id));
  const reposByProvider = new Map<string, Repository[]>();
  const orphans: Repository[] = [];
  for (const repo of repositories) {
    if (!providerIds.has(repo.remoteProviderId)) {
      orphans.push(repo);
      continue;
    }
    const list = reposByProvider.get(repo.remoteProviderId);
    if (list) list.push(repo);
    else reposByProvider.set(repo.remoteProviderId, [repo]);
  }
  const reposOf = (providerId: string) => reposByProvider.get(providerId) ?? [];

  // Feed names are matched ignoring case, as the server does.
  const sameFeed = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

  // Every feed there is, plus any the repository selected that is not among them:
  // a feed deleted since stays listed (and checked) until the user drops it.
  const feedOptions = [
    ...packageFeeds.map((f) => ({ name: f.name, missing: false })),
    ...(editingRepo?.packageFeeds ?? []).filter(
      (s) => !packageFeeds.some((f) => sameFeed(f.name, s.name)),
    ),
  ];

  const toggleFeed = (name: string, checked: boolean) =>
    setSelectedFeeds((current) =>
      checked ? [...current, name] : current.filter((s) => !sameFeed(s, name)),
    );

  if (isLoading) {
    return <p className="settings-card-note">Loading...</p>;
  }

  const renderRepo = (repo: Repository) => (
    <ConnectionTest
      key={`${repo.id}|${repo.updatedAt ?? repo.createdAt}`}
      run={() => repositoryService.test(repo.id)}
    >
      {({ button, outcome }) => (
        <div className="repo-row">
          <div className="repo-row-line">
            <div className="repo-id">
              <span className="repo-name">{repo.name}</span>
              <span className="repo-url">{repo.cloneUrl}</span>
              {repo.address && (
                <span className="repo-address">
                  <span className="repo-label">Address</span>
                  <span className="repo-value">{repo.address}</span>
                </span>
              )}
              {repo.otherAddresses && repo.otherAddresses.length > 0 && (
                <span className="repo-address">
                  <span className="repo-label">Also</span>
                  <span className="repo-value">{repo.otherAddresses.join(", ")}</span>
                </span>
              )}
              {repo.address === null && (
                <span className="repo-url-warning" role="alert">
                  This clone URL gives no address, so work items cannot name this repository and do
                  not start. Edit it and correct the clone URL.
                </span>
              )}
              {repo.cloneUrlHasCredentials && (
                <span className="repo-url-warning" role="alert">
                  This clone URL contains a credential. Move it to the remote provider's API key and
                  remove it from the URL.
                </span>
              )}
            </div>
            <span className={`repo-status-badge status-${repo.defaultIntakeStatus}`}>
              New items start in: {workItemStatusLabel(repo.defaultIntakeStatus)}
            </span>
            <div className="repo-actions">
              {button}
              <button className="btn btn-secondary btn-small" onClick={() => openEdit(repo)}>
                Edit
              </button>
              {confirmDelete === repo.id ? (
                <div className="delete-confirm">
                  <button
                    className="btn btn-danger btn-small"
                    onClick={() => handleDelete(repo.id)}
                  >
                    Confirm
                  </button>
                  <button className="btn btn-small" onClick={() => setConfirmDelete(null)}>
                    Cancel
                  </button>
                </div>
              ) : (
                <button
                  className="btn btn-danger btn-small"
                  onClick={() => setConfirmDelete(repo.id)}
                >
                  Delete
                </button>
              )}
            </div>
          </div>
          {outcome && <div className="repo-outcome">{outcome}</div>}
          {deleteError?.id === repo.id && (
            <div className="repo-outcome">
              <p role="alert" className="form-hint is-problem">
                {deleteError.message}
              </p>
            </div>
          )}
        </div>
      )}
    </ConnectionTest>
  );

  return (
    <>
      <div className="repo-header">
        <div className="settings-pane-header">
          <h2>Repositories</h2>
        </div>
        {(providers.length > 0 || orphans.length > 0) && (
          <button className="btn btn-primary" onClick={() => setProviderDialog({ provider: null })}>
            + New provider
          </button>
        )}
      </div>

      {addressFill &&
        (addressFill.total > 0 ||
          addressFill.duplicates.length > 0 ||
          addressFill.unmapped.total > 0) && (
          <div className="address-fill-offer">
            <p>
              {addressFill.total > 0
                ? "Work items without a repository address do not start."
                : "Some work items or repositories have an address to sort out."}
            </p>
            <button className="btn btn-secondary" onClick={() => setShowAddressFill(true)}>
              Fill in repository addresses
            </button>
          </div>
        )}

      {loadError !== null ? (
        <div className="repo-load-error" role="alert">
          <p>{`Couldn't load the providers and repositories: ${loadError}`}</p>
          <button
            className="btn btn-secondary"
            disabled={retrying}
            onClick={() => {
              setRetrying(true);
              void loadData().finally(() => setRetrying(false));
            }}
          >
            {retrying ? "Retrying…" : "Retry"}
          </button>
        </div>
      ) : providers.length === 0 && orphans.length === 0 ? (
        <div className="repo-empty-page">
          <p>Add a remote provider first — repositories are added under one.</p>
          <button className="btn btn-primary" onClick={() => setProviderDialog({ provider: null })}>
            + New provider
          </button>
        </div>
      ) : (
        <div className="provider-list">
          {providers.map((provider) => {
            const repos = reposOf(provider.id);
            return (
              <section key={provider.id} className="provider-card" aria-label={provider.name}>
                {/* Keyed by the provider's version apart from its repositories, so a save
                    clears its own test outcome only. See docs/adr/0021-client-state-scoped-to-its-entity.md */}
                <ConnectionTest
                  key={`${provider.id}|${provider.updatedAt ?? provider.createdAt}`}
                  run={() => remoteProviderService.test(provider.id)}
                >
                  {({ button, outcome }) => (
                    <div className="provider-details">
                      <div className="provider-card-header">
                        <div className="provider-name">
                          {provider.name}
                          <span className="provider-type">{provider.type}</span>
                        </div>
                        <div className="repo-actions">
                          {button}
                          <button
                            id={`provider-edit-${provider.id}`}
                            className="btn btn-secondary btn-small"
                            onClick={() => setProviderDialog({ provider })}
                          >
                            Edit
                          </button>
                        </div>
                      </div>
                      <div className="provider-facts">
                        <span>
                          <span className="repo-label">URL</span>
                          <span className="repo-value">{provider.baseUrl}</span>
                        </span>
                        <span>
                          <span className="repo-label">API key</span>
                          <span className={`repo-value${provider.apiKey ? " repo-masked" : ""}`}>
                            {provider.apiKey ? "••••••••" : "(not set)"}
                          </span>
                        </span>
                      </div>
                      {outcome && <div className="provider-outcome">{outcome}</div>}
                    </div>
                  )}
                </ConnectionTest>
                <div className="provider-repos-head">
                  <span>Repositories ({repos.length})</span>
                  <button
                    className="btn btn-primary btn-small"
                    onClick={() => openCreate(provider.id)}
                  >
                    + Add repository
                  </button>
                </div>
                {repos.length === 0 ? (
                  <div className="provider-repos-empty">No repositories yet.</div>
                ) : (
                  <div className="provider-repos">{repos.map(renderRepo)}</div>
                )}
              </section>
            );
          })}
          {orphans.length > 0 && (
            <section className="provider-card" aria-label="Provider not found">
              <div className="provider-card-header">
                <div className="provider-name">Provider not found</div>
              </div>
              <div className="provider-facts">
                These repositories name a remote provider that is not in the list.
              </div>
              <div className="provider-repos">{orphans.map(renderRepo)}</div>
            </section>
          )}
        </div>
      )}

      {providerDialog && (
        <ProviderDialog
          provider={providerDialog.provider}
          onClose={() => {
            setProviderDialog(null);
            if (searchParams.has("new")) setSearchParams({}, { replace: true });
          }}
          onSaved={loadData}
        />
      )}

      {showAddressFill && addressFill && (
        <AddressFillDialog
          preview={addressFill}
          onFill={async () => {
            const { written } = await repositoryService.fillAddresses();
            await loadAddressFill();
            return written;
          }}
          onClose={() => setShowAddressFill(false)}
        />
      )}

      {showModal && (
        <div className="modal-overlay" onMouseDown={closeForm}>
          <div
            className="modal-content"
            onMouseDown={(e) => e.stopPropagation()}
            role="dialog"
            aria-modal="true"
            aria-label={editingRepo ? "Edit Repository" : "New Repository"}
          >
            <div className="modal-header">
              <h2>{editingRepo ? "Edit Repository" : "New Repository"}</h2>
              <button className="btn-close" disabled={isSaving} onClick={closeForm}>
                &times;
              </button>
            </div>
            <div className="modal-body">
              <div className="form-group">
                <label htmlFor="repoName">Name</label>
                <input
                  id="repoName"
                  type="text"
                  value={name}
                  onChange={(e) => setName(e.target.value)}
                  required
                />
              </div>
              <div className="form-group">
                <label htmlFor="repoCloneUrl">Clone URL</label>
                <input
                  id="repoCloneUrl"
                  type="text"
                  value={cloneUrl}
                  onChange={(e) => setCloneUrl(e.target.value)}
                  onBlur={() => void inspectRemote()}
                  required
                />
                {isInspecting && <span className="repo-hint">Fetching remote details…</span>}
              </div>
              <div className="form-group">
                <label htmlFor="repoOtherAddresses">Other addresses</label>
                <textarea
                  id="repoOtherAddresses"
                  className="repo-env-textarea"
                  rows={3}
                  value={otherAddresses}
                  aria-describedby="repoOtherAddressesHint"
                  onChange={(e) => setOtherAddresses(e.target.value)}
                  placeholder="github.com/owner/repo"
                  spellCheck={false}
                />
                <span className="repo-hint" id="repoOtherAddressesHint">
                  One per line. Work items that name one of these run on this repository too, such
                  as after it moved.
                </span>
              </div>
              <div className="form-group">
                <label htmlFor="repoProvider">Remote Provider</label>
                <select
                  id="repoProvider"
                  value={remoteProviderId}
                  onChange={(e) => setRemoteProviderId(e.target.value)}
                  required
                >
                  <option value="">Select provider...</option>
                  {providers.map((p) => (
                    <option key={p.id} value={p.id}>
                      {p.name} ({p.type})
                    </option>
                  ))}
                </select>
              </div>
              <div className="form-group">
                <label htmlFor="repoDefaultBranch">Default Branch</label>
                <input
                  id="repoDefaultBranch"
                  type="text"
                  value={defaultBranch}
                  onChange={(e) => {
                    branchTyped.current = true;
                    setDefaultBranch(e.target.value);
                  }}
                />
              </div>
              <div className="form-group">
                <label htmlFor="repoWorktreesPath">Worktrees Path</label>
                <input
                  id="repoWorktreesPath"
                  type="text"
                  value={worktreesPath}
                  onChange={(e) => setWorktreesPath(e.target.value)}
                />
              </div>
              <div className="form-group">
                <label htmlFor="repoPreviewEnv">Custom .env</label>
                <textarea
                  id="repoPreviewEnv"
                  className="repo-env-textarea"
                  rows={5}
                  value={previewEnv.value}
                  disabled={previewEnv.loading}
                  onChange={(e) => previewEnv.setValue(e.target.value)}
                  placeholder={
                    previewEnv.loading
                      ? "Loading…"
                      : "KEY=value\n# injected into preview processes; uncommitted secrets go here"
                  }
                  spellCheck={false}
                />
                {previewEnv.loadError && (
                  // An unreadable value must not look like an absent one: without
                  // this the field is blank and enabled, exactly like "none stored".
                  <span className="repo-hint repo-hint-error" role="alert">
                    {previewEnv.loadError}
                  </span>
                )}
                <span className="repo-hint">
                  Stored encrypted. Set as environment variables when a preview installs and starts,
                  never written into the worktree. Overrides the env in ild.config.json. Clear the
                  field to remove it.
                </span>
              </div>
              <div className="form-group">
                <label className="repo-feed-option">
                  <input
                    type="checkbox"
                    checked={keepPreviewData}
                    aria-describedby="repoKeepPreviewDataHint"
                    onChange={(e) => setKeepPreviewData(e.target.checked)}
                  />
                  Keep preview data between runs
                </label>
                <span className="repo-hint" id="repoKeepPreviewDataHint">
                  The volumes in ild.config.json become one folder for every work item and run of
                  this repository, so their data carries over from one preview to the next. Only one
                  preview of the repository runs at a time while this is on. Turning it off leaves
                  the data in place.
                </span>
                {editingRepo && (
                  <PreviewDataDelete
                    key={editingRepo.id}
                    repositoryId={editingRepo.id}
                    wording={{
                      trigger: "Reset preview data",
                      confirmGroup: "Reset preview data",
                      warning: `This wipes the preview data for every work item in ${editingRepo.name}.`,
                      confirm: "Confirm reset",
                      done: "The preview data was reset.",
                      failed: "Could not reset the preview data.",
                    }}
                  />
                )}
              </div>
              <div className="form-group">
                <label htmlFor="repoParallelism">Parallelism (0 = unlimited)</label>
                <input
                  id="repoParallelism"
                  type="number"
                  min={0}
                  max={1000}
                  value={parallelism}
                  aria-describedby="repoParallelismHint"
                  onChange={(e) =>
                    setParallelism(Math.min(1000, Math.max(0, parseInt(e.target.value, 10) || 0)))
                  }
                />
                <span className="repo-hint" id="repoParallelismHint">
                  How many of this repository's work items run at once. The rest wait in Ready until
                  one is Done.
                </span>
              </div>
              <div className="form-group">
                <span className="repo-group-label" id="repoPackageFeeds">
                  Package feeds
                </span>
                <div className="repo-feed-list" role="group" aria-labelledby="repoPackageFeeds">
                  {feedOptions.map((option) => (
                    <label key={option.name} className="repo-feed-option">
                      <input
                        type="checkbox"
                        checked={selectedFeeds.some((s) => sameFeed(s, option.name))}
                        onChange={(e) => toggleFeed(option.name, e.target.checked)}
                      />
                      {option.missing ? `${option.name} (missing)` : option.name}
                    </label>
                  ))}
                </div>
                {packageFeedsError && (
                  <span className="repo-hint repo-hint-error" role="alert">
                    {packageFeedsError}
                  </span>
                )}
                <span className="repo-hint">
                  {feedOptions.length === 0 && !packageFeedsError
                    ? "No package feeds yet — add them under Settings → Package feeds. "
                    : ""}
                  Their credentials reach every process of this repository&apos;s runs and previews;
                  .npmrc and nuget.config still decide where packages come from.
                </span>
              </div>
              <div className="form-group">
                <label htmlFor="repoGating">New items start in</label>
                <select
                  id="repoGating"
                  value={defaultIntakeStatus}
                  onChange={(e) => setDefaultIntakeStatus(e.target.value as WorkItemStatus)}
                >
                  <option value={WorkItemStatus.Backlog}>Backlog</option>
                  <option value={WorkItemStatus.WorkQueue}>Work queue</option>
                </select>
                <span className="repo-hint">
                  For items created through the API. Items created by agents, and items no tag gives
                  a loop, start in the Backlog.
                </span>
              </div>
              <div className="form-group">
                <span className="detail-label">Default permissions for new work items</span>
                <PermissionsPanel
                  value={defaultPermissions}
                  onChange={(next) => {
                    setDefaultPermissions(next);
                    setDefaultPermissionsChanged(true);
                  }}
                />
                <span className="repo-hint">
                  What an AI may do on a new work item of this repository. Existing items keep
                  theirs.
                </span>
              </div>
            </div>
            <div className="modal-footer repo-form-footer">
              {saveError && (
                <p role="alert" className="form-hint is-problem">
                  {saveError}
                </p>
              )}
              <button className="btn btn-secondary" disabled={isSaving} onClick={closeForm}>
                Cancel
              </button>
              <button className="btn btn-primary" disabled={isSaving} onClick={requestSave}>
                {editingRepo ? "Update" : "Create"}
              </button>
            </div>
          </div>
        </div>
      )}

      {askingMove && editingRepo?.address && (
        <AddressMoveDialog
          oldAddress={editingRepo.address}
          onAnswer={answerMove}
          onCancel={() => setAskingMove(false)}
        />
      )}

      <style>{`
        .repo-header {
          display: flex;
          justify-content: space-between;
          align-items: center;
          margin-bottom: 1.5rem;
        }

        .repo-form-footer {
          position: sticky;
          bottom: 0;
          flex-wrap: wrap;
          background-color: #1e1e30;
        }

        .repo-form-footer .form-hint {
          flex: 1 1 100%;
          margin: 0;
          overflow-wrap: anywhere;
        }

        .delete-confirm {
          display: flex;
          gap: 0.25rem;
        }

        .repo-load-error,
        .repo-empty-page {
          background-color: #1e1e30;
          border: 1px dashed #3a3a5c;
          border-radius: 0.5rem;
          padding: 2rem;
          text-align: center;
          color: #a0a0b0;
          font-size: 0.9rem;
        }

        .repo-load-error p,
        .repo-empty-page p {
          margin: 0 0 1rem;
        }

        .rp-secret-input-row {
          display: flex;
          gap: 0.5rem;
          align-items: center;
        }

        .rp-secret-input-row input {
          flex: 1;
          min-width: 0;
        }

        .repo-env-textarea {
          width: 100%;
          font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
          font-size: 0.8rem;
          resize: vertical;
        }

        .repo-status-badge {
          padding: 0.125rem 0.5rem;
          border-radius: 0.25rem;
          font-size: 0.75rem;
          font-weight: 600;
        }

        .status-Backlog {
          background-color: #3a3a5c;
          color: #a0a0b0;
        }

        .status-WorkQueue {
          background-color: #1a3a2a;
          color: #22c55e;
        }

        .modal-body .form-group {
          display: flex;
          flex-direction: column;
          gap: 0.25rem;
        }

        .modal-body label,
        .repo-group-label {
          font-size: 0.75rem;
          color: #a0a0b0;
        }

        .repo-feed-list {
          display: flex;
          flex-wrap: wrap;
          gap: 0.25rem 1rem;
        }

        .modal-body .repo-feed-option {
          display: flex;
          align-items: center;
          gap: 0.35rem;
          font-size: 0.85rem;
          color: #e0e0e0;
        }

        .repo-hint {
          font-size: 0.7rem;
          color: #707090;
        }

        .repo-hint-error {
          color: #f87171;
        }

        .modal-body input,
        .modal-body select {
          padding: 0.5rem;
          background-color: #2a2a40;
          border: 1px solid #3a3a5c;
          border-radius: 0.375rem;
          color: #e0e0e0;
          font-size: 0.875rem;
        }

        .modal-body .repo-feed-option input {
          padding: 0;
        }

      `}</style>
    </>
  );
}
