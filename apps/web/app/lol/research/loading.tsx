import { ResearchFilterLoading, ResearchReportLoading, ResearchShell } from "./ResearchShell";

export default function HistoricalResearchLoading() {
  return <ResearchShell><ResearchFilterLoading /><ResearchReportLoading /></ResearchShell>;
}
