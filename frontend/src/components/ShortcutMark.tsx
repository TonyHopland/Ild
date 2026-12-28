/** The number on an answer that its key presses. */
export default function ShortcutMark({ index }: { index: number }) {
  return (
    <kbd className="feedback-shortcut-mark" aria-hidden="true">
      {index + 1}
    </kbd>
  );
}
