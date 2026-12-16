import type { IconName } from "../components/Icon";

export const APP_NAME = "ILD";

// How many cards each Taskboard column fetches from the server per page.
export const TASKBOARD_PAGE_SIZE = 20;

export const WORK_ITEM_PRIORITIES = [
  { value: "Low", label: "Low", color: "#6b7280" },
  { value: "Medium", label: "Medium", color: "#f59e0b" },
  { value: "High", label: "High", color: "#ef4444" },
  { value: "Critical", label: "Critical", color: "#dc2626" },
] as const;

export const ROUTES = {
  HOME: "/",
  LOGIN: "/login",
  TASKBOARD: "/taskboard",
  NEEDS_YOU: "/needs-you",
  LOOP_EDITOR: "/loop-editor",
  ANALYTICS: "/analytics",
  CHAT: "/chat",
  CHAT_SCHEDULES: "/chat/schedules",
  SETTINGS: "/settings",
  REPOSITORIES: "/repositories",
  AI_PROVIDERS: "/ai-providers",
  GLOBAL_VARIABLES: "/settings/global-variables",
} as const;

/**
 * The app's pages, in menu order: the header's nav on a wide screen. On a
 * phone the ones with a `tab` label sit on the tab bar under it, and the rest
 * go in the More menu.
 */
export const NAV_ITEMS: readonly { label: string; path: string; icon: IconName; tab?: string }[] = [
  { label: "Taskboard", path: ROUTES.TASKBOARD, icon: "board", tab: "Taskboard" },
  { label: "Needs you", path: ROUTES.NEEDS_YOU, icon: "bell", tab: "Needs you" },
  { label: "Loop Editor", path: ROUTES.LOOP_EDITOR, icon: "loop", tab: "Loops" },
  { label: "Analytics", path: ROUTES.ANALYTICS, icon: "chart", tab: "Analytics" },
  { label: "Chat", path: ROUTES.CHAT, icon: "chat", tab: "Chat" },
  { label: "Settings", path: ROUTES.SETTINGS, icon: "gear" },
  { label: "Repositories", path: ROUTES.REPOSITORIES, icon: "repo" },
  { label: "AI Providers", path: ROUTES.AI_PROVIDERS, icon: "chat" },
];

export const DEFAULT_PAGE_SIZE = 20;
