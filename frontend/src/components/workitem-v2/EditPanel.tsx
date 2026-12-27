import { useEffect, useRef, useState } from "react";
import { useHasOtherIlds } from "../../hooks/useHasOtherIlds";
import { Link } from "react-router";
import {
  WorkItem,
  WorkItemStatus,
  AiProviderOverrideMode,
  BranchNameCheck,
  WorkItemPermissions,
  RunBranchRenameState,
} from "../../types";
import { workItemService, loopRunService } from "../../services/auth";
import { agentLabel } from "../../utils/agentLabel";
import { parseTags } from "../../utils/workItemJson";
import TagAutocomplete from "../TagAutocomplete";
import DialogFooter from "./DialogFooter";
import AttachmentPicker from "./AttachmentPicker";
import type { WorkItemDetail } from "./useWorkItemDetail";
import PermissionsPanel from "./PermissionsPanel";
import { BranchRenameOffer } from "./BranchRename";
import LoopPicker from "./LoopPicker";
import { DEFAULT_WORK_ITEM_PERMISSIONS, summarizePermissions } from "../../utils/permissions";
import { WORK_ITEM_STATUS_ORDER } from "../../utils/labels";
import { loopNamedBy, pickableTemplates, splitTags, withoutTag } from "../../utils/loopTags";
import { errorMessage } from "../../utils/errorMessage";
import { sameTag } from "../../utils/taskboardFilter";

/** What the form compares its fields with: the item as it was when the form opened, or was last saved from it. */
interface Baseline {
  title: string;
  description: string;
  /** A list, never joined text: a tag, a loop's name included, may contain a comma. */
  tags: string[];
  loopName: string | null;
  queued: boolean;
  repositoryId: string;
  repositoryAddress: string | null;
  severalRepositoriesMatch: boolean;
  aiProviderOverride: AiProviderOverrideMode;
  aiProviderOverrideId: string;
  agentName: string | null;
  branchNameOverride: string;
  baseBranchOverride: string;
  issueUrl: string;
}

/** Stands in the Agent field for one the item targets and this ILD cannot tell; never sent. */
const MISSING_AGENT = "missing";

const overrides = (item: WorkItem | null) =>
  (item?.aiProviderOverride ?? AiProviderOverrideMode.None) !== AiProviderOverrideMode.None;

const baselineOf = (item: WorkItem | null): Baseline => ({
  title: item?.title ?? "",
  description: item?.description ?? "",
  tags: item ? parseTags(item) : [],
  loopName: item?.loopName ?? null,
  queued: item?.status === WorkItemStatus.WorkQueue || item?.status === WorkItemStatus.Ready,
  repositoryId: item?.repositoryId ?? "",
  repositoryAddress: item?.repositoryAddress ?? null,
  severalRepositoriesMatch: item?.startBlock?.kind === "severalRepositoriesMatch",
  aiProviderOverride: item?.aiProviderOverride ?? AiProviderOverrideMode.None,
  aiProviderOverrideId: !overrides(item)
    ? ""
    : item?.aiProviderOverrideId || (item?.agentIsMissing || item?.agentName ? MISSING_AGENT : ""),
  agentName: (overrides(item) && item?.agentName) || null,
  branchNameOverride: item?.branchNameOverride ?? "",
  baseBranchOverride: item?.baseBranchOverride ?? "",
  issueUrl: item?.issueUrl ?? "",
});

const sameList = (a: string[], b: string[]) =>
  a.length === b.length && a.every((value, i) => value === b[i]);

/** What the item names, as an option that leaves it alone. */
const unmatchedOption = (name: string, several: boolean) =>
  `${name} (${several ? "several" : "not"} on this ILD)`;

interface EditPanelProps {
  /** The item being edited, or null to create a new one. */
  workItem: WorkItem | null;
  detail: WorkItemDetail;
  onSave: (workItem: WorkItem) => void;
  onDone: () => void;
  /** Reports whether any field differs from its initial value, so the dialog can
   *  guard close paths against discarding unsaved edits. */
  onDirtyChange?: (dirty: boolean) => void;
  /** Opens the dialog's delete confirmation — the delete control lives here in
   *  the edit view rather than the detail footer. Omitted in create mode, where
   *  there is no item to delete. */
  onRequestDelete?: () => void;
}

/**
 * Work item form for the V2 dialog — the same fields and save behaviour for
 * both editing an existing item and creating a new one (when workItem is null),
 * rendered inside the full-screen layout.
 */
export default function EditPanel({
  workItem,
  detail,
  onSave,
  onDone,
  onDirtyChange,
  onRequestDelete,
}: EditPanelProps) {
  // Not read from the item again: it may be changed elsewhere while the form is open, and only what the person
  // changed here is sent.
  const [base, setBase] = useState(() => baselineOf(workItem));
  // The item names a repository this ILD cannot tell; leaving the field alone leaves the item's own value alone.
  const unmatchedRepository = workItem !== null && !base.repositoryId;
  const hasOtherIlds = useHasOtherIlds(unmatchedRepository);

  const [title, setTitle] = useState(base.title);
  const [description, setDescription] = useState(base.description);
  // The item's tags, used until the Tags field is edited; picking a loop takes the old and new loop's tags out
  // and pins the pick in loopChoice. Once the field is edited, tagsText holds only the other tags, with the loop
  // pinned in loopChoice. Until then the loop is read out of the list against the templates, which may load after
  // the form.
  const [itemTags, setItemTags] = useState(base.tags);
  const [tagsText, setTagsText] = useState<string | null>(null);
  const [loopChoice, setLoopChoice] = useState<string | null>(null);
  // Whether the person picked a loop, as opposed to the form preselecting one: only a pick is an edit.
  const [loopTouched, setLoopTouched] = useState(false);
  const [recentLoop, setRecentLoop] = useState<string | null>(null);
  const [loopError, setLoopError] = useState<string | null>(null);
  // Which of the two create buttons was pressed; read when the form submits.
  const queueAfterCreate = useRef(false);
  const [repositoryId, setRepositoryId] = useState(base.repositoryId);
  const [aiProviderOverride, setAiProviderOverride] = useState<AiProviderOverrideMode>(
    base.aiProviderOverride,
  );
  const [aiProviderOverrideId, setAiProviderOverrideId] = useState(base.aiProviderOverrideId);
  const [branchNameOverride, setBranchNameOverride] = useState(base.branchNameOverride);
  const [branchNameCheck, setBranchNameCheck] = useState<BranchNameCheck | null>(null);
  // Whether the item's current run can take a new branch name, and whether the person asked for it.
  const currentRunId = workItem?.currentLoopRunId ?? null;
  const [runBranch, setRunBranch] = useState<RunBranchRenameState | null>(null);
  const [renameRunBranch, setRenameRunBranch] = useState(false);
  // Only what the person changed; the rest follows the repository chosen.
  const [changedPermissions, setChangedPermissions] = useState<Partial<WorkItemPermissions>>({});
  const [baseBranchOverride, setBaseBranchOverride] = useState(base.baseBranchOverride);
  const [issueUrl, setIssueUrl] = useState(base.issueUrl);
  const [issueUrlError, setIssueUrlError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  const [submitError, setSubmitError] = useState<string | null>(null);
  // Problems with the two required fields, said beside them when Create or
  // Update is pressed, instead of the browser's own bubble.
  const [titleError, setTitleError] = useState<string | null>(null);
  const [repositoryError, setRepositoryError] = useState<string | null>(null);
  // The item a first press already created. A retry after a failed upload saves
  // onto it rather than creating a second work item.
  const [createdId, setCreatedId] = useState<string | null>(null);

  const templates = pickableTemplates(detail.templates);
  const loopIn = (tags: string[]) => tags.map((t) => loopNamedBy(t, templates)).find(Boolean)?.name;
  const loopsIn = (tags: string[]) =>
    templates.map((t) => t.name).filter((name) => tags.some((tag) => sameTag(tag, name)));
  // The loop the item stores decides, whether or not this ILD has it. A queued item that stores none has no loop,
  // whatever its tags name; any other gets the one its tags name when it is queued.
  const storedLoop = base.loopName
    ? (loopNamedBy(base.loopName, templates)?.name ?? base.loopName)
    : undefined;
  const loopOf = (tags: string[]) => storedLoop ?? (base.queued ? undefined : loopIn(tags));
  const baseLoop = loopOf(base.tags) ?? "";
  // What the person picked, else what the item already has, else what the repository's recent items use.
  const loopName =
    loopChoice ??
    (tagsText === null ? loopOf(itemTags) : storedLoop) ??
    (workItem === null
      ? (recentLoop ?? (templates.length === 1 ? templates[0].name : null))
      : null) ??
    "";
  const otherTagList =
    tagsText === null ? itemTags.filter((t) => !sameTag(t, loopName)) : splitTags(tagsText);
  const otherTags = tagsText ?? otherTagList.join(", ");
  const typedLoops = loopsIn(otherTagList);
  const onlyTypedLoop = !loopName && typedLoops.length === 1 ? typedLoops[0] : "";
  // With no loop chosen, the one loop typed as a tag is the one the item would run, so it becomes the choice.
  const soleTypedLoop = tagsText === null ? "" : onlyTypedLoop;
  const chosenLoop = loopName || soleTypedLoop;
  const loopChanged = !sameTag(chosenLoop, baseLoop);
  const plainTags = otherTagList.filter((t) => !sameTag(t, chosenLoop));
  // The server takes the loop from the tags when they are sent, so a pick is sent even when they already name it.
  const loopPicked = workItem !== null && loopTouched && !storedLoop;
  const tagsChanged =
    loopChanged ||
    loopPicked ||
    !sameList(
      plainTags,
      base.tags.filter((t) => !sameTag(t, baseLoop)),
    );
  // The tag is what chooses the loop. An item whose loop was renamed has it under no tag, and keeps it that way.
  const loopHasTag = loopChanged || base.tags.some((t) => sameTag(t, baseLoop));
  const tags = chosenLoop && loopHasTag ? [chosenLoop, ...plainTags] : plainTags;
  // As the server decides it: the stored loop stays while the tags name the same loops here as before.
  const loopsNow = loopsIn(tags);
  const keepsStoredLoop = !!storedLoop && !loopChanged && sameList(loopsNow, loopsIn(base.tags));
  const losesStoredLoop = !!storedLoop && !loopChanged && !loopsNow.includes(storedLoop);
  const otherLoops =
    onlyTypedLoop || keepsStoredLoop ? [] : typedLoops.filter((name) => !sameTag(name, loopName));
  const missingLoop = storedLoop && !loopNamedBy(storedLoop, templates) ? storedLoop : null;
  const overridesProvider = aiProviderOverride !== AiProviderOverrideMode.None;
  const agentId = overridesProvider ? aiProviderOverrideId : "";
  const overrideChanged =
    aiProviderOverride !== base.aiProviderOverride || agentId !== base.aiProviderOverrideId;
  // Whether the item already sets any of the folded overrides, so they open shown.
  const hasOverrides =
    base.aiProviderOverride !== AiProviderOverrideMode.None || base.baseBranchOverride !== "";
  const attachments = detail.editAttachments;
  const repositoryDefaults =
    detail.repositories.find((r) => r.id === repositoryId)?.defaultWorkItemPermissions ??
    DEFAULT_WORK_ITEM_PERMISSIONS;
  const creating = workItem === null;
  const hasChangedPermissions = Object.keys(changedPermissions).length > 0;
  const chosenPermissions: WorkItemPermissions = {
    ...repositoryDefaults,
    ...changedPermissions,
  };
  const changePermissions = (next: WorkItemPermissions) => {
    const changed: Partial<WorkItemPermissions> = {};
    for (const key of Object.keys(next) as (keyof WorkItemPermissions)[]) {
      // A toggle back to the repository's value is no longer a change of the person's.
      if (next[key] !== repositoryDefaults[key]) changed[key] = next[key];
    }
    setChangedPermissions(changed);
  };

  useEffect(() => {
    if (!currentRunId) {
      setRunBranch(null);
      return;
    }
    let cancelled = false;
    loopRunService
      .getBranchRename(currentRunId)
      .then((state) => {
        if (!cancelled) setRunBranch(state);
      })
      .catch(() => {
        if (!cancelled) setRunBranch(null);
      });
    return () => {
      cancelled = true;
    };
  }, [currentRunId]);

  // The tags in use, offered as the Tags field's suggestions.
  const [knownTags, setKnownTags] = useState<string[]>([]);
  useEffect(() => {
    let cancelled = false;
    Promise.resolve()
      .then(() => workItemService.getTagSuggestions())
      .then((found) => {
        if (!cancelled) setKnownTags(found);
      })
      .catch(() => {
        /* Suggestions are a convenience; the field works without them. */
      });
    return () => {
      cancelled = true;
    };
  }, []);

  // With nothing chosen for a new item, the loop most of the repository's latest items use.
  useEffect(() => {
    setRecentLoop(null);
    if (workItem !== null || !repositoryId || templates.length === 0) return;
    let cancelled = false;
    Promise.resolve()
      .then(() =>
        workItemService.getPage({
          repositoryId,
          statuses: [...WORK_ITEM_STATUS_ORDER],
          skip: 0,
          take: 20,
        }),
      )
      .then((page) => {
        if (cancelled) return;
        const counts = new Map<string, number>();
        for (const item of page.items) {
          const named = parseTags(item)
            .map((t) => loopNamedBy(t, detail.templates))
            .find(Boolean);
          if (named) counts.set(named.name, (counts.get(named.name) ?? 0) + 1);
        }
        const best = [...counts.entries()].sort((a, b) => b[1] - a[1])[0];
        setRecentLoop(best ? best[0] : null);
      })
      .catch(() => {
        /* A preselection is a convenience; a failed lookup leaves the choice to the person. */
      });
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [repositoryId, workItem, detail.templates]);

  // A loop preselected after the Tags field was edited takes its name out of the field, as a picked one does.
  useEffect(() => {
    setTagsText((typed) => (typed === null ? null : withoutTag(typed, loopName)));
    // Only when the loop changes: typing its name is left alone until the field is left.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [loopName]);

  // Advice on the branch name, debounced while typing. Deliberately never gates
  // the submit button: what counts is what the remote says when the run starts,
  // and the server refuses on save a name that may not be used at all.
  useEffect(() => {
    // An answer about another name, repository or base says nothing about these.
    setBranchNameCheck(null);
    const name = branchNameOverride.trim();
    if (!name) return;
    let cancelled = false;
    const timer = setTimeout(() => {
      workItemService
        .checkBranchName(name, {
          repositoryId,
          workItemId: workItem?.id ?? createdId ?? undefined,
          baseBranchOverride: baseBranchOverride.trim(),
        })
        .then((result) => {
          if (!cancelled) setBranchNameCheck(result);
        })
        .catch(() => {
          // Advice only — a failed lookup must not surface as a form error.
        });
    }, 400);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [branchNameOverride, baseBranchOverride, repositoryId, workItem?.id, createdId]);

  const branchNameProblem = branchNameCheck?.error ?? branchNameCheck?.warning ?? null;
  const branchState = repositoryId && !branchNameProblem ? (branchNameCheck?.state ?? null) : null;

  // A link must be on the provider of the repository's remote, so it is checked as it is typed and
  // again when the repository changes. The server refuses it on save all the same.
  useEffect(() => {
    const url = issueUrl.trim();
    if (!url || !repositoryId || url === base.issueUrl) {
      setIssueUrlError(null);
      return;
    }
    let cancelled = false;
    const timer = setTimeout(() => {
      workItemService
        .checkIssueUrl(url, repositoryId)
        .then((result) => {
          if (!cancelled) setIssueUrlError(result.error);
        })
        .catch(() => {
          if (!cancelled) setIssueUrlError(null);
        });
    }, 400);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [issueUrl, repositoryId, base.issueUrl]);

  // An empty value clears the field; one left out stays as it is, whatever it has become meanwhile.
  const changes: Partial<WorkItem> = {
    ...(title !== base.title ? { title } : {}),
    ...(description !== base.description ? { description } : {}),
    ...(tagsChanged ? { tags } : {}),
    ...(repositoryId && repositoryId !== base.repositoryId ? { repositoryId } : {}),
    ...(overrideChanged ? { aiProviderOverride } : {}),
    ...(overrideChanged && agentId !== MISSING_AGENT ? { aiProviderOverrideId: agentId } : {}),
    ...(branchNameOverride.trim() !== base.branchNameOverride
      ? { branchNameOverride: branchNameOverride.trim() }
      : {}),
    ...(baseBranchOverride.trim() !== base.baseBranchOverride
      ? { baseBranchOverride: baseBranchOverride.trim() }
      : {}),
    ...(issueUrl.trim() !== base.issueUrl ? { issueUrl: issueUrl.trim() } : {}),
  };
  // A loop the form preselected for a new item is not an edit.
  const { tags: _tags, ...otherChanges } = changes;
  const preselectedOnly = creating && !loopTouched && !soleTypedLoop && plainTags.length === 0;
  const dirty =
    Object.keys(otherChanges).length > 0 ||
    (tagsChanged && !preselectedOnly) ||
    attachments.staged.length > 0 ||
    hasChangedPermissions;

  useEffect(() => {
    onDirtyChange?.(dirty);
  }, [dirty, onDirtyChange]);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (submitting) return;
    const missingTitle = !title.trim();
    const missingRepository = !repositoryId && !unmatchedRepository;
    setTitleError(missingTitle ? "Give it a title." : null);
    setRepositoryError(missingRepository ? "Pick the repository it is for." : null);
    if (missingTitle || missingRepository) {
      document.getElementById(missingTitle ? "wiv2-title" : "wiv2-repository")?.focus();
      return;
    }
    const queueIt = creating && queueAfterCreate.current;
    const needsLoop = queueIt && !chosenLoop;
    setLoopError(needsLoop ? "Pick the loop that runs it." : null);
    if (needsLoop) {
      document.getElementById("wiv2-loop")?.focus();
      return;
    }
    setSubmitting(true);
    setSubmitError(null);

    const sent: Baseline = {
      ...base,
      title,
      description,
      tags: tagsChanged ? tags : base.tags,
      repositoryId,
      aiProviderOverride,
      aiProviderOverrideId: agentId,
      agentName: agentId === MISSING_AGENT ? base.agentName : null,
      branchNameOverride: branchNameOverride.trim(),
      baseBranchOverride: baseBranchOverride.trim(),
      issueUrl: issueUrl.trim(),
    };

    try {
      // The whole save is one act, request and uploads together: the dialog
      // stays closed to dismissal for all of it, not just the uploading part.
      await detail.whileBusy(async () => {
        let saved: WorkItem;
        if (workItem) {
          // Before the save: a name the run cannot have must not stay on the work item.
          if (renameRunBranch && runBranch?.eligible && currentRunId) {
            try {
              await loopRunService.renameBranch(currentRunId, branchNameOverride.trim());
            } catch (err) {
              setSubmitError(
                `Not saved: the current run's branch was not renamed: ${errorMessage(err, "Unknown error")}`,
              );
              return;
            }
          }
          saved = await workItemService.update(workItem.id, changes);
          setBase({ ...sent, loopName: tagsChanged ? (saved.loopName ?? null) : base.loopName });
          setLoopTouched(false);
        } else if (createdId) {
          // The update carries no permissions, so they are saved first, and nothing is queued under the old ones.
          try {
            await workItemService.setPermissions(createdId, chosenPermissions);
          } catch (err) {
            setSubmitError(
              `Created, but ${queueIt ? "not queued: " : ""}the permissions were not saved: ${errorMessage(err, "Unknown error")}`,
            );
            return;
          }
          saved = await workItemService.update(createdId, changes);
          setBase(sent);
        } else {
          // The buttons alone decide where it goes, not the repository's "New items start in".
          saved = await workItemService.create({
            ...changes,
            title,
            description,
            tags,
            // Sent with it, so no run can start under other ones in between.
            ...(hasChangedPermissions ? { permissions: chosenPermissions } : {}),
            startInBacklog: true,
          });
          setCreatedId(saved.id);
          setBase(sent);
        }
        onSave(saved);

        // What this save carries is whatever the staging list holds by the time
        // the save returns, never what it held when the button was pressed: the
        // human can drop a file while the request is in flight, and a form that
        // closed on the older answer would discard it without a word. The reread
        // is inside the drain for the same reason — a file staged while it runs
        // is still this save's to send.
        while (attachments.hasPending()) {
          const outcome = await attachments.uploadAll(saved.id);
          // The dialog moved to another work item under this save: what is staged
          // now belongs to that one, and this form is gone.
          if (outcome.abandoned) return;
          if (!outcome.ok) {
            // The item is saved and some files are on it; the form stays open
            // with the stragglers still staged, so pressing Save again sends only
            // those. What already landed is published too — the overview and the
            // board would otherwise hold the copy from before the batch.
            onSave(await workItemService.getById(saved.id).catch(() => saved));
            setSubmitError(outcome.errors.join(" "));
            return;
          }
          // The parent gets the copy that carries the uploads. A reread that fails
          // makes the save no less done, so it keeps the one it already has.
          onSave(await workItemService.getById(saved.id).catch(() => saved));
        }
        if (queueIt) {
          // Last, so the run starts with its attachments in place. A refusal leaves the item in the
          // backlog and the form open; pressing Create and queue again saves the form onto the item it
          // created, sends any files still staged, and moves it again.
          try {
            saved = await workItemService.moveTo(saved.id, WorkItemStatus.WorkQueue);
          } catch (err) {
            setSubmitError(`Created, but not queued: ${errorMessage(err, "Unknown error")}`);
            return;
          }
          onSave(saved);
        }
        onDone();
      });
    } catch (error) {
      console.error("Failed to save work item:", error);
      setSubmitError(
        `Failed to save: ${(error as { message?: string })?.message ?? "Unknown error"}`,
      );
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <form
      onSubmit={handleSubmit}
      onPaste={attachments.handlePaste}
      className="wiv2-edit-form"
      noValidate
    >
      {/* The Overview tab's own wrappers, so each column is where it was read. */}
      <div className="wiv2-content">
        <div className="wiv2-tabpanel">
          <div className="wiv2-overview wiv2-overview-cols">
            <div className="wiv2-overview-main">
              <div className="form-group">
                <label htmlFor="wiv2-title" className="is-required">
                  Title
                </label>
                <input
                  id="wiv2-title"
                  type="text"
                  value={title}
                  onChange={(e) => {
                    setTitle(e.target.value);
                    if (titleError && e.target.value.trim()) setTitleError(null);
                  }}
                  placeholder="What should change?"
                  required
                  aria-invalid={titleError ? true : undefined}
                  aria-describedby={titleError ? "wiv2-title-error" : undefined}
                />
                {titleError && (
                  <small id="wiv2-title-error" className="form-hint is-error">
                    {titleError}
                  </small>
                )}
              </div>
              <div className="form-group wiv2-edit-description">
                <label htmlFor="wiv2-description">Description</label>
                <textarea
                  id="wiv2-description"
                  value={description}
                  onChange={(e) => setDescription(e.target.value)}
                  placeholder="Context, acceptance criteria, links. Markdown works."
                />
              </div>
              <div className="form-group">
                <span id="wiv2-loop-label" className="detail-label">
                  Loop <small>{base.queued ? "(needed to start)" : "(needed to queue)"}</small>
                </span>
                <LoopPicker
                  templates={templates}
                  missing={missingLoop}
                  value={loopName}
                  onChange={(name) => {
                    // The old loop's tag leaves with the choice, and so does the new one's if it was typed as a tag.
                    if (tagsText === null) {
                      setItemTags(
                        itemTags.filter((t) => !sameTag(t, loopName) && !sameTag(t, name)),
                      );
                    } else {
                      setTagsText(withoutTag(tagsText, name));
                    }
                    setLoopChoice(name);
                    setLoopTouched(true);
                    setLoopError(null);
                  }}
                  error={loopName ? null : loopError}
                  unavailable={
                    detail.templatesLoaded
                      ? null
                      : detail.templatesFailed
                        ? "The loops could not be loaded. Reload the page to try again."
                        : "Loading the loops…"
                  }
                  labelId="wiv2-loop-label"
                  firstInputId="wiv2-loop"
                />
              </div>
            </div>
            <aside className="wiv2-overview-aside">
              <div className="form-group">
                <label
                  htmlFor="wiv2-repository"
                  className={unmatchedRepository ? undefined : "is-required"}
                >
                  Repository
                </label>
                <select
                  id="wiv2-repository"
                  value={repositoryId}
                  onChange={(e) => {
                    setRepositoryId(e.target.value);
                    if (e.target.value) setRepositoryError(null);
                  }}
                  aria-describedby={
                    repositoryError
                      ? "wiv2-repository-error"
                      : workItem
                        ? "wiv2-repository-hint"
                        : undefined
                  }
                  aria-invalid={repositoryError ? true : undefined}
                  required={!unmatchedRepository}
                >
                  <option value="">
                    {!unmatchedRepository
                      ? "Select repository..."
                      : base.repositoryAddress
                        ? unmatchedOption(
                            base.repositoryAddress.split("/").pop()!,
                            base.severalRepositoriesMatch,
                          )
                        : "Leave unchanged"}
                  </option>
                  {detail.repositories.map((r) => (
                    <option key={r.id} value={r.id}>
                      {r.name}
                    </option>
                  ))}
                </select>
                {repositoryError ? (
                  <small id="wiv2-repository-error" className="form-hint is-error">
                    {repositoryError}
                  </small>
                ) : (
                  workItem && (
                    <small id="wiv2-repository-hint" className="form-hint">
                      {unmatchedRepository ? (
                        <>
                          Now:{" "}
                          <span className="wiv2-edit-address">
                            {base.repositoryAddress ?? "no repository address"}
                          </span>
                          .{" "}
                          {hasOtherIlds
                            ? "Choosing a repository changes it for every ILD on this board."
                            : "Choosing a repository changes it."}
                        </>
                      ) : (
                        "Used from the next run on."
                      )}
                    </small>
                  )
                )}
                {detail.repositoriesLoaded && detail.repositories.length === 0 && (
                  <small className="form-hint">
                    <Link to="/settings/repositories">Add a repository</Link>
                  </small>
                )}
              </div>
              <div className="form-group">
                <label htmlFor="wiv2-branch-name">Branch name (optional)</label>
                <input
                  id="wiv2-branch-name"
                  type="text"
                  value={branchNameOverride}
                  onChange={(e) => setBranchNameOverride(e.target.value)}
                  placeholder="Empty: a new branch per run"
                  aria-describedby={
                    branchState
                      ? "wiv2-branch-name-state wiv2-branch-name-hint"
                      : "wiv2-branch-name-hint"
                  }
                />
                {branchState && (
                  <small
                    id="wiv2-branch-name-state"
                    className={branchState === "existing" ? "form-hint is-problem" : "form-hint"}
                  >
                    {branchState === "existing" &&
                      "This branch exists on the remote: runs continue it and add commits to it."}
                    {branchState === "new" &&
                      `Not on the remote yet: the run creates it from ${branchNameCheck?.baseBranch ?? "the default branch"}.`}
                    {branchState === "unknown" &&
                      "The remote could not be asked. A run does not start until it answers."}
                  </small>
                )}
                <small
                  id="wiv2-branch-name-hint"
                  className={branchNameProblem ? "form-hint is-problem" : "form-hint"}
                >
                  {branchNameProblem ??
                    (creating ? "Every run uses this branch." : "Used from the next run on.")}
                </small>
                <BranchRenameOffer
                  state={runBranch}
                  checked={renameRunBranch}
                  onChange={setRenameRunBranch}
                />
              </div>
              <div className="form-group">
                <label htmlFor="wiv2-tags">Tags</label>
                {loopName && loopHasTag && (
                  <span className="wiv2-loop-tag">
                    {loopName} <small>(set by the chosen loop)</small>
                  </span>
                )}
                <div
                  onBlur={() => {
                    // Typed while it was still being written, so it is taken out once the field is left.
                    if (tagsText === null) return;
                    const loop = loopName || soleTypedLoop;
                    const kept = withoutTag(tagsText, loop);
                    if (kept === tagsText) return;
                    if (!loopName) {
                      setLoopTouched(true);
                      setLoopError(null);
                    }
                    setLoopChoice(loop);
                    setTagsText(kept);
                  }}
                >
                  <TagAutocomplete
                    id="wiv2-tags"
                    value={otherTags}
                    onChange={(text) => {
                      // Pin the loop first: it was read out of the tags that are about to be replaced.
                      setLoopChoice(loopName || null);
                      setTagsText(text);
                    }}
                    options={knownTags}
                    placeholder="e.g. frontend, urgent"
                  />
                </div>
                {otherLoops.map((name) => (
                  <small key={name} role="alert" className="form-hint is-problem">
                    {losesStoredLoop
                      ? `“${name}” is a loop here and would replace “${storedLoop}”. Remove the tag to keep “${storedLoop}”.`
                      : `“${name}” is also a loop. Two loops match, so neither runs. Remove the tag or pick that loop instead.`}
                  </small>
                ))}
                <small className="form-hint">Other tags, used for filtering on the board.</small>
              </div>
              <div className="form-group">
                <label htmlFor="wiv2-issue-url">Linked issue (optional)</label>
                <input
                  id="wiv2-issue-url"
                  type="url"
                  value={issueUrl}
                  onChange={(e) => setIssueUrl(e.target.value)}
                  placeholder="Paste an issue's address"
                  aria-invalid={issueUrlError ? true : undefined}
                  aria-describedby="wiv2-issue-url-hint"
                />
                <small
                  id="wiv2-issue-url-hint"
                  className={issueUrlError ? "form-hint is-problem" : "form-hint"}
                  role={issueUrlError ? "alert" : undefined}
                >
                  {issueUrlError ??
                    "Agents can read this issue. Whether they may comment on it is set under Permissions."}
                </small>
              </div>

              <AttachmentPicker staging={attachments} inputId="wiv2-attachments" />
              {creating && (
                <details className="wiv2-edit-advanced">
                  <summary>
                    Permissions: {hasChangedPermissions ? "changed" : "repository defaults"}
                  </summary>
                  <div className="form-group">
                    <p className="wiv2-permissions-summary">
                      {summarizePermissions(chosenPermissions)}
                    </p>
                    <PermissionsPanel value={chosenPermissions} onChange={changePermissions} />
                    <small className="form-hint">
                      Filled from the repository's defaults. Change them any time on the work item.
                    </small>
                  </div>
                </details>
              )}
              {/* Rarely needed, so folded; open when the item already sets one of them. */}
              <details className="wiv2-edit-advanced" open={hasOverrides}>
                <summary>Overrides: base branch, AI agent</summary>
                <div className="form-group">
                  <label htmlFor="wiv2-base-branch">Base branch (optional)</label>
                  <input
                    id="wiv2-base-branch"
                    type="text"
                    value={baseBranchOverride}
                    onChange={(e) => setBaseBranchOverride(e.target.value)}
                    placeholder="Empty: the default branch"
                    aria-describedby="wiv2-base-branch-hint"
                  />
                  <small id="wiv2-base-branch-hint" className="form-hint">
                    New branches start here and PRs target it. It must exist on the remote.
                    {!creating && " Used from the next run on."}
                  </small>
                </div>
                <div className="form-group">
                  <label htmlFor="wiv2-ai-override">AI agent override</label>
                  <select
                    id="wiv2-ai-override"
                    value={aiProviderOverride}
                    onChange={(e) =>
                      setAiProviderOverride(e.target.value as AiProviderOverrideMode)
                    }
                  >
                    <option value={AiProviderOverrideMode.None}>Default (no override)</option>
                    <option value={AiProviderOverrideMode.OverrideDefault}>
                      Override default agent only
                    </option>
                    <option value={AiProviderOverrideMode.OverrideAll}>Override all agents</option>
                  </select>
                </div>
                <div className="form-group">
                  <label htmlFor="wiv2-ai-override-agent">Agent</label>
                  <select
                    id="wiv2-ai-override-agent"
                    value={agentId}
                    disabled={!overridesProvider}
                    onChange={(e) => setAiProviderOverrideId(e.target.value)}
                  >
                    <option value="">Select agent...</option>
                    {base.aiProviderOverrideId === MISSING_AGENT && (
                      <option value={MISSING_AGENT}>
                        {base.agentName
                          ? unmatchedOption(
                              base.agentName,
                              detail.aiAgents.some((a) => sameTag(a.name.trim(), base.agentName!)),
                            )
                          : "An agent this ILD does not have"}
                      </option>
                    )}
                    {overridesProvider &&
                      aiProviderOverrideId &&
                      aiProviderOverrideId !== MISSING_AGENT &&
                      detail.aiAgents.length > 0 &&
                      !detail.aiAgents.some((a) => a.id === aiProviderOverrideId) && (
                        <option value={aiProviderOverrideId}>Deleted agent</option>
                      )}
                    {detail.aiAgents.map((a) => (
                      <option key={a.id} value={a.id}>
                        {agentLabel(a)}
                      </option>
                    ))}
                  </select>
                </div>
              </details>
            </aside>
          </div>
        </div>
      </div>
      <DialogFooter>
        {workItem && onRequestDelete && (
          <button
            type="button"
            className="btn btn-danger"
            onClick={onRequestDelete}
            disabled={submitting}
          >
            Delete
          </button>
        )}
        {submitError && (
          <span role="alert" className="wiv2-footer-error">
            {submitError}
          </span>
        )}
        <span className="wiv2-footer-spacer" />
        <button type="button" className="btn btn-secondary" onClick={onDone} disabled={submitting}>
          Cancel
        </button>
        {workItem ? (
          <button type="submit" className="btn btn-primary" disabled={submitting}>
            {submitting ? "Saving..." : "Update"}
          </button>
        ) : (
          <>
            <button
              type="submit"
              className="btn btn-secondary"
              disabled={submitting}
              onClick={() => (queueAfterCreate.current = false)}
            >
              Save to backlog
            </button>
            <button
              type="submit"
              className="btn btn-primary"
              disabled={submitting}
              onClick={() => (queueAfterCreate.current = true)}
            >
              {submitting ? "Saving..." : "Create and queue"}
            </button>
          </>
        )}
      </DialogFooter>
    </form>
  );
}
