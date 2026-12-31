import type { components } from "@transcendence/api-client";
import { cn } from "@/lib/cn";
import { formatGames } from "@/lib/format";

type PointPath = components["schemas"]["SkillPointPathDto"];

export function pointPathText(path: PointPath | null | undefined, single = false) {
  if (!path || !/^[QWER]{4,18}$/.test(path.sequence) || !Number.isSafeInteger(path.games)
    || !Number.isSafeInteger(path.reachedGames) || path.games > path.reachedGames
    || (single ? path.games !== 1 || path.reachedGames !== 1 : path.games < 2)) return null;
  const evidence = single ? "" : ` · ${formatGames(path.games)} of ${formatGames(path.reachedGames)} games with this priority through point ${path.sequence.length}`;
  return `Skill points · ${path.sequence.split("").join(" → ")}${evidence}`;
}

export function SkillPointPath({ path, single = false }: { path?: PointPath | null; single?: boolean }) {
  if (!path || !pointPathText(path, single)) return null;
  const { sequence, games, reachedGames } = path;
  return (
    <figure className="@container mt-3 min-w-0 border-t border-border/50 pt-2">
      <figcaption className="flex flex-wrap items-baseline justify-between gap-x-2 gap-y-1 text-xs">
        <span className="font-semibold">{single ? "Points spent" : "Observed skill path"}</span>
        {!single && games < 100 && <span className="text-muted">Low sample</span>}
      </figcaption>
      <ol aria-label="Skill points in order" className="mt-2 grid grid-cols-6 gap-x-1 gap-y-2 @[16rem]:grid-cols-9 @[34rem]:grid-cols-18">
        {sequence.split("").map((key, i) => (
          <li key={i} className="grid justify-items-center gap-1 text-xs tabular-nums">
            <span className="text-muted"><span className="sr-only">Point </span>{i + 1}</span>
            <span className={cn("grid h-7 w-full max-w-10 place-items-center rounded border font-bold",
              key === "R" ? "border-info/35 bg-info/10 text-info" : "border-border bg-surface-2"
            )}>{key}</span>
          </li>
        ))}
      </ol>
      {!single && (
        <p className="mt-2 text-xs leading-relaxed text-muted">
          <strong className="font-semibold tabular-nums text-fg">{formatGames(games)} of {formatGames(reachedGames)}</strong>{" "}
          games with this max order and at least {sequence.length} points followed this path.
        </p>
      )}
    </figure>
  );
}
