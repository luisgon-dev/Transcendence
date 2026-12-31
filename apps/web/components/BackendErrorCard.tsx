import type { ReactNode } from "react";

import { Card } from "@/components/ui/Card";

export type BackendErrorCardProps = {
  title: string;
  message: string;
  hint?: string;
  requestId?: string | null;
  detail?: string | null;
  children?: ReactNode;
};

export function BackendErrorCard({
  title,
  message,
  hint,
  requestId,
  detail,
  children
}: BackendErrorCardProps) {
  // Cacheable reads share this marker. It cannot identify a request in server logs.
  const traceId = requestId === "cached-read" ? null : requestId;
  const hasTechnicalInfo = traceId || detail;

  return (
    <Card className="page-panel p-6" data-backend-error="true">
      <h1 className="type-title">{title}</h1>
      <p className="type-ui mt-3 text-fg/75">{message}</p>
      {hint ? <p className="mt-2 text-sm text-muted">{hint}</p> : null}
      {children ? <div className="mt-4">{children}</div> : null}
      {hasTechnicalInfo ? (
        <details className="mt-5 text-xs text-muted">
          <summary className="cursor-pointer select-none rounded hover:text-muted focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/40">
            Request details
          </summary>
          <div className="mt-2 space-y-2">
            {traceId ? (
              <p>
                Request ID: <code className="wrap-anywhere text-muted">{traceId}</code>
              </p>
            ) : null}
            {detail ? (
              <pre className="max-w-full overflow-x-auto rounded-lg border border-border/60 bg-surface-2/60 p-3 text-muted">
                {detail}
              </pre>
            ) : null}
          </div>
        </details>
      ) : null}
    </Card>
  );
}
