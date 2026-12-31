"use client";

import { Command } from "cmdk";
import Image from "next/image";
import { useRouter } from "next/navigation";
import { Dialog, VisuallyHidden } from "radix-ui";
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";

import { SearchIcon } from "@/components/ui/icons";
import { Select } from "@/components/ui/Select";
import { championCommands, type ChampionSearchItem } from "@/lib/championSearch";
import { savedPlayerPath, useDeviceFavorites } from "@/lib/deviceFavorites";
import { recordJourney } from "@/lib/journeyMetrics";
import { GLOBAL_SEARCH_OPEN_EVENT, isGlobalSearchShortcut } from "@/lib/globalSearch";
import { buildLolPublicSummonerSearchPath } from "@/lib/lolPublicApi";
import { LOL_REGION_OPTIONS } from "@/lib/lolRegions";
import { encodeRiotIdPath, parseRiotIdInput } from "@/lib/riotid";
import { searchMatchScore } from "@/lib/searchNormalization";
import { championIconUrl } from "@/lib/staticData";

type ChampionsResponse = {
  version: string;
  champions: Record<string, { id: string; name: string }>;
};

type SummonerSearchItem = {
  platformRegion: string;
  region: string;
  gameName: string;
  tagLine: string;
  profileIconId: number;
};

type SummonerSearchResponse = {
  items: SummonerSearchItem[];
};

type NavigationItem = {
  label: string;
  detail: string;
  href: string;
  keywords: string;
  requiresBuildLab?: boolean;
};

const NAVIGATION_ITEMS: readonly NavigationItem[] = [
  {
    label: "Tier List",
    detail: "Champion rankings",
    href: "/lol/tierlist",
    keywords: "tiers rankings"
  },
  {
    label: "Duo rankings",
    detail: "Compare Bot + Support and lane + Jungle pairs",
    href: "/lol/duos",
    keywords: "duos synergy partners lane pairs"
  },
  {
    label: "Favorites",
    detail: "Saved players on this device or account",
    href: "/account/favorites",
    keywords: "bookmarks saved players favourites"
  },
  {
    label: "Leaderboards",
    detail: "Regional and champion rankings",
    href: "/lol/leaderboards",
    keywords: "rank ladder"
  },
  {
    label: "Champions",
    detail: "Find a champion’s builds and matchups",
    href: "/lol/champions",
    keywords: "champion analytics"
  },
  {
    label: "Build Lab",
    detail: "Compare items, runes, and spells",
    href: "/lol/builds",
    keywords: "items runes spells builds wpa lab",
    requiresBuildLab: true
  },
  {
    label: "Draft Lab",
    detail: "Compare picks, teams, and your champion pool",
    href: "/lol/draft",
    keywords: "draft champion select team composition pool synergy"
  },
  {
    label: "Patch Research",
    detail: "Explore champion, matchup, and item trends across patches",
    href: "/lol/research",
    keywords: "historical data analytics patch history trends"
  },
  {
    label: "Items",
    detail: "Item usage and win rates",
    href: "/lol/items",
    keywords: "items runes builds atlas library"
  },
  {
    label: "Runes",
    detail: "Rune usage and win rates",
    href: "/lol/runes",
    keywords: "runes keystone shards library"
  },
  {
    label: "Live Game",
    detail: "Scout both teams in an active match",
    href: "/lol/live",
    keywords: "spectator current match"
  },
  {
    label: "Pro Solo Queue",
    detail: "See what pros build in ranked",
    href: "/lol/pro-builds",
    keywords: "pros pro builds"
  },
  {
    label: "Lobby search",
    detail: "Compare up to five players",
    href: "/lol/multi-search",
    keywords: "multi search scout team"
  }
];

const RESULT_ITEM_CLASS =
  "group flex min-h-12 cursor-pointer items-center gap-3 rounded-lg px-3 py-2 text-left text-fg/82 outline-none transition-colors data-[selected=true]:bg-primary/12 data-[selected=true]:text-fg";

function useDebouncedValue<T>(value: T, delayMs: number) {
  const [debounced, setDebounced] = useState(value);

  useEffect(() => {
    const timeoutId = window.setTimeout(() => setDebounced(value), delayMs);
    return () => window.clearTimeout(timeoutId);
  }, [delayMs, value]);

  return debounced;
}

function profileIconSrc(version: string, profileIconId: number) {
  return `https://ddragon.leagueoflegends.com/cdn/${version}/img/profileicon/${profileIconId}.png`;
}

function resultValue(kind: string, id: string | number) {
  return `${kind}:${id}`;
}

function ResultGroup({
  heading,
  children
}: {
  heading: string;
  children: React.ReactNode;
}) {
  return (
    <Command.Group
      heading={heading}
      className="px-2 py-1.5 text-xs text-muted [&_[cmdk-group-heading]]:px-2 [&_[cmdk-group-heading]]:py-2 [&_[cmdk-group-heading]]:font-medium [&_[cmdk-group-heading]]:uppercase [&_[cmdk-group-heading]]:tracking-[0.12em]"
    >
      {children}
    </Command.Group>
  );
}

export function GlobalCommandPalette({ buildLabEnabled = false, onReady }: { buildLabEnabled?: boolean; onReady?: () => void }) {
  const router = useRouter();
  const inputRef = useRef<HTMLInputElement | null>(null);
  const lastFocusedRef = useRef<HTMLElement | null>(null);
  const suggestionCacheRef = useRef<Map<string, SummonerSearchItem[]>>(new Map());
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [region, setRegion] = useState("na");
  const [selectedValue, setSelectedValue] = useState("");
  const [champions, setChampions] = useState<ChampionSearchItem[]>([]);
  const [ddragonVersion, setDdragonVersion] = useState<string | null>(null);
  const [championsLoaded, setChampionsLoaded] = useState(false);
  const [summonerResults, setSummonerResults] = useState<SummonerSearchItem[]>([]);
  const [summonerLoading, setSummonerLoading] = useState(false);

  const trimmedQuery = query.trim();
  const devicePlayers = useDeviceFavorites();
  const deviceShortcuts = trimmedQuery ? [] : devicePlayers.slice(0, 3);
  const debouncedQuery = useDebouncedValue(trimmedQuery, 150);
  const parsedRiotId = parseRiotIdInput(trimmedQuery);
  const championResults = useMemo(
    () => championCommands(champions, trimmedQuery, buildLabEnabled),
    [buildLabEnabled, champions, trimmedQuery]
  );
  const lookupPlayer = trimmedQuery.length >= 2 && !parsedRiotId &&
    (!championResults[0] || championResults[0].action === "overview");

  useEffect(() => {
    function openPalette() {
      lastFocusedRef.current = document.activeElement as HTMLElement | null;
      setOpen(true);
    }

    function onKeyDown(event: KeyboardEvent) {
      if (isGlobalSearchShortcut(event)) {
        event.preventDefault();
        openPalette();
      }
    }

    window.addEventListener("keydown", onKeyDown);
    window.addEventListener(GLOBAL_SEARCH_OPEN_EVENT, openPalette);
    onReady?.();
    return () => {
      window.removeEventListener("keydown", onKeyDown);
      window.removeEventListener(GLOBAL_SEARCH_OPEN_EVENT, openPalette);
    };
  }, [onReady]);

  useEffect(() => {
    if (!open) return;
    const rafId = window.requestAnimationFrame(() => inputRef.current?.focus());
    return () => window.cancelAnimationFrame(rafId);
  }, [open]);

  useEffect(() => {
    if (!open || championsLoaded) return;

    let active = true;
    void fetch("/api/static/champions", { cache: "force-cache" })
      .then(async (response) => {
        if (!response.ok) throw new Error("Failed to load champions.");
        const payload = (await response.json()) as ChampionsResponse;
        if (!active) return;

        setDdragonVersion(payload.version);
        setChampions(
          Object.entries(payload.champions)
            .map(([championId, champion]) => ({
              championId: Number(championId),
              name: champion.name,
              slug: champion.id
            }))
            .filter((champion) => Number.isFinite(champion.championId))
            .sort((a, b) => a.name.localeCompare(b.name))
        );
      })
      .catch(() => undefined)
      .finally(() => {
        if (active) setChampionsLoaded(true);
      });

    return () => {
      active = false;
    };
  }, [championsLoaded, open]);

  useEffect(() => {
    if (!open || !lookupPlayer || trimmedQuery !== debouncedQuery) {
      setSummonerResults([]);
      setSummonerLoading(false);
      return;
    }

    const cacheKey = `${region}|${trimmedQuery.toLocaleLowerCase()}`;
    const cached = suggestionCacheRef.current.get(cacheKey);
    if (cached) {
      setSummonerResults(cached);
      setSummonerLoading(false);
      return;
    }

    const abortController = new AbortController();
    setSummonerLoading(true);
    void fetch(buildLolPublicSummonerSearchPath(region, trimmedQuery, 6), {
      cache: "no-store",
      signal: abortController.signal
    })
      .then(async (response) => {
        if (!response.ok) throw new Error("Summoner search failed.");
        const payload = (await response.json()) as SummonerSearchResponse;
        if (abortController.signal.aborted) return;
        const items = Array.isArray(payload.items) ? payload.items : [];
        setSummonerResults(items);
        suggestionCacheRef.current.set(cacheKey, items);
        if (suggestionCacheRef.current.size > 60) {
          const oldestKey = suggestionCacheRef.current.keys().next().value as string | undefined;
          if (oldestKey) suggestionCacheRef.current.delete(oldestKey);
        }
      })
      .catch(() => {
        if (!abortController.signal.aborted) setSummonerResults([]);
      })
      .finally(() => {
        if (!abortController.signal.aborted) setSummonerLoading(false);
      });

    return () => abortController.abort();
  }, [debouncedQuery, lookupPlayer, open, region, trimmedQuery]);

  const navigationResults = useMemo(() => {
    const navigationItems = buildLabEnabled
      ? NAVIGATION_ITEMS
      : NAVIGATION_ITEMS.filter((item) => !item.requiresBuildLab);
    if (!trimmedQuery) return navigationItems;
    return navigationItems.map((item) => ({
      item,
      score: searchMatchScore(`${item.label} ${item.keywords}`, trimmedQuery)
    }))
      .filter((result) => result.score != null)
      .sort((a, b) => a.score! - b.score! || a.item.label.localeCompare(b.item.label))
      .map((result) => result.item);
  }, [buildLabEnabled, trimmedQuery]);

  const directPlayerPath = parsedRiotId
    ? `/lol/summoners/${region}/${encodeRiotIdPath(parsedRiotId)}`
    : null;
  const directPlayerValue = parsedRiotId
    ? resultValue("direct-player", `${parsedRiotId.gameName}-${parsedRiotId.tagLine}-${region}`)
    : null;

  const firstPlayer = summonerResults[0];
  const preferredValue = directPlayerValue ?? (
    deviceShortcuts[0] ? resultValue("device", savedPlayerPath(deviceShortcuts[0])) :
    championResults[0] ? resultValue("champion", championResults[0].href) :
    navigationResults[0] ? resultValue("navigation", navigationResults[0].href) :
    firstPlayer ? resultValue("player", `${firstPlayer.platformRegion}-${firstPlayer.gameName}-${firstPlayer.tagLine}`) :
    ""
  );

  // A late player response must not move the cursor away from a shortcut.
  useLayoutEffect(() => {
    if (open) setSelectedValue(preferredValue);
  }, [open, preferredValue, trimmedQuery]);

  const firstPath = directPlayerPath ?? championResults[0]?.href ?? navigationResults[0]?.href;
  useEffect(() => {
    if (!open || !firstPath || trimmedQuery.length < 2 || trimmedQuery !== debouncedQuery) return;
    router.prefetch(firstPath.split("#")[0]);
  }, [debouncedQuery, firstPath, open, router, trimmedQuery]);

  function navigate(path: string) {
    if (path.startsWith("/lol/summoners/")) recordJourney("lookup_started");
    setOpen(false);
    setQuery("");
    setSelectedValue("");
    router.push(path);
  }

  function renderChampionGroup() {
    if (championResults.length === 0) return null;
    const shortcuts = championResults.length > 1 && championResults[0].action === "overview" &&
      championResults[1].champion === championResults[0].champion;
    return (
      <ResultGroup heading="Champions">
        {!trimmedQuery ? (
          <p className="px-2 pb-2 text-sm text-muted">Try “Jinx counters” or {buildLabEnabled ? "“Jinx bot vs Cait”" : "“TF pro”"}</p>
        ) : null}
        {championResults.map(({ champion, href, label }, index) => (
          <Command.Item
            key={href}
            aria-label={shortcuts && index > 0 ? `${champion.name} ${label}` : undefined}
            value={resultValue("champion", href)}
            onSelect={() => navigate(href)}
            className={RESULT_ITEM_CLASS}
          >
            {shortcuts && index > 0 ? (
              <>
                <span aria-hidden="true" className="w-[34px] text-center text-muted">↳</span>
                <span className="text-sm font-medium">{label}</span>
              </>
            ) : (
              <>
                {ddragonVersion ? (
                  <Image
                    src={championIconUrl(ddragonVersion, champion.slug)}
                    alt=""
                    width={34}
                    height={34}
                    className="size-[34px] rounded-md"
                  />
                ) : (
                  <span className="size-[34px] rounded-md bg-surface-2" />
                )}
                <span className="min-w-0 flex-1 truncate text-sm font-medium">{champion.name}</span>{" "}
                <span className="max-w-[62%] text-right text-xs text-muted">{label}</span>
              </>
            )}
          </Command.Item>
        ))}
      </ResultGroup>
    );
  }

  function renderPlayerGroup() {
    if (!directPlayerPath && summonerResults.length === 0 && !summonerLoading) return null;
    return (
      <ResultGroup heading="Players">
        {directPlayerPath && parsedRiotId && directPlayerValue ? (
          <Command.Item
            value={directPlayerValue}
            onSelect={() => navigate(directPlayerPath)}
            className={RESULT_ITEM_CLASS}
          >
            <span className="flex size-[34px] items-center justify-center rounded-md bg-primary/12 font-semibold text-primary">
              #
            </span>
            <span className="min-w-0 flex-1 truncate font-medium">
              {parsedRiotId.gameName}
              <span className="text-muted">#{parsedRiotId.tagLine}</span>
            </span>
            <span className="text-xs uppercase text-muted">{region}</span>
          </Command.Item>
        ) : null}
        {summonerResults.map((summoner) => {
          const path = `/lol/summoners/${summoner.region}/${encodeRiotIdPath(summoner)}`;
          const value = resultValue(
            "player",
            `${summoner.platformRegion}-${summoner.gameName}-${summoner.tagLine}`
          );
          return (
            <Command.Item
              key={value}
              value={value}
              onSelect={() => navigate(path)}
              className={RESULT_ITEM_CLASS}
            >
              {ddragonVersion ? (
                <Image
                  src={profileIconSrc(ddragonVersion, summoner.profileIconId)}
                  alt=""
                  width={34}
                  height={34}
                  className="size-[34px] rounded-md"
                />
              ) : (
                <span className="size-[34px] rounded-md bg-surface-2" />
              )}
              <span className="min-w-0 flex-1 truncate font-medium">
                {summoner.gameName}
                <span className="text-muted">#{summoner.tagLine}</span>
              </span>
              <span className="text-xs text-muted">{summoner.platformRegion}</span>
            </Command.Item>
          );
        })}
        {summonerLoading ? (
          <p className="px-3 py-2 text-sm text-muted">Searching players…</p>
        ) : null}
      </ResultGroup>
    );
  }

  function renderNavigationGroup() {
    if (navigationResults.length === 0) return null;
    return (
      <ResultGroup heading="Navigation">
        {navigationResults.map((item) => (
          <Command.Item
            key={item.href}
            value={resultValue("navigation", item.href)}
            onSelect={() => navigate(item.href)}
            className={RESULT_ITEM_CLASS}
          >
            <span className="flex size-[34px] items-center justify-center rounded-md bg-surface-2 text-muted">
              ↗
            </span>
            <span className="min-w-0 flex-1">
              <span className="block truncate font-medium">{item.label}</span>
              <span className="block truncate text-xs text-muted">{item.detail}</span>
            </span>
          </Command.Item>
        ))}
      </ResultGroup>
    );
  }

  const hasResults =
    championResults.length > 0 ||
    navigationResults.length > 0 ||
    summonerResults.length > 0 ||
    Boolean(directPlayerPath) ||
    summonerLoading || (lookupPlayer && debouncedQuery !== trimmedQuery);
  const championFirst = !parsedRiotId && championResults.length > 0;

  return (
    <Dialog.Root
      open={open}
      onOpenChange={(nextOpen) => {
        setOpen(nextOpen);
        if (!nextOpen) {
          setQuery("");
          setSelectedValue("");
        }
      }}
    >
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 z-50 bg-bg/76" />
        <Dialog.Content
          aria-label="Global search"
          aria-modal="true"
          aria-describedby={undefined}
          onOpenAutoFocus={(event) => {
            event.preventDefault();
            inputRef.current?.focus();
          }}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            lastFocusedRef.current?.focus?.();
          }}
          className="fixed left-1/2 top-3 z-50 w-[min(720px,calc(100vw-24px))] -translate-x-1/2 overflow-hidden rounded-2xl border border-border/75 bg-surface shadow-overlay focus:outline-none sm:top-[max(1rem,8dvh)]"
        >
          <VisuallyHidden.Root asChild>
            <Dialog.Title>Global search</Dialog.Title>
          </VisuallyHidden.Root>
          <Command
            label="Search champions, players, or pages"
            shouldFilter={false}
            value={selectedValue}
            onValueChange={setSelectedValue}
          >
            <div className="flex items-center gap-1 border-b border-border/55 p-2 sm:gap-2 sm:p-3">
              <SearchIcon className="ml-1 hidden size-5 shrink-0 text-muted sm:block" />
              <Command.Input
                ref={inputRef}
                value={query}
                onValueChange={setQuery}
                placeholder="Champion, Riot ID or page"
                aria-label="Search champions, players, or pages"
                className="h-11 min-w-0 flex-1 bg-transparent px-1 text-base text-fg outline-none placeholder:text-muted"
              />
              <Select
                value={region}
                onValueChange={setRegion}
                options={[...LOL_REGION_OPTIONS]}
                ariaLabel="Summoner region"
                className="h-11 w-20 shrink-0 sm:w-[106px]"
              />
              <Dialog.Close aria-label="Close search" className="inline-flex size-11 shrink-0 items-center justify-center rounded-md text-muted hover:bg-surface-2 hover:text-fg focus-visible:ring-2 focus-visible:ring-primary">
                <svg viewBox="0 0 24 24" className="size-5" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" aria-hidden="true">
                  <path d="m6 6 12 12M18 6 6 18" />
                </svg>
              </Dialog.Close>
            </div>

            <Command.List className="max-h-[min(35rem,calc(100dvh-6rem))] overflow-y-auto overscroll-contain py-1 sm:max-h-[min(35rem,calc(90dvh-8rem))]">
              {deviceShortcuts.length > 0 && (
                <ResultGroup heading="Saved on this device">
                  {deviceShortcuts.map(player => {
                    const path = savedPlayerPath(player);
                    return (
                      <Command.Item key={path} value={resultValue("device", path)}
                        onSelect={() => navigate(path)} className={RESULT_ITEM_CLASS}>
                        <span className="type-caption shrink-0 text-muted">{player.region.toUpperCase()}</span>
                        <span className="truncate font-medium">{player.gameName}#{player.tagLine}</span>
                      </Command.Item>
                    );
                  })}
                </ResultGroup>
              )}
              {!hasResults ? (
                <Command.Empty className="px-5 py-10 text-center text-sm text-muted">
                  No results. Try a champion, page, or Riot ID.
                </Command.Empty>
              ) : parsedRiotId ? (
                <>
                  {renderPlayerGroup()}
                  {renderChampionGroup()}
                  {renderNavigationGroup()}
                </>
              ) : championFirst ? (
                <>
                  {renderChampionGroup()}
                  {renderPlayerGroup()}
                  {renderNavigationGroup()}
                </>
              ) : (
                <>
                  {renderNavigationGroup()}
                  {renderPlayerGroup()}
                  {renderChampionGroup()}
                </>
              )}
            </Command.List>

            <div className="hidden items-center justify-between border-t border-border/50 px-4 py-2 text-xs text-muted sm:flex">
              <span>↑↓ Select</span>
              <span>Enter Open · Esc Close</span>
            </div>
          </Command>
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
