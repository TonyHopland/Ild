import {
  useState,
  useEffect,
  useCallback,
  useRef,
  type Dispatch,
  type SetStateAction,
} from "react";
import type { NavigateFunction } from "react-router";
import type { Node, Edge } from "@xyflow/react";
import { loopTemplateService, aiAgentService } from "../../services/auth";
import type { AiAgent, LoopTemplate } from "../../types";
import type { SavedFrom } from "./useRequestReview";
import { loadErrorMessage } from "./utils/loadErrorMessage";

/** The template list and the AI agents, and what the sidebar does to a listed template. */
interface LoopTemplatesOptions {
  selectedTemplate: LoopTemplate | null;
  setSelectedTemplate: Dispatch<SetStateAction<LoopTemplate | null>>;
  setNodes: Dispatch<SetStateAction<Node[]>>;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setReadOnlyVersion: Dispatch<SetStateAction<number | null>>;
  setErrorText: (text: string) => void;
  routeTemplateId: string | undefined;
  navigate: NavigateFunction;
  replaceCanvas: (saved: string, clean: string, savedFrom?: SavedFrom) => void;
}

export function useLoopTemplates({
  selectedTemplate,
  setSelectedTemplate,
  setNodes,
  setEdges,
  setReadOnlyVersion,
  setErrorText,
  routeTemplateId,
  navigate,
  replaceCanvas,
}: LoopTemplatesOptions) {
  const [templates, setTemplates] = useState<LoopTemplate[]>([]);
  const [templatesLoaded, setTemplatesLoaded] = useState(false);
  const [aiAgents, setAiAgents] = useState<AiAgent[]>([]);
  const [cloningTemplateId, setCloningTemplateId] = useState<string | null>(null);
  const [cloneName, setCloneName] = useState("");
  const [showArchived, setShowArchived] = useState(false);

  const templatesRef = useRef<LoopTemplate[]>([]);

  useEffect(() => {
    void loadTemplates();
    void loadAiAgents();
  }, []);

  // Resolves to the list as it now is: the one just read, or the last one when the read failed.
  const loadTemplates = useCallback(async (): Promise<LoopTemplate[]> => {
    try {
      const data = await loopTemplateService.getAll({ includeArchived: true });
      setTemplates(data);
      templatesRef.current = data;
    } catch (error) {
      setErrorText(loadErrorMessage(error, "Failed to load loop templates."));
    } finally {
      setTemplatesLoaded(true);
    }
    return templatesRef.current;
  }, []);

  const loadAiAgents = async () => {
    try {
      const data = await aiAgentService.getAll();
      setAiAgents(Array.isArray(data) ? data : []);
    } catch (error) {
      setErrorText(loadErrorMessage(error, "Failed to load AI agents."));
    }
  };

  const handleClone = async (template: LoopTemplate) => {
    if (!cloneName.trim()) return;
    try {
      await loopTemplateService.clone(template.id, cloneName.trim());
      setCloningTemplateId(null);
      setCloneName("");
      void loadTemplates();
    } catch (error) {
      setErrorText(loadErrorMessage(error, "Failed to clone template."));
    }
  };

  const handleArchiveToggle = async (template: LoopTemplate) => {
    try {
      if (template.isArchived) {
        await loopTemplateService.unarchive(template.id);
      } else {
        await loopTemplateService.archive(template.id);
        if (selectedTemplate?.id === template.id) {
          replaceCanvas("", "");
          setSelectedTemplate(null);
          setNodes([]);
          setEdges([]);
          setReadOnlyVersion(null);
          if (routeTemplateId) void navigate("/loop-editor");
        }
      }
      void loadTemplates();
    } catch (error) {
      setErrorText(loadErrorMessage(error, "Failed to update template."));
    }
  };

  return {
    templates,
    templatesLoaded,
    templatesRef,
    aiAgents,
    showArchived,
    setShowArchived,
    cloningTemplateId,
    setCloningTemplateId,
    cloneName,
    setCloneName,
    loadTemplates,
    handleClone,
    handleArchiveToggle,
  };
}
