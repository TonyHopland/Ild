import { useState, useEffect, useCallback, useRef } from "react";
import { loopTemplateService, aiAgentService } from "../../services/auth";
import type { AiAgent, LoopTemplate } from "../../types";
import { loadErrorMessage } from "./utils/loadErrorMessage";

/** The template list and the AI agents, and what the sidebar does to a listed template. */
export function useLoopTemplates(setErrorText: (text: string) => void) {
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

  const handleArchiveToggle = async (template: LoopTemplate): Promise<boolean> => {
    try {
      if (template.isArchived) await loopTemplateService.unarchive(template.id);
      else await loopTemplateService.archive(template.id);
      void loadTemplates();
      return true;
    } catch (error) {
      setErrorText(loadErrorMessage(error, "Failed to update template."));
      return false;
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
