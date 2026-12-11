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
    // Captured and stopped so an Escape that closes the image does not also reach a dialog
    // underneath that closes on Escape.
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== "Escape") return;
      e.stopPropagation();
      onClose();
    };
    document.addEventListener("keydown", onKey, true);
    return () => document.removeEventListener("keydown", onKey, true);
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
