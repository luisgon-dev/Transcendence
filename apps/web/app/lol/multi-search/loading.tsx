import { MultiSearchClient } from "@/components/MultiSearchClient";

export default function Loading() {
  return (
    <div>
      <p role="status" className="sr-only">Loading lobby search…</p>
      <div inert>
        <MultiSearchClient />
      </div>
    </div>
  );
}
