import { formatRelativeTime } from "../utils/relativeTime";

/** When something happened, as "12 min ago", with the full date as its tooltip. */
export default function RelativeTime({ at }: { at: string }) {
  return (
    <time dateTime={at} title={new Date(at).toLocaleString()}>
      {formatRelativeTime(at, Date.now())}
    </time>
  );
}
