import { normalizeLolRegionSlug } from "@/lib/lolRegions";
import type { Metadata } from "next";

import { MultiSearchClient } from "@/components/MultiSearchClient";
import { socialImageUrl } from "@/lib/seo";

const title = "Champ Select Lobby Search";
const description = "Compare ranks, roles, recent form, and champion pools for up to five Riot IDs.";
const image = socialImageUrl(title, "Lobby search", "Ranks, recent roles, champion pools and form");

export const metadata: Metadata = {
  title,
  description,
  alternates: { canonical: "/lol/multi-search" },
  openGraph: {
    type: "website",
    title,
    description,
    url: "/lol/multi-search",
    images: [{ url: image, width: 1200, height: 630, alt: title }]
  },
  twitter: { card: "summary_large_image", title, description, images: [image] }
};

export default async function MultiSearchPage({ searchParams }: { searchParams: Promise<{ region?: string; riotId?: string; queue?: string }> }) {
  const params = await searchParams;
  return <MultiSearchClient key={JSON.stringify([params.region, params.riotId?.slice(0, 512)])} initialRegion={normalizeLolRegionSlug(params.region)} initialRiotId={params.riotId?.slice(0, 512)} queue={params.queue?.slice(0, 64)} />;
}
