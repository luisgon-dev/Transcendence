import { Badge } from "@/components/ui/Badge";
import { Card } from "@/components/ui/Card";
import { cn } from "@/lib/cn";
import {
  analyticsSampleCoveragePercent,
  analyticsSampleShortfall,
  type AnalyticsSampleLike,
  normalizeAnalyticsSample
} from "@/lib/analyticsSample";

type AnalyticsSampleBannerProps = {
  sample: AnalyticsSampleLike;
  /**
   * "card" (default) is the full Card readout. "strip" is a condensed single-line
   * row of the same badges + chips, for a page to dock/stick above its content.
   */
  variant?: "card" | "strip";
  /** Passthrough so the page can position the banner (e.g. sticky), unset by default. */
  className?: string;
};

export function AnalyticsSampleBanner({
  sample,
  variant = "card",
  className
}: AnalyticsSampleBannerProps) {
  const normalized = normalizeAnalyticsSample(sample);
  if (!normalized) return null;

  const coverage = analyticsSampleCoveragePercent(normalized);
  const shortfall = analyticsSampleShortfall(normalized);
  const patchAgeLabel =
    normalized.patchAgeHours >= 48
      ? `${Math.round(normalized.patchAgeHours / 24)}d old`
      : `${Math.round(normalized.patchAgeHours)}h old`;

  const tone =
    normalized.status === "sufficient"
      ? {
          card: "border-success/35 bg-success/10",
          badge: "border-success/35 bg-success/20 text-fg",
          kicker: "Stable sample",
          summary: "This selection meets the recommended game count."
        }
      : normalized.status === "low_sample"
        ? {
            card: "border-warning/40 bg-warning/10",
            badge: "border-warning/40 bg-warning/20 text-fg",
            kicker: "Low sample",
            summary:
              shortfall > 0
                ? `${shortfall === 1 ? "1 more game" : `${shortfall} more games`} to reach the recommended sample.`
                : "Few games match these filters. Results may change as more games are collected."
          }
        : {
            card: "border-danger/40 bg-danger/10",
            badge: "border-danger/40 bg-danger/20 text-fg",
            kicker: "No games match these filters",
            summary: "Select a different patch or adjust the filters."
          };
  const phaseLabel =
    normalized.patchPhase === "bootstrap"
      ? "Patch launch"
      : normalized.patchPhase === "provisional"
        ? "Early patch"
        : normalized.patchPhase === "maturing"
          ? "Sample growing"
          : "Established patch";

  const chips = (
    <>
      <span className="surface-chip rounded-full px-3 py-1.5 text-xs text-fg/72">
        {normalized.sampleSize.toLocaleString("en-US")} {normalized.sampleSize === 1 ? "game" : "games"}
      </span>
      <span className="surface-chip rounded-full px-3 py-1.5 text-xs text-fg/72">
        Patch {patchAgeLabel}
      </span>
      <span className="surface-chip rounded-full px-3 py-1.5 text-xs text-fg/72">
        {coverage}% of recommended games
      </span>
    </>
  );

  if (variant === "strip") {
    return (
      <div className={cn("flex flex-wrap items-center gap-2", className)}>
        <Badge className={tone.badge}>{tone.kicker}</Badge>
        <Badge>{phaseLabel}</Badge>
        <span className="hidden type-ui text-fg/75 sm:inline">{tone.summary}</span>
        <div className="ml-auto flex flex-wrap items-center gap-2">{chips}</div>
      </div>
    );
  }

  return (
    <Card className={cn("overflow-hidden px-4 py-3 md:px-4 md:py-3.5", tone.card, className)}>
      <div className="flex flex-col gap-3 lg:flex-row lg:items-center lg:justify-between">
        <div className="min-w-0">
          <div className="flex flex-wrap items-center gap-2">
            <Badge className={tone.badge}>{tone.kicker}</Badge>
            <Badge>{phaseLabel}</Badge>
            <span className="type-ui text-fg/80">{tone.summary}</span>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2">{chips}</div>
      </div>
    </Card>
  );
}
