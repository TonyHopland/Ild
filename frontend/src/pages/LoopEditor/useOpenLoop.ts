import {
  useState,
  useEffect,
  useRef,
  type Dispatch,
  type RefObject,
  type SetStateAction,
} from "react";
import { useLocation, useNavigate, useNavigationType, useParams } from "react-router";
import type { Node, Edge } from "@xyflow/react";
import { useLatest } from "../../hooks/useLatest";
import type { LoopTemplate, LoopTemplateExport } from "../../types";
import type { Opening } from "./useOpening";
import { unsavedFingerprint } from "./utils/unsavedFingerprint";

/** The canvas a save in flight is writing, as its fingerprint. */
export interface SavingCanvas {
  opening: number;
  clean: string;
}

interface OpenLoopOptions {
  opening: Opening;
  templates: LoopTemplate[];
  templatesRef: RefObject<LoopTemplate[]>;
  templatesLoaded: boolean;
  readOnlyVersion: number | null;
  selectedTemplateRef: RefObject<LoopTemplate | null>;
  isNewTemplateRef: RefObject<boolean>;
  newTemplateNameRef: RefObject<string>;
  createdFromNewCanvasRef: RefObject<string | null>;
  nodesRef: RefObject<Node[]>;
  savingRef: RefObject<SavingCanvas | null>;
  buildExportData: () => LoopTemplateExport;
  isCanvasDirty: () => boolean;
  selectTemplate: (template: LoopTemplate) => void;
  replaceCanvas: (saved: string, clean: string) => void;
  /** Archives or unarchives a listed template; false when that failed. */
  toggleArchived: (template: LoopTemplate) => Promise<boolean>;
  setSelectedTemplate: Dispatch<SetStateAction<LoopTemplate | null>>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setIsNewTemplate: Dispatch<SetStateAction<boolean>>;
  setNewTemplateName: Dispatch<SetStateAction<string>>;
  setReadOnlyVersion: Dispatch<SetStateAction<number | null>>;
  setOpenedTemplateId: Dispatch<SetStateAction<string | null>>;
}

/**
 * What is open on the canvas and the address that names it. Opening a loop, a
 * new one or an old version, and archiving the open one, go through here, which
 * asks before unsaved edits are lost.
 */
export function useOpenLoop({
  opening: { openingRef, isStillOpen },
  templates,
  templatesRef,
  templatesLoaded,
  readOnlyVersion,
  selectedTemplateRef,
  isNewTemplateRef,
  newTemplateNameRef,
  createdFromNewCanvasRef,
  nodesRef,
  savingRef,
  buildExportData,
  isCanvasDirty,
  selectTemplate,
  replaceCanvas,
  toggleArchived,
  setSelectedTemplate,
  setNodes,
  setEdges,
  setIsNewTemplate,
  setNewTemplateName,
  setReadOnlyVersion,
  setOpenedTemplateId,
}: OpenLoopOptions) {
  const navigate = useNavigate();
  const location = useLocation();
  const navigationType = useNavigationType();
  const { templateId: routeTemplateId } = useParams<{ templateId?: string }>();
  const addressRef = useLatest(routeTemplateId ?? null);
  const readOnlyVersionRef = useLatest(readOnlyVersion);

  // The replacement waiting for the human to agree to lose unsaved edits.
  const [question, setQuestion] = useState<{ replace: () => void; keep?: () => void } | null>(null);
  // An address the editor set itself, which the route is not to act on.
  const ownAddressRef = useRef<string | null | undefined>(undefined);
  // The navigation already acted on, so a reload of the list leaves the canvas alone.
  const handledKeyRef = useRef<string | null>(null);
  // Counts what the canvas was asked to show, so an older reply is not acted on.
  const askedRef = useRef(0);

  const shownLoopId = () =>
    selectedTemplateRef.current?.id ?? createdFromNewCanvasRef.current ?? null;

  const hasUnsavedEdits = () => {
    if (readOnlyVersionRef.current !== null) return false;
    if (!shownLoopId() && !isNewTemplateRef.current) return false;
    const untouched =
      isNewTemplateRef.current && nodesRef.current.length === 0 && !newTemplateNameRef.current;
    if (untouched || !isCanvasDirty()) return false;
    const saving = savingRef.current;
    return !(
      saving?.opening === openingRef.current &&
      saving.clean === unsavedFingerprint(buildExportData())
    );
  };

  /** For something to open once it has loaded: tells whether that is no longer wanted. */
  const awaitingCanvas = () => {
    const asked = ++askedRef.current;
    const since = openingRef.current;
    return () => asked !== askedRef.current || !isStillOpen(since);
  };

  const replacingCanvas = (replace: () => void, keep?: () => void) => {
    askedRef.current++;
    if (hasUnsavedEdits()) setQuestion({ replace, keep });
    else replace();
  };

  const setAddress = (id: string | null, replace = false) => {
    if (id === addressRef.current) return;
    ownAddressRef.current = id;
    void navigate(id ? `/loop-editor/${id}` : "/loop-editor", { replace });
  };

  const closeCanvas = () => {
    replaceCanvas("", "");
    setSelectedTemplate(null);
    setNodes([]);
    setEdges([]);
    setReadOnlyVersion(null);
    setIsNewTemplate(false);
    setNewTemplateName("");
    setOpenedTemplateId(null);
  };

  const newLoop = () =>
    replacingCanvas(() => {
      closeCanvas();
      setIsNewTemplate(true);
      setAddress(null);
    });

  const toggleArchive = (template: LoopTemplate) => {
    if (template.isArchived || shownLoopId() !== template.id) {
      void toggleArchived(template);
      return;
    }
    replacingCanvas(() => {
      const since = openingRef.current;
      const agreed = unsavedFingerprint(buildExportData());
      const close = () => {
        closeCanvas();
        setAddress(null);
      };
      void toggleArchived(template).then((archived) => {
        if (!archived || !isStillOpen(since)) return;
        // Edits made while archiving were not agreed to be lost. A question
        // already open covers them.
        if (unsavedFingerprint(buildExportData()) === agreed || !hasUnsavedEdits()) close();
        else {
          askedRef.current++;
          setQuestion((pending) => pending ?? { replace: close });
        }
      });
    });
  };

  // The URL says which loop is open, so a link to `/loop-editor/<id>` opens that
  // loop's graph directly. Each navigation is acted on once.
  const followRoute = () => {
    if (handledKeyRef.current === location.key) return;
    const address = routeTemplateId ?? null;
    const own = ownAddressRef.current;
    ownAddressRef.current = undefined;
    if (own === address) {
      handledKeyRef.current = location.key;
      return;
    }
    askedRef.current++;
    setQuestion(null);

    const shown = shownLoopId();
    // After Back or Forward the address is pushed again, not written over the entry gone to.
    const keep = () => setAddress(shownLoopId(), navigationType !== "POP");
    if (address === null) {
      handledKeyRef.current = location.key;
      if (shown === null) setOpenedTemplateId(null);
      else
        replacingCanvas(() => {
          closeCanvas();
          setAddress(null);
        }, keep);
      return;
    }
    // Navigating to the loop whose old version is shown opens its latest.
    if (address === shown && readOnlyVersionRef.current === null) {
      handledKeyRef.current = location.key;
      setOpenedTemplateId(address);
      return;
    }
    const match = templates.find((template) => template.id === address);
    if (match) {
      handledKeyRef.current = location.key;
      replacingCanvas(() => {
        setOpenedTemplateId(address);
        // The list may have been read again while the question was open.
        selectTemplate(templatesRef.current.find((template) => template.id === address) ?? match);
        setAddress(address);
      }, keep);
      return;
    }
    // A link to a loop that no longer exists goes back to what is open.
    if (templatesLoaded) {
      handledKeyRef.current = location.key;
      setAddress(shown, true);
    }
  };
  const followRouteRef = useLatest(followRoute);

  useEffect(() => {
    followRouteRef.current();
  }, [location.key, templates, templatesLoaded, followRouteRef]);

  return {
    awaitingCanvas,
    replacingCanvas,
    closeCanvas,
    setAddress,
    newLoop,
    toggleArchive,
    confirmingDiscard: question !== null,
    confirmDiscard: () => {
      setQuestion(null);
      question?.replace();
    },
    cancelDiscard: () => {
      setQuestion(null);
      question?.keep?.();
    },
  };
}
