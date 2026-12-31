import { WinRateText } from "@/components/WinRateText";
import { formatGames } from "@/lib/format";

export function ObservedBuildRecord({ build }: {
  build: { games: number; winRate: number; isLowSample?: boolean };
}) {
  const { games, winRate } = build;
  const small = build.isLowSample ?? games < 30;
  const wins = Math.round(winRate * games);
  return (
    <span className="inline-flex flex-wrap items-center justify-end gap-x-2 gap-y-0.5 text-right text-xs tabular-nums">
      {small ? (
        <>
          <span className="font-medium text-fg">{wins}W {games - wins}L</span>
          <span className="text-warning">Low sample</span>
        </>
      ) : (
        <>
          <WinRateText value={winRate} decimals={1} />
          <span className="text-muted">{formatGames(games)} games</span>
        </>
      )}
    </span>
  );
}
