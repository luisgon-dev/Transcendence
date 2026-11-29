import Link from "next/link";

import { Card } from "@/components/ui/Card";
import { Skeleton } from "@/components/ui/Skeleton";
import { buttonClassName } from "@/components/ui/buttonStyles";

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

export function CoachingUnavailable({ profileHref, message, title = "Performance analysis unavailable" }: {
  profileHref: string; message: string; title?: string;
}) {
  return <Card className="scroll-mt-[15rem] space-y-4 p-6 sm:p-8 md:scroll-mt-28">
    <h1 className="type-page-title">{title}</h1>
    <p className="max-w-prose text-muted">{message}</p>
    <Link href={profileHref} className={buttonClassName({ variant: "outline" })}>Back to profile</Link>
  </Card>;
}
