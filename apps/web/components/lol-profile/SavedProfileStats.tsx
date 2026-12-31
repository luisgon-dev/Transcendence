"use client";

import type { components } from "@transcendence/api-client";
import { type ReactNode, useEffect, useState } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { buildLolPublicSummonerByIdPath } from "@/lib/lolPublicApi";
import { ProfileStatsLoading } from "./ProfileStatsLoading";

type Datasets = {
  "champion-pool": components["schemas"]["SummonerChampionPool"];
  "season-recap": components["schemas"]["SummonerSeasonRecap"];
};

export function SavedProfileStats<T extends keyof Datasets>({ summonerId, dataset, children }: {
  summonerId: string;
  dataset: T;
  children: (data: Datasets[T]) => ReactNode;
}) {
  const [loaded, setLoaded] = useState<{ url: string; data: Datasets[T] | null } | null>(null);
  const [attempt, setAttempt] = useState(0);
  const url = `${buildLolPublicSummonerByIdPath(summonerId)}/stats/${dataset}`;
  useEffect(() => {
    const controller = new AbortController();
    void fetchAndConsumeWithTimeout(url, { signal: controller.signal, cache: "no-store" },
      async response => {
        if (!response.ok) throw new Error("Profile stats unavailable");
        const data = await response.json() as Datasets[T];
        if (dataset === "season-recap"
          ? !("days" in data) || !Array.isArray(data.days) || !Array.isArray(data.highlights)
          : !("records" in data) || !Array.isArray(data.records)) throw new Error("Missing profile stats");
        return data;
      }, { timeoutMs: 12_000 }
    ).then(data => {
      if (!controller.signal.aborted) setLoaded({ url, data });
    }).catch(() => {
      if (!controller.signal.aborted) setLoaded({ url, data: null });
    });
    return () => controller.abort();
  }, [url, attempt, dataset]);

  if (loaded?.url === url && loaded.data) return children(loaded.data);
  if (loaded?.url !== url) return <ProfileStatsLoading />;
  const label = dataset === "season-recap" ? "season recap" : "champion stats";
  return (
    <Card className="profile-section-card min-h-60 p-5">
      <p role="status" className="text-sm text-muted">Couldn’t load {label}.</p>
      <Button variant="outline" className="mt-3" onClick={() => {
        setLoaded(null);
        setAttempt(n => n + 1);
      }}>Retry</Button>
    </Card>
  );
}
