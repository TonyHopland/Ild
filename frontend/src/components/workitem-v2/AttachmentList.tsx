import { useEffect, useRef, useState } from "react";
import { WorkItem, WorkItemAttachment } from "../../types";
import { workItemService } from "../../services/auth";
import { formatBytes } from "../../utils/attachments";
import { imageUrl } from "../../utils/imageUrl";
import { saveBlob } from "../../utils/saveBlob";
import Icon from "../Icon";
import ImageLightbox from "../ImageLightbox";
import FoldedList from "../FoldedList";

interface AttachmentListProps {
  workItem: WorkItem;
  /** Lists the files without a way to remove them. */
  readOnly?: boolean;
  /**
   * A file has left the work item: the list needs rereading so the removal shows
   * without a page reload, and the edit form's staging rows have to let go of it.
   */
  onRemoved: (attachmentId: string) => void;
}

/**
 * The files on a work item, from the metadata the item already carries. The
 * bytes are fetched through the API client and saved under the attachment's own
 * name, or, for an image, shown in a lightbox: the token travels in a header, so a bare href would fetch them signed
 * out, and a blob URL opened in a tab would run on ILD's own origin.
 */
export default function AttachmentList({
  workItem,
  readOnly = false,
  onRemoved,
}: AttachmentListProps) {
  // Each row answers for itself. The rows act independently — a download on one
  // while another is being removed — so a single "busy" or a single error would
  // let one row's request re-enable another's controls and wipe its message.
  const [busy, setBusy] = useState<ReadonlySet<string>>(() => new Set());
  const [errors, setErrors] = useState<ReadonlyMap<string, string>>(() => new Map());
  // What this view has deleted. The work item is reread afterwards, but that
  // read is best-effort: a file the server has accepted the deletion of is gone
  // whether or not the reread arrives, and must not still be offered here.
  const [deleted, setDeleted] = useState<ReadonlySet<string>>(() => new Set());

  // The image being previewed: its URL, or a message while there is none to show. The URL
  // is released on stepping, closing and unmounting.
  const [preview, setPreview] = useState<{
    id: string;
    fileName: string;
    url?: string;
    message?: string;
  } | null>(null);
  const previewUrl = useRef<string | null>(null);
  // Raised whenever another image, or none, is asked for: a download that started under an
  // earlier number is dropped.
  const previewRequest = useRef(0);
  const releasePreviewUrl = () => {
    if (previewUrl.current) URL.revokeObjectURL(previewUrl.current);
    previewUrl.current = null;
  };
  useEffect(
    () => () => {
      previewRequest.current++;
      releasePreviewUrl();
    },
    [],
  );
  const closePreview = () => {
    previewRequest.current++;
    releasePreviewUrl();
    setPreview(null);
  };

  const agentUploaded = new Set(workItem.agentUploadedAttachmentIds ?? []);

  const attachments = (workItem.attachments ?? []).filter(
    (attachment) => !deleted.has(attachment.id),
  );

  const act = async (
    attachment: WorkItemAttachment,
    fallback: string,
    action: () => Promise<void>,
  ) => {
    setBusy((prev) => new Set(prev).add(attachment.id));
    setErrors((prev) => {
      const next = new Map(prev);
      next.delete(attachment.id);
      return next;
    });
    try {
      await action();
    } catch (e) {
      const message = (e as { message?: string })?.message ?? fallback;
      setErrors((prev) => new Map(prev).set(attachment.id, message));
    } finally {
      setBusy((prev) => {
        const next = new Set(prev);
        next.delete(attachment.id);
        return next;
      });
    }
  };

  const download = (attachment: WorkItemAttachment) =>
    act(attachment, `Failed to download ${attachment.fileName}.`, async () => {
      const blob = await workItemService.downloadAttachment(workItem.id, attachment.id);
      saveBlob(blob, attachment.fileName);
    });

  /** The image's URL, or null when another one has been asked for meanwhile. */
  const fetchPreviewUrl = async (attachment: WorkItemAttachment) => {
    const request = ++previewRequest.current;
    const blob = await workItemService.downloadAttachment(workItem.id, attachment.id);
    if (request !== previewRequest.current) return null;
    if (!blob.type.startsWith("image/")) throw new Error(`Can't preview ${attachment.fileName}.`);
    const url = await imageUrl(blob);
    if (request !== previewRequest.current) {
      URL.revokeObjectURL(url);
      return null;
    }
    releasePreviewUrl();
    previewUrl.current = url;
    return url;
  };

  const showPreview = (attachment: WorkItemAttachment) =>
    act(attachment, `Failed to load ${attachment.fileName}.`, async () => {
      const url = await fetchPreviewUrl(attachment);
      if (url) setPreview({ id: attachment.id, fileName: attachment.fileName, url });
    });

  const stepTo = async (attachment: WorkItemAttachment) => {
    const { id, fileName } = attachment;
    releasePreviewUrl();
    setPreview({ id, fileName, message: "Loading image…" });
    const loading = fetchPreviewUrl(attachment);
    const request = previewRequest.current;
    try {
      const url = await loading;
      if (url) setPreview({ id, fileName, url });
    } catch {
      if (request === previewRequest.current) failPreview(id, fileName);
    }
  };

  const failPreview = (id: string, fileName: string) => {
    releasePreviewUrl();
    setPreview({ id, fileName, message: `Couldn't load ${fileName}.` });
  };

  const images = attachments.filter((attachment) => attachment.contentType.startsWith("image/"));
  const previewIndex = images.findIndex((image) => image.id === preview?.id);
  const stepper = (index: number) => {
    const image = images[index];
    return image && (() => void stepTo(image));
  };
  const previewSteps =
    previewIndex >= 0 && images.length > 1
      ? { onPrevious: stepper(previewIndex - 1), onNext: stepper(previewIndex + 1) }
      : undefined;

  const remove = (attachment: WorkItemAttachment) =>
    act(attachment, `Failed to remove ${attachment.fileName}.`, async () => {
      await workItemService.deleteAttachment(workItem.id, attachment.id);
      setDeleted((prev) => new Set(prev).add(attachment.id));
      onRemoved(attachment.id);
    });

  if (attachments.length === 0) {
    return <span className="detail-value">No attachments.</span>;
  }

  return (
    <FoldedList items={attachments} buttonClassName="wiv2-meta-btn">
      {(shown) => (
        <ul className="wiv2-attach-list">
          {shown.map((attachment) => (
            <li key={attachment.id} className="wiv2-attach-list-entry">
              <div className="wiv2-attach-info">
                <span className="wiv2-attach-name" title={attachment.fileName}>
                  {attachment.fileName}
                </span>
                <span className="wiv2-attach-meta">
                  <span className="wiv2-attach-size">{formatBytes(attachment.sizeBytes)}</span>
                  {agentUploaded.has(attachment.id) && (
                    <span className="wiv2-attach-agent" title="Uploaded by an agent">
                      agent
                    </span>
                  )}
                </span>
              </div>
              <div className="wiv2-attach-actions">
                <button
                  type="button"
                  className="btn btn-icon btn-sm btn-secondary"
                  aria-label={`Download ${attachment.fileName}`}
                  title="Download"
                  onClick={() => void download(attachment)}
                  disabled={busy.has(attachment.id)}
                >
                  <Icon name="download" />
                </button>
                {attachment.contentType.startsWith("image/") && (
                  <button
                    type="button"
                    className="btn btn-icon btn-sm btn-secondary"
                    aria-label={`Preview ${attachment.fileName}`}
                    title="Preview"
                    onClick={() => void showPreview(attachment)}
                    disabled={busy.has(attachment.id)}
                  >
                    <Icon name="eye" />
                  </button>
                )}
                {!readOnly && (
                  <button
                    type="button"
                    className="btn btn-icon btn-sm btn-secondary"
                    aria-label={`Remove attachment ${attachment.fileName}`}
                    title="Remove"
                    onClick={() => void remove(attachment)}
                    disabled={busy.has(attachment.id)}
                  >
                    <Icon name="close" />
                  </button>
                )}
              </div>
              {errors.get(attachment.id) && (
                <span className="preview-message preview-error wiv2-attach-row-error">
                  {errors.get(attachment.id)}
                </span>
              )}
            </li>
          ))}
          {preview && (
            <ImageLightbox
              url={preview.url}
              alt={preview.fileName}
              message={preview.message}
              steps={previewSteps}
              onError={() => failPreview(preview.id, preview.fileName)}
              onClose={closePreview}
            />
          )}
        </ul>
      )}
    </FoldedList>
  );
}
