import { ApiError } from "../types";

const API_BASE: string = (import.meta.env?.VITE_API_BASE as string | undefined) ?? "/api/v1";

export const AUTH_UNAUTHORIZED_EVENT = "auth:unauthorized";

/**
 * A change was refused because another ILD holds the work item, or because the WorkItem Server did not
 * answer, so what is on screen may be out of date.
 */
export const CHANGE_REFUSED_EVENT = "work-item:change-refused";

export interface ChangeRefused {
  /** Null when the refused address does not name the item, as for a run or a request. */
  workItemId: string | null;
  claimedBy: string | null;
}

function announceRefusal(endpoint: string, claimedBy: string | undefined) {
  const id = /^\/workitems\/([^/?]+)/.exec(endpoint)?.[1];
  window.dispatchEvent(
    new CustomEvent<ChangeRefused>(CHANGE_REFUSED_EVENT, {
      detail: { workItemId: id ? decodeURIComponent(id) : null, claimedBy: claimedBy ?? null },
    }),
  );
}

async function send(endpoint: string, options: RequestInit = {}): Promise<Response> {
  const token = localStorage.getItem("auth_token");

  const headers: Record<string, string> = {
    ...(options.headers as Record<string, string>),
  };

  if (token) {
    headers["Authorization"] = `Bearer ${token}`;
  }

  const response = await fetch(`${API_BASE}${endpoint}`, {
    ...options,
    headers,
  });

  if (!response.ok) {
    if (response.status === 401 && !endpoint.startsWith("/auth/login")) {
      window.dispatchEvent(new CustomEvent(AUTH_UNAUTHORIZED_EVENT));
    }
    const errorBody = await response.text();
    let message = errorBody || response.statusText;
    let details: unknown;
    let code: string | undefined;
    let claimedBy: string | undefined;
    try {
      const parsed = JSON.parse(errorBody);
      message = parsed.error || parsed.message || message;
      details = parsed;
      code = typeof parsed.code === "string" ? parsed.code : undefined;
      claimedBy = typeof parsed.claimedBy === "string" ? parsed.claimedBy : undefined;
    } catch {
      // not JSON, use raw body
    }
    const error: ApiError = {
      status: response.status,
      message,
      details,
      code,
      ...(claimedBy && { claimedBy }),
    };
    if (options.method !== "GET" && (claimedBy || response.status === 503))
      announceRefusal(endpoint, claimedBy);
    throw error;
  }

  return response;
}

async function readJson<T>(response: Response): Promise<T> {
  const text = await response.text();
  if (!text) {
    return undefined as T;
  }

  return JSON.parse(text) as T;
}

async function request<T>(endpoint: string, options: RequestInit = {}): Promise<T> {
  const response = await send(endpoint, {
    ...options,
    headers: {
      "Content-Type": "application/json",
      ...(options.headers as Record<string, string>),
    },
  });

  return readJson<T>(response);
}

export const api = {
  get: <T>(endpoint: string, signal?: AbortSignal) =>
    request<T>(endpoint, { method: "GET", signal }),
  post: <T>(endpoint: string, body: unknown) =>
    request<T>(endpoint, {
      method: "POST",
      body: JSON.stringify(body),
    }),
  put: <T>(endpoint: string, body: unknown) =>
    request<T>(endpoint, {
      method: "PUT",
      body: JSON.stringify(body),
    }),
  patch: <T>(endpoint: string, body: unknown) =>
    request<T>(endpoint, {
      method: "PATCH",
      body: JSON.stringify(body),
    }),
  delete: <T>(endpoint: string) => request<T>(endpoint, { method: "DELETE" }),
  /**
   * Multipart POST. The request deliberately carries no Content-Type of its own:
   * only the browser can write the multipart boundary the body is framed with.
   */
  postForm: <T>(endpoint: string, form: FormData) =>
    send(endpoint, { method: "POST", body: form }).then(readJson<T>),
  getBlob: (endpoint: string) => send(endpoint, { method: "GET" }).then((r) => r.blob()),
  /** A JSON POST whose answer is a file: the bytes with the name the server gave them, if it gave one. */
  postForFile: async (
    endpoint: string,
    body: unknown,
  ): Promise<{ blob: Blob; fileName: string | null }> => {
    const response = await send(endpoint, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    });
    const disposition = response.headers.get("Content-Disposition") ?? "";
    return {
      blob: await response.blob(),
      fileName: /filename="?([^";]+)"?/.exec(disposition)?.[1] ?? null,
    };
  },
};
