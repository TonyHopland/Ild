import {
  Fragment,
  useEffect,
  useId,
  useLayoutEffect,
  useRef,
  useState,
  type KeyboardEvent,
  type ReactNode,
} from "react";
import Icon from "./Icon";

/** The least room an open menu keeps to either side of the screen: the padding of a phone dialog, which clips what reaches into it. */
const SCREEN_MARGIN = 16;

export interface MenuItem {
  /** Stable across renders and unique in its menu: the item's key. */
  id: string;
  label: string;
  onSelect: () => void;
  /** Shown in the danger colour; still one click, the action itself confirms if it needs to. */
  danger?: boolean;
  disabled?: boolean;
  /** What choosing it does, shown as its tooltip. */
  title?: string;
  /** Draws a rule above the item, to set it apart from those before it. */
  separated?: boolean;
}

/**
 * A ⋯ button that opens a short list of secondary actions, so a footer or a
 * header keeps one obvious primary button. It follows the menu pattern: opening
 * moves focus to the first item; the arrow keys, Home and End move between the
 * items that can be chosen; Escape closes it and returns focus to the button,
 * and does not also close the dialog it sits in; Tab closes it and moves on; a
 * click outside closes it. It opens aligned to its button and is moved sideways
 * where that would put part of it off the screen.
 */
export default function MenuButton({
  label,
  items,
  placement = "up",
  small = false,
  active = false,
  heading,
  children,
}: {
  /** Accessible name of the button, e.g. "More actions". */
  label: string;
  items: MenuItem[];
  /** Open above the button (a footer) or below it (a header). */
  placement?: "up" | "down";
  small?: boolean;
  /** The page on screen belongs to this menu: the button is marked as a selected tab is. */
  active?: boolean;
  /** A line of text at the top of the menu, not an item: who is signed in. */
  heading?: string;
  /** Replaces the ⋯ icon as the button's content. */
  children?: ReactNode;
}) {
  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const buttonRef = useRef<HTMLButtonElement>(null);
  const menuRef = useRef<HTMLDivElement>(null);
  const menuId = useId();

  const choosable = () =>
    [...(menuRef.current?.querySelectorAll<HTMLButtonElement>('[role="menuitem"]') ?? [])].filter(
      (item) => !item.disabled,
    );

  // Before the paint, so the menu never shows where it does not fit.
  useLayoutEffect(() => {
    const menu = menuRef.current;
    if (!open || !menu) return;
    const { left, right } = menu.getBoundingClientRect();
    const past = right - (document.documentElement.clientWidth - SCREEN_MARGIN);
    const shift = left < SCREEN_MARGIN ? SCREEN_MARGIN - left : past > 0 ? -past : 0;
    if (shift) menu.style.transform = `translateX(${shift}px)`;
  }, [open]);

  useEffect(() => {
    if (!open) return;
    choosable()[0]?.focus();
    const onDown = (e: MouseEvent) => {
      if (!rootRef.current?.contains(e.target as Node)) setOpen(false);
    };
    document.addEventListener("mousedown", onDown);
    return () => document.removeEventListener("mousedown", onDown);
  }, [open]);

  if (items.length === 0) return null;

  const close = (refocus: boolean) => {
    setOpen(false);
    if (refocus) buttonRef.current?.focus();
  };

  const onMenuKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    const all = choosable();
    const at = all.indexOf(document.activeElement as HTMLButtonElement);
    const move = (to: number) => {
      e.preventDefault();
      all[(to + all.length) % all.length]?.focus();
    };
    if (e.key === "ArrowDown") move(at + 1);
    else if (e.key === "ArrowUp") move(at < 0 ? all.length - 1 : at - 1);
    else if (e.key === "Home") move(0);
    else if (e.key === "End") move(all.length - 1);
    else if (e.key === "Tab") close(false);
  };

  return (
    <div
      className="menu-button"
      ref={rootRef}
      onKeyDown={(e) => {
        if (e.key === "Escape" && open) {
          e.stopPropagation();
          close(true);
        }
      }}
    >
      <button
        ref={buttonRef}
        type="button"
        className={`btn btn-secondary ${children ? "" : "btn-icon"} ${small ? "btn-sm" : ""} ${active ? "active" : ""}`}
        aria-label={children ? undefined : label}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-controls={open ? menuId : undefined}
        onClick={() => setOpen((o) => !o)}
        onKeyDown={(e) => {
          // Down or Up on the closed button opens the menu, as Enter and Space do.
          if (!open && (e.key === "ArrowDown" || e.key === "ArrowUp")) {
            e.preventDefault();
            setOpen(true);
          }
        }}
      >
        {children ?? <Icon name="dots" />}
      </button>
      {open && (
        <div
          ref={menuRef}
          className={`menu-popover menu-popover-${placement}`}
          role="menu"
          id={menuId}
          aria-label={label}
          onKeyDown={onMenuKeyDown}
        >
          {heading && <div className="menu-heading">{heading}</div>}
          {items.map((item) => (
            <Fragment key={item.id}>
              {item.separated && <hr className="menu-separator" />}
              <button
                type="button"
                role="menuitem"
                tabIndex={-1}
                className={`menu-item ${item.danger ? "menu-item-danger" : ""}`}
                disabled={item.disabled}
                title={item.title}
                onClick={() => {
                  close(true);
                  item.onSelect();
                }}
              >
                {item.label}
              </button>
            </Fragment>
          ))}
        </div>
      )}
    </div>
  );
}
