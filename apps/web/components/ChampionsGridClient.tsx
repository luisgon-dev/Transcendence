"use client";

import Image from "next/image";
import Link from "next/link";
import { useMemo, useState } from "react";

import { TierBadge } from "@/components/TierBadge";
import { WinRateText } from "@/components/WinRateText";
import { Card } from "@/components/ui/Card";
import { matchesChampion } from "@/lib/championSearch";
import { championHref } from "@/lib/championLinks";
import { championIconUrl } from "@/lib/staticData";
import { roleDisplayLabel } from "@/lib/roles";
import type { UITierGrade } from "@/lib/tierlist";

export type ChampionGridEntry = {
  championId: number;
  id: string;
  name: string;
  tier: UITierGrade | null;
  winRate: number | null;
  primaryRole: string | null;
};

export function ChampionsGridClient({
  champions,
  version,
  activePatch
}: {
  champions: ChampionGridEntry[];
  version: string;
  activePatch?: string | null;
}) {
  const [query, setQuery] = useState("");

  const filtered = useMemo(() => {
    if (!query.trim()) return champions;
    return champions.filter((c) => matchesChampion(query, c.name, c.id));
  }, [champions, query]);

  return (
    <div className="grid gap-4">
      <input
        type="text"
        value={query}
        onChange={(e) => setQuery(e.target.value)}
        placeholder="Search champions"
        className="control-input max-w-sm"
      />

      <div className="grid grid-cols-2 gap-3 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-6">
        {filtered.map((c) => (
          <Link key={c.championId} href={championHref(c.championId, { role: c.primaryRole, patch: activePatch })}>
            <Card className="group h-full p-3 transition hover:bg-surface-2/72">
              <div className="flex flex-col items-start gap-2 min-[450px]:flex-row min-[450px]:items-center">
                <Image
                  src={championIconUrl(version, c.id)}
                  alt=""
                  width={40}
                  height={40}
                  className="rounded-lg"
                />
                <div className="min-w-0 flex-1">
                  <p className="wrap-anywhere text-sm font-semibold text-fg group-hover:underline">
                    {c.name}
                  </p>
                  <div className="mt-0.5 flex min-h-[18px] flex-wrap items-center gap-1.5">
                    {c.tier ? <TierBadge tier={c.tier} /> : <span className="type-caption text-muted">Tier unavailable</span>}
                    <span className="type-caption text-muted">
                      {c.primaryRole ? roleDisplayLabel(c.primaryRole) : "Role unavailable"}
                    </span>
                  </div>
                  <div className="mt-0.5 min-h-[18px]">
                    {c.winRate != null ? (
                      <WinRateText
                        value={c.winRate}
                        decimals={1}
                        className="text-xs"
                      />
                    ) : (
                      <span className="text-xs text-muted">Win rate unavailable</span>
                    )}
                  </div>
                </div>
              </div>
            </Card>
          </Link>
        ))}
      </div>

      {filtered.length === 0 ? (
        <p className="text-center text-sm text-muted">
          No champions match &quot;{query}&quot;
        </p>
      ) : null}
    </div>
  );
}
