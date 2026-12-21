import { createContext } from "react";

/** What a group's frame or box can do; the editor provides it, a read-only canvas does not. */
export interface LoopGroupActions {
  toggle: (groupId: string) => void;
  rename: (groupId: string, name: string) => void;
  ungroup: (groupId: string) => void;
}

export const LoopGroupActionsContext = createContext<LoopGroupActions | null>(null);
