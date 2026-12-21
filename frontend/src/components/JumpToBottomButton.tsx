/** Offered when the reader has scrolled up and newer content is below the view. */
export default function JumpToBottomButton({
  onClick,
  className,
}: {
  onClick: () => void;
  /** Where the button sits; its look is the app's small secondary button. */
  className: string;
}) {
  return (
    <button
      type="button"
      className={`btn btn-sm btn-secondary ${className}`}
      onClick={onClick}
    >
      ↓ New messages
    </button>
  );
}
