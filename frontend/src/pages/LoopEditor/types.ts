import type { AiMatchRule, ConditionCase, VariableAssignment } from "../../types";
import type { OutputRow } from "../../utils/nodeOutputs";

/** Per-file outcome shown after a (possibly multi-file) template import. */
export interface ImportFeedbackItem {
  filename: string;
  status: "success" | "error" | "skipped";
  message: string;
}

export interface SessionPlaceholderUsage {
  name: string;
  count: number;
  /** The name interpolates a loop variable, so it is one session per value at run time — not one session. */
  templated?: boolean;
}

export interface NodeSettingsSnapshot {
  label: string;
  cmdCommand: string;
  aiPrompt: string;
  aiProviderTag: string;
  aiTools: string[];
  aiMatchRules: AiMatchRule[];
  outputRows: OutputRow[];
  aiUseSession: boolean;
  aiSessionPlaceholder: string;
  aiForkFromPlaceholder: string;
  startCreateWorktree: boolean;
  startRunInstall: boolean;
  humanInputLabel: string;
  humanPrompt: string;
  promptNodePrompt: string;
  prDescriptionTemplate: string;
  conditionCases: ConditionCase[];
  conditionDefaultEdge: string;
  conditionOutput: string;
  assignments: VariableAssignment[];
  checkNames: string;
}

export interface LoopTemplateVersion {
  id: string;
  loopTemplateId: string;
  versionNumber: number;
  createdAt: string;
  nodeCount?: number | null;
}
