// What takes the keyboard while it is open: what is inside is its own, and a modal or a menu also
// takes it from the page behind.
const MODAL_OR_MENU = '[aria-modal="true"], [role="menu"]';
const DIALOG_OR_MENU = `[role="dialog"], [role="alertdialog"], ${MODAL_OR_MENU}`;

/**
 * Whether a key press is meant for something other than `controls`: a field the person is typing in,
 * a dialog or menu the controls are not part of, or a modal or menu open on top of them. A dialog or
 * menu is known by its role or `aria-modal`.
 */
export function isKeyForElsewhere(e: KeyboardEvent, controls: Element | null): boolean {
  if (e.target instanceof Element) {
    if (e.target.closest("input, textarea, select, [contenteditable]")) return true;
    const around = e.target.closest(DIALOG_OR_MENU);
    if (around && !around.contains(controls)) return true;
  }
  // Focus may stay behind what opened, so the key's target alone does not tell.
  return [...document.querySelectorAll(MODAL_OR_MENU)].some((open) => !open.contains(controls));
}

/** Whether a key press is one for a shortcut of `controls`: a plain key, pressed once, meant for them. */
export function isShortcutEvent(e: KeyboardEvent, controls: Element | null): boolean {
  if (!controls || e.defaultPrevented || e.ctrlKey || e.metaKey || e.altKey || e.repeat)
    return false;
  return !isKeyForElsewhere(e, controls);
}
