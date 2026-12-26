import type { InstanceInfo } from "../types";
import { api } from "./api";

export const instanceService = {
  get: (): Promise<InstanceInfo> => api.get<InstanceInfo>("/instance"),
  /** An empty name goes back to the default. */
  rename: (name: string): Promise<InstanceInfo> => api.put<InstanceInfo>("/instance", { name }),
};
