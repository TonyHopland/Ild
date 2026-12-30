import { useEffect } from "react";
import { createPortal } from "react-dom";
import Icon from "./Icon";
import "./ImageLightbox.css";

/** The way to the neighbouring images; a missing one means there is none that way. */
export interface LightboxSteps {
  onPrevious?: () => void;
  onNext?: () => void;
}

/** An image shown full screen over the page; Escape, the × button or a click outside the arrows closes it. */
export default function ImageLightbox({
  url,
  alt,
  message,
  steps,
  onError,
  onClose,
}: {
  url?: string;
  alt?: string;
  /** Shown in place of the image while there is no url. */
  message?: string;
  /** Adds the previous and next arrows. */
  steps?: LightboxSteps;
  /** The browser could not show the image at `url`. */
  onError?: () => void;
  onClose: () => void;
}) {
  useEffect(() => {
    // Captured and stopped so an Escape that closes the image does not also reach a dialog
    // underneath that closes on Escape.
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.stopPropagation();
        onClose();
        return;
      }
      if (!steps || e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) return;
      if (e.key !== "ArrowLeft" && e.key !== "ArrowRight") return;
      e.preventDefault();
      e.stopPropagation();
      (e.key === "ArrowLeft" ? steps.onPrevious : steps.onNext)?.();
    };
    document.addEventListener("keydown", onKey, true);
    return () => document.removeEventListener("keydown", onKey, true);
  }, [onClose, steps]);

  // aria-disabled, not disabled: the arrow keeps keyboard focus when stepping reaches an end.
  const arrow = (side: "previous" | "next", step: (() => void) | undefined) => (
    <button
      type="button"
      className={`image-lightbox-step image-lightbox-${side}`}
      aria-label={side === "previous" ? "Previous image" : "Next image"}
      aria-disabled={!step}
      onClick={(e) => {
        e.stopPropagation();
        step?.();
      }}
    >
      <Icon name={side === "previous" ? "back" : "chevron"} size={28} />
    </button>
  );

  return createPortal(
    <div
      className="markdown-attachment-lightbox"
      role="dialog"
      aria-modal="true"
      aria-label={alt || "Image"}
      onClick={onClose}
    >
      {url ? (
        <img src={url} alt={alt ?? ""} onError={onError} />
      ) : (
        <span className="image-lightbox-message" role="status">
          {message}
        </span>
      )}
      {steps && (
        <>
          {arrow("previous", steps.onPrevious)}
          {arrow("next", steps.onNext)}
        </>
      )}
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
