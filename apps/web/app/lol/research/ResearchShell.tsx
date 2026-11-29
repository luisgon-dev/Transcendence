import type { ReactNode } from "react";
import { Card } from "@/components/ui/Card";
import { Skeleton } from "@/components/ui/Skeleton";
import { Toolbar } from "@/components/ui/Toolbar";

export function ResearchShell({ children }: { children: ReactNode }) {
  return <div className="mx-auto flex w-full min-w-0 max-w-[1500px] flex-col gap-5 pb-8">
    <Toolbar title="Historical research" meta={<span>Ranked Solo/Duo · Multi-patch observations</span>} />
    <p className="px-1 text-sm text-muted">Study how a champion&apos;s performance, matchups, and builds have changed over time. Each result is tied to a patch and the matches actually observed.</p>
    {children}
  </div>;
}

export function ResearchFilterLoading() {
  return <Card className="p-4 sm:p-5" role="status" aria-label="Loading research filters">
    <div className="grid grid-cols-2 items-end gap-3 sm:grid-cols-3 lg:grid-cols-[minmax(10rem,1.5fr)_1fr_1fr_1fr_1fr_0.75fr_auto]" aria-hidden="true">
      {["Champion", "Role", "Rank", "Region", "Ending patch", "Window"].map((label, index) => <div key={label} className={`min-w-0 space-y-1.5 ${index === 0 ? "col-span-2 sm:col-span-1" : ""}`}>
        <span className="field-label">{label}</span><Skeleton className="h-11 w-full" />
      </div>)}
      <Skeleton className="col-span-2 h-10 sm:col-span-1 lg:w-28" />
    </div>
  </Card>;
}

export function ResearchReportLoading() {
  return <Card className="space-y-4 p-4 sm:p-6" role="status" aria-label="Loading historical research report">
    <Skeleton className="h-8 w-52 max-w-full" /><Skeleton className="h-5 w-72 max-w-full" />
    <Skeleton className="h-60 w-full" /><Skeleton className="h-8 w-full" /><Skeleton className="h-8 w-full" />
  </Card>;
}
