"use client";

import { useEffect, useMemo, useState } from "react";
import Image from "next/image";

import { ParticipantRuneCard } from "@/components/lol-profile/ParticipantRuneCard";
import { ScoreboardTeamTable } from "@/components/lol-profile/ScoreboardTeamTable";
import { useStaticData } from "@/components/lol-profile/StaticDataContext";
import { MatchLeadChart } from "@/components/lol-profile/MatchLeadChart";
import { recordedTimeline } from "@/lib/matchTimeline";
import { SegmentedControl } from "@/components/ui/SegmentedControl";
import { cn } from "@/lib/cn";
import { plural } from "@/lib/format";
import { deriveMatchTakeaways, type Takeaway, type TakeawayTone } from "@/lib/matchInsights";
import { roleDisplayLabel } from "@/lib/roles";
import { championIconUrl } from "@/lib/staticData";
import { buildLolPublicSummonerMatchTimelinePath } from "@/lib/lolPublicApi";

import {
  buildAlignedParticipantRows,
  isCurrentProfilePlayer,
  matchKdaRatio,
  participantDisplayName,
  type MatchDetail,
  type MatchParticipant,
  type MatchTeamObjectives,
  type MatchTimeline
} from "@/components/lol-profile/shared";

type ScoreboardTab = "overview" | "runes";

const TABS = [
  { value: "overview" as const, label: "Overview" },
  { value: "runes" as const, label: "Runes" }
];

function RuneTabCell({
  participant,
  roleKey
}: {
  participant: MatchParticipant | null;
  roleKey: string;
}) {
  const { championStatic } = useStaticData();
  if (!participant) {
    return (
      <div className="rounded-control border border-dashed border-border/35 bg-surface/35 px-3 py-3 type-caption text-muted">
        {roleDisplayLabel(roleKey)} unavailable
      </div>
    );
  }

  const champion = championStatic?.champions[String(participant.championId)];

  return (
    <div className="surface-subtle grid content-start gap-2 rounded-control p-3">
      <div className="flex items-center gap-2">
        {champion && championStatic ? (
          <Image
            src={championIconUrl(championStatic.version, champion.id)}
            alt={champion.name}
            width={28}
            height={28}
            className="rounded-lg border border-border/55"
          />
        ) : (
          <div className="h-7 w-7 rounded-lg border border-border/55 bg-surface/70" />
        )}
        <div className="min-w-0">
          <p className="truncate text-sm font-medium text-fg/95">
            {participantDisplayName(participant.gameName, participant.tagLine)}
          </p>
          <p className="type-caption text-muted tabular-nums">
            {participant.kills}/{participant.deaths}/{participant.assists} · {matchKdaRatio(participant).toFixed(2)} KDA
          </p>
        </div>
      </div>
      <ParticipantRuneCard participant={participant} />
    </div>
  );
}

const TAKEAWAY_TONE_CLASS: Record<TakeawayTone, string> = {
  good: "text-success",
  bad: "text-danger",
  neutral: "text-muted"
};

function TakeawayIcon({ tone }: { tone: TakeawayTone }) {
  const className = cn("mt-0.5 h-3.5 w-3.5 shrink-0", TAKEAWAY_TONE_CLASS[tone]);
  if (tone === "good") {
    return (
      <svg viewBox="0 0 16 16" aria-hidden="true" className={className} fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
        <path d="m3.5 8.5 3 3 6-7" />
      </svg>
    );
  }
  if (tone === "bad") {
    return (
      <svg viewBox="0 0 16 16" aria-hidden="true" className={className} fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round">
        <path d="M8 2 1.5 13.5h13L8 2Z" />
        <path d="M8 6.25v3.25" />
        <path d="M8 11.75h.01" />
      </svg>
    );
  }
  return (
    <svg viewBox="0 0 16 16" aria-hidden="true" className={className} fill="currentColor" stroke="none">
      <circle cx="8" cy="8" r="2.75" />
    </svg>
  );
}

// Calm, scannable post-game summary — a tone-iconed strip of the most salient
// facts about the viewing player's game. Renders nothing when there's no signal.
function MatchTakeaways({ takeaways }: { takeaways: Takeaway[] }) {
  if (takeaways.length === 0) return null;
  return (
    <div className="surface-subtle grid gap-1.5 rounded-control px-3 py-2.5">
      <p className="type-overline text-muted">Match highlights</p>
      <ul className="grid gap-x-4 gap-y-1 sm:grid-cols-2">
        {takeaways.map((takeaway, idx) => (
          <li key={idx} className="flex items-start gap-1.5">
            <TakeawayIcon tone={takeaway.tone} />
            <span className="text-sm leading-snug text-fg/90 tabular-nums">{takeaway.text}</span>
          </li>
        ))}
      </ul>
    </div>
  );
}

function TeamObjectivesSummary({ team, side }: { team: MatchTeamObjectives | undefined; side: "blue" | "red" }) {
  const obj = (n: number, noun: string) => `${n} ${plural(n, noun)}`;
  const items = team
    ? [
        team.dragon.kills > 0 ? obj(team.dragon.kills, "Dragon") : null,
        team.baron.kills > 0 ? obj(team.baron.kills, "Baron") : null,
        team.riftHerald.kills > 0 ? obj(team.riftHerald.kills, "Herald") : null,
        team.horde.kills > 0 ? obj(team.horde.kills, "Grub") : null,
        obj(team.tower.kills, "Tower"),
        team.inhibitor.kills > 0 ? obj(team.inhibitor.kills, "Inhibitor") : null
      ].filter(Boolean)
    : [];

  return (
    <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
      <span className={`type-overline font-semibold ${side === "blue" ? "text-info" : "text-danger"}`}>
        {side === "blue" ? "Blue" : "Red"}
      </span>
      {team?.firstBlood ? (
        <span className="surface-chip type-caption rounded-full px-2 py-0.5 text-fg/80">First blood</span>
      ) : null}
      <span className="type-caption text-fg/72 tabular-nums">{items.length > 0 ? items.join(" · ") : "—"}</span>
    </div>
  );
}

function ObjectivesStrip({ objectives }: { objectives: MatchTeamObjectives[] }) {
  const blue = objectives.find((o) => o.teamId === 100);
  const red = objectives.find((o) => o.teamId === 200);
  return (
    <div className="surface-subtle flex flex-wrap items-center justify-between gap-x-6 gap-y-2 rounded-control px-3 py-2">
      <TeamObjectivesSummary team={blue} side="blue" />
      <TeamObjectivesSummary team={red} side="red" />
    </div>
  );
}

// Tabbed post-game view. Overview always uses the complete scoreboard; Runes
// aligns both teams by role for side-by-side comparison. Runes also surface via
// a tooltip on each scoreboard row's keystone, so a single player can be
// inspected without leaving Overview.
export function MatchScoreboard({
  detail,
  summonerId,
  region,
  gameName,
  tagLine
}: {
  detail: MatchDetail;
  summonerId: string;
  region: string;
  gameName: string;
  tagLine: string;
}) {
  const [tab, setTab] = useState<ScoreboardTab>("overview");
  const [result, setResult] = useState<{ url: string; timeline: MatchTimeline | null }>();
  const [attempt, setAttempt] = useState(0);
  const matchId = detail.matchId;
  const url = summonerId && matchId ? buildLolPublicSummonerMatchTimelinePath(summonerId, matchId) : "";
  const timeline = result?.url === url ? result.timeline : undefined;

  useEffect(() => {
    if (!url) return;
    const controller = new AbortController();
    (async () => {
      try {
        const res = await fetch(url, { cache: "no-store", signal: controller.signal });
        const data = res.ok ? recordedTimeline(await res.json(), matchId) : null;
        if (!controller.signal.aborted) setResult({ url, timeline: data });
      } catch {
        if (!controller.signal.aborted) setResult({ url, timeline: null });
      }
    })();
    return () => controller.abort();
  }, [url, matchId, attempt]);

  const participants = detail.participants ?? [];
  const profileTeam = participants.find(p => isCurrentProfilePlayer(p, gameName, tagLine))?.teamId;
  const blue = participants.filter((p) => p.teamId === 100);
  const red = participants.filter((p) => p.teamId === 200);
  const blueBans = detail.bans?.find((b) => b.teamId === 100)?.bannedChampionIds ?? [];
  const redBans = detail.bans?.find((b) => b.teamId === 200)?.bannedChampionIds ?? [];
  // Normalize damage bars to the whole lobby's top dealer so the carry reads across both teams.
  const matchMaxDamage = Math.max(1, ...participants.map((p) => p.totalDamageDealtToChampions));
  const alignedRows = buildAlignedParticipantRows(participants);
  // overviewStats isn't threaded into the scoreboard — derive from in-match signal only.
  const takeaways = useMemo(
    () => deriveMatchTakeaways({ detail, gameName, tagLine, timeline }),
    [detail, gameName, tagLine, timeline]
  );

  return (
    <div className="flex flex-col gap-3">
      <SegmentedControl<ScoreboardTab>
        options={TABS}
        value={tab}
        onValueChange={setTab}
        ariaLabel="Match detail view"
        className="w-fit"
      />

      {tab === "overview" ? (
        <div className="flex flex-col gap-3">
          <MatchTakeaways takeaways={takeaways} />
          {detail.objectives && detail.objectives.length > 0 ? (
            <ObjectivesStrip objectives={detail.objectives} />
          ) : null}
          {timeline?.frames.length ? (
            <MatchLeadChart key={matchId} frames={timeline.frames} profileTeam={profileTeam} />
          ) : timeline === null ? (
            <div className="flex flex-wrap items-center gap-x-3 text-sm text-muted">
              Couldn&apos;t load the team timeline.
              <button type="button" className="min-h-11 font-semibold text-primary hover:underline"
                onClick={() => { setResult(undefined); setAttempt(value => value + 1); }}>
                Retry timeline
              </button>
            </div>
          ) : url ? (
            <p className="text-xs text-muted" role="status">
              {timeline ? "No complete team snapshots for this game." : "Loading team timeline…"}
            </p>
          ) : null}
          <ScoreboardTeamTable
            participants={blue}
            teamId={100}
            durationSeconds={detail.duration}
            maxDamage={matchMaxDamage}
            bans={blueBans}
            region={region}
            gameName={gameName}
            tagLine={tagLine}
          />
          <ScoreboardTeamTable
            participants={red}
            teamId={200}
            durationSeconds={detail.duration}
            maxDamage={matchMaxDamage}
            bans={redBans}
            region={region}
            gameName={gameName}
            tagLine={tagLine}
          />
        </div>
      ) : (
        <div className="flex flex-col gap-3">
          {alignedRows.map((row, rowIndex) => (
            <div key={`${row.roleKey}-${rowIndex}`} className="flex flex-col gap-2">
              <p className="type-overline px-1 text-muted">{roleDisplayLabel(row.roleKey)}</p>
              <div className="grid grid-cols-1 gap-2 sm:grid-cols-2">
                <RuneTabCell participant={row.blue} roleKey={row.roleKey} />
                <RuneTabCell participant={row.red} roleKey={row.roleKey} />
              </div>
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
