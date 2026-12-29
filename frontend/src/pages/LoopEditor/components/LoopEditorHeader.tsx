interface LoopEditorHeaderProps {
  /** A loop is open, so it can be saved and exported. */
  hasLoop: boolean;
  name: string;
  /** The loop is new and unsaved: its name is typed here. */
  isNewTemplate: boolean;
  version: number | null;
  unsaved: boolean;
  saveSuccess: boolean;
  isSaving: boolean;
  readOnlyVersion: number | null;
  /** A saved loop whose versions can be listed. */
  canShowVersions: boolean;
  onNameChange: (name: string) => void;
  onSave: () => void;
  onShowVersions: () => void;
  onExport: () => void;
  onExitReadOnlyMode: () => void;
  onShowGlobalVariables: () => void;
}

export function LoopEditorHeader({
  hasLoop,
  name,
  isNewTemplate,
  version,
  unsaved,
  saveSuccess,
  isSaving,
  readOnlyVersion,
  canShowVersions,
  onNameChange,
  onSave,
  onShowVersions,
  onExport,
  onExitReadOnlyMode,
  onShowGlobalVariables,
}: LoopEditorHeaderProps) {
  const globalVariablesButton = (
    <button type="button" className="btn btn-secondary btn-sm" onClick={onShowGlobalVariables}>
      Global variables
    </button>
  );
  return (
    <div className="loop-editor-header">
      {hasLoop ? (
        <>
          <div className="loop-editor-header-title">
            {isNewTemplate ? (
              <input
                type="text"
                className="new-template-name-input"
                placeholder="Template name"
                aria-label="Template name"
                value={name}
                onChange={(event) => onNameChange(event.target.value)}
              />
            ) : (
              <h1 className="loop-editor-header-name" title={name}>
                {name}
              </h1>
            )}
            <span className="loop-editor-header-version">
              {version === null ? "New" : `v${version}`}
            </span>
            {readOnlyVersion === null &&
              (saveSuccess ? (
                <span className="save-success">Saved!</span>
              ) : (
                <span
                  className={`loop-editor-header-state ${unsaved ? "loop-editor-header-unsaved" : ""}`}
                >
                  {unsaved ? "Unsaved changes" : "Saved"}
                </span>
              ))}
          </div>
          {readOnlyVersion === null && (
            <div className="loop-editor-header-actions">
              {globalVariablesButton}
              {canShowVersions && (
                <button type="button" className="btn btn-secondary btn-sm" onClick={onShowVersions}>
                  Versions
                </button>
              )}
              <button
                type="button"
                className="btn btn-secondary btn-sm"
                onClick={onExport}
                title="Export template to JSON"
              >
                ⬆ Export
              </button>
              <button
                type="button"
                className="btn btn-primary btn-sm"
                onClick={onSave}
                disabled={isSaving}
              >
                {isSaving ? "Saving..." : "Save"}
              </button>
            </div>
          )}
        </>
      ) : (
        <>
          <h1 className="page-title">Loop Editor</h1>
          {globalVariablesButton}
        </>
      )}
      {readOnlyVersion !== null && (
        <div className="readonly-banner" onClick={onExitReadOnlyMode}>
          Viewing v{readOnlyVersion} (read-only) - click to exit
        </div>
      )}
    </div>
  );
}
