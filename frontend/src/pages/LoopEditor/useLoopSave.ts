import { type Dispatch, type RefObject, type SetStateAction } from "react";
import type { Node, Edge } from "@xyflow/react";
import { loopTemplateService } from "../../services/auth";
import {
  nodesToLoopNodes,
  edgesToLoopNodeEdges,
  isGroupNode,
} from "../../utils/loopGraphConverter";
import type { RoomPushes } from "../../utils/loopGroups";
import type { LoopNode, LoopNodeEdge, LoopTemplate, LoopTemplateExport } from "../../types";
import type { SavedFrom } from "./useRequestReview";
import { loadErrorMessage } from "./utils/loadErrorMessage";
import { validateLoopGraphLocally } from "./utils/loopGraphValidation";
import { unsavedFingerprint } from "./utils/unsavedFingerprint";
import { useOpeningState, type Opening } from "./useOpening";
import type { SavingCanvas } from "./useOpenLoop";

interface LoopSaveOptions {
  opening: Opening;
  nodes: Node[];
  edges: Edge[];
  selectedTemplate: LoopTemplate | null;
  isNewTemplate: boolean;
  createdFromNewCanvas: string | null;
  nodesRef: RefObject<Node[]>;
  edgesRef: RefObject<Edge[]>;
  roomPushes: RefObject<Map<string, RoomPushes>>;
  lastSavedExportRef: RefObject<string>;
  saveTimeoutRef: RefObject<ReturnType<typeof setTimeout> | null>;
  templatesRef: RefObject<LoopTemplate[]>;
  savingRef: RefObject<SavingCanvas | null>;
  setAddress: (id: string, replace: boolean) => void;
  /** Shows, or warns of, a new version of a loop that was saved without its canvas. */
  showNewVersion: (templateId: string, known: number | undefined) => Promise<void>;
  buildExportData: () => LoopTemplateExport;
  replaceCanvas: (saved: string, clean: string, savedFrom?: SavedFrom) => void;
  loadTemplates: () => Promise<LoopTemplate[]>;
  saveFromProposalId: string | null;
  setSelectedTemplate: Dispatch<SetStateAction<LoopTemplate | null>>;
  setValidationErrors: Dispatch<SetStateAction<string[]>>;
  setSaveSuccess: Dispatch<SetStateAction<boolean>>;
  setIsNewTemplate: Dispatch<SetStateAction<boolean>>;
  setNewTemplateName: Dispatch<SetStateAction<string>>;
  setCreatedFromNewCanvas: Dispatch<SetStateAction<string | null>>;
  setOpenedTemplateId: Dispatch<SetStateAction<string | null>>;
  setErrorText: (text: string) => void;
}

/**
 * Saving the open loop through the review of what changes. A save finishes for
 * the loop it was started on, and leaves the screen alone once that is no longer
 * what is shown.
 */
export function useLoopSave({
  opening,
  nodes,
  edges,
  selectedTemplate,
  isNewTemplate,
  createdFromNewCanvas,
  nodesRef,
  edgesRef,
  roomPushes,
  lastSavedExportRef,
  saveTimeoutRef,
  templatesRef,
  savingRef,
  setAddress,
  showNewVersion,
  buildExportData,
  replaceCanvas,
  loadTemplates,
  saveFromProposalId,
  setSelectedTemplate,
  setValidationErrors,
  setSaveSuccess,
  setIsNewTemplate,
  setNewTemplateName,
  setCreatedFromNewCanvas,
  setOpenedTemplateId,
  setErrorText,
}: LoopSaveOptions) {
  const { openingRef, isStillOpen } = opening;
  const [isSaving, setIsSaving] = useOpeningState(opening, false);
  // Save-time review gate (ADR-0011): while the diff modal is open, holds the
  // last-saved vs currently-edited loop JSON AND the frozen graph that was
  // reviewed. persistSave writes the frozen graph (not the live canvas), so an AI
  // push arriving mid-review can't change what the human actually saves. Two
  // representations are kept on purpose: the export `snapshot`/`after` string
  // drives the whole-document diff view, while `nodes`/`edges` are the
  // LoopNode[]/LoopNodeEdge[] we persist. Null when the modal is closed.
  const [saveDiff, setSaveDiff] = useOpeningState<{
    before: string;
    after: string;
    snapshot: LoopTemplateExport;
    /** The canvas fingerprint the save leaves clean. */
    clean: string;
    nodes: LoopNode[];
    edges: LoopNodeEdge[];
    /** The proposal under review when Save was clicked; the server decides whether it applies. */
    fromProposalId: string | null;
    /** What the save was asked for: the opening, its loop and the version listed then. */
    since: number;
    isNew: boolean;
    loopId: string | null;
    version: number | undefined;
  } | null>(opening, null);

  // Human Save opens a review gate (ADR-0011): the local graph check runs first
  // (so a structurally-broken loop never reaches the modal), then we show the
  // whole-document JSON diff of last-saved vs currently-edited loop and wait for
  // an explicit confirm before persisting.
  const handleSave = () => {
    if (isSaving) return;

    const errors = validateLoopGraphLocally(
      nodes.filter((node) => !isGroupNode(node)),
      edges,
    );
    if (errors.length > 0) {
      setValidationErrors(errors);
      return;
    }
    setValidationErrors([]);

    // Baseline is the last document actually persisted (lastSavedExportRef), NOT
    // selectedTemplate — an AI edit overwrites selectedTemplate with its own doc,
    // so diffing against it would hide the AI's change. Freeze the live canvas once
    // — both the export snapshot (for the diff view/baseline) and the lossless
    // LoopNode[]/LoopNodeEdge[] (for persistence) — so the reviewed diff, the
    // persisted payload, and the new baseline are all the same document even if the
    // canvas mutates while the modal is open.
    const snapshot = buildExportData();
    const after = JSON.stringify(snapshot, null, 2);
    const before = lastSavedExportRef.current;
    const frozenNodes = nodesToLoopNodes(nodesRef.current, roomPushes.current);
    const frozenEdges = edgesToLoopNodeEdges(edgesRef.current);
    const loopId = selectedTemplate?.id ?? createdFromNewCanvas;
    setSaveDiff({
      before,
      after,
      snapshot,
      clean: unsavedFingerprint(snapshot),
      nodes: frozenNodes,
      edges: frozenEdges,
      fromProposalId: saveFromProposalId,
      since: openingRef.current,
      isNew: isNewTemplate,
      loopId,
      version: templatesRef.current.find((template) => template.id === loopId)?.version,
    });
  };

  const cancelSave = () => {
    if (isSaving) return;
    setSaveDiff(null);
  };

  // After a save the saved loop is the one shown: selected in the list, the
  // route pointing at it. The canvas itself is left as the user has it.
  // Without the fetched template the canvas keeps its name and `createdFromNewCanvas`
  // stands in for the open loop.
  const showSavedLoop = (id: string, template: LoopTemplate | undefined) => {
    if (template) {
      setSelectedTemplate((current) => (current?.id === id ? current : template));
      setNewTemplateName("");
    }
    setIsNewTemplate(false);
    setOpenedTemplateId(id);
    setAddress(id, true);
  };

  const persistSave = async () => {
    if (isSaving) return;
    // Persist exactly the snapshot the modal reviewed, never the live canvas — so
    // an AI applyLoopDocument push landing while the modal is open can't slip
    // unreviewed changes into the save or drift the baseline.
    const pending = saveDiff;
    if (!pending) return;
    const { since, isNew, loopId } = pending;

    const fail = (errors: string[]) => {
      if (isStillOpen(since)) setValidationErrors(errors);
      else setErrorText(`Failed to save "${pending.snapshot.name}": ${errors.join(", ")}`);
    };
    // The loop was written, but something else is on screen now: only the list is
    // brought up to date, and the loop's canvas if it was opened again.
    const savedElsewhere = async (id: string) => {
      if (isNew) await loadTemplates();
      else await showNewVersion(id, pending.version);
    };

    setIsSaving(true);
    setValidationErrors([]);
    savingRef.current = { opening: since, clean: pending.clean };

    try {
      // Persist the frozen graph, not the export snapshot: the snapshot is only
      // used for metadata (name/description/recoveryPolicy) and the diff strings.
      const loopNodes = pending.nodes;
      const loopEdges = pending.edges;
      const validationResult = await loopTemplateService.validate({
        nodes: loopNodes,
        edges: loopEdges,
      });
      if (!validationResult.valid) {
        fail(validationResult.errors);
        return;
      }

      const document = {
        name: pending.snapshot.name,
        description: pending.snapshot.description,
        recoveryPolicy: pending.snapshot.recoveryPolicy,
        nodes: loopNodes,
        edges: loopEdges,
      };
      let savedId: string | undefined;
      if (isNew) {
        savedId = (await loopTemplateService.create(document)).id;
      } else if (loopId) {
        savedId = loopId;
        await loopTemplateService.update(loopId, {
          ...document,
          fromRequestId: pending.fromProposalId,
        });
      }
      if (!isStillOpen(since)) {
        if (savedId) await savedElsewhere(savedId);
        return;
      }
      if (isNew && savedId) setCreatedFromNewCanvas(savedId);

      // The document we just persisted becomes the new diff baseline — it is
      // exactly the snapshot the modal reviewed (pending.after === serialized
      // pending.snapshot). Refresh here (never in applyLoopDocument) so a later
      // re-save diffs against what is now in the DB. Saved from review: the
      // proposal is Applied, or the save was an ordinary one if it had gone
      // stale. Either way that review is over.
      replaceCanvas(pending.after, pending.clean, { proposalId: pending.fromProposalId });

      setSaveSuccess(true);
      if (saveTimeoutRef.current) clearTimeout(saveTimeoutRef.current);
      saveTimeoutRef.current = setTimeout(() => {
        setSaveSuccess(false);
      }, 3000);
      const reloaded = await loadTemplates();
      // The id is adopted even when the reload failed or lacks the loop, so the
      // next save updates it instead of creating a second one.
      if (savedId) {
        let saved = reloaded.find((t) => t.id === savedId);
        if (!saved) {
          try {
            saved = await loopTemplateService.getById(savedId);
          } catch (error) {
            if (isStillOpen(since))
              setErrorText(loadErrorMessage(error, "Failed to load the saved loop."));
          }
        }
        if (isStillOpen(since)) showSavedLoop(savedId, saved);
        else await savedElsewhere(savedId);
      }
    } catch (error) {
      if (error && typeof error === "object" && "message" in error) {
        fail([String((error as { message: string }).message)]);
      } else {
        fail(["Failed to save template."]);
      }
    } finally {
      if (savingRef.current?.opening === since) savingRef.current = null;
      if (isStillOpen(since)) {
        setIsSaving(false);
        setSaveDiff(null);
      }
    }
  };

  return {
    handleSave,
    cancelSave,
    persistSave,
    saveDiff,
    isSaving,
  };
}
