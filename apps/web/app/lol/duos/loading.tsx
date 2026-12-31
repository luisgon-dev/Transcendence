import { Skeleton } from "@/components/ui/Skeleton";

export default function Loading() {
  return (
    <div className="grid gap-3">
      <span role="status" className="sr-only">Loading duo rankings…</span>
      <Skeleton className="h-20 w-full" />
      <Skeleton className="h-28 w-full sm:h-14" />
      {Array.from({ length: 9 }, (_, index) => <Skeleton key={index} className="h-16 w-full" />)}
    </div>
  );
}
