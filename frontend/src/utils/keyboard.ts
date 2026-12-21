/**
 * Whether a key press is one for a page shortcut: a plain key, pressed once, not meant for a
 * field the person is typing in.
 */
export function isShortcutEvent(e: KeyboardEvent): boolean {
  if (e.ctrlKey || e.metaKey || e.altKey || e.repeat) return false;
  return !(
    e.target instanceof Element && e.target.closest("input, textarea, select, [contenteditable]")
  );
}
