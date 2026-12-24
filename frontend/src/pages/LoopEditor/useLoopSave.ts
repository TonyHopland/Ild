import { useState, type Dispatch, type RefObject, type SetStateAction } from "react";
import type { NavigateFunction } from "react-router";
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

interface LoopSaveOptions {
  nodes: Node[];
  edges: Edge[];
  selectedTemplate: LoopTemplate | null;
  isNewTemplate: boolean;
  createdFromNewCanvas: string | null;
  routeTemplateId: string | undefined;
  navigate: NavigateFunction;
  nodesRef: RefObject<Node[]>;
  edgesRef: RefObject<Edge[]>;
  roomPushes: RefObject<Map<string, RoomPushes>>;
  lastSavedExportRef: RefObject<string>;
  saveTimeoutRef: RefObject<ReturnType<typeof setTimeout> | null>;
  navigatingToSavedRef: RefObject<string | null>;
  buildExportData: () => LoopTemplateExport;
  replaceCanvas: (saved: string, clean: string, savedFrom?: SavedFrom) => void;
  loadTemplates: () => Promise<LoopTemplate[]>;
  saveFromProposalId: string | null;
  setSelectedTemplate: Dispatch<SetStateAction<LoopTemplate | null>>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setValidationErrors: Dispatch<SetStateAction<string[]>>;
  setSaveSuccess: Dispatch<SetStateAction<boolean>>;
  setIsNewTemplate: Dispatch<SetStateAction<boolean>>;
  setNewTemplateName: Dispatch<SetStateAction<string>>;
  setReadOnlyVersion: Dispatch<SetStateAction<number | null>>;
  setCreatedFromNewCanvas: Dispatch<SetStateAction<string | null>>;
  setOpenedTemplateId: Dispatch<SetStateAction<string | null>>;
  setErrorText: (text: string) => void;
}

/** Starting a new loop, and saving the open one through the review of what changes. */
export function useLoopSave({
  nodes,
  edges,
  selectedTemplate,
  isNewTemplate,
  createdFromNewCanvas,
  routeTemplateId,
  navigate,
  nodesRef,
  edgesRef,
  roomPushes,
  lastSavedExportRef,
  saveTimeoutRef,
  navigatingToSavedRef,
  buildExportData,
  replaceCanvas,
  loadTemplates,
  saveFromProposalId,
  setSelectedTemplate,
  setNodes,
  setEdges,
  setValidationErrors,
  setSaveSuccess,
  setIsNewTemplate,
  setNewTemplateName,
  setReadOnlyVersion,
  setCreatedFromNewCanvas,
  setOpenedTemplateId,
  setErrorText,
}: LoopSaveOptions) {
  const [isSaving, setIsSaving] = useState(false);
  // Save-time review gate (ADR-0011): while the diff modal is open, holds the
  // last-saved vs currently-edited loop JSON AND the frozen graph that was
  // reviewed. persistSave writes the frozen graph (not the live canvas), so an AI
  // push arriving mid-review can't change what the human actually saves. Two
  // representations are kept on purpose: the export `snapshot`/`after` string
  // drives the whole-document diff view, while `nodes`/`edges` are the
  // LoopNode[]/LoopNodeEdge[] we persist. Null when the modal is closed.
  const [saveDiff, setSaveDiff] = useState<{
    before: string;
    after: string;
    snapshot: LoopTemplateExport;
    /** The canvas fingerprint the save leaves clean. */
    clean: string;
    nodes: LoopNode[];
    edges: LoopNodeEdge[];
    /** The proposal under review when Save was clicked; the server decides whether it applies. */
    fromProposalId: string | null;
  } | null>(null);

  const handleNewTemplate = () => {
    replaceCanvas("", "");
    setSelectedTemplate(null);
    setNodes([]);
    setEdges([]);
    setValidationErrors([]);
    setSaveSuccess(false);
    setIsNewTemplate(true);
    setNewTemplateName("");
    setReadOnlyVersion(null);
    if (routeTemplateId) void navigate("/loop-editor");
  };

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
    setSaveDiff({
      before,
      after,
      snapshot,
      clean: unsavedFingerprint(snapshot),
      nodes: frozenNodes,
      edges: frozenEdges,
      fromProposalId: saveFromProposalId,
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
    navigatingToSavedRef.current = routeTemplateId === id ? null : id;
    void navigate(`/loop-editor/${id}`, { replace: true });
  };

  const persistSave = async () => {
    if (isSaving) return;
    // Persist exactly the snapshot the modal reviewed, never the live canvas — so
    // an AI applyLoopDocument push landing while the modal is open can't slip
    // unreviewed changes into the save or drift the baseline.
    const pending = saveDiff;
    if (!pending) return;

    setIsSaving(true);
    setValidationErrors([]);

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
        setValidationErrors(validationResult.errors);
        return;
      }

      let savedId: string | undefined;
      if (isNewTemplate) {
        const created = await loopTemplateService.create({
          name: pending.snapshot.name,
          description: pending.snapshot.description,
          recoveryPolicy: pending.snapshot.recoveryPolicy,
          nodes: loopNodes,
          edges: loopEdges,
        });
        savedId = created.id;
        setCreatedFromNewCanvas(savedId);
      } else if (selectedTemplate?.id ?? createdFromNewCanvas) {
        savedId = (selectedTemplate?.id ?? createdFromNewCanvas)!;
        await loopTemplateService.update(savedId, {
          name: pending.snapshot.name,
          description: pending.snapshot.description,
          recoveryPolicy: pending.snapshot.recoveryPolicy,
          nodes: loopNodes,
          edges: loopEdges,
          fromRequestId: pending.fromProposalId,
        });
      }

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
            setErrorText(loadErrorMessage(error, "Failed to load the saved loop."));
          }
        }
        showSavedLoop(savedId, saved);
      }
    } catch (error) {
      if (error && typeof error === "object" && "message" in error) {
        setValidationErrors([String((error as { message: string }).message)]);
      } else {
        setValidationErrors(["Failed to save template."]);
      }
    } finally {
      setIsSaving(false);
      setSaveDiff(null);
    }
  };

  return {
    handleNewTemplate,
    handleSave,
    cancelSave,
    persistSave,
    saveDiff,
    isSaving,
  };
}
