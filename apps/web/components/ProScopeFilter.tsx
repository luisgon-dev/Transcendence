import Link from "next/link";

import { cn } from "@/lib/cn";
import type { ProBuildScope } from "@/lib/proBuilds";

const SCOPES = [
  ["pro", "Pros"],
  ["highelo", "One-tricks"],
  ["all", "Both"]
] as const;

export function ProScopeFilter({
  scope,
  hrefFor
}: {
  scope: ProBuildScope;
  hrefFor: (scope: ProBuildScope) => string;
}) {
  return (
    <nav aria-label="Tracked players" className="inline-flex rounded-control border border-border bg-surface-2/45 p-0.5">
      {SCOPES.map(([value, label]) => (
        <Link
          key={value}
          href={hrefFor(value)}
          prefetch={false}
          aria-current={scope === value ? "page" : undefined}
          className={cn(
            "type-ui inline-flex min-h-11 items-center rounded-control px-3 font-medium transition-colors",
            scope === value ? "bg-fg text-bg" : "text-muted hover:bg-surface-2 hover:text-fg"
          )}
        >
          {label}
        </Link>
      ))}
    </nav>
  );
}

export function OneTrickCriteria() {
  return (
    <p className="type-caption mt-2 leading-relaxed text-muted">
      One-tricks played a champion in at least 30 of their last 50 completed solo queue games.
      We check eligibility from the start of this patch and include all their picks.
    </p>
  );
}
