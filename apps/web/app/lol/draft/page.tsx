import type { Metadata } from "next";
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

export default function DraftPage() { return <DraftPlanner />; }
