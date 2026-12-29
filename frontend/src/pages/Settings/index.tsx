import { useEffect, useRef } from "react";
import { Link, useParams } from "react-router";
import IldSettings from "./sections/IldSettings";
import UserSettings from "./sections/UserSettings";
import NetworkSettings from "./sections/NetworkSettings";
import PackageFeedsSettings from "./sections/PackageFeedsSettings";
import ToolsSettings from "./sections/ToolsSettings";
import LoggingSettings from "./sections/LoggingSettings";
import WorkItemServerSettings from "./sections/WorkItemServerSettings";
import StorageSettings from "./sections/StorageSettings";
import Repositories from "../Repositories";
import AiProviders from "../AiProviders";
import { ErrorBoundary } from "../../components/ErrorBoundary";
import GlobalVariables from "../GlobalVariables";
import ExternalAccessSettings from "./sections/ExternalAccessSettings";
import AgentInstructionsSettings from "./sections/AgentInstructionsSettings";
import "./Settings.css";

function Icon({ path }: { path: string }) {
  return (
    <svg
      width="16"
      height="16"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="1.8"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
    >
      <path d={path} />
    </svg>
  );
}

const SECTIONS = [
  {
    id: "ild",
    label: "General",
    icon: "M12 3v3m0 12v3m9-9h-3M6 12H3m14.5-6.5-2 2m-7 7-2 2m0-11 2 2m7 7 2 2M15 12a3 3 0 1 1-6 0 3 3 0 0 1 6 0Z",
    Component: IldSettings,
  },
  {
    id: "repositories",
    label: "Repositories",
    icon: "M4 4h12a4 4 0 0 1 4 4v12H8a4 4 0 0 1-4-4V4Zm0 12a4 4 0 0 1 4-4h12",
    Component: Repositories,
  },
  {
    id: "ai-providers",
    label: "AI Providers",
    icon: "M6 6h12v12H6V6Zm3.5 3.5h5v5h-5v-5ZM9 2v4m6-4v4M9 18v4m6-4v4M2 9h4m-4 6h4m12-6h4m-4 6h4",
    Component: AiProviders,
  },
  {
    id: "user",
    label: "User",
    icon: "M12 12a4 4 0 1 0 0-8 4 4 0 0 0 0 8Zm8 8a8 8 0 0 0-16 0",
    Component: UserSettings,
  },
  {
    id: "network",
    label: "Network",
    icon: "M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18Zm0 0c2.5-2.5 3.5-5.5 3.5-9S14.5 5.5 12 3m0 18c-2.5-2.5-3.5-5.5-3.5-9S9.5 5.5 12 3M3.5 9h17m-17 6h17",
    Component: NetworkSettings,
  },
  {
    id: "package-feeds",
    label: "Package feeds",
    icon: "M21 8 12 3 3 8v8l9 5 9-5V8Zm-18 0 9 5 9-5M12 13v8",
    Component: PackageFeedsSettings,
  },
  {
    id: "agent-instructions",
    label: "Agent instructions",
    icon: "M4 5h16v11H9l-5 4V5Zm4 4h8m-8 3h5",
    Component: AgentInstructionsSettings,
  },
  {
    id: "tools",
    label: "Tools",
    icon: "M14.7 6.3a4 4 0 0 0-5.4 5.4L3 18v3h3l6.3-6.3a4 4 0 0 0 5.4-5.4l-2.5 2.5-3-3 2.5-2.5Z",
    Component: ToolsSettings,
  },
  {
    id: "logging",
    label: "Logging",
    icon: "M5 3h9l5 5v13H5V3Zm9 0v5h5M8 13h8m-8 4h5",
    Component: LoggingSettings,
  },
  {
    id: "global-variables",
    label: "Global variables",
    icon: "M8 4C5.5 4 5 5.5 5 7v2c0 1.5-.5 3-3 3 2.5 0 3 1.5 3 3v2c0 1.5.5 3 3 3m8-16c2.5 0 3 1.5 3 3v2c0 1.5.5 3 3 3-2.5 0-3 1.5-3 3v2c0 1.5-.5 3-3 3",
    Component: GlobalVariables,
  },
  {
    id: "work-item-server",
    label: "WorkItem Server",
    icon: "M4 5h16v6H4V5Zm0 8h16v6H4v-6Zm4-5h.01M8 16h.01",
    Component: WorkItemServerSettings,
  },
  {
    id: "storage",
    label: "Storage",
    icon: "M4 6c0-1.7 3.6-3 8-3s8 1.3 8 3-3.6 3-8 3-8-1.3-8-3Zm0 0v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3",
    Component: StorageSettings,
  },
  {
    id: "ai-access",
    label: "Share with an AI",
    icon: "M8 12h8m-4-4 4 4-4 4M4 5h16v14H4V5Z",
    Component: ExternalAccessSettings,
  },
] as const;

/**
 * Settings, one page per group. The section comes from the URL so a page is
 * linkable and the browser's Back button walks the groups; `/settings` on its
 * own is the first one rather than a redirect, so the plain link still works.
 */
export default function Settings() {
  const { section } = useParams<{ section?: string }>();
  const active = SECTIONS.find((s) => s.id === section) ?? SECTIONS[0];
  const Section = active.Component;
  const navRef = useRef<HTMLElement>(null);

  // On a phone the sections are one sideways row. Only the row is scrolled:
  // scrollIntoView would also move the page to reach it.
  useEffect(() => {
    const nav = navRef.current;
    const link = nav?.querySelector('[aria-current="page"]');
    if (!nav || !link) return;
    const row = nav.getBoundingClientRect();
    const box = link.getBoundingClientRect();
    nav.scrollLeft += box.left + box.width / 2 - (row.left + row.width / 2);
  }, [active.id]);

  return (
    <div className="page-container">
      <h1 className="page-title">Settings</h1>
      <div className="settings-page">
        <nav className="settings-nav" aria-label="Settings sections" ref={navRef}>
          <span className="settings-nav-heading">Settings</span>
          {SECTIONS.map((s) => (
            // Not a NavLink: `/settings` with no section renders the first one,
            // which a link matching on its own path cannot know. Highlight and
            // aria-current both come from the section actually on screen, so
            // what is shown as current and what is announced cannot disagree.
            <Link
              key={s.id}
              to={`/settings/${s.id}`}
              className={s.id === active.id ? "settings-nav-link active" : "settings-nav-link"}
              aria-current={s.id === active.id ? "page" : undefined}
            >
              <Icon path={s.icon} />
              {s.label}
            </Link>
          ))}
        </nav>
        <div className="settings-pane">
          {/* Keyed on the section so moving to another one clears a crash. */}
          <ErrorBoundary key={active.id}>
            <Section />
          </ErrorBoundary>
        </div>
      </div>
    </div>
  );
}
