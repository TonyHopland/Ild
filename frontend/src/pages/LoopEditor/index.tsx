import "./LoopEditor.css";
import { useState, useEffect, useRef } from "react";
import { useNavigate, useParams } from "react-router";
import { useNodesState, useEdgesState, type Node, type Edge } from "@xyflow/react";
import "@xyflow/react/dist/style.css";
import { useMediaQuery } from "../../hooks/useMediaQuery";
import { useIsMobile } from "../../hooks/useIsMobile";
import { LoopCanvas } from "./components/LoopCanvas";
import ConfirmModal from "../../components/ConfirmModal";
import ErrorBanner from "../../components/ErrorBanner";
import { loopTemplateService, globalVariableService } from "../../services/auth";
import { useSharedWorkItemHub } from "../../hooks/useWorkItemHub";
import { usePendingLoopTemplateProposalCounts } from "../../hooks/usePendingLoopTemplateProposalCounts";
import type { RoomPushes, LayoutUndo } from "../../utils/loopGroups";
import {
  fixedNamedOutputs,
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
import { type AiToolDefinition, type LoopTemplate, type NodeType } from "../../types";
import { EdgePanels } from "./components/EdgePanels";
import { LoopEditorHeader } from "./components/LoopEditorHeader";
import { LoopEditorSidebar } from "./components/LoopEditorSidebar";
import { NodeSettingsModal } from "./components/NodeSettingsModal";
import ProposalReviewBanner from "./components/ProposalReviewBanner";
import SaveDiffModal from "./components/SaveDiffModal";
import ExportGlobalVariablesModal from "./components/ExportGlobalVariablesModal";
import GlobalVariableConflictModal from "./components/GlobalVariableConflictModal";
import GlobalVariablesPanel from "./components/GlobalVariablesPanel";
import ImportConflictModal from "./components/ImportConflictModal";
import ImportFeedbackPanel from "./components/ImportFeedbackPanel";
import { useNodeSettingsDraft } from "./useNodeSettingsDraft";
import { useLoopImportExport } from "./useLoopImportExport";
import { useRequestReview } from "./useRequestReview";
import { useLoopTemplates } from "./useLoopTemplates";
import { useLoopDocument } from "./useLoopDocument";
import { useLoopSave } from "./useLoopSave";
import { useVersionHistory } from "./useVersionHistory";
import { useLoopChatContext, useLoopChatSession } from "./useLoopChatContext";
import { useEdgeEditing } from "./useEdgeEditing";
import { useNodeEditing } from "./useNodeEditing";
import { useLoopGroups } from "./useLoopGroups";
import { collectSessionPlaceholderUsages, type GroupPrompt } from "./utils/canvas";
import { loadErrorMessage } from "./utils/loadErrorMessage";

export default function LoopEditor() {
  const navigate = useNavigate();
  const { templateId: routeTemplateId } = useParams<{ templateId?: string }>();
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

  // How far opening each group pushed other nodes aside, to put them back on closing.
  const roomPushes = useRef(new Map<string, RoomPushes>());
  // The canvas before the last Tidy up, while Undo layout can put it back.
  const [layoutUndo, setLayoutUndo] = useState<LayoutUndo | null>(null);
  const [searchOpen, setSearchOpen] = useState(false);
  const canvasRef = useRef<HTMLDivElement>(null);
  // What Group opened below the toolbar: the name form, or how to select nodes for it.
  const [groupPrompt, setGroupPrompt] = useState<GroupPrompt | null>(null);
  const [selectedNode, setSelectedNode] = useState<Node | null>(null);
  const [selectedEdge, setSelectedEdge] = useState<Edge | null>(null);
  const [showEdgeDeletePanel, setShowEdgeDeletePanel] = useState(false);
  const [showNodeSettingsModal, setShowNodeSettingsModal] = useState(false);
  const [fixedOutputs, setFixedOutputs] = useState<FixedOutputs>(new Map());
  const [saveSuccess, setSaveSuccess] = useState(false);
  const [validationErrors, setValidationErrors] = useState<string[]>([]);
  const [isNewTemplate, setIsNewTemplate] = useState(false);
  const [newTemplateName, setNewTemplateName] = useState("");
  const [readOnlyVersion, setReadOnlyVersion] = useState<number | null>(null);
  const [globalNames, setGlobalNames] = useState<string[]>([]);
  const [showGlobalVariables, setShowGlobalVariables] = useState(false);
  const [errorText, setErrorText] = useState("");
  const board = useSharedWorkItemHub();
  const pendingProposalCounts = usePendingLoopTemplateProposalCounts();
  const [sidebarVisible, setSidebarVisible] = useState(true);

  const reactFlowInstance = useRef<any>(null);
  const saveTimeoutRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  const isNarrow = useMediaQuery("(max-width: 900px)");
  // A phone views a loop rather than builds one: no palette, and nodes stay put.
  const isPhone = useIsMobile();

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

  const {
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
  } = useLoopTemplates({
    selectedTemplate,
    setSelectedTemplate,
    setNodes,
    setEdges,
    setReadOnlyVersion,
    setErrorText,
    routeTemplateId,
    navigate,
    replaceCanvas: (saved, clean) => replaceCanvas(saved, clean),
  });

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

  const sessionPlaceholderUsages = collectSessionPlaceholderUsages(nodes);
  const selectedPlaceholderUsage = sessionPlaceholderUsages.find(
    (entry) => entry.name === aiSessionPlaceholder.trim(),
  );
  const availableAiTools: AiToolDefinition[] = resolvedAiAgent?.supportedTools ?? [];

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

  const chatSession = useLoopChatSession();

  // Mirror the current loop metadata into refs during render (see buildExportData /
  // applyLoopDocument) so a reader always sees the latest state, never a
  // one-commit-stale value from a deferred effect.
  selectedTemplateRef.current = selectedTemplate;
  isNewTemplateRef.current = isNewTemplate;
  newTemplateNameRef.current = newTemplateName;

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

  const {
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
  } = useLoopDocument({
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
  });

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

  const { handleNewTemplate, handleSave, cancelSave, persistSave, saveDiff, isSaving } =
    useLoopSave({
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
    });

  const {
    showVersionHistory,
    setShowVersionHistory,
    versionHistory,
    handleShowVersionHistory,
    handleSelectVersion,
    exitReadOnlyMode,
  } = useVersionHistory({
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
  });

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

  useLoopChatContext({
    session: chatSession,
    buildExportData,
    selectedTemplateRef,
    isNewTemplateRef,
    createdFromNewCanvasRef,
    applyLoopDocument,
  });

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

  const {
    pendingConnection,
    edgeType,
    edgeName,
    setEdgeName,
    edgeError,
    onEdgesChangeCustom,
    removeEdgesOf,
    onConnect,
    confirmEdge,
    cancelEdge,
    selectEdge,
    onEdgeClick,
    deleteSelectedEdge,
  } = useEdgeEditing({
    nodes,
    edges,
    edgesRef,
    setEdges,
    selectedEdge,
    setSelectedEdge,
    setSelectedNode,
    setShowEdgeDeletePanel,
    setShowNodeSettingsModal,
    canvasRef,
  });

  const {
    labelError,
    onDrop,
    onDragOver,
    onNodeClick,
    handleSaveNodeSettings,
    handleCancelNodeSettings,
    validateLabel,
    deleteSelectedNode,
  } = useNodeEditing({
    draft,
    nodes,
    selectedNode,
    setSelectedNode,
    setSelectedEdge,
    setShowEdgeDeletePanel,
    setShowNodeSettingsModal,
    setNodes,
    setEdges,
    setLayoutUndo,
    setErrorText,
    fixedOutputs,
    reactFlowInstance,
    startImport,
    removeEdgesOf,
  });

  const canEdit = readOnlyVersion === null;
  const {
    onNodesChange,
    shownEdges,
    openGroup,
    groupActions,
    selectedGroupable,
    canGroupSelection,
    confirmGroup,
    handleTidyUp,
    handleUndoLayout,
  } = useLoopGroups({
    nodes,
    edges,
    nodesRef,
    edgesRef,
    setNodes,
    setEdges,
    onNodesChangeRaw,
    removeEdgesOf,
    roomPushes,
    setSelectedEdge,
    layoutUndo,
    setLayoutUndo,
    groupPrompt,
    setGroupPrompt,
    canEdit,
    isPhone,
    fitCanvas,
  });

  const hasLoop = Boolean(selectedTemplate || isNewTemplate || createdFromNewCanvas);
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

          <LoopCanvas
            hasLoop={hasLoop}
            canvasKey={canvasKey}
            isPhone={isPhone}
            canEdit={canEdit}
            nodes={nodes}
            shownEdges={shownEdges}
            canvasRef={canvasRef}
            reactFlowInstance={reactFlowInstance}
            nodesRef={nodesRef}
            setNodes={setNodes}
            openGroup={openGroup}
            groupActions={groupActions}
            onNodesChange={onNodesChange}
            onEdgesChange={onEdgesChangeCustom}
            onConnect={onConnect}
            onNodeClick={onNodeClick}
            selectEdge={selectEdge}
            onEdgeClick={onEdgeClick}
            onDrop={onDrop}
            onDragOver={onDragOver}
            layoutUndo={layoutUndo}
            handleTidyUp={handleTidyUp}
            handleUndoLayout={handleUndoLayout}
            groupPrompt={groupPrompt}
            setGroupPrompt={setGroupPrompt}
            selectedGroupable={selectedGroupable}
            canGroupSelection={canGroupSelection}
            confirmGroup={confirmGroup}
            searchOpen={searchOpen}
            setSearchOpen={setSearchOpen}
            validationErrors={validationErrors}
          >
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
                        (selectedNode.data as { config?: Record<string, unknown> }).config,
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
          </LoopCanvas>
        </div>
      </div>
    </div>
  );
}
