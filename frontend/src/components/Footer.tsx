import { useEffect, useState } from "react";

interface HealthVersion {
  version: string;
}

export default function Footer() {
  const [version, setVersion] = useState<string>("");

  useEffect(() => {
    fetch("/api/v1/health")
      .then((res) => res.json() as Promise<HealthVersion>)
      .then((data) => setVersion(data.version ?? ""))
      .catch(() => setVersion(""));
  }, []);

  return (
    <footer className="app-footer">
      <span className="footer-version">ILD v{version || "0.1.0"}-beta</span>
      <style>{`
        .app-footer {
          text-align: center;
          padding: 0.75rem 1rem;
          border-top: 1px solid var(--border);
          background-color: var(--surface);
          font-size: 0.75rem;
          color: var(--text-3);
        }

        .footer-version {
          font-family: monospace;
        }
      `}</style>
    </footer>
  );
}
