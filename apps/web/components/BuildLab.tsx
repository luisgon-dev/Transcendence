"use client";

import Image from "next/image";
import Link from "next/link";
import { useEffect, useMemo, useState } from "react";
import { useRouter, useSearchParams } from "next/navigation";

import { BuildSummary, RecommendedBuild, StageList, stageNote, type Lookups, type ItemLookup, type RuneLookup, type SpellLookup } from "@/components/BuildLabResults";
import { Button } from "@/components/ui/Button";
import { EmptyState } from "@/components/ui/EmptyState";
import { championHref } from "@/lib/championLinks";
import { Skeleton } from "@/components/ui/Skeleton";
import { SegmentedControl } from "@/components/ui/SegmentedControl";
import { Select } from "@/components/ui/Select";
import {
  BUILD_LAB_MODES,
  BUILD_LAB_ROLES,
  BUILD_LAB_SECTIONS,
  formatCompactCount,
  formatPercent,
  buildLabChampionHref,
  buildLabPermalink,
  buildLabRegionLabel,
  buildLabRegionOptions,
  buildLabRequestQuery,
  clearBuildLabSelection,
  hasBuildLabSelection,
  normalizeBuildLabRole,
  readBuildLabUrl,
  selectBuildLabOption,
  undoLastBuildLabSelection,
  type BuildLabMode,
  type BuildLabOption,
  type BuildLabResponse,
  type BuildLabSection,
  type BuildLabStage,
  type BuildLabState,
} from "@/lib/buildLab";
import { cn } from "@/lib/cn";
import { buildRiotItemSet, riotItemSetFilename } from "@/lib/riotItemSet";
import { roleDisplayLabel } from "@/lib/roles";
import {
  championIconUrl
} from "@/lib/staticData";

type ChampionOption = { championId: number; slug: string; name: string };
const LOAD_ERROR = "The stats service didn’t return results. Your filters and build are still here.";
// Full labels from sm up; a phone splits the control three ways and the long ones would wrap.
const MODE_LABELS: Record<BuildLabMode, { short: string; full: string }> = {
  supported: { short: "Supported", full: "Best supported" },
  impact: { short: "WR gain", full: "Largest win-rate gain" },
  common: { short: "Common", full: "Most common" }
};

const SECTION_LABELS: Record<BuildLabSection, string> = {
  items: "Items",
  runes: "Runes",
  spells: "Spells",
  skills: "Skills"
};

async function problemDetail(response: Response) {
  if (!(response.headers.get("content-type") ?? "").includes("json")) return null;
  try {
    const body = (await response.json()) as { detail?: string; title?: string };
    return body.detail?.trim() || body.title?.trim() || null;
  } catch {
    return null;
  }
}

// Rendered on the server and again in the browser, so it must not depend on either one's time zone
// or locale: a locale-formatted local time differs between the two and breaks hydration.
const COUNTED_AT_FORMAT = new Intl.DateTimeFormat("en-US", {
  month: "short",
  day: "numeric",
  hour: "2-digit",
  minute: "2-digit",
  hourCycle: "h23",
  timeZone: "UTC"
});

function formatCountedAt(value: string) {
  return `${COUNTED_AT_FORMAT.format(new Date(value))} UTC`;
}

export function BuildLab({
  championId,
  championSlug,
  championName,
  champions,
  version,
  itemVersion,
  items,
  runes,
  spellVersion,
  spells,
  initialResponse
}: {
  championId: number;
  championSlug: string;
  championName: string;
  champions: ChampionOption[];
  version: string;
  itemVersion: string;
  items: ItemLookup;
  runes: RuneLookup;
  spellVersion: string;
  spells: SpellLookup;
  initialResponse: BuildLabResponse | null;
}) {
  const router = useRouter();
  const searchParams = useSearchParams();
  const { state, issues: linkIssues } = useMemo(() => readBuildLabUrl(searchParams), [searchParams]);
  const query = buildLabRequestQuery(state).toString();
  const [attempt, setAttempt] = useState(0);
  const key = `${championId}:${attempt}:${query}`;
  // The server already fetched the initial URL. A different set of filters must never
  // display its recommendation, even for the render before an effect begins.
  const [result, setResult] = useState(() => ({
    key, body: initialResponse, error: initialResponse ? null : LOAD_ERROR
  }));
  const loading = key !== result.key;
  const response = loading ? null : result.body;
  const [selectionError, setSelectionError] = useState<string | null>(null);
  const role = state.role ?? normalizeBuildLabRole(response?.context.role);
  const opponent = champions.find((entry) => entry.championId === state.opponentChampionId);
  const coverage = response?.coverage;
  const optionsCoverage = result.body?.coverage ?? initialResponse?.coverage;
  const lookups: Lookups = { items, runes, spells, itemVersion, spellVersion };

  const championOptions = useMemo(
    () => champions.map((champion) => ({ value: String(champion.championId), label: champion.name })),
    [champions]
  );
  const opponentOptions = useMemo(
    () => [
      { value: "none", label: "Any lane opponent" },
      ...champions
        .filter((champion) => champion.championId !== championId)
        .map((champion) => ({ value: String(champion.championId), label: champion.name }))
    ],
    [championId, champions]
  );
  const regionOptions = buildLabRegionOptions(optionsCoverage?.includedRegions ?? [], state.region);

  useEffect(() => {
    if (!loading) return;
    const controller = new AbortController();
    async function read() {
      try {
        const res = await fetch(`/api/trn/public/lol/analytics/build-lab/${championId}?${query}`, {
          cache: "no-store",
          signal: controller.signal
        });
        const body = res.ok ? (await res.json()) as BuildLabResponse | null : null;
        const error = body ? null : (res.status === 400 && await problemDetail(res)) || LOAD_ERROR;
        if (!controller.signal.aborted) setResult({ key, body, error });
      } catch {
        if (!controller.signal.aborted) setResult({ key, body: null, error: LOAD_ERROR });
      }
    }
    void read();
    return () => controller.abort();
  }, [championId, key, loading, query]);

  // Incremental selection uses replace: locking six items must not bury the previous page under six
  // history entries. Only the champion switch (a different route) pushes.
  function updateState(next: BuildLabState) {
    setSelectionError(null);
    window.history.replaceState(null, "", buildLabPermalink(championId, next));
  }

  function selectOption(stage: BuildLabStage, option: BuildLabOption) {
    const result = selectBuildLabOption(state, stage.family, stage.stage, option.actionIds);
    if (result.error) {
      setSelectionError(result.error);
      return;
    }
    updateState(result.state);
  }

  const patches = optionsCoverage?.includedPatches ?? [];
  const patchOptions = [
    { value: "recent", label: "Recent patches" },
    ...patches.map((patch) => ({ value: patch, label: patch })),
    ...(state.patch && !patches.includes(state.patch)
      ? [{ value: state.patch, label: state.patch }]
      : [])
  ];
  const pooled = (coverage?.includedPatches.length ?? 0) > 1;

  return (
    // min-w-0: a grid item defaults to min-width:auto, which let a wide child widen the whole page.
    <div className="grid min-w-0 gap-5 [&>*]:min-w-0">
      <header className="flex items-start justify-between gap-4 border-b border-border/60 pb-5">
        <div className="flex min-w-0 items-center gap-3 sm:gap-4">
          <Image
            src={championIconUrl(version, championSlug)}
            alt=""
            width={64}
            height={64}
            className="size-14 rounded-card border border-border/60 sm:size-16"
          />
          <div className="min-w-0">
            <p className="type-kicker text-primary">
              Build Lab<span className="hidden sm:inline"> · Ranked Solo/Duo</span>
            </p>
            <h1 className="type-page-title mt-1 truncate">{championName}</h1>
            <p className="mt-1 hidden text-sm text-muted sm:block">
              Compare build choices at similar gold leads or deficits.
            </p>
          </div>
        </div>
        <Link
          href={championHref(championId, { role, region: state.region, patch: state.patch })}
          className="shrink-0 pt-1 text-sm font-medium text-fg/70 hover:text-fg"
        >
          <span className="sm:hidden">Overview</span>
          <span className="hidden sm:inline">Champion overview</span>
        </Link>
      </header>

      <section aria-label="Build Lab filters" className="grid gap-3 border-b border-border/50 pb-5">
        <div className="grid grid-cols-2 gap-x-3 gap-y-3 lg:grid-cols-5">
          <label className="grid min-w-0 gap-1.5">
            <span className="type-kicker text-muted">Champion</span>
            <Select
              value={String(championId)}
              options={championOptions}
              onValueChange={(value) => router.push(buildLabChampionHref(Number(value), {
                patch: state.patch,
                region: state.region
              }))}
              ariaLabel="Champion"
              className="w-full"
            />
          </label>
          <label className="grid min-w-0 gap-1.5">
            <span className="type-kicker text-muted">Role</span>
            <Select
              value={role ?? ""}
              placeholder="Choose a role"
              options={BUILD_LAB_ROLES.map((role) => ({
                value: role,
                label: roleDisplayLabel(role)
              }))}
              onValueChange={(role) =>
                updateState({
                  ...state,
                  role: normalizeBuildLabRole(role),
                  itemPath: [],
                  starter: [],
                  boots: undefined,
                  keystone: undefined,
                  runePage: [],
                  spellPair: [],
                  skillPriority: [],
                  skillStart: []
                })
              }
              ariaLabel="Role"
              className="w-full"
            />
          </label>
          <label className="grid min-w-0 gap-1.5">
            <span className="type-kicker text-muted">Lane opponent</span>
            <Select
              value={state.opponentChampionId ? String(state.opponentChampionId) : "none"}
              options={opponentOptions}
              onValueChange={(value) =>
                updateState({
                  ...state,
                opponentChampionId: value === "none" ? undefined : Number(value),
                region: undefined
                })
              }
              ariaLabel="Lane opponent"
              className="w-full"
            />
          </label>
          <label className="grid min-w-0 gap-1.5">
            <span className="type-kicker text-muted">Region</span>
            <Select
              value={state.opponentChampionId ? "ALL" : state.region ?? "ALL"}
              options={regionOptions}
              onValueChange={(region) =>
                updateState({ ...state, region: region === "ALL" ? undefined : region, opponentChampionId: undefined })
              }
              ariaLabel="Region"
              className="w-full"
            />
          </label>
          <label className="col-span-2 grid min-w-0 gap-1.5 lg:col-span-1">
            <span className="type-kicker text-muted">Patch</span>
            <Select
              value={state.patch ?? "recent"}
              options={patchOptions}
              onValueChange={(patch) =>
                updateState({ ...state, patch: patch === "recent" ? undefined : patch })
              }
              ariaLabel="Patch"
              className="w-full"
            />
          </label>
        </div>
        {state.opponentChampionId ? (
          <p className="text-xs text-muted">Matchup results use all regions. Choosing a region clears the lane opponent.</p>
        ) : null}
        <div className="flex flex-col gap-3 md:flex-row md:items-center md:justify-between">
          <SegmentedControl
            value={state.section}
            onValueChange={(section) => updateState({ ...state, section })}
            options={BUILD_LAB_SECTIONS.map((section) => ({
              value: section,
              label: SECTION_LABELS[section]
            }))}
            ariaLabel="Analytics section"
            className="grid w-full grid-cols-4 md:inline-flex md:w-auto"
          />
          <SegmentedControl
            value={state.mode}
            onValueChange={(mode) => updateState({ ...state, mode })}
            options={BUILD_LAB_MODES.map((mode) => ({
              value: mode,
              "aria-label": MODE_LABELS[mode].full,
              label: (
                <>
                  <span className="sm:hidden">{MODE_LABELS[mode].short}</span>
                  <span className="hidden sm:inline">{MODE_LABELS[mode].full}</span>
                </>
              )
            }))}
            ariaLabel="Ranking mode"
            className="grid w-full grid-cols-3 md:inline-flex md:w-auto"
          />
        </div>
      </section>

      <section className="overflow-hidden rounded-card border border-border/60 bg-surface">
        {response && coverage ? (
          <div className="flex flex-wrap items-center gap-x-4 gap-y-1.5 border-b border-border/50 px-4 py-3 text-xs text-muted">
            <span className="type-kicker text-fg/80">
              {opponent ? `vs. ${opponent.name} · ` : ""}{buildLabRegionLabel(response.context.requestedRegion)}
            </span>
            {coverage.includedPatches.length > 0 ? (
              <span>{pooled ? `Patches ${coverage.includedPatches.join(", ")}` : `Patch ${coverage.includedPatches[0]}`}</span>
            ) : null}
            <span>All tracked ranks</span>
            {coverage.lastCountedAtUtc ? (
              <span className="sm:ml-auto">Updated {formatCountedAt(coverage.lastCountedAtUtc)}</span>
            ) : null}
          </div>
        ) : null}

        {linkIssues.length > 0 ? (
          <div
            className="border-b border-border/45 bg-warning/10 px-4 py-2.5 text-xs text-warning"
            role="status"
          >
            {linkIssues.map((issue) => (
              <p key={issue}>{issue}</p>
            ))}
          </div>
        ) : null}

        {response?.available && response.summary ? (
          <RecommendedBuild
            summary={response.summary}
            lookups={lookups}
            exportItemSet={(() => {
              const title = [
                `${championName}${state.role ? ` · ${roleDisplayLabel(state.role)}` : ""}`,
                coverage?.includedPatches.length
                  ? (pooled ? `Patches ${coverage.includedPatches.join(", ")}` : `Patch ${coverage.includedPatches[0]}`)
                  : ""
              ].filter(Boolean).join(" · ");
              const itemSet = buildRiotItemSet({
                championId,
                title,
                starterIds: response.summary.starter?.actionIds,
                bootsIds: response.summary.boots?.actionIds,
                coreIds: response.summary.items.flatMap((item) => item.actionIds)
              });
              return itemSet ? { itemSet, filename: riotItemSetFilename(championName, championId, state.role) } : null;
            })()}
            onFollow={() => {
              const summary = response.summary!;
              updateState({
                ...state,
                section: "items",
                itemPath: summary.items.map((item) => item.actionIds[0]),
                starter: summary.starter?.actionIds ?? state.starter,
                boots: summary.boots?.actionIds[0] ?? state.boots,
                runePage: summary.runePage?.actionIds ?? state.runePage,
                keystone: summary.runePage?.actionIds[0] ?? state.keystone,
                spellPair: summary.spellPair?.actionIds ?? state.spellPair,
                skillPriority: summary.skillPriority?.actionIds ?? state.skillPriority
              });
            }}
          />
        ) : null}

        <BuildSummary
          state={state}
          lookups={lookups}
          exportItemSet={(() => {
            if (state.section !== "items") return null;
            const title = [
              `${championName}${state.role ? ` · ${roleDisplayLabel(state.role)}` : ""} · Build Lab`,
              coverage?.includedPatches.length
                ? (pooled ? `Patches ${coverage.includedPatches.join(", ")}` : `Patch ${coverage.includedPatches[0]}`)
                : ""
            ].filter(Boolean).join(" · ");
            const itemSet = buildRiotItemSet({
              championId,
              title,
              starterIds: state.starter,
              bootsIds: state.boots ? [state.boots] : null,
              coreIds: state.itemPath
            });
            return itemSet ? { itemSet, filename: riotItemSetFilename(championName, championId, state.role) } : null;
          })()}
          onUndo={() => updateState(undoLastBuildLabSelection(state))}
          onClear={() => updateState(clearBuildLabSelection(state))}
        />

        {selectionError ? (
          <p
            className="border-b border-border/45 bg-warning/10 px-4 py-2.5 text-xs text-warning"
            role="alert"
          >
            {selectionError}
          </p>
        ) : null}

        {loading ? (
          <div className="grid min-h-48 content-start gap-3 p-4" role="status">
            <span className="text-sm text-muted">Updating {championName} {SECTION_LABELS[state.section].toLowerCase()}…</span>
            <Skeleton className="h-14 w-full rounded-control" />
            <Skeleton className="h-14 w-full rounded-control" />
          </div>
        ) : !response ? (
          <EmptyState
            title="Couldn’t load Build Lab"
            description={result.error ?? LOAD_ERROR}
            action={<Button size="sm" variant="outline" onClick={() => setAttempt((value) => value + 1)}>Try again</Button>}
            className="m-4"
          />
        ) : !response.available ? (
          <EmptyState
            title="Not enough games yet"
            description={
              response.unavailableReason ??
              "There aren’t any games for this champion and role yet."
            }
            action={
              hasBuildLabSelection(state) || state.opponentChampionId || state.region ? (
                <Button
                  size="sm"
                  variant="outline"
                  onClick={() =>
                    updateState({
                      ...clearBuildLabSelection(state),
                      opponentChampionId: undefined,
                      region: undefined
                    })
                  }
                >
                  Show all games for this role
                </Button>
              ) : undefined
            }
            className="m-4"
          />
        ) : (
          <div className="divide-y divide-border/50">
            {response.stages.map((stage) => {
              const note = stageNote(stage, response);
              return (
                <section key={`${stage.family}-${stage.stage}`} aria-labelledby={`stage-${stage.family}-${stage.stage}`}>
                  <div className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1.5 px-4 pb-2.5 pt-4">
                    <h2 id={`stage-${stage.family}-${stage.stage}`} className="type-section">
                      {stage.label}
                    </h2>
                    <span className="flex flex-wrap items-center gap-2 text-xs tabular-nums text-muted">
                      {note ? (
                        <span
                          className={cn(
                            "rounded-control border px-1.5 py-0.5",
                            stage.isFallback
                              ? "border-warning/35 bg-warning/10 text-warning"
                              : "border-border/60"
                          )}
                        >
                          {note}
                        </span>
                      ) : null}
                      {stage.games.toLocaleString("en-US", { maximumFractionDigits: 2 })} {pooled ? "weighted games" : "games"} · {formatPercent(stage.winRate)} win rate
                    </span>
                  </div>
                  <StageList
                    stage={stage}
                    section={state.section}
                    lookups={lookups}
                    onSelect={selectOption}
                  />
                </section>
              );
            })}
          </div>
        )}
      </section>

      <div className="grid gap-1.5 text-xs leading-relaxed text-muted">
        <p>Adjusted win rate compares choices at similar gold leads or deficits. “Few games” marks less certain estimates.</p>
        {pooled ? (
          <p>Game counts are weighted. Older games count less when a patch changed this champion or choice.</p>
        ) : null}
        {coverage && coverage.countedMatches > 0 ? (
          <p>The full dataset covers {formatCompactCount(coverage.countedMatches)} games across all champions and regions. Each step shows its own sample.</p>
        ) : null}
      </div>
    </div>
  );
}
