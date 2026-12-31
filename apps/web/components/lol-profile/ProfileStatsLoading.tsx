import { Card } from "@/components/ui/Card";
import { Skeleton } from "@/components/ui/Skeleton";

// Keep the history below the results while both the component and the data load.
export function ProfileStatsLoading() {
  return (
    <Card className="profile-section-card min-h-[32rem] p-4 sm:p-5">
      <p role="status" className="sr-only">Loading player stats…</p>
      <div className="flex items-center justify-between gap-3">
        <Skeleton className="h-6 w-36" />
        <Skeleton className="h-11 w-24" />
      </div>
      <Skeleton className="mt-2 h-4 w-48" />
      <div className="mt-6 grid grid-cols-2 gap-3 sm:grid-cols-4">
        {Array.from({ length: 4 }, (_, i) => <Skeleton key={i} className="h-14" />)}
      </div>
      <div className="mt-6 grid gap-3">
        {Array.from({ length: 5 }, (_, i) => <Skeleton key={i} className="h-12" />)}
      </div>
    </Card>
  );
}
