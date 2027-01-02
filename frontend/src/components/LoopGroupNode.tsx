import { useState } from "react";
import { Handle, Position, type NodeProps } from "@xyflow/react";
import type { LoopGroupData } from "../utils/loopGraphConverter";
import { useLoopGroupActions } from "./loopGroupActions";
import { useNodeRole } from "./loopHighlight";

/**
 * A named frame around some nodes of a loop, or, collapsed, one box standing
 * for them. Visual only: the engine never sees it. Lines into or out of a
 * collapsed group attach to its box through the same handles a node has.
 */
export default function LoopGroupNode({ id, data }: NodeProps) {
  const role = useNodeRole(id);
  const group = data as LoopGroupData;
  const actions = useLoopGroupActions();
  const [renaming, setRenaming] = useState(false);
  const [moreOpen, setMoreOpen] = useState(false);
  const [draftName, setDraftName] = useState(group.name);

  const commitRename = () => {
    const name = draftName.trim();
    if (name && name !== group.name) actions.edit?.rename(group.groupId, name);
    setRenaming(false);
  };

  const count = `${group.memberCount} ${group.memberCount === 1 ? "node" : "nodes"}`;

  // With nothing to drag or edit, the whole box is the way in.
  const opensOnTap = !actions.edit && group.collapsed;

  return (
    <div
      className={`loop-group ${group.collapsed ? "loop-group-collapsed" : "loop-group-expanded"} ${opensOnTap ? "loop-group-tappable" : ""}`}
      data-testid={`loop-group-${group.groupId}`}
      data-hl={role === "none" ? undefined : role}
      onClick={
        opensOnTap
          ? (event) => {
              // The Expand button toggles by itself.
              if (!(event.target as Element).closest("button")) actions.toggle(group.groupId);
            }
          : undefined
      }
    >
      <Handle
        type="target"
        position={Position.Left}
        id="target-handle"
        isConnectable={false}
        style={{ background: "var(--handle)", borderColor: "var(--handle-border)" }}
      />
      <Handle
        type="source"
        position={Position.Right}
        id="success"
        isConnectable={false}
        style={{ background: "var(--edge-success)", borderColor: "var(--success-border)" }}
      />
      <Handle
        type="source"
        position={Position.Bottom}
        id="fail"
        isConnectable={false}
        style={{ background: "var(--edge-failure)", borderColor: "var(--danger)" }}
      />
      <Handle
        type="source"
        position={Position.Top}
        id="respond"
        isConnectable={false}
        style={{ background: "var(--edge-custom)", borderColor: "var(--attention-border)" }}
      />
      <div className="loop-group-header loop-group-drag">
        {renaming ? (
          <input
            className="loop-group-name-input nodrag"
            aria-label="Group name"
            autoFocus
            value={draftName}
            onChange={(event) => setDraftName(event.target.value)}
            onBlur={commitRename}
            onKeyDown={(event) => {
              if (event.key === "Enter") commitRename();
              if (event.key === "Escape") setRenaming(false);
            }}
          />
        ) : (
          <span className="loop-group-title">
            <span className="loop-group-name">{group.name}</span>
            <span className="loop-group-count">{count}</span>
          </span>
        )}
        {!renaming && (
          <span className="loop-group-actions nodrag">
            <button
              type="button"
              className="loop-group-btn loop-group-btn-main"
              onClick={() => actions.toggle(group.groupId)}
              aria-label={`${group.collapsed ? "Expand" : "Collapse"} group ${group.name}`}
              title={group.collapsed ? "Expand" : "Collapse"}
            >
              {group.collapsed ? "Expand" : "Collapse"}
            </button>
            {actions.edit && (
              <>
                <button
                  type="button"
                  className="loop-group-btn loop-group-btn-more"
                  onClick={() => setMoreOpen((open) => !open)}
                  aria-label={`More actions for group ${group.name}`}
                  aria-expanded={moreOpen}
                  title="More"
                >
                  •••
                </button>
                {moreOpen && (
                  <span className="loop-group-more">
                    <button
                      type="button"
                      className="loop-group-btn"
                      onClick={() => {
                        setDraftName(group.name);
                        setMoreOpen(false);
                        setRenaming(true);
                      }}
                      aria-label={`Rename group ${group.name}`}
                    >
                      Rename
                    </button>
                    <button
                      type="button"
                      className="loop-group-btn"
                      onClick={() => {
                        setMoreOpen(false);
                        actions.edit?.ungroup(group.groupId);
                      }}
                      aria-label={`Ungroup ${group.name}`}
                      title="Remove the group, keep its nodes"
                    >
                      Ungroup
                    </button>
                  </span>
                )}
              </>
            )}
          </span>
        )}
      </div>
    </div>
  );
}
