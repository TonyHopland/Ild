import { useState, useRef, type Dispatch, type RefObject, type SetStateAction } from "react";
import type { Node, Edge } from "@xyflow/react";
import { loopTemplateService } from "../../services/auth";
import { templateToNodes, templateToEdges, storedPushes } from "../../utils/loopGraphConverter";
import type { RoomPushes } from "../../utils/loopGroups";
import { serializeForExport } from "../../utils/loopTemplateExport";
import type { LoopTemplate } from "../../types";
import type { LoopTemplateVersion } from "./types";
import { canvasFingerprintOf } from "./utils/canvas";
import { loadErrorMessage } from "./utils/loadErrorMessage";
import type { Opening } from "./useOpening";

interface VersionHistoryOptions {
  opening: Opening;
  replacingCanvas: (replace: () => void) => void;
  closeCanvas: () => void;
  setAddress: (id: string | null) => void;
  setOpenedTemplateId: Dispatch<SetStateAction<string | null>>;
  selectedTemplateRef: RefObject<LoopTemplate | null>;
  templatesRef: RefObject<LoopTemplate[]>;
  roomPushes: RefObject<Map<string, RoomPushes>>;
  replaceCanvas: (saved: string, clean: string) => void;
  setSelectedTemplate: Dispatch<SetStateAction<LoopTemplate | null>>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setReadOnlyVersion: Dispatch<SetStateAction<number | null>>;
  setIsNewTemplate: Dispatch<SetStateAction<boolean>>;
  setErrorText: (text: string) => void;
}

/** A loop's old versions: listing them, opening one read-only, and leaving it. */
export function useVersionHistory({
  opening: { openingRef, isStillOpen },
  replacingCanvas,
  closeCanvas,
  setAddress,
  setOpenedTemplateId,
  selectedTemplateRef,
  templatesRef,
  roomPushes,
  replaceCanvas,
  setSelectedTemplate,
  setNodes,
  setEdges,
  setReadOnlyVersion,
  setIsNewTemplate,
  setErrorText,
}: VersionHistoryOptions) {
  const [showVersionHistory, setShowVersionHistory] = useState(false);
  const [versionHistory, setVersionHistory] = useState<LoopTemplateVersion[]>([]);

  const handleShowVersionHistory = async (template: LoopTemplate) => {
    try {
      const versions = (await loopTemplateService.getVersions(
        template.id,
      )) as LoopTemplateVersion[];
      setVersionHistory(versions);
      setShowVersionHistory(true);
    } catch (error) {
      setErrorText(loadErrorMessage(error, "Failed to load versions."));
    }
  };

  // Only the latest version asked for is opened, and not over something opened since.
  const requestRef = useRef(0);

  const handleSelectVersion = async (loopTemplateId: string, versionNumber: number) => {
    const request = ++requestRef.current;
    const since = openingRef.current;
    const isLate = () => request !== requestRef.current || !isStillOpen(since);
    try {
      const graph = await loopTemplateService.getVersionGraph(loopTemplateId, versionNumber);
      if (isLate()) return;
      // A version is only its graph; the rest is the loop's. The open loop can
      // be missing from the list: saved while the list could not be reloaded.
      const open = selectedTemplateRef.current;
      const loop =
        templatesRef.current.find((template) => template.id === loopTemplateId) ??
        (open?.id === loopTemplateId ? open : undefined);
      if (!loop) {
        setErrorText("Failed to load version: its loop is not in the list.");
        return;
      }
      const version: LoopTemplate = {
        ...loop,
        nodes: graph.nodes,
        edges: graph.edges,
      };
      replacingCanvas(() => {
        replaceCanvas(
          JSON.stringify(serializeForExport(version), null, 2),
          canvasFingerprintOf(version),
        );
        setSelectedTemplate(version);
        roomPushes.current = storedPushes(version.nodes);
        setNodes(templateToNodes(version));
        setEdges(templateToEdges(version));
        setReadOnlyVersion(versionNumber);
        setShowVersionHistory(false);
        setIsNewTemplate(false);
        setOpenedTemplateId(loopTemplateId);
        setAddress(loopTemplateId);
      });
    } catch (error) {
      if (!isLate()) setErrorText(loadErrorMessage(error, "Failed to load version."));
    }
  };

  const exitReadOnlyMode = () => {
    closeCanvas();
    setAddress(null);
  };

  return {
    showVersionHistory,
    setShowVersionHistory,
    versionHistory,
    handleShowVersionHistory,
    handleSelectVersion,
    exitReadOnlyMode,
  };
}
