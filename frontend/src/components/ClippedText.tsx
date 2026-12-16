import { useState, type ReactNode } from "react";

export const CLIP_LENGTH = 4000;

/** The start of `text`, at most `limit` characters, never ending in half a surrogate pair. */
export function clip(text: string, limit: number = CLIP_LENGTH): string {
  if (text.length <= limit) return text;
  const end = /[\uD800-\uDBFF]/.test(text[limit - 1]) ? limit - 1 : limit;
  return text.slice(0, end);
}

/**
 * A long text shown by its start, with a button for the rest, so a value of hundreds of
 * kilobytes does not weigh down the page until a person asks for it.
 */
export function ClippedText({
  text,
  limit = CLIP_LENGTH,
  render = (shown: string) => <pre>{shown}</pre>,
}: {
  text: string;
  limit?: number;
  render?: (shown: string) => ReactNode;
}) {
  const [all, setAll] = useState(false);
  if (all || text.length <= limit) return <>{render(text)}</>;
  return (
    <>
      {render(clip(text, limit))}
      <button type="button" className="clipped-text-more" onClick={() => setAll(true)}>
        Show all ({text.length.toLocaleString("en-US")} characters)
      </button>
    </>
  );
}
