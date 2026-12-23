// What takes the keyboard while it is open: what is inside is its own, and a modal or a menu also
// takes it from the page behind.
const MODAL_OR_MENU = '[aria-modal="true"], [role="menu"]';
const DIALOG_OR_MENU = `[role="dialog"], [role="alertdialog"], ${MODAL_OR_MENU}`;

/**
 * Whether a key press is one for a shortcut of `controls`: a plain key, pressed once, not meant for
 * a field the person is typing in, nor for a dialog or menu the controls are not part of, and with
 * no modal or menu open on top of them. A dialog or menu is known by its role or `aria-modal`.
 */
export function isShortcutEvent(e: KeyboardEvent, controls: Element | null): boolean {
  if (!controls || e.ctrlKey || e.metaKey || e.altKey || e.repeat) return false;
  if (e.target instanceof Element) {
    if (e.target.closest("input, textarea, select, [contenteditable]")) return false;
    const around = e.target.closest(DIALOG_OR_MENU);
    if (around && !around.contains(controls)) return false;
  }
  // Focus may stay behind what opened, so the key's target alone does not tell.
  return [...document.querySelectorAll(MODAL_OR_MENU)].every((open) => open.contains(controls));
}
