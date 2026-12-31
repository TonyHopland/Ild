import { formatRelativeTime } from "../utils/relativeTime";

/** When something happened, as "12 min ago", with the full date as its tooltip. */
export default function RelativeTime({ at, text }: { at: string; text?: string }) {
  return (
    <time dateTime={at} title={new Date(at).toLocaleString()}>
      {text ?? formatRelativeTime(at, Date.now())}
    </time>
  );
}
