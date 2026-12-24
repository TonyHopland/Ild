import { useState, useCallback, type Dispatch, type RefObject, type SetStateAction } from "react";
import type { NavigateFunction } from "react-router";
import type { Node, Edge } from "@xyflow/react";
import { loopTemplateService } from "../../services/auth";
import { templateToNodes, templateToEdges, storedPushes } from "../../utils/loopGraphConverter";
import type { RoomPushes } from "../../utils/loopGroups";
import { serializeForExport } from "../../utils/loopTemplateExport";
import type { LoopTemplate } from "../../types";
import type { LoopTemplateVersion } from "./types";
import type { SavedFrom } from "./useRequestReview";
import { canvasFingerprintOf } from "./utils/canvas";
import { loadErrorMessage } from "./utils/loadErrorMessage";

/** A loop's old versions: listing them, opening one read-only, and leaving it. */
interface VersionHistoryOptions {
  routeTemplateId: string | undefined;
  navigate: NavigateFunction;
  selectedTemplateRef: RefObject<LoopTemplate | null>;
  templatesRef: RefObject<LoopTemplate[]>;
  roomPushes: RefObject<Map<string, RoomPushes>>;
  replaceCanvas: (saved: string, clean: string, savedFrom?: SavedFrom) => void;
  setSelectedTemplate: Dispatch<SetStateAction<LoopTemplate | null>>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setReadOnlyVersion: Dispatch<SetStateAction<number | null>>;
  setValidationErrors: Dispatch<SetStateAction<string[]>>;
  setSaveSuccess: Dispatch<SetStateAction<boolean>>;
  setIsNewTemplate: Dispatch<SetStateAction<boolean>>;
  setErrorText: (text: string) => void;
}

export function useVersionHistory({
  routeTemplateId,
  navigate,
  selectedTemplateRef,
  templatesRef,
  roomPushes,
  replaceCanvas,
  setSelectedTemplate,
  setNodes,
  setEdges,
  setReadOnlyVersion,
  setValidationErrors,
  setSaveSuccess,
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

  const handleSelectVersion = useCallback(
    async (loopTemplateId: string, versionNumber: number) => {
      try {
        const graph = await loopTemplateService.getVersionGraph(loopTemplateId, versionNumber);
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
        setValidationErrors([]);
        setSaveSuccess(false);
        setIsNewTemplate(false);
      } catch (error) {
        setErrorText(loadErrorMessage(error, "Failed to load version."));
      }
    },
    [setEdges, setNodes, replaceCanvas],
  );

  const exitReadOnlyMode = () => {
    replaceCanvas("", "");
    setReadOnlyVersion(null);
    setSelectedTemplate(null);
    setNodes([]);
    setEdges([]);
    if (routeTemplateId) void navigate("/loop-editor");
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
