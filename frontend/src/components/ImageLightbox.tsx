import { useEffect } from "react";
import { createPortal } from "react-dom";
import "./ImageLightbox.css";

/** An image shown full screen over the page; Escape, the × button or a click anywhere closes it. */
export default function ImageLightbox({
  url,
  alt,
  onClose,
}: {
  url: string;
  alt?: string;
  onClose: () => void;
}) {
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  return createPortal(
    <div
      className="markdown-attachment-lightbox"
      role="dialog"
      aria-modal="true"
      aria-label={alt || "Image"}
      onClick={onClose}
    >
      <img src={url} alt={alt ?? ""} />
      <button
        type="button"
        className="markdown-attachment-close"
        aria-label="Close"
        onClick={onClose}
      >
        ×
      </button>
    </div>,
    document.body,
  );
}
