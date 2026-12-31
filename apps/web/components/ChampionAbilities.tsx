"use client";

import Image from "next/image";
import { Popover } from "radix-ui";
import { useState } from "react";

import type { Ability, ChampionKit } from "@/lib/championAbilities";

function AbilityButton({ ability, version }: { ability: Ability; version: string }) {
  const [failed, setFailed] = useState(false);
  const { slot, name, icon, description, cooldown } = ability;
  const key = slot === "P" ? "Passive" : slot;
  return (
    <Popover.Root>
      <Popover.Trigger
        type="button"
        aria-label={`${key} · ${name}`}
        className="relative grid size-11 shrink-0 place-items-center rounded-control border border-border bg-surface-2 font-semibold shadow-sm hover:border-fg focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-fg data-[state=open]:ring-2 data-[state=open]:ring-fg"
      >
        {icon && !failed ? (
          <>
            <Image src={icon} alt="" width={42} height={42}
              className="size-full rounded-[inherit] object-cover" onError={() => setFailed(true)} />
            <span aria-hidden="true" className="absolute bottom-0 right-0 grid size-4 place-items-center rounded-br-[inherit] rounded-tl bg-black/90 text-[11px] leading-none text-white">{slot}</span>
          </>
        ) : <span aria-hidden="true">{slot}</span>}
      </Popover.Trigger>
      <Popover.Portal>
        <Popover.Content
          aria-label={name}
          sideOffset={10}
          collisionPadding={12}
          className="z-50 max-h-[var(--radix-popover-content-available-height)] w-[min(22rem,calc(100vw-24px))] overflow-y-auto rounded-card border border-border bg-surface p-4 shadow-overlay"
        >
          <div className="flex items-start justify-between gap-3">
            <div>
              <p className="type-overline text-muted">{key === "Passive" ? key : `${key} ability`}</p>
              <h2 className="mt-1 text-base font-bold leading-snug">{name}</h2>
            </div>
            <Popover.Close type="button" aria-label="Close ability details"
              className="-mr-2 -mt-2 grid size-11 shrink-0 place-items-center rounded-control text-muted hover:bg-surface-2 hover:text-fg">
              <svg aria-hidden="true" width="18" height="18" viewBox="0 0 24 24" stroke="currentColor" strokeWidth="2" fill="none"><path d="m6 6 12 12M6 18 18 6" /></svg>
            </Popover.Close>
          </div>
          <p className="mt-2 text-sm leading-relaxed">{description}</p>
          {cooldown && (
            <p className="mt-3 text-sm font-semibold tabular-nums">
              <span className="mr-2 font-normal text-muted">Base cooldown</span>{cooldown}
            </p>
          )}
          <p className="mt-3 border-t border-border pt-2 text-xs text-muted">Base kit · Data Dragon {version}</p>
        </Popover.Content>
      </Popover.Portal>
    </Popover.Root>
  );
}

export function ChampionAbilities({ kit }: { kit: ChampionKit }) {
  return (
    <div role="group" aria-label="Champion abilities" className="flex flex-wrap items-center gap-1.5 sm:gap-2">
      {kit.abilities.map(ability => <AbilityButton key={ability.slot} ability={ability} version={kit.version} />)}
    </div>
  );
}
