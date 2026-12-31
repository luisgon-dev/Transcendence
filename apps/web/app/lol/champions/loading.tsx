import { Skeleton } from "@/components/ui/Skeleton";
import { Toolbar } from "@/components/ui/Toolbar";

export default function Loading() {
  return (
    <div className="grid min-w-0 gap-3">
      <p className="sr-only" role="status">Loading champions…</p>
      <Toolbar title="Champions" filters={<Skeleton className="h-12 w-full sm:h-28" />} />
      <Skeleton className="h-7 w-60" />
      <Skeleton className="h-36 w-full sm:h-11 sm:max-w-2xl" />
      <div className="mt-8 grid grid-cols-2 gap-3 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 xl:grid-cols-6">
        {Array.from({ length: 30 }, (_, i) => <Skeleton key={i} className="h-20" />)}
      </div>
    </div>
  );
}
