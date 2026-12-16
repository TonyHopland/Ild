import { api } from "./api";
import type {
  ActorPermissions,
  ActorPermissionsView,
  ExternalAgentGrant,
  ExternalAgentGrantDetail,
  IssuedExternalAgentGrant,
} from "../types";

export const externalGrantService = {
  list: () => api.get<ExternalAgentGrant[]>("/external-grants"),

  get: (id: string) => api.get<ExternalAgentGrantDetail>(`/external-grants/${id}`),

  create: (name: string, lifetimeMinutes: number, permissions: ActorPermissions) =>
    api.post<IssuedExternalAgentGrant>("/external-grants", { name, lifetimeMinutes, permissions }),

  renew: (
    id: string,
    body: { lifetimeMinutes: number; permissions?: ActorPermissions; name?: string },
  ) => api.post<IssuedExternalAgentGrant>(`/external-grants/${id}/renew`, body),

  getPermissions: (id: string) =>
    api.get<ActorPermissionsView>(`/external-grants/${id}/permissions`),

  /** Changes what a grant may do from its next call; a part left out stays, the ids edit the selected list. */
  setPermissions: (
    id: string,
    permissions: Partial<ActorPermissions>,
    addWorkItemIds: string[] = [],
    removeWorkItemIds: string[] = [],
  ) =>
    api.put<ActorPermissionsView>(`/external-grants/${id}/permissions`, {
      permissions,
      addWorkItemIds,
      removeWorkItemIds,
    }),

  revoke: (id: string) => api.post<void>(`/external-grants/${id}/revoke`, {}),

  revokeAll: () => api.post<{ revoked: number }>("/external-grants/revoke-all", {}),
};
