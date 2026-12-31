import Image from "next/image";
import Link from "next/link";
import { CopySetup } from "@/components/CopySetup";
import { ExportItemSet } from "@/components/ExportItemSet";
import { buildRiotItemSet, riotItemSetFilename } from "@/lib/riotItemSet";
import { roleDisplayLabel } from "@/lib/roles";
import { formatDurationSeconds, formatGames } from "@/lib/format";

import {
  buildLabChampionHref,
  buildLabRegionLabel,
  abilityLetter,
  formatLift,
  formatPercent,
  liftToneClass,
  type BuildLabCoverage,
  type BuildLabOption,
  type BuildLabSummary
} from "@/lib/buildLab";
import type { components } from "@transcendence/api-client";
import { pointPathText, SkillPointPath } from "@/components/SkillPointPath";
import { SkillOrderRows } from "@/components/BuildBreakdown";
import { ItemBuildDisplay } from "@/components/ItemBuildDisplay";
import { rankTierDisplayLabel } from "@/lib/ranks";
import { itemIconUrl, runeIconUrl, summonerSpellIconUrl } from "@/lib/staticData";

export type ChampionRecommendationSummary = {
  available: boolean;
  coverage: BuildLabCoverage;
  summary?: BuildLabSummary | null;
  unavailableReason?: string | null;
};

type Choice = { label: string; name: string; icons: string[]; option: BuildLabOption };

function gamesLabel(option: BuildLabOption) {
  return `${Math.round(option.games).toLocaleString("en-US")} games${option.isGlobalFallback ? " · Global" : ""}${option.isLowSample ? " · Low sample" : ""}`;
}

function ChoiceRow({ choice, hideLabel = false }: { choice: Choice; hideLabel?: boolean }) {
  const { option, label, name, icons } = choice;
  return (
    <div className="flex min-h-12 items-center gap-2.5">
      <span className="flex shrink-0 -space-x-1">
        {icons.map((src, index) => (
          <Image key={index} src={src} alt="" width={36} height={36}
            className="size-9 rounded-control border border-border/60 bg-surface-2 object-cover" />
        ))}
      </span>
      <div className="min-w-0 flex-1">
        {hideLabel ? null : (
          <p className="text-xs text-muted">
            {label}
            {option.averageTimingMinutes ? ` · ${formatDurationSeconds(Math.round(option.averageTimingMinutes * 60))} avg` : ""}
          </p>
        )}
        <p className="wrap-anywhere text-sm font-semibold text-fg">{name}</p>
      </div>
      <span className={`max-w-24 text-right text-xs tabular-nums ${option.isLowSample ? "text-warning" : "text-muted"}`}>
        {gamesLabel(option)}
      </span>
    </div>
  );
}

function Evidence({ choices, rank, pooled }: { choices: Choice[]; rank?: string; pooled: boolean }) {
  return (
    <details className="border-t border-border/50 px-4">
      <summary className="min-h-11 cursor-pointer py-3 text-sm font-medium hover:text-primary">
        Win rates and sample details
      </summary>
      <p className="mb-3 max-w-3xl text-sm text-muted">
        Each item follows the previous core choices. Later purchases only count games that reached that step.
        Starters, boots, runes and spells are counted separately. Adjusted win rates account for gold differences
        at purchase and pull small samples toward the average. Lift compares a choice to others at the same step.
        {pooled ? " Game counts weight changed choices from older patches less." : ""}
        {rank ? ` The ${rank} filter applies to the champion stats and observed skills.` : ""}
      </p>
      <dl className="divide-y divide-border/40 pb-3">
        {choices.map(({ label, name, option }) => (
          <div key={label} className="grid gap-x-4 gap-y-1 py-2 text-xs sm:grid-cols-[minmax(10rem,1fr)_2fr]">
            <dt className="font-semibold">{label}{label !== "Rune page" ? ` · ${name}` : ""}</dt>
            <dd className="flex flex-wrap gap-x-3 gap-y-1 tabular-nums text-muted">
              <span><strong className="text-fg">{formatPercent(option.adjustedWinRate)}</strong> adjusted</span>
              <span>95% range {formatPercent(option.confidenceLow)}–{formatPercent(option.confidenceHigh)}</span>
              <span>Lift <b className={liftToneClass(option.lift)}>{formatLift(option.lift)}</b></span>
              <span>{formatPercent(option.pickRate)} pick</span>
              <span>{formatPercent(option.winRate)} observed</span>
            </dd>
          </div>
        ))}
      </dl>
    </details>
  );
}

export function ChampionRecommendation({
  recommendation,
  skillOrder,
  observedItems,
  sampledGames,
  championId,
  championName,
  showBuildLab = true,
  role,
  patch,
  region,
  pageRankTier,
  itemVersion,
  items,
  runeById,
  spellVersion,
  spells
}: {
  recommendation?: ChampionRecommendationSummary | null;
  skillOrder?: components["schemas"]["SkillOrderDto"] | null;
  observedItems?: number[];
  sampledGames?: number | null;
  championId: number;
  championName?: string;
  showBuildLab?: boolean;
  role: string;
  patch?: string | null;
  region?: string | null;
  /** The rank filter the surrounding page is showing, so the two scopes cannot be conflated. */
  pageRankTier?: string | null;
  itemVersion: string;
  items: Record<string, { name: string }>;
  runeById: Record<string, { name: string; icon: string }>;
  spellVersion: string;
  spells: Record<string, { id: string; name: string }>;
}) {
  const summary = recommendation?.available ? recommendation.summary : null;
  const rank = rankTierDisplayLabel(pageRankTier ?? "ALL");
  const sample = sampledGames ? ` · Sample of ${formatGames(sampledGames)} games` : "";
  const title = `${championName ?? `Champion ${championId}`} · ${roleDisplayLabel(role)}`;
  const labHref = showBuildLab ? buildLabChampionHref(championId, { role, patch, region }) : null;
  const itemName = (id: number) => items[String(id)]?.name ?? `Item ${id}`;
  const itemChoice = (option: BuildLabOption, label: string): Choice => ({
    label, option,
    name: option.actionIds.map(itemName).join(" + "),
    icons: option.actionIds.map(id => itemIconUrl(itemVersion, id))
  });
  const scopeSuffix = (option: BuildLabOption) => option.isGlobalFallback ? " · Global fallback" : "";
  const observedSkills = skillOrder?.maxOrder
    ? `Skills · ${rank} · ${skillOrder.firstThree.split("").join(" → ")} · Max ${skillOrder.maxOrder.split(">").join(" → ")}`
    : null;

  if (!summary) {
    if (!observedItems?.length && !skillOrder && !recommendation) return null;
    const observedItemSet = buildRiotItemSet({
      championId,
      title: [title, patch ? `Patch ${patch}` : ""].filter(Boolean).join(" · "),
      coreIds: observedItems
    });
    return (
      <section id="setup" className="scroll-mt-20 rounded-card border border-border/65 bg-surface p-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <h2 className="type-section">Observed setup</h2>
          <div className="flex flex-wrap items-center gap-2">
            {observedItemSet ? (
              <ExportItemSet
                itemSet={observedItemSet}
                filename={riotItemSetFilename(championName, championId, role)}
              />
            ) : null}
            {labHref ? <Link href={labHref} className="text-sm font-semibold text-primary hover:underline">Explore in Build Lab</Link> : null}
          </div>
        </div>
        <p className="my-2 text-sm text-muted">{rank}{sample}</p>
        <div className="grid gap-3 sm:grid-cols-2">
          {observedItems?.length ? (
            <ItemBuildDisplay allItems={[]} coreItems={observedItems} situationalItems={[]} version={itemVersion} items={items} />
          ) : null}
          {skillOrder ? (
            <div className="min-w-0">
              <SkillOrderRows order={skillOrder} />
              <SkillPointPath path={skillOrder.pointPath} />
            </div>
          ) : null}
        </div>
        {!observedItems?.length && !skillOrder ? (
          <p className="text-sm text-muted">{recommendation?.unavailableReason ?? "Not enough games yet"}</p>
        ) : null}
      </section>
    );
  }

  const patches = recommendation?.coverage.includedPatches ?? [];
  const patchLabel = patches.length > 1 ? `Patches ${patches.join(", ")}` : patches[0] ? `Patch ${patches[0]}` : "";
  const regionLabel = buildLabRegionLabel(region);
  const core = summary.items.map((option, i) => itemChoice(option, `Item ${i + 1}`));
  const starter = summary.starter ? itemChoice(summary.starter, "Start") : null;
  const boots = summary.boots ? itemChoice(summary.boots, "Boots") : null;
  const spell = summary.spellPair;
  const spellsChoice: Choice | null = spell ? {
    label: "Spells", option: spell,
    name: spell.actionIds.map(id => spells[String(id)]?.name ?? `Spell ${id}`).join(" + "),
    icons: spell.actionIds.flatMap(id => {
      const meta = spells[String(id)];
      return meta ? [summonerSpellIconUrl(spellVersion, meta.id)] : [];
    })
  } : null;
  const runes = summary.runePage;
  const runeNames = (runes?.actionIds ?? []).map(id => runeById[String(id)]?.name ?? `Rune ${id}`);
  const groups = [["Primary", 0, 4], ["Secondary", 4, 6], ["Shards", 6, 9]] as const;
  const max = !observedSkills && summary.skillPriority;
  const choices = [
    starter, ...core, boots, spellsChoice,
    runes ? { label: "Rune page", option: runes, name: runeNames.join(", "), icons: [] } : null,
    max ? { label: "Max order", option: max, name: max.actionIds.map(abilityLetter).join(" → "), icons: [] } : null
  ].filter((choice): choice is Choice => choice != null);
  const hasFallback = choices.some(choice => choice.option.isGlobalFallback);
  const uncertainScope = region && region !== "ALL" && choices.some(choice => choice.option.isGlobalFallback == null);
  const scopeNote = uncertainScope ? "Some choices may use global games." : hasFallback ? "Global choices use all regions." : "";
  const copy = [
    [title, patchLabel, regionLabel, "All tracked ranks"].filter(Boolean).join(" · "),
    scopeNote,
    ...choices.map(choice => `${choice.label} · ${choice.name}${scopeSuffix(choice.option)}`),
    observedSkills,
    pointPathText(skillOrder?.pointPath)
  ].filter(Boolean).join("\n");

  const itemSet = buildRiotItemSet({
    championId,
    title: [title, patchLabel].filter(Boolean).join(" · "),
    starterIds: summary.starter?.actionIds,
    bootsIds: summary.boots?.actionIds,
    coreIds: summary.items.flatMap(option => option.actionIds)
  });

  return (
    <section id="setup" className="scroll-mt-20 rounded-card border border-border/65 bg-surface">
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-border/50 px-4 py-3">
        <div className="min-w-0 flex-1">
          <h2 className="type-section">Recommended setup</h2>
          <p className="mt-1 flex flex-wrap gap-x-2 gap-y-1 text-xs text-muted">
            <span>All tracked ranks</span><span>{patchLabel}</span><span>{regionLabel}</span>
          </p>
        </div>
        <div className="flex flex-wrap items-start gap-2">
          {itemSet ? (
            <ExportItemSet
              itemSet={itemSet}
              filename={riotItemSetFilename(championName, championId, role)}
            />
          ) : null}
          <CopySetup key={copy} text={copy} />
        </div>
        {scopeNote ? <p className="w-full text-xs text-muted">{scopeNote}</p> : null}
      </div>
      <div className="grid divide-y divide-border/50 lg:grid-cols-[1.15fr_1fr_1fr] lg:divide-x lg:divide-y-0">
        <div className="min-w-0 px-4 py-3">
          <h3 className="mb-1 text-sm font-bold">Core build</h3>
          {core.length ? core.map(choice => <ChoiceRow key={choice.label} choice={choice} />) :
            <p className="text-sm text-muted">Not enough games yet</p>}
          {starter || boots ? (
            <div className="mt-2 border-t border-border/40 pt-2">
              {starter ? <ChoiceRow choice={starter} /> : null}
              {boots ? <ChoiceRow choice={boots} /> : null}
            </div>
          ) : null}
        </div>

        <div className="min-w-0 scroll-mt-20 px-4 py-3" id="runes">
          <div className="flex flex-wrap items-baseline justify-between gap-2">
            <h3 className="text-sm font-bold">Rune page</h3>
            {runes ? <span className="text-xs tabular-nums text-muted">{gamesLabel(runes)}</span> : null}
          </div>
          {runes ? groups.map(([label, from, to]) => (
            runes.actionIds.length > from ? (
              <div key={label} className="mt-2">
                <p className="mb-1 text-xs text-muted">{label}</p>
                <ul className="flex flex-wrap gap-x-3 gap-y-1">
                  {runes.actionIds.slice(from, to).map((id, i) => {
                    const icon = runeById[String(id)]?.icon;
                    return (
                      <li key={i} className="flex items-center gap-1.5 text-xs font-medium">
                        {icon ? <Image src={runeIconUrl(icon)} alt="" width={26} height={26} className="size-[26px] rounded-full bg-bg" /> : null}
                        {runeNames[from + i]}
                      </li>
                    );
                  })}
                </ul>
              </div>
            ) : null
          )) : <p className="mt-2 text-sm text-muted">Not enough games yet</p>}
        </div>

        <div className="flex min-w-0 flex-col gap-3 px-4 py-3">
          <h3 className="text-sm font-bold">Summoner spells</h3>
          {spellsChoice ? <ChoiceRow choice={spellsChoice} hideLabel /> :
            <p className="text-sm text-muted">Not enough games yet</p>}
          <div className="border-t border-border/40 pt-3">
            <h3 className="mb-2 text-sm font-bold">Skills</h3>
            {skillOrder?.maxOrder ? (
              <>
                <SkillOrderRows order={skillOrder} />
                <p className="mt-2 text-xs tabular-nums text-muted">
                  {rank} · {formatGames(skillOrder.games)} games with this max order{sample}
                  {skillOrder.games < 100 ? " · Low sample" : ""}
                </p>
                <SkillPointPath path={skillOrder.pointPath} />
              </>
            ) : max ? (
              <p className="text-sm">Max {max.actionIds.map(abilityLetter).join(" → ")} · {gamesLabel(max)}</p>
            ) : <p className="text-sm text-muted">Not enough games yet</p>}
          </div>
          {labHref ? (
            <Link href={labHref} className="mt-auto inline-flex min-h-11 items-center text-sm font-semibold text-primary hover:underline">
              Explore in Build Lab
            </Link>
          ) : null}
        </div>
      </div>
      <Evidence choices={choices} rank={pageRankTier && pageRankTier.toUpperCase() !== "ALL" ? rank : undefined} pooled={patches.length > 1} />
    </section>
  );
}
