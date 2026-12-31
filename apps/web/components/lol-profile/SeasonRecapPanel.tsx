"use client";

import Image from "next/image";
import { useState } from "react";

import { Button } from "@/components/ui/Button";
import { Card } from "@/components/ui/Card";
import { Select } from "@/components/ui/Select";
import { formatGames, formatShare, plural } from "@/lib/format";
import { championDisplayName } from "@/lib/gameDisplay";
import { roleDisplayLabel } from "@/lib/roles";
import { championIconUrl } from "@/lib/staticData";

import { poolTotals } from "./championPool";
import { formatHistoryCoverage } from "./PerformanceCard";
import { SavedProfileStats } from "./SavedProfileStats";
import { activityMonths, playTime, recapDate, recapText, recordLabels, type SeasonRecap } from "./seasonRecap";
import type { ChampionStatic, RankInfo } from "./shared";

type Props = {
  title: string;
  championStatic: ChampionStatic | null;
  soloRank?: RankInfo | null;
  profileSeason?: string;
  onMatch: (matchId: string, page: number) => void;
};

export function SeasonRecapPanel({ summonerId, ...props }: Props & { summonerId: string }) {
  return (
    <SavedProfileStats summonerId={summonerId} dataset="season-recap">
      {recap => <RecapContent recap={recap} {...props} />}
    </SavedProfileStats>
  );
}

function CopyRecap({ recap, title }: { recap: SeasonRecap; title: string }) {
  const [copied, setCopied] = useState(false);
  const [manual, setManual] = useState("");
  async function copy() {
    const text = recapText(title, recap, window.location.origin + window.location.pathname);
    try {
      await navigator.clipboard.writeText(text);
      setManual("");
      setCopied(true);
    } catch {
      setCopied(false);
      setManual(text);
    }
  }
  return (
    <div className={manual ? "w-full" : undefined}>
      <Button type="button" variant="outline" className="min-h-11 px-3" onClick={copy}>
        <span aria-live="polite">{copied ? "Copied" : "Copy recap"}</span>
      </Button>
      {manual ? (
        <label className="mt-3 grid gap-1 text-sm">Select and copy your recap
          <textarea readOnly value={manual} className="min-h-40 w-full rounded-control border border-border bg-surface-2 p-3"
            onFocus={event => event.currentTarget.select()} />
        </label>
      ) : null}
    </div>
  );
}

function ChampionPortrait({ catalog, id }: { catalog: ChampionStatic | null; id: number }) {
  const champion = catalog?.champions[String(id)];
  return catalog && champion ? (
    <Image src={championIconUrl(catalog.version, champion.id)} alt="" width={44} height={44}
      className="size-11 shrink-0 rounded-control" />
  ) : null;
}

export function RecapContent({ recap, title, championStatic, soloRank, profileSeason, onMatch }: Props & { recap: SeasonRecap }) {
  const totals = poolTotals(recap.days);
  const coverage = profileSeason === recap.seasonKey && soloRank
    ? formatHistoryCoverage(null, totals.games, soloRank) : null;
  function name(id: number) {
    const champion = championStatic?.champions[String(id)];
    return champion ? championDisplayName(champion) : id > 0 ? `Champion #${id}` : "Unknown champion";
  }
  const favorite = recap.mostPlayed;
  const streakStart = recap.streakStartedAt != null ? recapDate(recap.streakStartedAt) : "";
  const streakEnd = recap.streakEndedAt != null ? recapDate(recap.streakEndedAt) : "";

  return (
    <Card className="profile-section-card min-w-0 space-y-5 p-3 tabular-nums sm:p-5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 className="text-lg font-bold tracking-tight sm:text-xl">{recap.seasonDisplayName} recap</h2>
        {totals.games > 0 && <CopyRecap title={title} recap={recap} />}
      </div>
      <p className="-mt-3 text-sm text-muted">Ranked Solo/Duo · {recap.isTruncated ? "Latest " : ""}
        {formatGames(totals.games)} saved {plural(totals.games, "game")}</p>
      {totals.games ? (
        <>
          <dl className="grid grid-cols-2 gap-x-3 gap-y-4 sm:grid-cols-4">
            {[
              ["Win rate", formatShare(totals.rate), `${totals.wins}W · ${totals.losses}L`],
              ["Time played", playTime(totals.durationSeconds), `${recap.days.length} active ${plural(recap.days.length, "day")}`],
              ["KDA", totals.kda.toFixed(2), totals.averages],
              ["Best win streak", String(recap.longestWinStreak), streakStart === streakEnd ? streakStart : `${streakStart} – ${streakEnd}`]
            ].map(([label, value, detail]) => (
              <div key={label}>
                <dt className="text-sm text-muted">{label}</dt>
                <dd className="mt-1 text-xl font-bold tracking-tight sm:text-2xl">{value}</dd>
                {detail ? <dd className="type-caption mt-0.5 text-muted">{detail}</dd> : null}
              </div>
            ))}
          </dl>
          {favorite ? (
            <div className="flex flex-wrap items-center gap-3">
              <ChampionPortrait catalog={championStatic} id={favorite.championId} />
              <div>
                <p className="type-caption text-muted">Most played of {recap.championsPlayed} {plural(recap.championsPlayed, "champion")}</p>
                <p className="font-bold">{name(favorite.championId)} <span className="ml-1 text-sm font-normal text-muted">
                  {favorite.wins}W {favorite.games - favorite.wins}L · {formatShare(favorite.wins / favorite.games)}
                </span></p>
              </div>
            </div>
          ) : null}
          <p className="type-caption text-muted">
            {coverage ? <>{coverage}. </> : null}
            Streaks and records cover saved games only. Remakes and early surrenders are excluded.
          </p>
          <RecapCalendar days={recap.days} />
          {recap.highlights.length ? (
            <section className="border-t border-border pt-5">
              <h3 className="font-semibold">Personal records</h3>
              <ul className="mt-1 divide-y divide-border">
                {recap.highlights.map(game => (
                  <li key={game.matchId} className="flex flex-wrap items-center justify-between gap-2 py-3">
                    <div className="flex min-w-0 flex-1 basis-52 items-center gap-3">
                      <ChampionPortrait catalog={championStatic} id={game.championId} />
                      <div>
                        <p className="text-sm font-semibold">{recordLabels(game)}</p>
                        <p className="type-caption mt-1 text-muted">{name(game.championId)} · {roleDisplayLabel(game.role)} · {recapDate(game.matchDate)}</p>
                        <p className="type-caption mt-1">
                          <strong className={game.win ? "text-win" : "text-loss"}>{game.win ? "Win" : "Loss"}</strong>
                          {" · "}{game.kills} / {game.deaths} / {game.assists}
                        </p>
                      </div>
                    </div>
                    {game.historyPosition ? (
                      <Button variant="outline" className="min-h-11" aria-label={`View match as ${name(game.championId)} on ${recapDate(game.matchDate)}`}
                        onClick={() => onMatch(game.matchId, Math.ceil(game.historyPosition! / 20))}>View match</Button>
                    ) : null}
                  </li>
                ))}
              </ul>
            </section>
          ) : null}
        </>
      ) : (
        <p className="text-sm text-muted">No completed Solo/Duo games are saved for this season. {coverage}</p>
      )}
    </Card>
  );
}

function RecapCalendar({ days }: Pick<SeasonRecap, "days">) {
  const months = activityMonths(days);
  const [period, setPeriod] = useState(months[0].value);
  const [selected, setSelected] = useState<string | null>(null);
  const month = months.find(item => item.value === period) ?? months[0];
  const busiest = Math.max(...month.rows.map(row => row.games));
  const picked = month.rows.find(row => row.dateUtc === selected);
  const totals = poolTotals(picked ? [picked] : month.rows);

  return (
    <section className="border-t border-border pt-5">
      <div className="mb-4 flex flex-wrap items-center justify-between gap-2">
        <h3 className="font-semibold">Match activity</h3>
        <Select ariaLabel="Activity month" value={month.value} className="sm:h-11"
          options={months} onValueChange={value => { setPeriod(value); setSelected(null); }} />
      </div>
      <div className="grid gap-5 md:grid-cols-[minmax(0,1.35fr)_minmax(0,1fr)]">
        <div>
          <div className="type-caption grid grid-cols-7 gap-1 text-center text-muted">
            {["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"].map(label => <span key={label}>{label}</span>)}
          </div>
          <div className="mt-2 grid grid-cols-7 gap-1" role="group" aria-label={`Saved games by day in ${month.label}, UTC`}>
            {Array.from({ length: month.offset }, (_, i) => <span key={`space${i}`} />)}
            {month.dates.map((date, i) => {
              if (!date) return <span key={i} className="grid min-h-11 place-items-center rounded-control bg-surface-2 text-sm text-muted">{i + 1}</span>;
              const strength = date.games >= 6 ? "bg-win/35" : date.games >= 3 ? "bg-win/20" : "bg-win/10";
              const daily = `${i + 1} ${month.label} · ${date.games} ${plural(date.games, "game")}, ${date.wins} won`;
              return (
                <button key={date.dateUtc} type="button" aria-pressed={date.dateUtc === picked?.dateUtc}
                  onClick={() => setSelected(date.dateUtc === picked?.dateUtc ? null : date.dateUtc)}
                  aria-label={daily} title={daily}
                  className={`${strength} flex min-h-11 flex-col items-center justify-center rounded-control text-sm font-semibold leading-tight hover:ring-1 hover:ring-inset hover:ring-fg focus-visible:outline-2 focus-visible:outline-primary aria-pressed:ring-2 aria-pressed:ring-inset aria-pressed:ring-fg`}>
                  {i + 1}
                  <span className="mt-1 h-1 rounded-sm bg-win" aria-hidden="true"
                    style={{ width: `${Math.max(10, date.games * 80 / busiest)}%` }} />
                </button>
              );
            })}
          </div>
          <p className="type-caption mt-2 text-muted">Longer bars mean more games. Select a day for its totals (UTC).</p>
        </div>
        <div>
          <div aria-live="polite" aria-atomic="true">
            <h4 className="font-semibold">{picked ? recapDate(picked.dateUtc) : month.label}</h4>
            <p className="mt-1 text-sm text-muted">{formatGames(totals.games)} {plural(totals.games, "game")} · {playTime(totals.durationSeconds)}</p>
            <p className="mt-3 flex items-baseline justify-between gap-2 text-sm">
              <strong className="text-xl">{formatShare(totals.rate)}</strong>
              <span>{totals.wins}W · {totals.losses}L</span>
            </p>
            <div className="mt-1.5 h-2 overflow-hidden rounded-sm bg-loss" aria-hidden="true">
              <div className="h-full bg-win" style={{ width: `${totals.rate * 100}%` }} />
            </div>
            <dl className="mt-3 grid gap-2 text-sm">
              {[
                ["KDA", totals.kda.toFixed(2)], ["Avg K / D / A", totals.averages],
                ["CS / min", totals.cs?.toFixed(2) ?? "—"], ["Damage / game", formatGames(Math.round(totals.damage))],
                ["Vision / game", totals.vision.toFixed(1)]
              ].map(([label, value]) => (
                <div key={label} className="flex flex-wrap justify-between gap-x-2">
                  <dt className="text-muted">{label}</dt>
                  <dd className="font-semibold">{value}</dd>
                </div>
              ))}
            </dl>
          </div>
          {picked ? <Button className="mt-2 min-h-11" variant="outline" onClick={() => setSelected(null)}>Show whole month</Button> : null}
        </div>
      </div>
    </section>
  );
}
