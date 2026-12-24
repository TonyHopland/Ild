import {
  useState,
  useCallback,
  useMemo,
  useRef,
  type Dispatch,
  type RefObject,
  type SetStateAction,
} from "react";
import type { Node, Edge } from "@xyflow/react";
import {
  templateToNodes,
  templateToEdges,
  nodesToLoopNodes,
  storedPushes,
  edgesToLoopNodeEdges,
} from "../../utils/loopGraphConverter";
import type { RoomPushes, LayoutUndo } from "../../utils/loopGroups";
import {
  serializeForExport,
  parseImportFile,
  exportNodesToLoopNodes,
  exportEdgesToLoopNodeEdges,
} from "../../utils/loopTemplateExport";
import { type LoopTemplate, type LoopTemplateExport, RecoveryPolicy } from "../../types";
import type { SavedFrom } from "./useRequestReview";
import { canvasFingerprintOf, type GroupPrompt } from "./utils/canvas";
import { loadErrorMessage } from "./utils/loadErrorMessage";
import { unsavedFingerprint } from "./utils/unsavedFingerprint";

/** The open loop as a document: putting one on the canvas, reading it back, and whether it is saved. */
interface LoopDocumentOptions {
  nodes: Node[];
  edges: Edge[];
  selectedTemplate: LoopTemplate | null;
  isNewTemplate: boolean;
  newTemplateName: string;
  nodesRef: RefObject<Node[]>;
  edgesRef: RefObject<Edge[]>;
  selectedTemplateRef: RefObject<LoopTemplate | null>;
  isNewTemplateRef: RefObject<boolean>;
  newTemplateNameRef: RefObject<string>;
  createdFromNewCanvasRef: RefObject<string | null>;
  roomPushes: RefObject<Map<string, RoomPushes>>;
  reactFlowInstance: RefObject<any>;
  setSelectedTemplate: Dispatch<SetStateAction<LoopTemplate | null>>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setValidationErrors: Dispatch<SetStateAction<string[]>>;
  setSaveSuccess: Dispatch<SetStateAction<boolean>>;
  setIsNewTemplate: Dispatch<SetStateAction<boolean>>;
  setNewTemplateName: Dispatch<SetStateAction<string>>;
  setReadOnlyVersion: Dispatch<SetStateAction<number | null>>;
  setLayoutUndo: Dispatch<SetStateAction<LayoutUndo | null>>;
  setSearchOpen: Dispatch<SetStateAction<boolean>>;
  setGroupPrompt: Dispatch<SetStateAction<GroupPrompt | null>>;
  setCreatedFromNewCanvas: Dispatch<SetStateAction<string | null>>;
  setErrorText: (text: string) => void;
  closeReview: (savedFrom?: SavedFrom) => void;
}

export function useLoopDocument({
  nodes,
  edges,
  selectedTemplate,
  isNewTemplate,
  newTemplateName,
  nodesRef,
  edgesRef,
  selectedTemplateRef,
  isNewTemplateRef,
  newTemplateNameRef,
  createdFromNewCanvasRef,
  roomPushes,
  reactFlowInstance,
  setSelectedTemplate,
  setNodes,
  setEdges,
  setValidationErrors,
  setSaveSuccess,
  setIsNewTemplate,
  setNewTemplateName,
  setReadOnlyVersion,
  setLayoutUndo,
  setSearchOpen,
  setGroupPrompt,
  setCreatedFromNewCanvas,
  setErrorText,
  closeReview,
}: LoopDocumentOptions) {
  // The last document actually persisted to the DB, as a serialized
  // ild-loop-template/v2 string — the true baseline for the save-review diff
  // (ADR-0011). Captured when a template/version loads and refreshed after a
  // successful save; deliberately NOT updated by applyLoopDocument, so AI edits
  // (which overwrite selectedTemplate) still show up as a pending delta at Save.
  const lastSavedExportRef = useRef<string>("");
  // The canvas fingerprint as last loaded (a template, a version, a reviewed
  // proposal) or saved; a canvas that no longer matches it holds unsaved changes.
  // Kept apart from lastSavedExportRef, the save diff's baseline, because a
  // reviewed proposal is loaded but not saved: it is clean here and still a change
  // there.
  const cleanFingerprintRef = useRef<string>("");
  // Bumped when the clean fingerprint moves, so the "Unsaved changes" state follows a save.
  const [cleanVersion, setCleanVersion] = useState(0);

  // Every replacement of the canvas ends the open proposal review, except a
  // save's (`savedFrom` given): that ends the review only if it is the one the
  // save was made from, since another can have opened while the save ran.
  const replaceCanvas = useCallback(
    (saved: string, clean: string, savedFrom?: SavedFrom) => {
      lastSavedExportRef.current = saved;
      cleanFingerprintRef.current = clean;
      setCleanVersion((version) => version + 1);
      setLayoutUndo(null);
      // A save keeps the canvas as it is, so what an open group pushed aside is still to be put back.
      if (!savedFrom) roomPushes.current.clear();
      setSearchOpen(false);
      setGroupPrompt(null);
      if (!savedFrom) setCreatedFromNewCanvas(null);
      closeReview(savedFrom);
    },
    [closeReview],
  );

  const selectTemplate = useCallback(
    (template: LoopTemplate) => {
      replaceCanvas(
        JSON.stringify(serializeForExport(template), null, 2),
        canvasFingerprintOf(template),
      );
      setSelectedTemplate(template);
      roomPushes.current = storedPushes(template.nodes);
      setNodes(templateToNodes(template));
      setEdges(templateToEdges(template));
      setValidationErrors([]);
      setSaveSuccess(false);
      setIsNewTemplate(false);
      setNewTemplateName("");
      setReadOnlyVersion(null);
    },
    [setEdges, setNodes, replaceCanvas],
  );

  // --- Export ---
  // Issue #5: nodes/edges change on every React Flow interaction, so we read
  // them from refs inside the handler instead of capturing in useCallback deps.
  // The same builder backs the loop editor context relay (ADR-0011), which reads
  // the metadata from refs too, so the document the chat sees is always the live
  // graph as-of the moment it is pulled.
  const buildExportData = useCallback((): LoopTemplateExport => {
    const loopNodes = nodesToLoopNodes(nodesRef.current, roomPushes.current);
    const loopEdges = edgesToLoopNodeEdges(edgesRef.current);

    const exportTemplate: LoopTemplate = selectedTemplateRef.current
      ? {
          ...selectedTemplateRef.current,
          nodes: loopNodes,
          edges: loopEdges,
        }
      : {
          id: "",
          name: newTemplateNameRef.current || "Untitled",
          description: "",
          version: 0,
          recoveryPolicy: RecoveryPolicy.AutoResume,
          nodes: loopNodes,
          edges: loopEdges,
          createdAt: new Date().toISOString(),
          updatedAt: new Date().toISOString(),
          isArchived: false,
        };

    return serializeForExport(exportTemplate);
  }, []);

  const fitCanvas = useCallback(() => {
    // After the new positions have been drawn.
    requestAnimationFrame(() => void reactFlowInstance.current?.fitView?.({ duration: 300 }));
  }, []);

  // Replaces the open loop with `rawDocument` as transient unsaved state, and
  // returns what it now holds; null, leaving it untouched, when nothing is open
  // or the document is malformed (reported under `rejectedAs`).
  const loadDocument = useCallback(
    (rawDocument: string, rejectedAs: string): LoopTemplate | null => {
      // Only apply when a loop is actually open; otherwise the canvas is showing
      // the empty-state and there is nothing to replace.
      if (
        !selectedTemplateRef.current &&
        !isNewTemplateRef.current &&
        !createdFromNewCanvasRef.current
      )
        return null;

      // A programmatic import into transient unsaved state: reuse the import
      // validator, and on a malformed document leave the loop untouched.
      // parseImportFile returns { ok: false } for bad input, but guard against an
      // unexpected throw too so a rogue payload can never crash the render.
      let result;
      try {
        result = parseImportFile(rawDocument);
      } catch (error) {
        setErrorText(`${rejectedAs}: ${loadErrorMessage(error, "Invalid loop document.")}`);
        return null;
      }
      if (!result.ok) {
        setErrorText(`${rejectedAs}: ${result.error}`);
        return null;
      }

      const parsed = result.data;
      const loopNodes = exportNodesToLoopNodes(parsed.nodes);
      const loopEdges = exportEdgesToLoopNodeEdges(parsed.edges);
      const base = selectedTemplateRef.current;
      const applied: LoopTemplate = base
        ? {
            ...base,
            name: parsed.name,
            description: parsed.description,
            recoveryPolicy: parsed.recoveryPolicy,
            nodes: loopNodes,
            edges: loopEdges,
          }
        : {
            id: "",
            name: parsed.name,
            description: parsed.description,
            version: 0,
            recoveryPolicy: parsed.recoveryPolicy,
            nodes: loopNodes,
            edges: loopEdges,
            createdAt: new Date().toISOString(),
            updatedAt: new Date().toISOString(),
            isArchived: false,
          };

      // An empty canvas was never fitted: there was nothing to fit.
      if (nodesRef.current.length === 0) fitCanvas();
      setNodes(templateToNodes(applied));
      setLayoutUndo(null);
      roomPushes.current = storedPushes(applied.nodes);
      setEdges(templateToEdges(applied));
      // Keep the editor's saveable metadata in step so a subsequent human Save
      // persists exactly what the AI produced.
      if (base) setSelectedTemplate(applied);
      else setNewTemplateName(parsed.name);
      return applied;
    },
    [setNodes, setEdges, setSelectedTemplate, setNewTemplateName, setErrorText, fitCanvas],
  );

  const applyLoopDocument = useCallback(
    (rawDocument: string) => void loadDocument(rawDocument, "AI loop edit rejected"),
    [loadDocument],
  );

  const isCanvasDirty = useCallback(
    () => unsavedFingerprint(buildExportData()) !== cleanFingerprintRef.current,
    [buildExportData],
  );

  const markClean = useCallback((loaded: LoopTemplate) => {
    cleanFingerprintRef.current = canvasFingerprintOf(loaded);
    setCleanVersion((version) => version + 1);
  }, []);

  // Dirty is read off the live canvas against the last clean fingerprint; the
  // version ticks when a save or a load moves that baseline.
  const unsaved = useMemo(
    () => isCanvasDirty(),
    // eslint-disable-next-line react-hooks/exhaustive-deps -- nodes, edges and the template are what the export is made of
    [isCanvasDirty, nodes, edges, selectedTemplate, newTemplateName, isNewTemplate, cleanVersion],
  );

  return {
    lastSavedExportRef,
    replaceCanvas,
    selectTemplate,
    buildExportData,
    fitCanvas,
    loadDocument,
    applyLoopDocument,
    isCanvasDirty,
    markClean,
    unsaved,
  };
}
