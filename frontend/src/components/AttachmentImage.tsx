import { useEffect, useState } from "react";
import { createPortal } from "react-dom";
import { workItemService } from "../services/auth";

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
  | { state: "unavailable" }
  | { state: "ready"; url: string };

/**
 * An image attached to a work item, shown inline. The token travels in a header, so a bare
 * `<img src>` would load signed out: the bytes are fetched through the API client and shown from
 * an object URL, released when this unmounts. Only an image content type is shown; anything else is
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
      .then((blob) => {
        if (cancelled) return;
        if (!blob.type.startsWith("image/")) {
          setLoaded({ state: "unavailable" });
          return;
        }
        url = URL.createObjectURL(blob);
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

  useEffect(() => {
    if (!enlarged) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setEnlarged(false);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [enlarged]);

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
      {enlarged &&
        createPortal(
          <div
            className="markdown-attachment-lightbox"
            role="dialog"
            aria-modal="true"
            aria-label={alt || "Image"}
            onClick={() => setEnlarged(false)}
          >
            <img src={loaded.url} alt={alt ?? ""} />
            <button
              type="button"
              className="markdown-attachment-close"
              aria-label="Close"
              onClick={() => setEnlarged(false)}
            >
              ×
            </button>
          </div>,
          document.body,
        )}
    </>
  );
}
