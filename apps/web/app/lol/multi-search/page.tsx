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

type QueryValue = string | string[] | undefined;

function first(value: QueryValue) {
  return Array.isArray(value) ? value[0] : value;
}

export default async function MultiSearchPage({ searchParams }: {
  searchParams: Promise<{ region?: QueryValue; riotId?: QueryValue; queue?: QueryValue }>;
}) {
  const params = await searchParams;
  const region = normalizeLolRegionSlug(first(params.region));
  const riotId = first(params.riotId)?.slice(0, 512);
  return (
    <MultiSearchClient
      key={JSON.stringify([region, riotId])}
      initialRegion={region}
      initialRiotId={riotId}
      queue={first(params.queue)?.slice(0, 64)}
    />
  );
}
