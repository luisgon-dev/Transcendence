import { renderToReadableStream } from "react-dom/server";
import { expect, it, vi } from "vitest";
import type { BackendJsonResult } from "@/lib/backendCall";
import type { HistoricalCatalog, HistoricalResearch } from "@/lib/historicalResearch";
import type { ChampionMap, ItemMap } from "@/lib/staticData";

const fetchBackend = vi.fn();
const fetchChampions = vi.fn();
const fetchItems = vi.fn();
vi.mock("@/lib/backendCall", () => ({ fetchBackendJson: (url: string) => fetchBackend(url) }));
vi.mock("@/lib/env", () => ({ getBackendBaseUrl: () => "https://test.invalid" }));
vi.mock("@/lib/staticData", () => ({ fetchChampionMap: () => fetchChampions(), fetchItemMap: () => fetchItems() }));

const { default: HistoricalResearchPage } = await import("./page");

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(complete => { resolve = complete; });
  return { promise, resolve };
}

function unavailable<T>(): BackendJsonResult<T> {
  return { requestId: "unavailable", url: "", durationMs: 0, status: 503, ok: false, body: null };
}

it("streams the actual research introduction before data or search parameters resolve and starts independent reads together", async () => {
  const params = deferred<Record<string, string>>();
  const catalog = deferred<BackendJsonResult<HistoricalCatalog>>();
  const report = deferred<BackendJsonResult<HistoricalResearch>>();
  const champions = deferred<ChampionMap>();
  const items = deferred<ItemMap>();
  fetchBackend.mockImplementation((url: string) => url.endsWith("/catalog") ? catalog.promise : report.promise);
  fetchChampions.mockReturnValue(champions.promise);
  fetchItems.mockReturnValue(items.promise);

  const stream = await renderToReadableStream(<HistoricalResearchPage searchParams={params.promise} />);
  const reader = stream.getReader();
  const decoder = new TextDecoder();
  const first = await reader.read();
  const shell = decoder.decode(first.value);
  expect(shell).toContain("Historical research");
  expect(shell).toContain("Study how a champion");
  expect(shell).toContain("Loading research filters");
  expect(shell).toContain("Loading historical research report");
  expect(fetchBackend).not.toHaveBeenCalled();

  params.resolve({ championId: "112", role: "MIDDLE" });
  await vi.waitFor(() => {
    expect(fetchBackend).toHaveBeenCalledTimes(2);
    expect(fetchChampions).toHaveBeenCalledTimes(1);
    expect(fetchItems).toHaveBeenCalledTimes(1);
  });
  expect(fetchBackend.mock.calls[0][0]).toContain("/history/112?role=MIDDLE");

  catalog.resolve(unavailable());
  champions.resolve({ version: "1", champions: { "112": { id: "Viktor", name: "Viktor" } } });
  let html = "";
  while (!html.includes("Apply filters")) {
    const chunk = await reader.read();
    if (chunk.done) throw new Error("Research filter controls did not stream");
    html += decoder.decode(chunk.value, { stream: true });
  }
  expect(html).toContain("Viktor");
  expect(html).not.toContain("Historical research is unavailable");

  report.resolve(unavailable());
  items.resolve({ version: "1", items: {} });
  while (true) {
    const chunk = await reader.read();
    if (chunk.done) break;
    html += decoder.decode(chunk.value, { stream: true });
  }
  expect(html).toContain("Historical research is unavailable");
  expect(html).toContain("Your chosen filters are preserved");
});
