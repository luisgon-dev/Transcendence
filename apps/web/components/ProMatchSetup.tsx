"use client";

import Image from "next/image";
import Link from "next/link";
import { useId, useState } from "react";

import type { components } from "@transcendence/api-client";
import { pointPathText, SkillPointPath } from "@/components/SkillPointPath";
import { CopySetup } from "@/components/CopySetup";
import { buttonClassName } from "@/components/ui/buttonStyles";
import { cn } from "@/lib/cn";

type Selection = { name: string; icon?: string };
export type ProLoadoutSection = { label: string; choices: Selection[] };

export function ProMatchSetup({
  player, title, date, sections, skills, pointPath, reviewHref
}: {
  player: string;
  title: string;
  date: string | null;
  sections: ProLoadoutSection[];
  skills: string[];
  pointPath?: components["schemas"]["SkillPointPathDto"] | null;
  reviewHref: string | null;
}) {
  const [open, setOpen] = useState(false);
  const id = useId();
  const recorded = sections.filter((section) => section.choices.length);
  const text = [
    title, date,
    ...recorded.map(({ label, choices }) => `${label} · ${choices.map((choice) => choice.name).join(" → ")}`),
    ...skills,
    pointPathText(pointPath, true)
  ].filter(Boolean).join("\n");

  return (
    <>
      <button
        type="button"
        className="type-ui inline-flex min-h-11 min-w-11 items-center justify-center gap-1.5 self-center rounded-control px-1 text-fg hover:bg-surface-2 focus-visible:ring-2 focus-visible:ring-primary"
        aria-expanded={open}
        aria-controls={id}
        aria-label={`Build for ${player}${date ? ` on ${date}` : ""}`}
        onClick={() => setOpen(!open)}
      >
        <span className="hidden xl:inline">Build</span>
        <svg aria-hidden="true" viewBox="0 0 16 16" className={cn("size-4", open && "rotate-180")}>
          <path d="m3 6 5 5 5-5" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
        </svg>
      </button>
      <div id={id} hidden={!open} className="col-span-full min-w-0">
        {open ? (
          <div className="grid gap-4 border-t border-border/60 py-3">
            <header className="flex flex-wrap items-center justify-between gap-2">
              <div>
                <h3 className="type-ui font-semibold text-fg">{title}</h3>
                {date ? <p className="type-caption text-muted">{date}</p> : null}
              </div>
              <div className="flex flex-wrap items-center gap-2">
                {reviewHref ? (
                  <Link href={reviewHref} prefetch={false} className={buttonClassName({ variant: "outline", size: "sm" })}>
                    Match review
                  </Link>
                ) : null}
                {recorded.length || skills.length ? <CopySetup text={text} /> : null}
              </div>
            </header>
            {recorded.length ? (
              <dl className="grid grid-cols-2 gap-x-3 gap-y-4 md:grid-cols-3 xl:grid-cols-5">
                {recorded.map(({ label, choices }) => (
                  <div key={label}>
                    <dt className="type-caption font-semibold text-muted">{label}</dt>
                    <dd>
                      <ol className="mt-2 grid gap-1.5">
                        {choices.map(({ name, icon }, index) => (
                          <li key={index} className="flex items-center gap-1.5 text-sm text-fg">
                            {icon ? <Image src={icon} alt="" width={24} height={24} className="size-6 shrink-0 rounded-md" /> : null}
                            <span className="wrap-anywhere">{name}</span>
                          </li>
                        ))}
                      </ol>
                    </dd>
                  </div>
                ))}
              </dl>
            ) : (
              <p className="type-ui text-muted">Items, runes and spells weren’t recorded for this game.</p>
            )}
            {skills.length ? (
              <div className="type-ui flex flex-wrap gap-x-6 gap-y-1 text-fg">
                {skills.map((line) => <span key={line}>{line}</span>)}
              </div>
            ) : null}
            <SkillPointPath path={pointPath} single />
          </div>
        ) : null}
      </div>
    </>
  );
}
