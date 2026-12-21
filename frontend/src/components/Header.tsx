import { useId } from "react";
import { NavLink, useLocation, useNavigate } from "react-router";
import { useAuth } from "../hooks/useAuth";
import { NAV_ITEMS, ADMIN_ITEMS, APP_NAME, ROUTES } from "../utils/constants";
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
  const { pathname } = useLocation();
  const onAdminPage = ADMIN_ITEMS.some((item) => pathname.startsWith(item.path));
  const adminItems: MenuItem[] = [
    ...ADMIN_ITEMS.map((item) => ({
      id: item.path,
      label: item.label,
      onSelect: () => navigate(item.path),
    })),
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
                    <span id={badge.id} className="nav-badge" aria-hidden="true">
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
          <div className="header-admin">
            <MenuButton
              label="Admin"
              items={adminItems}
              placement="down"
              small
              active={onAdminPage}
              heading={user?.username ? `Signed in as ${user.username}` : undefined}
            >
              <Icon name="gear" /> Admin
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
           the Admin button. */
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
          color: #e0e0e0;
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
          color: #a0a0b0;
          text-decoration: none;
          font-size: 0.875rem;
          transition: all 0.15s ease;
        }

        /* Drawn inside the link: a scroll container clips ink overflow at its
           padding box, and the nav has no padding, so a ring drawn outward
           would lose its top and bottom edges. */
        .nav-link:focus-visible {
          outline: 2px solid #6366f1;
          outline-offset: -2px;
        }

        .nav-link:hover {
          color: #e0e0e0;
          background-color: #2d2d44;
        }

        .nav-link.active {
          color: #fff;
          background-color: #3a3a5c;
        }

        .nav-badge {
          margin-left: 0.15rem;
          min-width: 1rem;
          padding: 0 0.3rem;
          border-radius: 0.5rem;
          background: #b91c1c;
          color: #fff;
          font-size: 0.7rem;
          font-weight: 600;
          line-height: 1rem;
          display: inline-block;
          text-align: center;
        }

        .header-user {
          display: flex;
          align-items: center;
          gap: 1rem;
        }

        .header-admin .btn {
          display: inline-flex;
          align-items: center;
          gap: 0.4rem;
        }

        /* Marked as a selected tab is, on the admin pages. */
        .header-admin .btn.active {
          color: #fff;
          background-color: #3a3a5c;
        }

        /* Phone: the tab bar and its More menu carry the navigation, the user
           and Log out, so the header keeps the brand and the scheduler. */
        @media (max-width: 767px) {
          .header {
            height: calc(3.5rem + env(safe-area-inset-top));
            padding-top: env(safe-area-inset-top);
          }

          .header-nav,
          .header-admin {
            display: none;
          }
        }
      `}</style>
    </header>
  );
}
