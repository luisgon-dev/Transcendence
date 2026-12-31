import { cn } from "@/lib/cn";
import { formatGames, formatPercent, winRateColorClass } from "@/lib/format";

type StatCell = {
  label: string;
  value: string;
  colorClass?: string;
};

export function StatsBar({
  banRate,
  winRate,
  pickRate,
  games,
  lowSample,
  className
}: {
  banRate?: number | null;
  winRate?: number | null;
  pickRate?: number | null;
  games?: number | null;
  lowSample?: boolean;
  className?: string;
}) {
  const cells: (StatCell | null)[] = [
    winRate != null
      ? {
          label: "Win Rate",
          value: formatPercent(winRate, { decimals: 2 }),
          colorClass: lowSample ? "text-fg" : winRateColorClass(winRate)
        }
      : null,
    pickRate != null
      ? { label: "Pick Rate", value: formatPercent(pickRate, { decimals: 1 }) }
      : null,
    banRate != null
      ? { label: "Ban Rate", value: formatPercent(banRate, { decimals: 1 }) }
      : null,
    games != null
      ? { label: "Matches", value: formatGames(games) }
      : null
  ];

  const validCells = cells.filter(Boolean) as StatCell[];

  if (validCells.length === 0) return null;
  return (
    <dl
      className={cn(
        "flex flex-wrap items-center justify-between gap-x-2 gap-y-3 border-y border-border/50 py-2.5 sm:justify-start sm:gap-x-10",
        className
      )}
    >
      {validCells.map((cell) => (
        <div key={cell.label} className="grid gap-0.5">
          <dt className="text-xs text-muted">
            {cell.label}
          </dt>
          <dd className={cn("text-base font-bold tabular-nums sm:text-xl", cell.colorClass)}>
            {cell.value}
          </dd>
        </div>
      ))}
    </dl>
  );
}
