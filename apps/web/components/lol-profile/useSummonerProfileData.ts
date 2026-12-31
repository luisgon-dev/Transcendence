"use client";

import { useCallback, useEffect, useMemo, useRef, useState } from "react";

import {
  normalizeRoleKey,
  normalizeInitialQueue,
  normalizeInitialSort,
  pickApiError,
  type RefreshNotice,
  type ApiErrorResponse,
  type ChampionStatic,
  type ItemStatic,
  type MatchDetail,
  type MatchSortOption,
  type MatchSummary,
  type PagedResultDto,
  type QueueOption,
  type RankHistoryEntry,
  type RuneStatic,
  type SpellStatic,
  type SummonerLookupResponse,
  type SummonerProfileResponse
} from "@/components/lol-profile/shared";
import { fetchAndConsumeWithTimeout } from "@/lib/fetchWithTimeout";
import { LANE_ROLES } from "@/lib/roles";
import { normalizeSearchText } from "@/lib/searchNormalization";
import { acceptedOperation, operationFailure, operationRequestSignal, pollOperation } from "@/lib/operations";
import { historyQueueOptions } from "@/lib/queues";
import {
  buildLolPublicSummonerByIdPath,
  buildLolPublicSummonerByRiotIdPath,
  buildLolPublicSummonerRankHistoryPath,
  buildLolUserSummonerRefreshPath
} from "@/lib/lolPublicApi";

export function useProfileStaticData(initial: {
  championStatic: ChampionStatic | null;
  itemStatic: ItemStatic | null;
  spellStatic: SpellStatic | null;
  runeStatic: RuneStatic | null;
}) {
  const { championStatic: initialChampion, itemStatic: initialItem,
    spellStatic: initialSpell, runeStatic: initialRune } = initial;
  const [championStatic, setChampionStatic] = useState(initialChampion);
  const [itemStatic, setItemStatic] = useState(initialItem);
  const [spellStatic, setSpellStatic] = useState(initialSpell);
  const [runeStatic, setRuneStatic] = useState(initialRune);
  const [attempt, setAttempt] = useState(0);
  const [staticUnavailable, setStaticUnavailable] = useState(false);
  const [staticBusy, setStaticBusy] = useState(!initialChampion || !initialItem || !initialSpell || !initialRune);
  const retryStaticData = useCallback(() => { setStaticBusy(true); setAttempt(value => value + 1); }, []);

  useEffect(() => {
    let cancelled = false;
    let failed = false;
    const controller = new AbortController();
    async function load<T>(url: string, present: T | null, save: (value: T) => void) {
      if (present) return;
      try {
        const data = await fetchAndConsumeWithTimeout(url, { signal: controller.signal }, async response => {
          if (!response.ok) throw new Error("Static data unavailable");
          return await response.json() as T;
        }, { timeoutMs: 12_000 });
        if (!cancelled) save(data);
      } catch { if (!cancelled) failed = true; }
    }
    void Promise.all([
      load("/api/static/champions", initialChampion, setChampionStatic),
      load("/api/static/items", initialItem, setItemStatic),
      load("/api/static/spells", initialSpell, setSpellStatic),
      load("/api/static/runes", initialRune, setRuneStatic)
    ]).then(() => {
      if (!cancelled) { setStaticUnavailable(failed); setStaticBusy(false); }
    });
    return () => { cancelled = true; controller.abort(); };
  }, [initialChampion, initialItem, initialRune, initialSpell, attempt]);

  return useMemo(
    () => ({ championStatic, itemStatic, spellStatic, runeStatic, staticUnavailable, staticBusy, retryStaticData }),
    [championStatic, itemStatic, runeStatic, spellStatic, staticUnavailable, staticBusy, retryStaticData]
  );
}

export function useSummonerRefreshPolling({
  region,
  gameName,
  tagLine,
  initialLookup,
  splitProfileReads = true,
  initialError
}: {
  region: string;
  gameName: string;
  tagLine: string;
  initialLookup: SummonerLookupResponse | null;
  splitProfileReads?: boolean;
  initialError: ApiErrorResponse | null;
}) {
  const initialProfile = initialLookup?.status === "ready" ? initialLookup.profile ?? null : null;
  const initialAccepted =
    initialLookup && initialLookup.status !== "ready"
      ? {
          message: initialLookup.message ?? undefined
        }
      : null;
  const [profile, setProfile] = useState<SummonerProfileResponse | null>(initialProfile);
  const [accepted, setAccepted] = useState<RefreshNotice | null>(initialAccepted);
  const [error, setError] = useState<ApiErrorResponse | null>(initialError);
  const [busy, setBusy] = useState(false);
  const [polling, setPolling] = useState(false);
  const [refreshRevision, setRefreshRevision] = useState(0);
  const request = useRef<AbortController | null>(null);

  const fetchProfileOnce = useCallback(async (signal: AbortSignal) => {
    const path = buildLolPublicSummonerByRiotIdPath(region, gameName, tagLine);
    const res = await fetch(splitProfileReads ? `${path}?includePlayedWith=false` : path, {
      cache: "no-store", signal: operationRequestSignal(signal)
    });
    const json = (await res.json().catch(() => null)) as unknown;
    if (!res.ok) {
      throw new Error(pickApiError(res.status, json).message ?? "Profile reload failed.");
    }
    const lookup = json as SummonerLookupResponse | null;
    if (lookup?.status === "ready" && lookup.profile) {
      signal.throwIfAborted();
      setProfile(lookup.profile);
      setRefreshRevision((value) => value + 1);
      return;
    }
    throw new Error("The refresh finished, but the updated profile couldn't load. Reload the page to try again.");
  }, [gameName, region, tagLine, splitProfileReads]);

  useEffect(() => {
    setProfile(initialLookup?.status === "ready" ? initialLookup.profile ?? null : null);
    setAccepted(initialLookup?.status !== "ready" ? { message: initialLookup?.message ?? undefined } : null);
    setError(initialError);
    setPolling(false);
    setBusy(false);
    setRefreshRevision(0);
    return () => {
      request.current?.abort();
      request.current = null;
    };
  }, [region, gameName, tagLine, initialLookup, initialError]);

  const queueRefresh = useCallback(async () => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    setPolling(true);
    setError(null);
    try {
      const res = await fetch(buildLolUserSummonerRefreshPath(region, gameName, tagLine), {
        method: "POST", signal: operationRequestSignal(controller.signal)
      });
      const json: unknown = await res.json().catch(() => null);
      controller.signal.throwIfAborted();
      if (!res.ok) {
        setAccepted(null);
        setError(res.status === 401
          ? { code: "REFRESH_SIGN_IN", message: "Sign in to refresh this profile." }
          : pickApiError(res.status, json));
        return;
      }
      const operation = acceptedOperation(json);
      setBusy(false);
      setAccepted({ message: "Refresh queued. We’ll update the profile and fetch recent matches." });
      const completed = await pollOperation(operation, "user", controller.signal, (progress) => {
        if (progress.status === "retrying") {
          setAccepted({ message: "Trying the profile refresh again…" });
        } else if (progress.status === "running") {
          setAccepted({ message: "Refreshing the profile and fetching recent matches…" });
        }
      }, "summoner_refresh", { region, gameName, tagLine });
      if (completed.status === "failed") throw new Error(operationFailure(completed));
      if (completed.status === "succeeded" &&
          (!Number.isFinite(Date.parse(completed.result.profileUpdatedAtUtc ?? "")) ||
           !Number.isFinite(Date.parse(completed.result.recentImportCompletedAtUtc ?? "")))) {
        throw new Error("Couldn't confirm the profile and recent matches were updated.");
      }
      await fetchProfileOnce(controller.signal);
      const missingMatches = (completed.result.deferredMatchCount ?? 0) + (completed.result.failedMatchCount ?? 0);
      const warnings = completed.result.warningCodes ?? [];
      let recentMessage = "Profile and recent matches updated.";
      if (completed.status === "partial") {
        recentMessage = missingMatches > 0
          ? "The refresh finished. Some recent matches are still missing."
          : "The refresh finished. Some profile data couldn't be updated.";
      } else if (warnings.some((code) => code.toLowerCase() === "mastery_unavailable")) {
        recentMessage += " Champion mastery couldn't be updated.";
      } else if (warnings.length > 0) {
        recentMessage += " Some extra profile data couldn't be updated.";
      }
      const child = completed.phases.find((phase) => phase.name === "fullHistory" && phase.operationId);
      setAccepted({ message: child ? `${recentMessage} Older matches are still importing.` : recentMessage });
      if (child?.operationId) {
        try {
          const history = await pollOperation({
            operationId: child.operationId,
            statusUrl: `/api/lol/operations/${child.operationId}`,
            retryAfterSeconds: completed.retryAfterSeconds
          }, "user", controller.signal, undefined, "full_history", { region, gameName, tagLine });
          if (history.status === "failed") {
            setAccepted({ message: `${recentMessage} Older matches couldn’t be fully imported.` });
          } else {
            await fetchProfileOnce(controller.signal);
            setAccepted({ message: `${recentMessage} ${history.status === "partial" ? "Some older matches are still missing." : "Older matches imported."}` });
          }
        } catch (childError) {
          if (controller.signal.aborted) return;
          const detail = childError instanceof Error ? childError.message : "Check again shortly.";
          setAccepted({ message: `${recentMessage} We couldn’t confirm whether older matches finished importing. ${detail}` });
        }
      }
    } catch (errorValue) {
      if (controller.signal.aborted) return;
      setAccepted(null);
      setError({
        message: errorValue instanceof Error ? errorValue.message : "Request failed.",
        code: "CLIENT_FETCH_FAILED"
      });
    } finally {
      if (request.current === controller) {
        request.current = null;
        setBusy(false);
        setPolling(false);
      }
    }
  }, [gameName, region, tagLine, fetchProfileOnce]);

  return { profile, accepted, error, busy, polling, queueRefresh, refreshRevision };
}

export function useRankHistory(
  summonerId: string | null | undefined,
  initialRankHistory: RankHistoryEntry[] | null,
  refreshRevision = 0
) {
  const [history, setHistory] = useState({ summonerId, entries: initialRankHistory });
  const serverSummonerId = useRef(initialRankHistory && summonerId ? summonerId : null);

  useEffect(() => {
    if (!summonerId || (refreshRevision === 0 && serverSummonerId.current === summonerId)) return;
    let cancelled = false;
    void (async () => {
      try {
        const res = await fetch(buildLolPublicSummonerRankHistoryPath(summonerId), { cache: "no-store" });
        if (!res.ok || cancelled) return;
        const json = (await res.json().catch(() => null)) as RankHistoryEntry[] | null;
        if (!cancelled && Array.isArray(json)) setHistory({ summonerId, entries: json });
      } catch {
        // Keep any saved history for this player if the refresh fails.
      }
    })();
    return () => {
      cancelled = true;
    };
  }, [summonerId, refreshRevision]);

  return history.summonerId === summonerId ? history.entries : null;
}

export function useMatchHistory({
  summonerId,
  championStatic,
  initialPage,
  initialQueue,
  initialRole = "ALL",
  initialSort,
  initialChampion,
  initialExpandMatchId,
  initialHistory,
  refreshRevision = 0
}: {
  summonerId: string | null | undefined;
  championStatic: ChampionStatic | null;
  initialPage: number;
  initialQueue: string;
  initialRole?: string;
  initialSort: string;
  initialChampion: string;
  initialExpandMatchId: string | null;
  initialHistory: PagedResultDto<MatchSummary> | null;
  refreshRevision?: number;
}) {
  const [page, setPage] = useState(Math.max(1, initialPage));
  const [queue, setQueue] = useState(normalizeInitialQueue(initialQueue));
  const [sort, setSort] = useState<MatchSortOption>(normalizeInitialSort(initialSort));
  const [championFilter, setChampionFilter] = useState(initialChampion.trim());
  const [role, setRole] = useState(() => {
    const token = normalizeRoleKey(initialRole);
    return LANE_ROLES.some(lane => lane === token) ? token : "ALL";
  });
  const [retry, setRetry] = useState(0);
  const selectedChampionId = useMemo(() => {
    const token = championFilter.trim();
    if (!token) return null;
    if (/^[1-9]\d*$/.test(token) && Number(token) <= 2147483647) return Number(token);
    const name = normalizeSearchText(token);
    if (!name) return null;
    const match = Object.entries(championStatic?.champions ?? {}).find(([, champ]) =>
      normalizeSearchText(champ.name) === name || normalizeSearchText(champ.id) === name);
    return match ? Number(match[0]) : null;
  }, [championFilter, championStatic]);
  const unresolved = Boolean(championFilter.trim()) && !selectedChampionId;
  const championHint = unresolved ? "Choose a champion from the list or enter their full name." : null;
  const historyKey = [summonerId, page, queue, role, sort, selectedChampionId, refreshRevision, retry].join(":");
  const initialIsUnfiltered = queue === "ALL" && role === "ALL" && sort === "DATE_DESC" && !championFilter.trim();
  const [loaded, setLoaded] = useState(() => ({
    key: initialHistory && summonerId && initialIsUnfiltered && initialHistory.page === page ? historyKey : "",
    history: initialHistory,
    error: null as string | null
  }));
  const current = loaded.key === historyKey && !unresolved;
  const history = current && !loaded.error ? loaded.history : null;
  const historyError = current ? loaded.error : null;
  const historyBusy = Boolean(summonerId) && !unresolved && !current;
  const [expandedMatchId, setExpandedMatchId] = useState<string | null>(initialExpandMatchId);
  const [jump, setJump] = useState(initialExpandMatchId);
  const [details, setDetails] = useState<Record<string, MatchDetail | null>>({});
  const [detailBusy, setDetailBusy] = useState<Record<string, boolean>>({});
  const [detailFailed, setDetailFailed] = useState<Record<string, boolean>>({});
  const detailRequests = useRef(new Map<string, AbortController>());

  const queueOptions = useMemo<QueueOption[]>(
    () => historyQueueOptions(loaded.history?.facets?.queues ?? [], queue),
    [loaded.history?.facets?.queues, queue]
  );

  const championOptions = useMemo(() => {
    const champions = championStatic?.champions ?? {};
    return (loaded.history?.facets?.championIds ?? Object.keys(champions).map(Number))
      .map(id => ({ id, label: champions[String(id)]?.name ?? String(id) }))
      .sort((a, b) => a.label.localeCompare(b.label));
  }, [championStatic, loaded.history?.facets?.championIds]);

  useEffect(() => {
    if (!summonerId || !historyBusy) return;
    const controller = new AbortController();
    void (async () => {
      try {
        const params = new URLSearchParams({ page: String(page), pageSize: "20" });
        if (queue.startsWith("family:")) params.set("queueFamily", queue.slice(7));
        else if (queue.startsWith("id:")) params.append("queueIds", queue.slice(3));
        else if (queue.startsWith("type:")) params.set("queueFamily", queue.slice(5));
        if (selectedChampionId) params.set("championId", String(selectedChampionId));
        if (role !== "ALL") params.set("role", role);
        if (sort !== "DATE_DESC") params.set("sort", sort);
        const res = await fetch(
          `${buildLolPublicSummonerByIdPath(summonerId)}/matches/recent?${params}`,
          { cache: "no-store", signal: controller.signal }
        );
        const json = await res.json().catch(() => null);
        if (!res.ok || !Array.isArray(json?.items)) {
          throw new Error(typeof json?.message === "string" ? json.message : "Couldn't load matches. Try again.");
        }
        if (controller.signal.aborted) return;
        if (page > 1 && page > json.totalPages) {
          setPage(Math.max(1, json.totalPages));
          return;
        }
        setLoaded({ key: historyKey, history: json, error: null });
      } catch (error) {
        if (controller.signal.aborted) return;
        setLoaded(previous => ({
          ...previous,
          key: historyKey,
          error: error instanceof Error ? error.message : "Couldn't load matches. Try again."
        }));
      }
    })();
    return () => controller.abort();
  }, [page, queue, role, sort, historyBusy, historyKey, selectedChampionId, summonerId]);

  useEffect(() => {
    // Imported matches can change detail/stat enrichment without changing their IDs.
    // Preserve the user's page, filters, sort, and expanded selection.
    const requests = detailRequests.current;
    for (const controller of requests.values()) controller.abort();
    requests.clear();
    setDetails({});
    setDetailBusy({});
    setDetailFailed({});
    return () => {
      for (const controller of requests.values()) controller.abort();
      requests.clear();
    };
  }, [refreshRevision, summonerId]);

  const visibleMatches = useMemo(() => history?.items ?? [], [history]);

  useEffect(() => {
    if (!history || !expandedMatchId) return;
    if (visibleMatches.some((match) => match.matchId === expandedMatchId && !match.summaryOnly)) return;
    setExpandedMatchId(null);
  }, [expandedMatchId, history, visibleMatches]);

  const loadDetail = useCallback(async (matchId: string) => {
    if (Object.hasOwn(details, matchId) || !summonerId || detailRequests.current.has(matchId)) return;
    const controller = new AbortController();
    detailRequests.current.set(matchId, controller);
    setDetailBusy((state) => ({ ...state, [matchId]: true }));
    setDetailFailed((state) => ({ ...state, [matchId]: false }));
    try {
      const res = await fetch(
        `${buildLolPublicSummonerByIdPath(summonerId)}/matches/${encodeURIComponent(matchId)}`,
        { cache: "no-store", signal: controller.signal }
      );
      const json = (await res.json().catch(() => null)) as MatchDetail | null;
      if (controller.signal.aborted) return;
      // Only a 404 means the match has no stored detail. A timeout or 5xx is transient, so it stays
      // out of `details`: caching it as null would read "unavailable" until a full page reload.
      if (res.ok || res.status === 404) {
        setDetails((state) => ({ ...state, [matchId]: res.ok && json?.participants ? json : null }));
      } else {
        setDetailFailed((state) => ({ ...state, [matchId]: true }));
      }
    } catch {
      if (!controller.signal.aborted) setDetailFailed((state) => ({ ...state, [matchId]: true }));
    } finally {
      if (detailRequests.current.get(matchId) === controller) {
        detailRequests.current.delete(matchId);
        setDetailBusy((state) => ({ ...state, [matchId]: false }));
      }
    }
  }, [details, summonerId]);

  useEffect(() => {
    // A profile record can jump to a different page or an archived summary.
    // Wait for that page before asking for a scoreboard that may not exist.
    if (expandedMatchId && visibleMatches.some(match => match.matchId === expandedMatchId && !match.summaryOnly)) {
      void loadDetail(expandedMatchId);
    }
  }, [expandedMatchId, visibleMatches, loadDetail]);

  useEffect(() => {
    if (!jump || !history) return;
    const frame = window.requestAnimationFrame(() => {
      const target = document.getElementById(`match-summary-${jump}`) ?? document.getElementById("history");
      target?.focus({ preventScroll: true });
      target?.scrollIntoView?.({ block: "center" });
      setJump(null);
    });
    return () => window.cancelAnimationFrame(frame);
  }, [history, jump]);

  const toggleExpanded = useCallback((matchId: string) => {
    setExpandedMatchId((current) => current === matchId ? null : matchId);
  }, []);

  return {
    page,
    queue,
    role,
    sort,
    championFilter,
    championHint,
    history,
    historyBusy,
    historyError,
    visibleMatches,
    queueOptions,
    championOptions,
    expandedMatchId,
    details,
    detailBusy,
    detailFailed,
    retryDetail: loadDetail,
    toggleExpanded,
    retryHistory: () => setRetry(value => value + 1),
    setRole: (value: string) => { setRole(value); setPage(1); },
    openMatch: (matchId: string, targetPage: number) => {
      setRole("ALL");
      setQueue("ALL");
      setSort("DATE_DESC");
      setChampionFilter("");
      setPage(targetPage);
      setExpandedMatchId(matchId);
      setJump(matchId);
    },
    resetFilters: () => {
      setRole("ALL");
      setQueue("ALL");
      setSort("DATE_DESC");
      setChampionFilter("");
      setPage(1);
    },
    setQueue: (value: string) => { setQueue(value); setPage(1); },
    setChampionFilter: (value: string) => { setChampionFilter(value); setPage(1); },
    setSort: (value: MatchSortOption) => { setSort(value); setPage(1); },
    setPage
  };
}
