import { Card } from "@/components/ui/Card";
import { Skeleton } from "@/components/ui/Skeleton";

export default function HistoricalResearchLoading() {
  return <div className="flex flex-col gap-5" role="status" aria-label="Loading historical research">
    <Skeleton className="h-12 w-72 max-w-full" />
    <Card className="p-4"><Skeleton className="h-12 w-full" /></Card>
    <Card className="space-y-4 p-5"><Skeleton className="h-8 w-52" /><Skeleton className="h-60 w-full" />
      <Skeleton className="h-8 w-full" /><Skeleton className="h-8 w-full" /></Card>
  </div>;
}
