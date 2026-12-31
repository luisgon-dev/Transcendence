import type { Metadata } from "next";
import { Suspense } from "react";
import { DraftPlanner } from "@/components/draft/DraftPlanner";
import { socialImageUrl } from "@/lib/seo";

const title = "Draft Intelligence & Champion Pool";
const description = "Explore team compositions, compare lane and ally-pair evidence, prepare contextual builds, and plan a champion pool.";
const image = socialImageUrl(title, "Ranked Solo/Duo", "Team compositions, champion pools, and matchup evidence");

export const metadata: Metadata = {
  title,
  description,
  alternates: { canonical: "/lol/draft" },
  openGraph: { type: "website", title, description, url: "/lol/draft", images: [{ url: image, width: 1200, height: 630, alt: title }] },
  twitter: { card: "summary_large_image", title, description, images: [image] }
};

type DraftPageProps = { searchParams: Promise<{ draft?: string | string[] }> };

async function RequestedDraft({ searchParams }: DraftPageProps) {
  const { draft } = await searchParams;
  const code = Array.isArray(draft) || (draft && draft.length > 300) ? "" : draft;
  return <DraftPlanner key={code ?? "default"} initialCode={code} />;
}

export default function DraftPage(props: DraftPageProps) {
  return (
    <Suspense fallback={<p role="status" className="text-muted">Loading draft…</p>}>
      <RequestedDraft {...props} />
    </Suspense>
  );
}
