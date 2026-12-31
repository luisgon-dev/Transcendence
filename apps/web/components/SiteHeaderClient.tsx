"use client";

import Link from "next/link";
import { usePathname } from "next/navigation";
import { Popover } from "radix-ui";
import { useState } from "react";

import { BrandMark } from "@/components/BrandMark";
import { GlobalSearchLauncher } from "@/components/GlobalSearchLauncher";
import { ThemeToggle } from "@/components/ui/ThemeToggle";
import { ChevronRightIcon } from "@/components/ui/icons";
import { cn } from "@/lib/cn";

type NavLink = { href: string; label: string; primary?: boolean; requiresBuildLab?: boolean };

// Build Lab ships behind a flag; the item/rune library is unconditional, so navigation never loses
// a surface when the flag is off.
const NAV_LINKS: NavLink[] = [
  { href: "/lol/tierlist", label: "Tier List", primary: true },
  { href: "/lol/champions", label: "Champions", primary: true },
  { href: "/lol/leaderboards", label: "Leaderboards", primary: true },
  { href: "/lol/draft", label: "Draft Lab", primary: true },
  { href: "/account/favorites", label: "Favorites" },
  { href: "/lol/builds", label: "Build Lab", requiresBuildLab: true },
  { href: "/lol/duos", label: "Duo rankings" },
  { href: "/lol/research", label: "Patch Research" },
  { href: "/lol/items", label: "Items" },
  { href: "/lol/runes", label: "Runes" },
  { href: "/lol/pro-builds", label: "Pro Solo Queue" },
  { href: "/lol/live", label: "Live game" },
  { href: "/lol/multi-search", label: "Lobby search" },
  { href: "/about", label: "About the data" }
];

function navLinkClass(isActive: boolean): string {
  return cn(
    "type-ui relative inline-flex min-h-11 items-center whitespace-nowrap rounded-md px-2 py-2 transition-colors duration-150 ease-[cubic-bezier(0.25,1,0.5,1)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/30 focus-visible:ring-offset-2 focus-visible:ring-offset-bg sm:px-2.5",
    isActive ? "font-semibold text-fg" : "text-muted hover:text-fg",
    isActive &&
      "after:absolute after:inset-x-2 after:bottom-0 after:h-0.5 after:rounded-full after:bg-primary"
  );
}

export function SiteHeaderClient({
  children,
  patch,
  buildLabEnabled = false
}: {
  children: React.ReactNode;
  patch?: string | null;
  buildLabEnabled?: boolean;
}) {
  const pathname = usePathname();
  const [open, setOpen] = useState(false);
  const links = NAV_LINKS.filter((link) => buildLabEnabled || !link.requiresBuildLab);
  const current = links.find(({ href }) => pathname === href || pathname?.startsWith(`${href}/`));
  function navLink(link: NavLink, inPanel = false) {
    const active = current === link;
    return (
      <Link
        key={link.href}
        href={link.href}
        aria-current={active ? "page" : undefined}
        onClick={() => setOpen(false)}
        className={cn(navLinkClass(active), inPanel && "w-full", inPanel && link.primary && "lg:hidden")}
      >
        {link.label}
      </Link>
    );
  }

  return (
    <header className="sticky top-0 z-40 border-b border-border/55 bg-bg/88 backdrop-blur-md">
      <div className="mx-auto flex w-full max-w-[1440px] items-center gap-1 px-3 py-2 sm:gap-2 sm:px-6 sm:py-3 xl:gap-4">
        <Link
          href="/"
          className="group -ml-1 mr-auto inline-flex min-h-11 min-w-0 items-center gap-2 rounded-md px-1 py-1 touch-manipulation focus-visible:ring-2 focus-visible:ring-primary sm:gap-3"
        >
          <BrandMark className="h-9 w-9 shrink-0 transition group-hover:scale-105" />
          <div className="sr-only min-w-0 gap-0.5 min-[360px]:not-sr-only min-[360px]:grid">
            <span className="type-wordmark truncate text-fg">Transcendence</span>{" "}
            <span className="type-overline sr-only items-center gap-2 text-muted sm:not-sr-only sm:inline-flex">
              <span className="sr-only xl:not-sr-only">League of Legends</span>{" "}
              {patch ? <span className="type-tabular text-fg/70">Patch {patch}</span> : null}
            </span>
          </div>
          <span className="sr-only">home</span>
        </Link>

        <nav aria-label="Primary" className="hidden shrink-0 items-center lg:flex">
          {links.filter(link => link.primary).map(link => navLink(link))}
        </nav>

        <div className="flex shrink-0 items-center gap-1 sm:gap-2">
          <GlobalSearchLauncher
            variant="header"
            size="sm"
            className="w-11 px-0 xl:w-auto xl:px-3"
          />
          <ThemeToggle />
        </div>

        <Popover.Root open={open} onOpenChange={setOpen}>
          <Popover.Trigger className={cn(navLinkClass(Boolean(current && !current.primary)), "group shrink-0 gap-1")}>
            <span className="lg:hidden">Menu</span>
            <span className="hidden lg:inline">More</span>
            <ChevronRightIcon className="size-4 rotate-90 group-data-[state=open]:-rotate-90" />
          </Popover.Trigger>
          <Popover.Portal>
            <Popover.Content
              aria-label="Site menu"
              align="end"
              sideOffset={8}
              collisionPadding={12}
              className="z-50 max-h-[var(--radix-popover-content-available-height)] w-[min(24rem,calc(100vw-24px))] overflow-y-auto rounded-card border border-border bg-surface p-2 shadow-overlay"
            >
              <nav aria-label="All tools" className="grid grid-cols-1 min-[360px]:grid-cols-2">
                {links.map(link => navLink(link, true))}
              </nav>
              <div className="mt-2 border-t border-border px-1 pt-2 lg:hidden" onClickCapture={event => {
                if ((event.target as Element).closest("a")) setOpen(false);
              }}>
                {children}
              </div>
            </Popover.Content>
          </Popover.Portal>
        </Popover.Root>
        <div className="hidden shrink-0 lg:block">{children}</div>
      </div>
    </header>
  );
}
