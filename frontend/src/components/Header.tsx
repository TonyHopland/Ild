import { useId } from "react";
import { NavLink, useNavigate } from "react-router";
import { useAuth } from "../hooks/useAuth";
import { NAV_ITEMS, APP_NAME, ROUTES } from "../utils/constants";
import Icon from "./Icon";
import MenuButton, { type MenuItem } from "./MenuButton";
import { useChatInbox } from "./ChatInbox";
import { useNeedsYouCount } from "../hooks/useNeedsYou";
import SchedulerChip from "./SchedulerChip";

export default function Header() {
  const { user, logout } = useAuth();
  const { unreadCount } = useChatInbox();
  const unreadBadgeId = useId();
  const needsYou = useNeedsYouCount();
  const needsYouBadgeId = useId();
  const navigate = useNavigate();
  const username = user?.username || "User";
  const userItems: MenuItem[] = [
    {
      id: "settings",
      label: "User settings",
      onSelect: () => navigate(ROUTES.USER_SETTINGS),
    },
    { id: "logout", label: "Log out", separated: true, onSelect: () => void logout() },
  ];

  return (
    <header className="header">
      <div className="header-content">
        <div className="header-brand">
          <NavLink to="/taskboard">
            {/* Decorative: the link is named by the title beside it. */}
            <img src="/ild.svg" alt="" aria-hidden="true" />
            {APP_NAME}
          </NavLink>
        </div>
        <nav className="header-nav">
          {NAV_ITEMS.map((item) => {
            const badge =
              item.path === ROUTES.CHAT && unreadCount > 0
                ? { id: unreadBadgeId, count: unreadCount }
                : item.path === ROUTES.NEEDS_YOU && needsYou !== null && needsYou > 0
                  ? { id: needsYouBadgeId, count: needsYou }
                  : null;
            return (
              <NavLink
                key={item.path}
                to={item.path}
                className={({ isActive }) => (isActive ? "nav-link active" : "nav-link")}
                aria-describedby={badge?.id}
              >
                {item.label}
                {/* The link's name stays its label; the count reaches screen
                    readers as its description. */}
                {badge && (
                  <>
                    {" "}
                    <span id={badge.id} className="nav-badge count-badge" aria-hidden="true">
                      {badge.count}
                    </span>
                  </>
                )}
              </NavLink>
            );
          })}
        </nav>
        <div className="header-user">
          <SchedulerChip />
          <div className="header-user-menu">
            <MenuButton label="User" items={userItems} placement="down" small>
              <Icon name="user" /> <span className="header-username">{username}</span>
            </MenuButton>
          </div>
        </div>
      </div>
      <style>{`
        .header {
          position: fixed;
          top: 0;
          left: 0;
          right: 0;
          z-index: var(--z-header);
          background-color: var(--surface);
          border-bottom: 1px solid var(--border);
          height: 4rem;
        }

        .header-content {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 1rem;
          width: 100%;
          padding: 0 1rem;
          height: 100%;
        }

        /* Brand and user block keep their size; the nav is the only part that
           gives way, so a narrow viewport scrolls the nav instead of squashing
           the user button. */
        .header-brand,
        .header-user {
          flex-shrink: 0;
        }

        .header-brand a {
          display: flex;
          align-items: center;
          gap: 0.5rem;
          font-size: 1.25rem;
          font-weight: 700;
          color: var(--text);
          text-decoration: none;
        }

        /* The SVG pads its viewBox around the flame, so the image is drawn a
           little larger than the flame should look. */
        .header-brand img {
          display: block;
          width: 2rem;
          height: 2rem;
        }

        /* min-width: 0 lets this flex child shrink below its content width so the
           overflow can scroll; without it the nav stays at full width and pushes
           the last items off the viewport with no way to reach them. The
           scrollbar is hidden because it would sit across a 4rem-tall bar — the
           strip still scrolls by touch, wheel and keyboard focus. */
        .header-nav {
          display: flex;
          gap: 0.5rem;
          min-width: 0;
          overflow-x: auto;
          overscroll-behavior-x: contain;
          scrollbar-width: none;
        }

        .header-nav::-webkit-scrollbar {
          display: none;
        }

        .nav-link {
          flex-shrink: 0;
          white-space: nowrap;
          padding: 0.5rem 1rem;
          border-radius: 0.375rem;
          color: var(--text-2);
          text-decoration: none;
          font-size: 0.875rem;
          transition: all 0.15s ease;
        }

        /* Drawn inside the link: a scroll container clips ink overflow at its
           padding box, and the nav has no padding, so a ring drawn outward
           would lose its top and bottom edges. */
        .nav-link:focus-visible {
          outline: 2px solid var(--accent);
          outline-offset: -2px;
        }

        .nav-link:hover {
          color: var(--text);
          background-color: var(--surface-3);
        }

        .nav-link.active {
          color: var(--text);
          background-color: var(--surface-hover);
        }

        .nav-badge {
          margin-left: 0.15rem;
          min-width: 1rem;
          height: 1rem;
          padding: 0 0.3rem;
          border-radius: 0.5rem;
          background: var(--danger-fill);
          color: var(--on-fill);
          font-size: 0.7rem;
          font-weight: 600;
          line-height: 1rem;
          display: inline-block;
        }

        .header-user {
          display: flex;
          align-items: center;
          gap: 1rem;
        }

        .header-user-menu .btn {
          display: inline-flex;
          align-items: center;
          gap: 0.4rem;
        }

        /* This block never shrinks, so a long name is cut short. */
        .header-username {
          max-width: 10rem;
          overflow: hidden;
          text-overflow: ellipsis;
          white-space: nowrap;
        }

        /* Phone: the tab bar and its More menu carry the navigation, the user
           and Log out, so the header keeps the brand and the scheduler. */
        @media (max-width: 767px) {
          .header {
            height: calc(3.5rem + env(safe-area-inset-top));
            padding-top: env(safe-area-inset-top);
          }

          .header-nav,
          .header-user-menu {
            display: none;
          }
        }
      `}</style>
    </header>
  );
}
