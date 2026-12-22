import { createContext, useContext } from "react";

/** What a group's frame or box can do. */
export interface LoopGroupActions {
  toggle: (groupId: string) => void;
  /** Absent where the loop is only viewed. */
  edit?: {
    rename: (groupId: string, name: string) => void;
    ungroup: (groupId: string) => void;
  };
}

export const LoopGroupActionsContext = createContext<LoopGroupActions | null>(null);

export function useLoopGroupActions(): LoopGroupActions {
  const actions = useContext(LoopGroupActionsContext);
  if (!actions) throw new Error("A loop group needs LoopGroupActionsContext");
  return actions;
}
