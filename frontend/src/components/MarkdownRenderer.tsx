import { memo } from "react";
import ReactMarkdown, { type Components } from "react-markdown";
import remarkGfm from "remark-gfm";
import { opensInNewTab } from "../utils/linkTarget";
import AttachmentImage, { attachmentOfSrc } from "./AttachmentImage";
import "./MarkdownRenderer.css";

const components: Components = {
  a: ({ node: _node, ...props }) =>
    opensInNewTab(props.href, window.location.href) ? (
      <a {...props} target="_blank" rel="noopener noreferrer" />
    ) : (
      <a {...props} />
    ),
  table: ({ node: _node, ...props }) => (
    <div className="markdown-table">
      <table {...props} />
    </div>
  ),
  img: ({ node: _node, ...props }) => {
    const attachment = typeof props.src === "string" ? attachmentOfSrc(props.src) : null;
    return attachment ? <AttachmentImage {...attachment} alt={props.alt} /> : <img {...props} />;
  },
};

interface MarkdownRendererProps {
  content: string;
  className?: string;
}

/**
 * Renders markdown content with GFM support (tables, strikethrough, etc.).
 * Falls back to plain text when content is empty.
 */
export default memo(function MarkdownRenderer({ content, className }: MarkdownRendererProps) {
  if (!content) {
    return null;
  }

  return (
    <div className={`markdown-body ${className ?? ""}`}>
      <ReactMarkdown remarkPlugins={[remarkGfm]} components={components}>
        {content}
      </ReactMarkdown>
    </div>
  );
});
