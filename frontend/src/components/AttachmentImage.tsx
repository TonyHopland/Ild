import { useEffect, useState } from "react";
import { workItemService } from "../services/auth";
import { imageUrl } from "../utils/imageUrl";
import ImageLightbox from "./ImageLightbox";

/** The route a human sees an attachment under; an agent's reply refers to its images by it. */
const ATTACHMENT_SRC = /^\/api\/v1\/workitems\/([^/?#]+)\/attachments\/([0-9a-f-]{36})$/i;

export function attachmentOfSrc(
  src: string | undefined,
): { workItemId: string; attachmentId: string } | null {
  const match = src ? ATTACHMENT_SRC.exec(src) : null;
  return match ? { workItemId: decodeURIComponent(match[1]), attachmentId: match[2] } : null;
}

type Loaded =
  | { state: "loading" }
  | { state: "unavailable" }
  | { state: "failed" }
  | { state: "ready"; url: string };

/**
 * An image attached to a work item, shown inline. The token travels in a header, so a bare
 * `<img src>` would load signed out: the bytes are fetched through the API client and shown from
 * an `imageUrl`, released when this unmounts. Only an image content type is shown; anything else is
 * treated as unavailable rather than opened as a document on ILD's origin.
 */
export default function AttachmentImage({
  workItemId,
  attachmentId,
  alt,
}: {
  workItemId: string;
  attachmentId: string;
  alt?: string;
}) {
  const [loaded, setLoaded] = useState<Loaded>({ state: "loading" });
  const [enlarged, setEnlarged] = useState(false);

  useEffect(() => {
    let cancelled = false;
    let url: string | null = null;
    setLoaded({ state: "loading" });
    workItemService
      .downloadAttachment(workItemId, attachmentId)
      .then(async (blob) => {
        if (cancelled) return;
        if (!blob.type.startsWith("image/")) {
          setLoaded({ state: "unavailable" });
          return;
        }
        const made = await imageUrl(blob);
        if (cancelled) {
          URL.revokeObjectURL(made);
          return;
        }
        url = made;
        setLoaded({ state: "ready", url });
      })
      .catch((error: { status?: number }) => {
        if (!cancelled) setLoaded({ state: error?.status === 404 ? "unavailable" : "failed" });
      });
    return () => {
      cancelled = true;
      if (url) URL.revokeObjectURL(url);
    };
  }, [workItemId, attachmentId]);

  if (loaded.state === "loading") {
    return (
      <span className="markdown-attachment-placeholder" role="status">
        Loading image…
      </span>
    );
  }
  if (loaded.state === "failed") {
    return (
      <span className="markdown-attachment-missing">
        Couldn't load image{alt ? `: ${alt}` : ""}
      </span>
    );
  }
  if (loaded.state === "unavailable") {
    return (
      <span className="markdown-attachment-missing">
        Attachment no longer available{alt ? `: ${alt}` : ""}
      </span>
    );
  }

  return (
    <>
      <button
        type="button"
        className="markdown-attachment-open"
        aria-label={`View ${alt || "image"} full size`}
        onClick={() => setEnlarged(true)}
      >
        <img className="markdown-attachment-image" src={loaded.url} alt={alt ?? ""} />
      </button>
      {enlarged && <ImageLightbox url={loaded.url} alt={alt} onClose={() => setEnlarged(false)} />}
    </>
  );
}
