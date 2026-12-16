import { useCallback, useMemo, useState } from "react";
import type { Node } from "@xyflow/react";
import { nodeHasNamedOutputs } from "../../utils/edgeUtils";
import {
  applyOutputChoices,
  fixedNamedOutputs,
  hasSettingsProblems,
  mergeOutputs,
  nodeSettingsProblems,
  outputRenames,
  outputRowsOf,
  outputsAreDerived,
  routedOutputNames,
  unroutedRows,
  type FixedOutputs,
  type OutputChoice,
  type OutputRow,
} from "../../utils/nodeOutputs";
import {
  type AiMatchRule,
  type AiProvider,
  type ConditionCase,
  type VariableAssignment,
  NodeType,
} from "../../types";
import type { NodeSettingsSnapshot } from "./types";
import { sessionPlaceholderError } from "./utils/sessionPlaceholder";
import { resolveProviderForTag } from "../../utils/providerTags";
import { resolveToolSelection } from "./utils/toolSelection";

/** Pass-through default for a Condition node's Subject and Output templates. */
export const CONDITION_DEFAULT_TEMPLATE = "{{Node.Input}}";
/** A new Condition switch starts with one TextMatches case routing to "true". */
export const CONDITION_DEFAULT_CASE: ConditionCase = {
  variant: "TextMatches",
  subject: "",
  pattern: "",
  tag: "",
  edgeName: "true",
};
/** A new Condition switch's default edge, taken when no case matches. */
export const CONDITION_DEFAULT_EDGE = "false";

/** Reads an AI node's ordered output-match rules from its config. */
function readMatchRules(config: Record<string, unknown>): AiMatchRule[] {
  const rules = config.matchRules;
  if (!Array.isArray(rules)) return [];
  return rules
    .map((rule) => ({
      pattern: String((rule as AiMatchRule)?.pattern ?? ""),
      edgeName: String((rule as AiMatchRule)?.edgeName ?? ""),
    }))
    .filter((rule) => rule.pattern !== "" || rule.edgeName !== "");
}

/**
 * Reads a Condition switch's ordered cases from its config. A node with no
 * `cases` yet (a freshly dropped node whose defaults have not been written)
 * opens on a single starter case. (Pre-switch true/false configs are upgraded
 * by the backend's one-time migration, so no legacy shape reaches the editor.)
 */
function readConditionCases(config: Record<string, unknown>): ConditionCase[] {
  const raw = config.cases;
  if (Array.isArray(raw)) {
    return raw.map((c) => ({
      variant: String((c as ConditionCase)?.variant ?? CONDITION_DEFAULT_CASE.variant),
      subject: String((c as ConditionCase)?.subject ?? ""),
      pattern: String((c as ConditionCase)?.pattern ?? ""),
      tag: String((c as ConditionCase)?.tag ?? ""),
      edgeName: String((c as ConditionCase)?.edgeName ?? ""),
    }));
  }
  return [{ ...CONDITION_DEFAULT_CASE }];
}

/**
 * Reads a Set Variable node's assignments. A node with none yet opens with one
 * empty row to fill in.
 */
function readAssignments(config: Record<string, unknown>): VariableAssignment[] {
  const raw = config.assignments;
  if (Array.isArray(raw) && raw.length > 0) {
    return raw.map((a) => ({
      name: String((a as VariableAssignment)?.name ?? ""),
      value: String((a as VariableAssignment)?.value ?? ""),
      ...((a as VariableAssignment)?.mode === "append" ? { mode: "append" as const } : {}),
    }));
  }
  return [{ name: "", value: "" }];
}

/** The check names a Check node runs, as the comma separated text the settings edit; empty runs every check. */
function readCheckNames(config: Record<string, unknown>): string {
  const raw = config.checks;
  return Array.isArray(raw) ? raw.map(String).join(", ") : "";
}

function parseCheckNames(text: string): string[] {
  return text
    .split(",")
    .map((name) => name.trim())
    .filter((name) => name !== "");
}

/**
 * Reads a Condition switch's default output. A missing one reads as blank,
 * which the settings show as an error to fix rather than filling in a guess.
 */
function readConditionDefaultEdge(config: Record<string, unknown>): string {
  return typeof config.defaultEdge === "string" ? config.defaultEdge : "";
}

/** What saving a node's settings draft came to: problems the form already shows, a refusal to report, or the node's new settings. */
export type NodeSettingsSave =
  | { status: "problems" }
  | { status: "refused"; error: string }
  | {
      status: "saved";
      /** The node as the canvas holds it now, with the draft's label and config. */
      apply: (node: Node) => Node;
      renames: ReturnType<typeof outputRenames>;
      deleted: Set<string>;
    };

/**
 * The draft of one node's settings while its form is open: read from the node when the form opens, edited field by
 * field, and turned into the node's new label and config, with the output renames and deletions its edges follow.
 */
export function useNodeSettingsDraft(aiProviders: AiProvider[], fixedOutputs: FixedOutputs) {
  const [nodeLabel, setNodeLabel] = useState("");
  const [cmdCommand, setCmdCommand] = useState("");
  const [aiPrompt, setAiPrompt] = useState("");
  const [aiProviderTag, setAiProviderTag] = useState("");
  const [aiTools, setAiTools] = useState<string[]>([]);
  const [aiMatchRules, setAiMatchRules] = useState<AiMatchRule[]>([]);
  const [outputRows, setOutputRows] = useState<OutputRow[]>([]);
  // The choices made in this edit for outputs that have no row: success,
  // failure and the fixed outputs the node does not declare yet.
  const [outputChoices, setOutputChoices] = useState<ReadonlyMap<string, OutputChoice>>(new Map());
  const [aiUseSession, setAiUseSession] = useState(false);
  const [aiSessionPlaceholder, setAiSessionPlaceholder] = useState("");
  const [aiForkFromPlaceholder, setAiForkFromPlaceholder] = useState("");
  const [startCreateWorktree, setStartCreateWorktree] = useState(true);
  const [startRunInstall, setStartRunInstall] = useState(false);
  const [humanInputLabel, setHumanInputLabel] = useState("");
  const [humanPrompt, setHumanPrompt] = useState("");
  const [promptNodePrompt, setPromptNodePrompt] = useState("");
  const [prDescriptionTemplate, setPrDescriptionTemplate] = useState("");
  const [conditionCases, setConditionCases] = useState<ConditionCase[]>([]);
  const [conditionDefaultEdge, setConditionDefaultEdge] = useState("");
  const [conditionOutput, setConditionOutput] = useState(CONDITION_DEFAULT_TEMPLATE);
  const [assignments, setAssignments] = useState<VariableAssignment[]>([]);
  const [checkNames, setCheckNames] = useState("");
  const [original, setOriginal] = useState<NodeSettingsSnapshot | null>(null);

  const resolvedAiProvider = useMemo(
    () => resolveProviderForTag(aiProviders, aiProviderTag).provider,
    [aiProviders, aiProviderTag],
  );

  const open = useCallback(
    (node: Node) => {
      const data = node.data as {
        label: string;
        type: string;
        config?: Record<string, unknown>;
      };
      const config = data.config || {};
      const nodeAiProviderTag = (config.aiProviderTag as string) || "";
      const activeProvider = resolveProviderForTag(aiProviders, nodeAiProviderTag).provider;
      const resolvedAiTools = resolveToolSelection(activeProvider, config.toolAllowlist);
      const nodeOutputRows = outputRowsOf(data.type as NodeType, config);

      setNodeLabel(data.label || "");
      setCmdCommand((config.command as string) || "");
      setAiPrompt((config.prompt as string) || "");
      setAiProviderTag(nodeAiProviderTag);
      setAiTools(resolvedAiTools);
      setAiMatchRules(readMatchRules(config));
      setOutputRows(nodeOutputRows);
      setOutputChoices(new Map());
      setAiUseSession((config.useSession as boolean | undefined) ?? false);
      setAiSessionPlaceholder((config.sessionPlaceholder as string) || "");
      setAiForkFromPlaceholder((config.forkFromPlaceholder as string) || "");
      setStartCreateWorktree((config.createWorktree as boolean) ?? true);
      setStartRunInstall((config.runInstall as boolean) ?? false);
      setHumanInputLabel((config.inputLabel as string) || "");
      setHumanPrompt((config.prompt as string) || "");
      setPromptNodePrompt((config.prompt as string) || "");
      setPrDescriptionTemplate((config.prDescriptionTemplate as string) || "");
      setConditionCases(readConditionCases(config));
      setConditionDefaultEdge(readConditionDefaultEdge(config));
      setConditionOutput((config.output as string) ?? CONDITION_DEFAULT_TEMPLATE);
      setAssignments(readAssignments(config));
      setCheckNames(readCheckNames(config));

      setOriginal({
        label: data.label || "",
        cmdCommand: (config.command as string) || "",
        aiPrompt: (config.prompt as string) || "",
        aiProviderTag: nodeAiProviderTag,
        aiTools: resolvedAiTools,
        aiMatchRules: readMatchRules(config),
        outputRows: nodeOutputRows,
        aiUseSession: (config.useSession as boolean | undefined) ?? false,
        aiSessionPlaceholder: (config.sessionPlaceholder as string) || "",
        aiForkFromPlaceholder: (config.forkFromPlaceholder as string) || "",
        startCreateWorktree: (config.createWorktree as boolean) ?? true,
        startRunInstall: (config.runInstall as boolean) ?? false,
        humanInputLabel: (config.inputLabel as string) || "",
        humanPrompt: (config.prompt as string) || "",
        promptNodePrompt: (config.prompt as string) || "",
        prDescriptionTemplate: (config.prDescriptionTemplate as string) || "",
        conditionCases: readConditionCases(config),
        conditionDefaultEdge: readConditionDefaultEdge(config),
        conditionOutput: (config.output as string) ?? CONDITION_DEFAULT_TEMPLATE,
        assignments: readAssignments(config),
        checkNames: readCheckNames(config),
      });
    },
    [aiProviders],
  );

  // A keystroke that still resolves to the same provider keeps the node's
  // allowlist; only a change of provider resets it.
  const changeAiProviderTag = useCallback(
    (nextTag: string) => {
      setAiProviderTag(nextTag);
      const next = resolveProviderForTag(aiProviders, nextTag).provider;
      if (next?.id === resolvedAiProvider?.id) return;
      setAiTools(resolveToolSelection(next, undefined));
    },
    [aiProviders, resolvedAiProvider],
  );

  const changeOutputChoice = (name: string, choice: OutputChoice) =>
    setOutputChoices((choices) => new Map(choices).set(name, { ...choices.get(name), ...choice }));

  const save = (node: Node): NodeSettingsSave => {
    const type = (node.data as { type: NodeType }).type;

    // The modal shows these problems where they are; saving is refused here as
    // well, so nothing the server would reject reaches the canvas.
    const problems = nodeSettingsProblems(type, {
      rows: outputRows,
      fixed: fixedNamedOutputs(type, fixedOutputs),
      matchRules: aiMatchRules,
      cases: conditionCases,
      defaultEdge: conditionDefaultEdge,
    });
    if (hasSettingsProblems(problems)) return { status: "problems" };

    if (type === NodeType.AI && aiUseSession && !aiSessionPlaceholder.trim()) {
      return {
        status: "refused",
        error: "AI nodes with Use Session enabled must set a session placeholder.",
      };
    }

    // Session names are templated on a narrower grammar than prompts. The
    // server rejects the same shapes; catching them here saves a save round
    // trip, and — unlike a silent rewrite — leaves the author's text intact.
    if (type === NodeType.AI && aiUseSession) {
      const placeholderError =
        sessionPlaceholderError("Session name", aiSessionPlaceholder) ??
        sessionPlaceholderError("Fork from", aiForkFromPlaceholder);
      if (placeholderError) {
        return { status: "refused", error: placeholderError };
      }
    }

    // A renamed output takes the references to it along: this node's rules,
    // cases and default, and the Custom edges wired from it. A deleted one
    // takes its Custom edges with it; the dialog that confirmed the delete has
    // already removed its rules and cases.
    const derived = outputsAreDerived(type);
    const dropped = derived
      ? unroutedRows(
          outputRows,
          routedOutputNames(type, {
            matchRules: aiMatchRules,
            cases: conditionCases,
            defaultEdge: conditionDefaultEdge,
          }),
        )
      : [];
    const savedRows = outputRows.filter((row) => !dropped.includes(row));
    const renames = outputRenames(savedRows);
    const kept = new Set(savedRows.map((row) => row.originalName));
    const deleted = new Set(
      (original?.outputRows ?? [])
        .map((row) => row.originalName)
        .filter((name): name is string => name !== null && !kept.has(name)),
    );
    let referenced: string[] = [];

    const config: Record<string, unknown> = {};
    if (type === NodeType.Cmd) {
      config.command = cmdCommand;
    } else if (type === NodeType.AI) {
      config.prompt = aiPrompt;
      config.useSession = aiUseSession;
      config.aiProviderTag = aiProviderTag.trim() || undefined;
      config.aiProviderId = undefined;
      config.toolAllowlist = aiTools;
      config.adapterConfig = undefined;
      const cleanRules = aiMatchRules
        .map((rule) => ({ pattern: rule.pattern.trim(), edgeName: rule.edgeName.trim() }))
        .filter((rule) => rule.pattern !== "" && rule.edgeName !== "");
      config.matchRules = cleanRules;
      referenced = cleanRules.map((rule) => rule.edgeName);
      config.sessionPlaceholder = aiUseSession ? aiSessionPlaceholder.trim() : undefined;
      // A fork-from source is only meaningful with a managed session; an empty
      // value clears it so the node grows its session in place.
      const trimmedForkFrom = aiForkFromPlaceholder.trim();
      config.forkFromPlaceholder = aiUseSession && trimmedForkFrom ? trimmedForkFrom : undefined;
    } else if (type === NodeType.Start) {
      config.createWorktree = startCreateWorktree;
      config.runInstall = startRunInstall;
    } else if (type === NodeType.Human) {
      config.inputLabel = humanInputLabel;
      if (humanPrompt) config.prompt = humanPrompt;
    } else if (type === NodeType.Prompt) {
      if (promptNodePrompt) config.prompt = promptNodePrompt;
    } else if (type === NodeType.PR) {
      if (prDescriptionTemplate) config.prDescriptionTemplate = prDescriptionTemplate;
      config.prCommentTemplate = undefined;
    } else if (type === NodeType.Condition) {
      // Persist the switch: each case keeps only the params its variant uses,
      // plus the default edge and pass-through output. Clear the legacy
      // top-level predicate keys so a migrated node never keeps stale
      // variant/subject/pattern/tag behind.
      config.cases = conditionCases.map((c) => {
        const variant = c.variant.trim() || CONDITION_DEFAULT_CASE.variant;
        const persisted: Record<string, unknown> = { variant, edgeName: c.edgeName.trim() };
        // Include only the params the chosen variant uses (PrExists uses none),
        // matching the shape the backend migrator writes and the executor reads.
        if (variant === "TextMatches") {
          persisted.subject = c.subject.trim() || CONDITION_DEFAULT_TEMPLATE;
          persisted.pattern = c.pattern;
        } else if (variant === "HasTag") {
          persisted.tag = c.tag.trim();
        }
        return persisted;
      });
      const defaultEdge = conditionDefaultEdge.trim();
      config.defaultEdge = defaultEdge;
      referenced = [...conditionCases.map((c) => c.edgeName.trim()), defaultEdge];
      config.output = conditionOutput.trim() || CONDITION_DEFAULT_TEMPLATE;
      config.variant = undefined;
      config.subject = undefined;
      config.pattern = undefined;
      config.tag = undefined;
    } else if (type === NodeType.SetVariable) {
      config.assignments = assignments.map(({ name, value, mode }) =>
        mode === "append" ? { name, value, mode } : { name, value },
      );
    } else if (type === NodeType.Check) {
      config.checks = parseCheckNames(checkNames);
    }

    setOriginal(null);
    return {
      status: "saved",
      apply: (canvasNode) => {
        const current = (canvasNode.data as { config?: Record<string, unknown> }).config;
        const named = nodeHasNamedOutputs(type);
        const chosen = applyOutputChoices(
          named ? mergeOutputs(current?.outputs, savedRows, referenced) : current?.outputs,
          type,
          fixedOutputs.get(type) ?? [],
          outputChoices,
        );
        const outputs =
          named || Array.isArray(current?.outputs) || chosen.length > 0 ? { outputs: chosen } : {};
        return {
          ...canvasNode,
          data: {
            ...canvasNode.data,
            label: nodeLabel,
            config: { ...current, ...config, ...outputs },
          },
        };
      },
      renames,
      deleted,
    };
  };

  const discard = () => {
    if (original) {
      setNodeLabel(original.label);
      setCmdCommand(original.cmdCommand);
      setAiPrompt(original.aiPrompt);
      setAiProviderTag(original.aiProviderTag);
      setAiTools(original.aiTools);
      setAiMatchRules(original.aiMatchRules);
      setOutputRows(original.outputRows);
      setAiUseSession(original.aiUseSession);
      setAiSessionPlaceholder(original.aiSessionPlaceholder);
      setAiForkFromPlaceholder(original.aiForkFromPlaceholder);
      setStartCreateWorktree(original.startCreateWorktree);
      setStartRunInstall(original.startRunInstall);
      setHumanInputLabel(original.humanInputLabel);
      setHumanPrompt(original.humanPrompt);
      setPromptNodePrompt(original.promptNodePrompt);
      setPrDescriptionTemplate(original.prDescriptionTemplate);
      setConditionCases(original.conditionCases);
      setConditionDefaultEdge(original.conditionDefaultEdge);
      setConditionOutput(original.conditionOutput);
      setAssignments(original.assignments);
      setCheckNames(original.checkNames);
    }
    setOriginal(null);
  };

  return {
    nodeLabel,
    setNodeLabel,
    cmdCommand,
    setCmdCommand,
    aiPrompt,
    setAiPrompt,
    aiProviderTag,
    changeAiProviderTag,
    aiTools,
    setAiTools,
    aiMatchRules,
    setAiMatchRules,
    outputRows,
    setOutputRows,
    outputChoices,
    changeOutputChoice,
    aiUseSession,
    setAiUseSession,
    aiSessionPlaceholder,
    setAiSessionPlaceholder,
    aiForkFromPlaceholder,
    setAiForkFromPlaceholder,
    startCreateWorktree,
    setStartCreateWorktree,
    startRunInstall,
    setStartRunInstall,
    humanInputLabel,
    setHumanInputLabel,
    humanPrompt,
    setHumanPrompt,
    promptNodePrompt,
    setPromptNodePrompt,
    prDescriptionTemplate,
    setPrDescriptionTemplate,
    conditionCases,
    setConditionCases,
    conditionDefaultEdge,
    setConditionDefaultEdge,
    conditionOutput,
    setConditionOutput,
    assignments,
    setAssignments,
    checkNames,
    setCheckNames,
    resolvedAiProvider,
    open,
    save,
    discard,
  };
}
