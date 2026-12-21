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
  REPOSITORIES: "/settings/repositories",
  AI_PROVIDERS: "/settings/ai-providers",
  GLOBAL_VARIABLES: "/settings/global-variables",
} as const;

/**
 * The everyday pages: the header's nav on a wide screen and the tab bar on a
 * phone, each under its short `tab` label.
 */
export const NAV_ITEMS: readonly { label: string; path: string; icon: IconName; tab: string }[] = [
  { label: "Taskboard", path: ROUTES.TASKBOARD, icon: "board", tab: "Taskboard" },
  { label: "Needs you", path: ROUTES.NEEDS_YOU, icon: "bell", tab: "Needs you" },
  { label: "Chat", path: ROUTES.CHAT, icon: "chat", tab: "Chat" },
  { label: "Loop Editor", path: ROUTES.LOOP_EDITOR, icon: "loop", tab: "Loops" },
  { label: "Analytics", path: ROUTES.ANALYTICS, icon: "chart", tab: "Analytics" },
];

/** The rarely-visited pages: the header's Admin menu, and More on a phone. */
export const ADMIN_ITEMS: readonly { label: string; path: string; icon: IconName }[] = [
  { label: "Settings", path: ROUTES.SETTINGS, icon: "gear" },
  { label: "Repositories", path: ROUTES.REPOSITORIES, icon: "repo" },
  { label: "AI Providers", path: ROUTES.AI_PROVIDERS, icon: "cpu" },
];

export const DEFAULT_PAGE_SIZE = 20;
