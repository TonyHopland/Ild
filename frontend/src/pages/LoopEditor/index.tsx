import "./LoopEditor.css";
import { useState, useEffect, useLayoutEffect, useCallback, useMemo, useRef } from "react";
import { useNavigate, useParams } from "react-router";
import {
  ReactFlow,
  Background,
  Controls,
  MiniMap,
  Panel,
  useNodesState,
  useEdgesState,
  type Node,
  type Edge,
  type Connection,
  NodeChangeset,
  type OnEdgesChange,
} from "@xyflow/react";
import "@xyflow/react/dist/style.css";
import { useMediaQuery } from "../../hooks/useMediaQuery";
import { useIsMobile } from "../../hooks/useIsMobile";
import LoopNodeComponent from "../../components/LoopNodeComponent";
import LoopEdgeComponent from "../../components/LoopEdgeComponent";
import LoopGroupNode from "../../components/LoopGroupNode";
import { LoopGroupActionsContext, type LoopGroupActions } from "../../components/loopGroupActions";
import { LoopEdgeInteractionContext } from "../../components/loopEdgeInteraction";
import { LoopHighlightLayer, LoopHighlightProvider } from "../../components/LoopHighlightLayer";
import ConfirmModal from "../../components/ConfirmModal";
import ErrorBanner from "../../components/ErrorBanner";
import { loopTemplateService, aiAgentService, globalVariableService } from "../../services/auth";
import { useSignalR } from "../../hooks/useSignalR";
import { useSharedWorkItemHub } from "../../hooks/useWorkItemHub";
import { usePendingLoopTemplateProposalCounts } from "../../hooks/usePendingLoopTemplateProposalCounts";
import { setOpenLoopProvider } from "../../utils/openLoopDocument";
import { getCurrentChatSessionId, subscribeChatSessionId } from "../../services/chatSessionStore";
import {
  templateToNodes,
  templateToEdges,
  nodesToLoopNodes,
  storedPushes,
  edgesToLoopNodeEdges,
  groupIdOf,
  groupNodesById,
  isGroupNode,
  layoutGroups,
  LOOP_GROUP_NODE_TYPE,
  sizeOf,
  DEFAULT_NODE_SIZE,
  type LoopGroupData,
} from "../../utils/loopGraphConverter";
import {
  displayEdges,
  forgetMovedPushes,
  groupableIds,
  groupDragsToMembers,
  makeRoom,
  makeRoomForOpenGroups,
  moveBack,
  type RoomPushes,
  restoreLayout,
  type LayoutUndo,
  groupNodes,
  ungroup,
  updateGroup,
} from "../../utils/loopGroups";
import { snapshotPositions, tidyUp } from "../../utils/autoLayout";
import { nodeStyleOf } from "../../utils/nodeStyles";
import { isKeyForElsewhere } from "../../utils/keyboard";
import {
  serializeForExport,
  parseImportFile,
  exportNodesToLoopNodes,
  exportEdgesToLoopNodeEdges,
} from "../../utils/loopTemplateExport";
import {
  checkEdgeConstraints,
  buildEdge,
  appendEdge,
  updateOutputEdges,
  LOOP_EDGE_TYPE,
} from "../../utils/edgeUtils";
import {
  fixedNamedOutputs,
  initialOutputs,
  namedOutputNames,
  outputColorOf,
  outputConfirmationOf,
  outputDefaultOf,
  outputVisibilityOf,
  readFixedOutputs,
  successFailureOutputs,
  wiredOutputsOf,
  wiredSuccessFailureOf,
  type FixedOutputs,
} from "../../utils/nodeOutputs";
import {
  type AiToolDefinition,
  type AiAgent,
  type LoopNode,
  type LoopNodeEdge,
  type LoopTemplate,
  type LoopTemplateExport,
  type ChatLoopUpdatePayload,
  EdgeType,
  NodeType,
  RecoveryPolicy,
} from "../../types";
import { EdgePanels } from "./components/EdgePanels";
import { LoopEditorHeader } from "./components/LoopEditorHeader";
import { LoopEditorSidebar } from "./components/LoopEditorSidebar";
import { NodeSearch } from "./components/NodeSearch";
import { NodeSettingsModal } from "./components/NodeSettingsModal";
import ProposalReviewBanner from "./components/ProposalReviewBanner";
import SaveDiffModal from "./components/SaveDiffModal";
import ExportGlobalVariablesModal from "./components/ExportGlobalVariablesModal";
import GlobalVariableConflictModal from "./components/GlobalVariableConflictModal";
import GlobalVariablesPanel from "./components/GlobalVariablesPanel";
import ImportConflictModal from "./components/ImportConflictModal";
import ImportFeedbackPanel from "./components/ImportFeedbackPanel";
import {
  useNodeSettingsDraft,
  CONDITION_DEFAULT_CASE,
  CONDITION_DEFAULT_EDGE,
  CONDITION_DEFAULT_TEMPLATE,
} from "./useNodeSettingsDraft";
import { useLoopImportExport } from "./useLoopImportExport";
import { useRequestReview, type SavedFrom } from "./useRequestReview";
import type { LoopTemplateVersion, SessionPlaceholderUsage } from "./types";
import { loadErrorMessage } from "./utils/loadErrorMessage";
import { validateLoopGraphLocally } from "./utils/loopGraphValidation";
import { isTemplatedSessionName } from "./utils/sessionPlaceholder";
import { unsavedFingerprint } from "./utils/unsavedFingerprint";

/**
 * The fingerprint of `template` as the canvas holds it right after opening it,
 * so it can be told apart from a canvas that has been edited since.
 */
function canvasFingerprintOf(template: LoopTemplate): string {
  return unsavedFingerprint(
    serializeForExport({
      ...template,
      nodes: nodesToLoopNodes(templateToNodes(template), storedPushes(template.nodes)),
      edges: edgesToLoopNodeEdges(templateToEdges(template)),
    }),
  );
}

const nodeTypes = {
  loopNode: LoopNodeComponent,
  [LOOP_GROUP_NODE_TYPE]: LoopGroupNode,
};

function miniMapColor(node: Node): string {
  return isGroupNode(node) ? "#3b3f5c" : nodeStyleOf((node.data as { type: string }).type).border;
}

const edgeTypes = {
  [LOOP_EDGE_TYPE]: LoopEdgeComponent,
};

const paletteItems = [
  { type: NodeType.Start, label: "Start" },
  { type: NodeType.Cmd, label: "Cmd" },
  { type: NodeType.AI, label: "AI" },
  { type: NodeType.Human, label: "Human" },
  { type: NodeType.Prompt, label: "Prompt" },
  { type: NodeType.SetVariable, label: "Set Variable" },
  { type: NodeType.Check, label: "Check" },
  { type: NodeType.PR, label: "PR" },
  { type: NodeType.Condition, label: "Condition" },
  { type: NodeType.Cleanup, label: "Cleanup" },
];

// React Flow's default is Ctrl/Cmd only. Shift also draws the selection box, which
// skips whatever has its `nokey` class, so a Shift+click on a node stays a click.
const multiSelectionKeys = ["Shift", "Meta", "Control"];

const readOnlyTitle = "Old versions can't be edited";

type GroupPrompt = { kind: "name"; name: string } | { kind: "message" };

/** Why Group cannot frame the selection yet, when `groupable` of its nodes are free. */
function groupSelectionHelp(nodes: Node[], groupable: number): string {
  const grouped = nodes.some(
    (node) => node.selected && !node.hidden && !isGroupNode(node) && groupIdOf(node) !== undefined,
  );
  const howTo = "Shift+click the nodes you want to group, or Shift+drag around them.";
  if (!grouped) return howTo;
  return groupable === 0
    ? "The selected nodes are already in a group."
    : `Some selected nodes are already in a group. ${howTo}`;
}

function collectSessionPlaceholderUsages(nodes: Node[]): SessionPlaceholderUsage[] {
  const counts = new Map<string, number>();

  for (const node of nodes) {
    const data = node.data as { type?: string; config?: Record<string, unknown> };
    if (data.type !== NodeType.AI) continue;

    const config = data.config || {};
    const rawPlaceholder =
      typeof config.sessionPlaceholder === "string" ? config.sessionPlaceholder : "";
    const placeholder = rawPlaceholder.trim();
    if (!placeholder) continue;

    counts.set(placeholder, (counts.get(placeholder) ?? 0) + 1);
  }

  // Lanes are keyed by the authored string, template and all. That is the right
  // key: two nodes naming "ticket_{{Var.n}}" do share a session at run time (one
  // per value of n), and two different templates never do. A templated lane is
  // flagged rather than rewritten, so the picker can say it expands per run
  // instead of pretending it is one conversation.
  return Array.from(counts.entries())
    .map(([name, count]) => ({ name, count, templated: isTemplatedSessionName(name) }))
    .sort((left, right) => left.name.localeCompare(right.name));
}

export default function LoopEditor() {
  const navigate = useNavigate();
  const { templateId: routeTemplateId } = useParams<{ templateId?: string }>();
  const [templates, setTemplates] = useState<LoopTemplate[]>([]);
  const [templatesLoaded, setTemplatesLoaded] = useState(false);
  const [selectedTemplate, setSelectedTemplate] = useState<LoopTemplate | null>(null);
  const [nodes, setNodes, onNodesChangeRaw] = useNodesState<Node>([]);
  const [edges, setEdges] = useEdgesState<Edge>([]);
  const nodesRef = useRef<Node[]>([]);
  const edgesRef = useRef<Edge[]>([]);

  // Track the latest graph in refs so callbacks (handleExport, the loop editor
  // context relay) read the current graph without stale closures. Assigned during
  // render — not in an effect — so a reader never observes a one-commit-stale
  // snapshot (an effect would lag the commit and intermittently drop fresh state).
  nodesRef.current = nodes;
  edgesRef.current = edges;

  // Loop editor context (ADR-0011): the chat bubble and the live-loop applier both
  // need the current loop metadata without re-creating their stable callbacks, so
  // mirror it into refs alongside the graph refs above (synced during render below,
  // once the metadata state is declared).
  const selectedTemplateRef = useRef<LoopTemplate | null>(null);
  const isNewTemplateRef = useRef(false);
  const newTemplateNameRef = useRef("");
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
  // How far opening each group pushed other nodes aside, to put them back on closing.
  const roomPushes = useRef(new Map<string, RoomPushes>());
  // The canvas before the last Tidy up, while Undo layout can put it back.
  const [layoutUndo, setLayoutUndo] = useState<LayoutUndo | null>(null);
  const [searchOpen, setSearchOpen] = useState(false);
  const searchInputRef = useRef<HTMLInputElement>(null);
  const canvasRef = useRef<HTMLDivElement>(null);
  // What Group opened below the toolbar: the name form, or how to select nodes for it.
  const [groupPrompt, setGroupPrompt] = useState<GroupPrompt | null>(null);
  const [selectedNode, setSelectedNode] = useState<Node | null>(null);
  const [selectedEdge, setSelectedEdge] = useState<Edge | null>(null);
  const [pendingConnection, setPendingConnection] = useState<Connection | null>(null);
  const [edgeType, setEdgeType] = useState<EdgeType>(EdgeType.OnSuccess);
  const [edgeName, setEdgeName] = useState("");
  const [edgeError, setEdgeError] = useState<string | null>(null);
  const [showEdgeDeletePanel, setShowEdgeDeletePanel] = useState(false);
  const [showNodeSettingsModal, setShowNodeSettingsModal] = useState(false);
  const [aiAgents, setAiAgents] = useState<AiAgent[]>([]);
  const [fixedOutputs, setFixedOutputs] = useState<FixedOutputs>(new Map());
  const draft = useNodeSettingsDraft(aiAgents, fixedOutputs);
  const {
    nodeLabel,
    setNodeLabel,
    cmdCommand,
    setCmdCommand,
    aiPrompt,
    setAiPrompt,
    aiProviderTag,
    aiTools,
    setAiTools,
    aiMatchRules,
    setAiMatchRules,
    outputRows,
    setOutputRows,
    outputChoices,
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
    checkNames,
    setAssignments,
    setCheckNames,
    resolvedAiAgent,
  } = draft;
  const [labelError, setLabelError] = useState<string | null>(null);
  const [saveSuccess, setSaveSuccess] = useState(false);
  const [validationErrors, setValidationErrors] = useState<string[]>([]);
  const [isNewTemplate, setIsNewTemplate] = useState(false);
  const [newTemplateName, setNewTemplateName] = useState("");
  const [cloningTemplateId, setCloningTemplateId] = useState<string | null>(null);
  const [cloneName, setCloneName] = useState("");
  const [showVersionHistory, setShowVersionHistory] = useState(false);
  const [versionHistory, setVersionHistory] = useState<LoopTemplateVersion[]>([]);
  const [readOnlyVersion, setReadOnlyVersion] = useState<number | null>(null);
  const [globalNames, setGlobalNames] = useState<string[]>([]);
  const [showGlobalVariables, setShowGlobalVariables] = useState(false);
  const [errorText, setErrorText] = useState("");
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
  const board = useSharedWorkItemHub();
  const pendingProposalCounts = usePendingLoopTemplateProposalCounts();
  const [sidebarVisible, setSidebarVisible] = useState(true);
  const [showArchived, setShowArchived] = useState(false);

  const templatesRef = useRef<LoopTemplate[]>([]);

  const reactFlowInstance = useRef<any>(null);
  const saveTimeoutRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const isNarrow = useMediaQuery("(max-width: 900px)");
  // A phone views a loop rather than builds one: no palette, and nodes stay put.
  const isPhone = useIsMobile();

  const sessionPlaceholderUsages = collectSessionPlaceholderUsages(nodes);
  const selectedPlaceholderUsage = sessionPlaceholderUsages.find(
    (entry) => entry.name === aiSessionPlaceholder.trim(),
  );
  const availableAiTools: AiToolDefinition[] = resolvedAiAgent?.supportedTools ?? [];

  useEffect(() => {
    void loadTemplates();
    void loadAiAgents();
  }, []);

  // Without the fixed outputs the editor still works: a node lists only what it
  // declares, and the server fills the fixed ones in on save.
  useEffect(() => {
    let active = true;
    Promise.resolve()
      .then(() => loopTemplateService.getNodeOutputs())
      .then(
        (outputs) => {
          if (active) setFixedOutputs(readFixedOutputs(outputs));
        },
        (error) => {
          if (active) setErrorText(loadErrorMessage(error, "Failed to load node outputs."));
        },
      );
    return () => {
      active = false;
    };
  }, []);

  // Offered by the prompt fields; when they cannot be read the fields offer
  // only the bare {{Global.}} and the editor carries on. Read again when the
  // global variables panel closes, as it may have added or removed names.
  useEffect(() => {
    if (showGlobalVariables) return;
    let active = true;
    Promise.resolve()
      .then(() => globalVariableService.getAll())
      .then(
        (variables) => {
          if (active && Array.isArray(variables)) setGlobalNames(variables.map((v) => v.name));
        },
        () => {},
      );
    return () => {
      active = false;
    };
  }, [showGlobalVariables]);

  useEffect(() => {
    return () => {
      if (saveTimeoutRef.current) clearTimeout(saveTimeoutRef.current);
    };
  }, []);

  // Loop editor context (ADR-0011): subscribe to the chat hub directly so an AI
  // edit lands on this canvas, and track the user's chat session so we only act on
  // our own session's events. The id comes from the shared store ChatBubble
  // publishes to, so a session started — or restarted — after this editor mounts
  // still re-joins the correct group (seed at mount, then react to every change).
  const {
    connectionState: chatConnectionState,
    on: onChat,
    off: offChat,
    invoke: invokeChat,
  } = useSignalR("/hubs/chat");
  const [chatSessionId, setChatSessionId] = useState<string | null>(() =>
    getCurrentChatSessionId(),
  );
  const chatSessionIdRef = useRef<string | null>(null);
  chatSessionIdRef.current = chatSessionId;

  useEffect(() => {
    // Return the unsubscribe so the module-level listener is removed on unmount.
    return subscribeChatSessionId(setChatSessionId);
  }, []);

  // Mirror the current loop metadata into refs during render (see buildExportData /
  // applyLoopDocument) so a reader always sees the latest state, never a
  // one-commit-stale value from a deferred effect.
  selectedTemplateRef.current = selectedTemplate;
  isNewTemplateRef.current = isNewTemplate;
  newTemplateNameRef.current = newTemplateName;

  const onEdgesChangeCustom: OnEdgesChange = useCallback(
    (changes) => {
      setEdges((previousEdges) => {
        const nextEdges = changes.applyTo(previousEdges);
        return nextEdges.map((edge) => {
          const previousEdge = previousEdges.find((candidate) => candidate.id === edge.id);
          if (!previousEdge) return edge;

          let restoredEdge = edge;
          if (previousEdge.data && !edge.data) {
            restoredEdge = { ...restoredEdge, data: previousEdge.data };
          }
          if (previousEdge.sourceHandle && !edge.sourceHandle) {
            restoredEdge = { ...restoredEdge, sourceHandle: previousEdge.sourceHandle };
          }
          if (previousEdge.targetHandle && !edge.targetHandle) {
            restoredEdge = { ...restoredEdge, targetHandle: previousEdge.targetHandle };
          }
          return restoredEdge;
        });
      });
    },
    [setEdges],
  );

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

  // The saved loop's id while a save's navigation to it is still in progress.
  const navigatingToSavedRef = useRef<string | null>(null);
  // Id of a loop just created from the "new" canvas and still open on it. The
  // canvas keeps its "new" key for that loop so adopting its id doesn't remount
  // ReactFlow and reset the viewport. It also stands in as the open loop's id
  // when the saved loop could not be fetched back.
  const [createdFromNewCanvas, setCreatedFromNewCanvas] = useState<string | null>(null);
  const createdFromNewCanvasRef = useRef<string | null>(null);
  createdFromNewCanvasRef.current = createdFromNewCanvas;

  // The template the route asked for, once it is open on the canvas.
  const [openedTemplateId, setOpenedTemplateId] = useState<string | null>(null);

  const proposalReview = useRequestReview({
    board,
    routeTemplateOpen: routeTemplateId !== undefined && openedTemplateId === routeTemplateId,
    selectedTemplate,
    readOnlyVersion,
    editor: {
      currentTemplates: () => templatesRef.current,
      loadTemplates,
      showTemplate: (template) => selectTemplate(template),
      loadDocument: (rawDocument, rejectedAs) => loadDocument(rawDocument, rejectedAs),
      isCanvasDirty: () => isCanvasDirty(),
      markClean: (loaded) => markClean(loaded),
      setErrorText,
    },
  });
  const {
    shownReview,
    saveFromProposalId,
    closeReview,
    refreshReview,
    discardReview,
    handleListedProposalDecided,
  } = proposalReview;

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

  // The URL is the source of truth for which template is open, so a link to
  // `/loop-editor/<id>` opens that template's graph directly. Tracking the id we
  // last opened keeps an unrelated `templates` refresh (save, clone, archive)
  // from re-loading — and clobbering — the canvas the user is editing.
  useEffect(() => {
    if (routeTemplateId && routeTemplateId === navigatingToSavedRef.current) {
      navigatingToSavedRef.current = null;
    }
    if (!routeTemplateId) {
      // A save just sent the URL to the loop it opened: the route is still on
      // its way, and that loop is already open.
      if (navigatingToSavedRef.current !== null) return;
      setOpenedTemplateId(null);
      return;
    }
    if (openedTemplateId === routeTemplateId) return;

    const match = templates.find((template) => template.id === routeTemplateId);
    if (match) {
      setOpenedTemplateId(routeTemplateId);
      selectTemplate(match);
      return;
    }
    // A link to a template that no longer exists bounces back to the bare editor
    // so the URL always matches what is actually open.
    if (templatesLoaded) {
      void navigate("/loop-editor", { replace: true });
    }
  }, [routeTemplateId, openedTemplateId, templates, templatesLoaded, selectTemplate, navigate]);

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
  // Without the fetched template the canvas keeps its name and the id above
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

  const {
    exportChoice,
    handleExport,
    finishExport,
    cancelExport,
    variableConflict,
    answerVariableConflict,
    importConflictName,
    handleImportConflictSkip,
    handleImportConflictUpdate,
    importFeedback,
    dismissImportFeedback,
    importFileInputRef,
    openImportFilePicker,
    handleImportFileChange,
    startImport,
  } = useLoopImportExport({ buildExportData, loadTemplates, templatesRef, setErrorText });

  // --- Loop editor context (ADR-0011) ---
  // While a loop is open, expose its live document to the chat bubble (which sends
  // it with each message) and apply AI edits the chat hub pushes back. Only the
  // human Save persists — applying an edit mutates transient canvas state only.

  // Register the live-loop getter for the duration of the mount. It returns null
  // when nothing is open so a message sent from an empty editor carries no loop.
  useEffect(() => {
    setOpenLoopProvider(() =>
      selectedTemplateRef.current || isNewTemplateRef.current || createdFromNewCanvasRef.current
        ? buildExportData()
        : null,
    );
    return () => setOpenLoopProvider(null);
  }, [buildExportData]);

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

  // Join the current session's hub group, and leave it when the id changes (e.g.
  // the user ends one session and starts another) so we never linger on a stale
  // group or miss the new one.
  useEffect(() => {
    if (chatConnectionState !== "connected" || !chatSessionId) return;
    // The server refuses a chat the caller does not own, so the invocation can
    // reject: log it rather than leaving an unhandled rejection.
    void invokeChat("SubscribeToChat", chatSessionId)?.catch((err) => console.error(err));
    return () => {
      void invokeChat("UnsubscribeFromChat", chatSessionId)?.catch((err) => console.error(err));
    };
  }, [chatConnectionState, chatSessionId, invokeChat]);

  useEffect(() => {
    const onLoopUpdate = (msg: { payload: ChatLoopUpdatePayload }) => {
      if (msg.payload.chatSessionId !== chatSessionIdRef.current) return;
      applyLoopDocument(msg.payload.document);
    };
    onChat("ChatLoopUpdate", onLoopUpdate);
    return () => offChat("ChatLoopUpdate", onLoopUpdate);
  }, [onChat, offChat, applyLoopDocument]);

  const onInit = useCallback((flow: any) => {
    reactFlowInstance.current = flow;
  }, []);

  // Identifies the loop currently open in the canvas. Used as the ReactFlow
  // `key` so that opening a different loop (or version, or a proposal under
  // review) remounts the canvas and re-runs the `fitView` prop — otherwise only
  // the first loop opened gets fitted and later loops risk being drawn outside
  // the viewport.
  const canvasKey =
    isNewTemplate ||
    (createdFromNewCanvas && (!selectedTemplate || selectedTemplate.id === createdFromNewCanvas))
      ? "new"
      : `${selectedTemplate?.id ?? "none"}:${readOnlyVersion ?? `v${selectedTemplate?.version}`}:${shownReview?.proposal.id ?? "saved"}`;

  const onDrop = useCallback(
    (event: React.DragEvent) => {
      event.preventDefault();
      event.stopPropagation();

      // Check for JSON file drops first
      const files = event.dataTransfer.files;
      if (files && files.length > 0) {
        const jsonFiles = Array.from(files).filter((f) => f.name.endsWith(".json"));
        if (jsonFiles.length > 0) {
          startImport(jsonFiles);
          return;
        }
      }

      // Fall back to node palette drop
      const nodeType = event.dataTransfer.getData("application/loop-node-type");
      if (!nodeType || !reactFlowInstance.current) return;

      const pointer = reactFlowInstance.current.screenToFlowPosition({
        x: event.clientX,
        y: event.clientY,
      });
      const position = {
        x: pointer.x - DEFAULT_NODE_SIZE.width / 2,
        y: pointer.y - DEFAULT_NODE_SIZE.height / 2,
      };

      // Every node starts with the fixed outputs of its type. A Condition node
      // ships with a usable default switch: one TextMatches case routing to a
      // declared "true" output and a declared "false" default, plus a
      // pass-through Output, so its outlets work out of the box.
      const initialConfig =
        nodeType === NodeType.Condition
          ? {
              cases: [{ ...CONDITION_DEFAULT_CASE }],
              defaultEdge: CONDITION_DEFAULT_EDGE,
              output: CONDITION_DEFAULT_TEMPLATE,
              outputs: initialOutputs(nodeType, fixedOutputs, [
                CONDITION_DEFAULT_CASE.edgeName,
                CONDITION_DEFAULT_EDGE,
              ]),
            }
          : { outputs: initialOutputs(nodeType, fixedOutputs) };

      const newNode: Node = {
        id: `node-${Date.now()}`,
        type: "loopNode",
        position,
        data: {
          label: nodeType,
          type: nodeType,
          config: initialConfig,
        },
      };

      setNodes((currentNodes) => currentNodes.concat(newNode));
      setLayoutUndo(null);
    },
    [setNodes, startImport, fixedOutputs],
  );

  const onDragOver = useCallback((event: React.DragEvent) => {
    event.preventDefault();
    // Show copy effect for file drops, move effect for node palette drops
    const isFileDrop = event.dataTransfer.types.includes("Files");
    event.dataTransfer.dropEffect = isFileDrop ? "copy" : "move";
  }, []);

  const onNodeClick = useCallback(
    (event: React.MouseEvent, node: Node) => {
      // A group is moved and folded from its own frame, and a click that
      // extends the selection must not also open a node.
      if (isGroupNode(node) || event.shiftKey || event.metaKey || event.ctrlKey) return;
      setSelectedNode(node);
      setSelectedEdge(null);
      setShowEdgeDeletePanel(false);
      draft.open(node);
      setShowNodeSettingsModal(true);
    },
    [draft.open],
  );

  const handleSaveNodeSettings = () => {
    if (!selectedNode) return;
    const result = draft.save(selectedNode);
    if (result.status === "problems") return;
    if (result.status === "refused") {
      setErrorText(result.error);
      return;
    }
    setNodes((currentNodes) =>
      currentNodes.map((node) => (node.id === selectedNode.id ? result.apply(node) : node)),
    );
    setEdges((currentEdges) =>
      updateOutputEdges(currentEdges, selectedNode.id, result.renames, result.deleted),
    );

    setSelectedNode(null);
    setShowNodeSettingsModal(false);
  };

  const handleCancelNodeSettings = () => {
    draft.discard();
    setSelectedNode(null);
    setShowNodeSettingsModal(false);
  };

  const validateLabel = useCallback(
    (label: string) => {
      if (!label.trim()) {
        setLabelError("Label is required");
        return false;
      }

      const duplicates = nodes.filter(
        (node) =>
          node.id !== selectedNode?.id &&
          (node.data as { label?: string }).label?.trim() === label.trim(),
      );
      if (duplicates.length > 0) {
        setLabelError("Label must be unique");
        return false;
      }

      setLabelError(null);
      return true;
    },
    [nodes, selectedNode],
  );

  // Every edge to a removed node goes, also one the canvas draws merged with others.
  const removeEdgesOf = useCallback(
    (nodeIds: ReadonlySet<string>) =>
      setEdges((currentEdges) =>
        currentEdges.filter((edge) => !nodeIds.has(edge.source) && !nodeIds.has(edge.target)),
      ),
    [setEdges],
  );

  const deleteSelectedNode = useCallback(() => {
    if (!selectedNode) return;
    setNodes((currentNodes) => currentNodes.filter((node) => node.id !== selectedNode.id));
    setLayoutUndo(null);
    removeEdgesOf(new Set([selectedNode.id]));
    setSelectedNode(null);
    setShowNodeSettingsModal(false);
  }, [selectedNode, removeEdgesOf, setNodes]);

  const onConnect = useCallback(
    (connection: Connection) => {
      const sourceNode = nodes.find((node) => node.id === connection.source);
      if (!sourceNode || isGroupNode(sourceNode)) return;

      let nextEdgeType = EdgeType.OnSuccess;
      if (connection.sourceHandle === "fail") nextEdgeType = EdgeType.OnFailure;
      // The top handle is the single custom outlet; the edge name is chosen in
      // the Configure-Edge panel's "Which output?" dropdown.
      if (connection.sourceHandle === "respond") nextEdgeType = EdgeType.Custom;

      const result = checkEdgeConstraints(
        connection.source,
        sourceNode.data?.type as NodeType,
        nextEdgeType,
        edges,
      );
      if (!result.allowed) {
        setEdgeError(result.error ?? "Cannot create edge");
        return;
      }

      setEdgeType(nextEdgeType);
      setEdgeName("");
      setEdgeError(null);
      setPendingConnection(connection);
    },
    [edges, nodes, setEdges],
  );

  const confirmEdge = useCallback(() => {
    if (!pendingConnection) return;

    const trimmedName = edgeName.trim();
    if (edgeType === EdgeType.Custom) {
      if (!trimmedName) {
        setEdgeError("Select which output to connect");
        return;
      }
      if (
        edges.some(
          (edge) =>
            edge.source === pendingConnection.source &&
            edge.data?.edgeType === EdgeType.Custom &&
            ((edge.data as { name?: string | null })?.name ?? "") === trimmedName,
        )
      ) {
        setEdgeError(`The '${trimmedName}' edge is already connected from this node`);
        return;
      }
    }

    const newEdge = buildEdge({
      source: pendingConnection.source,
      target: pendingConnection.target,
      edgeType,
      name: edgeType === EdgeType.Custom ? trimmedName : null,
      sourceHandle: pendingConnection.sourceHandle ?? "success",
      targetHandle: pendingConnection.targetHandle ?? "target-handle",
    });

    setEdges((currentEdges) => appendEdge(newEdge, currentEdges));
    setPendingConnection(null);
    setEdgeName("");
    setEdgeError(null);
  }, [edgeName, edgeType, edges, pendingConnection, setEdges]);

  const cancelEdge = useCallback(() => {
    setPendingConnection(null);
    setEdgeName("");
    setEdgeError(null);
    setSelectedEdge(null);
    setShowEdgeDeletePanel(false);
  }, []);

  const selectEdge = useCallback(
    (shown: Edge) => {
      // A line drawn to a collapsed group's box stands for real ones; only those can be picked.
      const edge = edgesRef.current.find((candidate) => candidate.id === shown.id) ?? shown;
      if (edge.source !== shown.source || edge.target !== shown.target) return;
      setSelectedEdge(edge);
      setSelectedNode(null);
      setShowNodeSettingsModal(false);
      setShowEdgeDeletePanel(true);
      // Mirror React Flow's own path-click selection so a label-selected edge is
      // highlighted too, single-selecting just this one.
      setEdges((currentEdges) =>
        currentEdges.map((candidate) => {
          const shouldSelect = candidate.id === edge.id;
          return candidate.selected === shouldSelect
            ? candidate
            : { ...candidate, selected: shouldSelect };
        }),
      );
    },
    [setEdges],
  );

  const onEdgeClick = useCallback(
    (_event: React.MouseEvent, edge: Edge) => selectEdge(edge),
    [selectEdge],
  );

  const deleteSelectedEdge = useCallback(() => {
    if (!selectedEdge) return;
    setEdges((currentEdges) => currentEdges.filter((edge) => edge.id !== selectedEdge.id));
    setSelectedEdge(null);
    setShowEdgeDeletePanel(false);
  }, [selectedEdge, setEdges]);

  useEffect(() => {
    const handleKeyDown = (event: KeyboardEvent) => {
      if (isKeyForElsewhere(event, canvasRef.current)) return;
      if ((event.key === "Delete" || event.code === "Delete") && selectedEdge) {
        deleteSelectedEdge();
      }
    };

    window.addEventListener("keydown", handleKeyDown);
    return () => window.removeEventListener("keydown", handleKeyDown);
  }, [deleteSelectedEdge, selectedEdge]);

  const onPaletteDragStart = useCallback(
    (nodeType: NodeType, event: React.DragEvent<HTMLDivElement>) => {
      event.dataTransfer.setData("application/loop-node-type", nodeType);
    },
    [],
  );

  // --- Groups, search, tidy up ---
  // A group moves with its frame, and a frame follows its members, so changes to
  // a group's own position become the members'.
  const onNodesChange = useCallback(
    (changes: NodeChangeset) => {
      const all = changes.toArray();
      // Moving, adding or removing nodes by hand makes the snapshot of an earlier layout stale.
      if (
        all.some(
          (change) =>
            change.type === "position" || change.type === "add" || change.type === "remove",
        )
      ) {
        setLayoutUndo(null);
      }
      const removed = all.flatMap((change) => (change.type === "remove" ? [change.id] : []));
      if (removed.length > 0) removeEdgesOf(new Set(removed));
      const applied = groupDragsToMembers(all, nodesRef.current);
      forgetMovedPushes(roomPushes.current, applied, nodesRef.current);
      onNodesChangeRaw(new NodeChangeset(applied));
    },
    [onNodesChangeRaw, removeEdgesOf],
  );

  // Frames and boxes are derived from their members: refit them when a member
  // moves, is measured, is added or removed.
  useEffect(() => {
    const fitted = layoutGroups(nodes);
    if (fitted.length !== nodes.length || fitted.some((node, index) => node !== nodes[index])) {
      setNodes(fitted);
    }
  }, [nodes, setNodes]);

  const shownEdges = useMemo(() => displayEdges(nodes, edges), [nodes, edges]);

  // The nodes with the group opened. Its frame is larger than its box, so what
  // it would cover is pushed aside, just far enough, and put back on closing.
  // Nothing else moves; Tidy up is its own button.
  const openGroup = useCallback((groupId: string): Node[] => {
    const opened = updateGroup(nodesRef.current, groupId, { collapsed: false });
    const room = makeRoom(opened, groupId);
    // A closed group has nothing to put back, so this is always a fresh record.
    if (Object.keys(room.pushes).length > 0) roomPushes.current.set(groupId, room.pushes);
    else roomPushes.current.delete(groupId);
    return room.nodes;
  }, []);

  const closeGroup = useCallback(
    (groupId: string): Node[] => {
      // An edge of a hidden member must not stay picked: Delete would remove it unseen.
      const hidden = new Set(
        nodesRef.current.filter((node) => groupIdOf(node) === groupId).map((node) => node.id),
      );
      const touches = (edge: Edge) => hidden.has(edge.source) || hidden.has(edge.target);
      setEdges((currentEdges) =>
        currentEdges.map((edge) =>
          edge.selected && touches(edge) ? { ...edge, selected: false } : edge,
        ),
      );
      setSelectedEdge((current) => (current && touches(current) ? null : current));
      const closed = updateGroup(nodesRef.current, groupId, { collapsed: true });
      const pushes = roomPushes.current.get(groupId);
      roomPushes.current.delete(groupId);
      // Putting things back can leave one under a group that is still open.
      return makeRoomForOpenGroups(pushes ? moveBack(closed, pushes) : closed, roomPushes.current);
    },
    [setEdges],
  );

  const canEdit = readOnlyVersion === null;
  const canEditGroups = canEdit && !isPhone;
  const groupActions = useMemo<LoopGroupActions>(
    () => ({
      toggle: (groupId) => {
        const frame = groupNodesById(nodesRef.current).get(groupId);
        if (!frame) return;
        setNodes(
          (frame.data as LoopGroupData).collapsed ? openGroup(groupId) : closeGroup(groupId),
        );
      },
      edit: canEditGroups
        ? {
            rename: (groupId, name) =>
              setNodes((current) => updateGroup(current, groupId, { name })),
            ungroup: (groupId) => {
              roomPushes.current.delete(groupId);
              setNodes((current) => ungroup(current, groupId));
            },
          }
        : undefined,
    }),
    [setNodes, openGroup, closeGroup, canEditGroups],
  );

  const selectedIds = nodes.filter((node) => node.selected).map((node) => node.id);
  const selectedGroupable = groupableIds(nodes, selectedIds);
  const canGroupSelection = selectedGroupable.length >= 2;
  if (groupPrompt?.kind === "message" && canGroupSelection) setGroupPrompt(null);
  if (groupPrompt?.kind === "name" && !canGroupSelection) setGroupPrompt({ kind: "message" });

  const confirmGroup = () => {
    const name = groupPrompt?.kind === "name" ? groupPrompt.name.trim() : "";
    if (!name) return;
    setNodes((current) =>
      groupNodes(
        current,
        groupableIds(
          current,
          current.filter((node) => node.selected).map((node) => node.id),
        ),
        name,
      ),
    );
    setGroupPrompt(null);
  };

  const handleTidyUp = () => {
    setLayoutUndo({
      positions: snapshotPositions(nodesRef.current),
      pushes: new Map(roomPushes.current),
      closed: new Set(
        [...groupNodesById(nodesRef.current)]
          .filter(([, frame]) => (frame.data as LoopGroupData).collapsed)
          .map(([groupId]) => groupId),
      ),
    });
    roomPushes.current.clear();
    setNodes((current) => tidyUp(current, edgesRef.current));
    fitCanvas();
  };

  const handleUndoLayout = () => {
    if (!layoutUndo) return;
    setNodes(restoreLayout(nodesRef.current, layoutUndo, roomPushes.current));
    setLayoutUndo(null);
    fitCanvas();
  };

  // Pans to a search hit. A hit inside a collapsed group is shown by panning to
  // the group's box; only when asked to `reveal` it is the group opened.
  const showNode = useCallback(
    (nodeId: string, reveal: boolean) => {
      const node = nodesRef.current.find((candidate) => candidate.id === nodeId);
      if (!node) return;
      const groupId = groupIdOf(node);
      const frame =
        groupId === undefined ? undefined : groupNodesById(nodesRef.current).get(groupId);
      const inClosedGroup = Boolean(frame && (frame.data as LoopGroupData).collapsed);
      const flow = reactFlowInstance.current;
      const panTo = (target: Node, width: number, height: number) =>
        flow?.setCenter?.(target.position.x + width / 2, target.position.y + height / 2, {
          zoom: Math.max(flow.getZoom?.() ?? 1, 0.8),
          duration: 250,
        });

      if (inClosedGroup && !reveal) {
        panTo(frame!, frame!.width ?? 0, frame!.height ?? 0);
        return;
      }
      const opened = inClosedGroup ? openGroup(groupId!) : nodesRef.current;
      setNodes(
        opened.map((candidate) =>
          Boolean(candidate.selected) === (candidate.id === nodeId)
            ? candidate
            : { ...candidate, selected: candidate.id === nodeId },
        ),
      );
      const placed = opened.find((candidate) => candidate.id === nodeId) ?? node;
      const size = sizeOf(placed);
      panTo(placed, size.width, size.height);
    },
    [setNodes, openGroup],
  );

  const onCanvasKeyDown = (event: React.KeyboardEvent) => {
    // Typing in a field, such as a node's prompt, keeps its own shortcuts.
    if (isKeyForElsewhere(event.nativeEvent, canvasRef.current)) return;
    if (event.key === "Escape" && groupPrompt?.kind === "message") setGroupPrompt(null);
    const modifier = event.ctrlKey || event.metaKey;
    if (modifier && event.key.toLowerCase() === "z" && !event.shiftKey && layoutUndo) {
      event.preventDefault();
      handleUndoLayout();
    }
  };

  const hasLoop = Boolean(selectedTemplate || isNewTemplate || createdFromNewCanvas);

  // On the window, so node search takes the browser's place before the canvas has
  // been touched. A layout effect: listening as soon as the loop is on screen.
  useLayoutEffect(() => {
    if (!hasLoop) return;
    const openSearch = (event: KeyboardEvent) => {
      if (!(event.ctrlKey || event.metaKey) || event.key.toLowerCase() !== "f") return;
      const inDialog = (event.target as Partial<Element>).closest?.('[role="dialog"]');
      if (inDialog || document.querySelector('[aria-modal="true"]')) return;
      event.preventDefault();
      setSearchOpen(true);
      searchInputRef.current?.select();
      searchInputRef.current?.focus();
    };
    window.addEventListener("keydown", openSearch);
    return () => window.removeEventListener("keydown", openSearch);
  }, [hasLoop]);

  // Dirty is read off the live canvas against the last clean fingerprint; the
  // version ticks when a save or a load moves that baseline.
  const unsaved = useMemo(
    () => isCanvasDirty(),
    // eslint-disable-next-line react-hooks/exhaustive-deps -- nodes, edges and the template are what the export is made of
    [isCanvasDirty, nodes, edges, selectedTemplate, newTemplateName, isNewTemplate, cleanVersion],
  );

  const selectedTemplateName = selectedTemplate?.name || newTemplateName || "Untitled";
  const showSidebar = sidebarVisible || isNarrow;

  return (
    <div className="page-container">
      <ErrorBanner message={errorText} onDismiss={() => setErrorText("")} />

      {/* Hidden file input for import */}
      <input
        ref={importFileInputRef}
        type="file"
        accept=".json,application/json"
        multiple
        style={{ display: "none" }}
        onChange={handleImportFileChange}
      />

      <ImportFeedbackPanel items={importFeedback} onDismiss={dismissImportFeedback} />

      {showGlobalVariables && (
        <GlobalVariablesPanel onClose={() => setShowGlobalVariables(false)} />
      )}
      {/* Save-time review gate (ADR-0011): whole-document JSON diff before persisting */}
      <SaveDiffModal
        isOpen={saveDiff !== null}
        beforeJson={saveDiff?.before ?? ""}
        afterJson={saveDiff?.after ?? ""}
        isSaving={isSaving}
        onConfirm={persistSave}
        onCancel={cancelSave}
      />

      {exportChoice && (
        <ExportGlobalVariablesModal
          names={exportChoice.variables.map((v) => v.name)}
          onInclude={() => finishExport(true)}
          onExcludeVariables={() => finishExport(false)}
          onCancel={cancelExport}
        />
      )}

      {variableConflict && (
        <GlobalVariableConflictModal
          name={variableConflict.name}
          current={variableConflict.current}
          imported={variableConflict.imported}
          onOverwrite={() => answerVariableConflict("overwrite")}
          onKeepCurrent={() => answerVariableConflict("keep")}
        />
      )}

      {importConflictName !== null && (
        <ImportConflictModal
          name={importConflictName}
          onSkip={handleImportConflictSkip}
          onUpdate={handleImportConflictUpdate}
        />
      )}

      <ConfirmModal
        isOpen={proposalReview.confirmingReplace}
        title="Replace unsaved changes?"
        message="The loop has changes that are not saved. Open the proposal in their place and lose them?"
        confirmText="Open proposal"
        onConfirm={proposalReview.confirmReplace}
        onCancel={proposalReview.cancelReplace}
      />

      <div
        className={`loop-editor-layout ${showSidebar ? "loop-editor-layout-with-sidebar" : "loop-editor-layout-collapsed"}`}
      >
        {showSidebar ? (
          <LoopEditorSidebar
            isNarrow={isNarrow}
            isSavedTemplateOpen={!isNewTemplate}
            showArchived={showArchived}
            templates={templates}
            selectedTemplateId={selectedTemplate?.id ?? null}
            pendingProposalCounts={pendingProposalCounts}
            reviewedProposalId={shownReview?.proposal.id ?? null}
            onListedProposalDecided={(templateId) => void handleListedProposalDecided(templateId)}
            cloningTemplateId={cloningTemplateId}
            cloneName={cloneName}
            showVersionHistory={showVersionHistory}
            versionHistory={versionHistory}
            onToggleSidebar={() => setSidebarVisible(false)}
            onCreateTemplate={handleNewTemplate}
            onImport={openImportFilePicker}
            onShowArchivedChange={setShowArchived}
            onSelectTemplate={(template) => navigate(`/loop-editor/${template.id}`)}
            onStartClone={(template) => {
              setCloningTemplateId(template.id);
              setCloneName(`Copy of ${template.name}`);
            }}
            onCloneNameChange={setCloneName}
            onConfirmClone={(template) => void handleClone(template)}
            onToggleArchive={(template) => void handleArchiveToggle(template)}
            onShowVersionHistory={(template) => void handleShowVersionHistory(template)}
            onBackToTemplates={() => setShowVersionHistory(false)}
            onSelectVersion={(loopTemplateId, versionNumber) =>
              void handleSelectVersion(loopTemplateId, versionNumber)
            }
          />
        ) : (
          <button
            className="loop-editor-sidebar-rail"
            onClick={() => setSidebarVisible(true)}
            aria-label="Expand loop menu"
          >
            <span className="loop-editor-sidebar-rail-grip" aria-hidden="true">
              <span />
              <span />
              <span />
            </span>
            <span className="loop-editor-sidebar-rail-arrow" aria-hidden="true">
              ▶
            </span>
            <span className="loop-editor-sidebar-rail-label" aria-hidden="true">
              LOOPS
            </span>
          </button>
        )}

        <div className="loop-editor-workspace">
          <LoopEditorHeader
            hasLoop={hasLoop}
            name={selectedTemplateName}
            isNewTemplate={isNewTemplate}
            version={
              readOnlyVersion ??
              (
                templates.find((candidate) => candidate.id === selectedTemplate?.id) ??
                selectedTemplate
              )?.version ??
              null
            }
            unsaved={unsaved}
            saveSuccess={saveSuccess}
            isSaving={isSaving}
            readOnlyVersion={readOnlyVersion}
            canShowVersions={Boolean(selectedTemplate?.id) && !isNewTemplate}
            onNameChange={setNewTemplateName}
            onSave={handleSave}
            onShowVersions={() => {
              if (!selectedTemplate) return;
              setSidebarVisible(true);
              void handleShowVersionHistory(selectedTemplate);
            }}
            onExport={() => void handleExport()}
            onExitReadOnlyMode={exitReadOnlyMode}
            onShowGlobalVariables={() => setShowGlobalVariables(true)}
          />

          {isPhone && (
            <p className="loop-editor-phone-note">
              Viewing only: building a loop needs a wider screen.
            </p>
          )}

          {shownReview && (
            <ProposalReviewBanner
              key={shownReview.proposal.id}
              proposal={shownReview.proposal}
              onDiscard={() => void discardReview()}
              onRejected={() => void discardReview()}
              onRefused={() => refreshReview()}
            />
          )}

          <div
            ref={canvasRef}
            className="loop-canvas-container"
            tabIndex={-1}
            onDrop={onDrop}
            onDragOver={onDragOver}
            onKeyDown={onCanvasKeyDown}
          >
            {hasLoop ? (
              <LoopEdgeInteractionContext.Provider value={selectEdge}>
                <LoopGroupActionsContext.Provider value={groupActions}>
                  <LoopHighlightProvider>
                    <ReactFlow
                      key={canvasKey}
                      nodes={nodes}
                      edges={shownEdges}
                      onNodesChange={onNodesChange}
                      onEdgesChange={onEdgesChangeCustom}
                      nodeTypes={nodeTypes}
                      edgeTypes={edgeTypes}
                      onInit={onInit}
                      onNodeClick={onNodeClick}
                      multiSelectionKeyCode={multiSelectionKeys}
                      // A click that slips a few pixels stays a click, and toggles the selection.
                      nodeDragThreshold={5}
                      onConnect={onConnect}
                      onEdgeClick={onEdgeClick}
                      // Not on a new loop: it would move the first node dropped away from the pointer.
                      fitView={canvasKey !== "new"}
                      minZoom={0.1}
                      nodesDraggable={!isPhone}
                      nodesConnectable={!isPhone}
                      panOnDrag={true}
                      zoomOnScroll={true}
                      elementsSelectable={true}
                    >
                      <Background />
                      <Controls />
                      <MiniMap
                        pannable
                        zoomable
                        nodeColor={miniMapColor}
                        bgColor="#151526"
                        maskColor="rgba(10, 10, 20, 0.7)"
                        className="loop-minimap"
                      />
                      <LoopHighlightLayer />

                      {!isPhone && (
                        <Panel position="top-left" className="node-palette-panel">
                          <div className="node-palette">
                            {paletteItems.map((item) => (
                              <div
                                key={item.type}
                                className={`palette-item ${canEdit ? "" : "palette-disabled"}`}
                                draggable={canEdit}
                                title={`Drag onto the canvas to add a ${item.label} node`}
                                onDragStart={(event) => onPaletteDragStart(item.type, event)}
                              >
                                {item.label}
                              </div>
                            ))}
                            <span className="palette-divider" aria-hidden="true" />
                            <button
                              type="button"
                              className="palette-action"
                              onClick={handleTidyUp}
                              disabled={!canEdit || nodes.length === 0}
                              title={canEdit ? "Lay the graph out left to right" : readOnlyTitle}
                            >
                              Tidy up
                            </button>
                            <button
                              type="button"
                              className="palette-action"
                              onClick={handleUndoLayout}
                              disabled={!canEdit || !layoutUndo}
                              title={
                                !canEdit
                                  ? readOnlyTitle
                                  : layoutUndo
                                    ? "Put the nodes back where they were before the last Tidy up (Ctrl+Z). Other edits are not undone."
                                    : "Nothing to undo. After Tidy up, this puts the nodes back."
                              }
                            >
                              Undo layout
                            </button>
                            <button
                              type="button"
                              className="palette-action"
                              onClick={() =>
                                setGroupPrompt(
                                  canGroupSelection
                                    ? { kind: "name", name: "" }
                                    : { kind: "message" },
                                )
                              }
                              disabled={!canEdit}
                              title={
                                canEdit
                                  ? "Frame nodes in a group. Select them with Shift+click or Shift+drag."
                                  : readOnlyTitle
                              }
                            >
                              Group
                            </button>
                            <button
                              type="button"
                              className="palette-action"
                              onClick={() => setSearchOpen(true)}
                              title="Find a node (Ctrl+F)"
                            >
                              Find
                            </button>
                          </div>
                          {groupPrompt?.kind === "name" && (
                            <form
                              className="loop-group-prompt"
                              onSubmit={(event) => {
                                event.preventDefault();
                                confirmGroup();
                              }}
                            >
                              <span className="loop-group-prompt-text">
                                {selectedGroupable.length} nodes
                              </span>
                              <input
                                autoFocus
                                aria-label="Group name"
                                placeholder="Group name"
                                value={groupPrompt.name}
                                onChange={(event) =>
                                  setGroupPrompt({ kind: "name", name: event.target.value })
                                }
                                onKeyDown={(event) => {
                                  if (event.key === "Escape") setGroupPrompt(null);
                                }}
                              />
                              <button type="submit" disabled={groupPrompt.name.trim() === ""}>
                                Create group
                              </button>
                            </form>
                          )}
                          {groupPrompt?.kind === "message" && (
                            <div className="loop-group-prompt">
                              <span className="loop-group-prompt-text" role="status">
                                {groupSelectionHelp(nodes, selectedGroupable.length)}
                              </span>
                              <button
                                type="button"
                                className="loop-group-prompt-dismiss"
                                aria-label="Dismiss"
                                onClick={() => setGroupPrompt(null)}
                              >
                                ×
                              </button>
                            </div>
                          )}
                        </Panel>
                      )}

                      {searchOpen && (
                        <Panel position="top-right" className="loop-search-panel">
                          <NodeSearch
                            inputRef={searchInputRef}
                            nodes={nodes}
                            onClose={() => setSearchOpen(false)}
                            onShowNode={showNode}
                            isHidden={(nodeId) =>
                              nodes.find((node) => node.id === nodeId)?.hidden === true
                            }
                          />
                        </Panel>
                      )}

                      {validationErrors.length > 0 && (
                        <Panel position="top-center" className="validation-errors-panel">
                          <div className="validation-errors-header">Validation Errors</div>
                          {validationErrors.map((error, index) => (
                            <div key={index} className="validation-error-badge">
                              {error}
                            </div>
                          ))}
                        </Panel>
                      )}

                      {showNodeSettingsModal && selectedNode && (
                        <NodeSettingsModal
                          selectedNode={selectedNode}
                          labelError={labelError}
                          nodeLabel={nodeLabel}
                          cmdCommand={cmdCommand}
                          aiPrompt={aiPrompt}
                          aiProviderTag={aiProviderTag}
                          aiTools={aiTools}
                          aiMatchRules={aiMatchRules}
                          outputRows={outputRows}
                          fixedOutputs={fixedNamedOutputs(
                            (selectedNode.data as { type: NodeType }).type,
                            fixedOutputs,
                          )}
                          wiredOutputs={wiredOutputsOf(selectedNode.id, edges, nodes)}
                          wiredSuccessFailure={wiredSuccessFailureOf(selectedNode.id, edges)}
                          successFailureOutputs={successFailureOutputs(
                            (selectedNode.data as { type: NodeType }).type,
                            (selectedNode.data as { config?: Record<string, unknown> }).config,
                            fixedOutputs,
                          )}
                          isOutputVisible={(name) =>
                            outputChoices.get(name)?.visible ??
                            outputVisibilityOf(
                              (selectedNode.data as { type: NodeType }).type,
                              (selectedNode.data as { config?: Record<string, unknown> }).config,
                              fixedOutputs,
                            )(name)
                          }
                          isOutputConfirmed={(name) =>
                            outputChoices.get(name)?.confirm ??
                            outputConfirmationOf(
                              (selectedNode.data as { config?: Record<string, unknown> }).config,
                            )(name)
                          }
                          isOutputDefault={(name) =>
                            outputChoices.get(name)?.default ??
                            outputDefaultOf(
                              (selectedNode.data as { config?: Record<string, unknown> }).config,
                            )(name)
                          }
                          outputColor={(name) => {
                            // null is a chosen default, so it must not fall through to the config.
                            const chosen = outputChoices.get(name)?.color;
                            return chosen !== undefined
                              ? chosen
                              : outputColorOf(
                                  (selectedNode.data as { config?: Record<string, unknown> })
                                    .config,
                                )(name);
                          }}
                          aiUseSession={aiUseSession}
                          aiSessionPlaceholder={aiSessionPlaceholder}
                          aiForkFromPlaceholder={aiForkFromPlaceholder}
                          startCreateWorktree={startCreateWorktree}
                          startRunInstall={startRunInstall}
                          humanInputLabel={humanInputLabel}
                          humanPrompt={humanPrompt}
                          promptNodePrompt={promptNodePrompt}
                          prDescriptionTemplate={prDescriptionTemplate}
                          conditionCases={conditionCases}
                          conditionDefaultEdge={conditionDefaultEdge}
                          conditionOutput={conditionOutput}
                          assignments={assignments}
                          checkNames={checkNames}
                          aiAgents={aiAgents}
                          availableAiTools={availableAiTools}
                          globalNames={globalNames}
                          sessionPlaceholderUsages={sessionPlaceholderUsages}
                          selectedPlaceholderUsage={selectedPlaceholderUsage}
                          onClose={handleCancelNodeSettings}
                          onDeleteNode={deleteSelectedNode}
                          onSave={handleSaveNodeSettings}
                          onValidateLabel={validateLabel}
                          onNodeLabelChange={setNodeLabel}
                          onCmdCommandChange={setCmdCommand}
                          onAiPromptChange={setAiPrompt}
                          onAiProviderTagChange={draft.changeAiProviderTag}
                          onAiToolsChange={setAiTools}
                          onAiMatchRulesChange={setAiMatchRules}
                          onOutputRowsChange={setOutputRows}
                          onOutputChoiceChange={draft.changeOutputChoice}
                          onAiUseSessionChange={setAiUseSession}
                          onAiSessionPlaceholderChange={setAiSessionPlaceholder}
                          onAiForkFromPlaceholderChange={setAiForkFromPlaceholder}
                          onStartCreateWorktreeChange={setStartCreateWorktree}
                          onStartRunInstallChange={setStartRunInstall}
                          onHumanInputLabelChange={setHumanInputLabel}
                          onHumanPromptChange={setHumanPrompt}
                          onPromptNodePromptChange={setPromptNodePrompt}
                          onPrDescriptionTemplateChange={setPrDescriptionTemplate}
                          onConditionCasesChange={setConditionCases}
                          onConditionDefaultEdgeChange={setConditionDefaultEdge}
                          onConditionOutputChange={setConditionOutput}
                          onAssignmentsChange={setAssignments}
                          onCheckNamesChange={setCheckNames}
                        />
                      )}

                      <EdgePanels
                        pendingConnection={pendingConnection !== null}
                        edgeType={edgeType}
                        edgeName={edgeName}
                        outputOptions={namedOutputNames(
                          nodes.find((node) => node.id === pendingConnection?.source),
                          fixedOutputs,
                        )}
                        edgeError={edgeError}
                        showEdgeDeletePanel={showEdgeDeletePanel}
                        selectedEdge={selectedEdge}
                        nodes={nodes}
                        onEdgeNameChange={setEdgeName}
                        onConfirmEdge={confirmEdge}
                        onCancelEdge={cancelEdge}
                        onDeleteEdge={deleteSelectedEdge}
                      />
                    </ReactFlow>
                  </LoopHighlightProvider>
                </LoopGroupActionsContext.Provider>
              </LoopEdgeInteractionContext.Provider>
            ) : (
              <div className="loop-canvas-empty">Select a template to view its graph</div>
            )}
          </div>
        </div>
      </div>
    </div>
  );
}
