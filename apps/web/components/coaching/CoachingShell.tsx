import Link from "next/link";

import { Card } from "@/components/ui/Card";
import { Skeleton } from "@/components/ui/Skeleton";
import { buttonClassName } from "@/components/ui/buttonStyles";

// This part of the report can render before either the player or the benchmark lookup finishes.
export function CoachingDashboardShell({ children }: { children: React.ReactNode }) {
  return <div className="mx-auto grid w-full min-w-0 max-w-[92rem] scroll-mt-[15rem] gap-5 md:scroll-mt-28">
    <header>
      <h1 className="type-page-title text-fg">Performance review</h1>
      <p className="mt-2 max-w-[70ch] text-sm leading-6 text-muted">
        Compare recent ranked games with earlier results and players in the same role.
      </p>
    </header>
    {children}
  </div>;
}

export function CoachingLoading() {
  return <div className="grid scroll-mt-[15rem] gap-5 md:scroll-mt-28" aria-busy="true" aria-label="Loading performance analysis">
    <Skeleton className="h-5 w-36" />
    <Skeleton className="h-36 w-full rounded-panel" />
    <div className="grid gap-4 lg:grid-cols-[minmax(0,2fr)_minmax(18rem,1fr)]">
      <Skeleton className="h-[28rem] w-full rounded-panel" />
      <Skeleton className="h-72 w-full rounded-panel" />
    </div>
  </div>;
}

export function CoachingUnavailable({ profileHref, message, nested, title = "Performance analysis unavailable" }: {
  profileHref: string; message: string; title?: string; nested?: boolean;
}) {
  const Heading = nested ? "h2" : "h1";
  return <Card className="scroll-mt-[15rem] space-y-4 p-6 sm:p-8 md:scroll-mt-28">
    <Heading className="type-page-title">{title}</Heading>
    <p className="max-w-prose text-muted">{message}</p>
    <Link href={profileHref} className={buttonClassName({ variant: "outline" })}>Back to profile</Link>
  </Card>;
}
