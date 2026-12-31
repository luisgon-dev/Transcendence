"use client";

import Link from "next/link";

import { cn } from "@/lib/cn";
import { roleDisplayLabel } from "@/lib/roles";
import { LinkPendingDot } from "@/components/ui/LinkPendingDot";

import { LaneIcon } from "./ui/LaneIcon";

/**
 * The prominent lane selector for the tier list — official LoL position icons
 * over accent-underline tabs, URL-driven (sets `?role=`). Sits directly above the
 * champion table so the chosen lane reads right onto the rows it filters.
 */
export function LaneTabs({
  roles,
  activeRole,
  baseHref,
  extraParams,
  className
}: {
  roles: readonly string[];
  activeRole: string;
  baseHref: string;
  extraParams?: Record<string, string>;
  className?: string;
}) {
  function buildHref(role: string) {
    const params = new URLSearchParams();
    if (role.toUpperCase() !== "ALL") params.set("role", role);
    if (extraParams) {
      for (const [key, value] of Object.entries(extraParams)) {
        if (value) params.set(key, value);
      }
    }
    const qs = params.toString();
    return qs ? `${baseHref}?${qs}` : baseHref;
  }

  return (
    <nav aria-label="Lane" className={cn("grid grid-cols-6 sm:flex sm:flex-wrap sm:gap-1", className)}>
      {roles.map((role) => {
        const active = role.toUpperCase() === activeRole.toUpperCase();
        return (
          <Link
            key={role}
            href={buildHref(role)}
            aria-label={roleDisplayLabel(role)}
            data-active={active}
            aria-current={active ? "page" : undefined}
            className={cn(
              "group relative inline-flex min-h-12 flex-col items-center justify-center gap-1 py-1 sm:min-h-11 sm:flex-row sm:gap-2 sm:px-3 sm:py-2 text-muted transition-colors duration-200 ease-[cubic-bezier(0.25,1,0.5,1)] hover:text-fg",
              "after:absolute after:inset-x-2 after:bottom-0 after:h-0.5 after:origin-center after:scale-x-0 after:rounded-full after:bg-primary after:transition-transform after:duration-200 after:[transition-timing-function:var(--ease-out-quart)] motion-reduce:after:transition-none",
              active && "text-primary after:scale-x-100"
            )}
          >
            <LaneIcon
              role={role}
              className="h-[18px] w-[18px] shrink-0 opacity-80 transition-opacity group-hover:opacity-100"
            />
            <span className="inline-flex items-center text-xs font-medium sm:gap-1.5 sm:text-sm">
              {role === "UTILITY" || role === "JUNGLE" ? (
                <>
                  <span className="sm:hidden">{role === "UTILITY" ? "Sup" : "Jg"}</span>
                  <span className="hidden sm:inline">{roleDisplayLabel(role)}</span>
                </>
              ) : roleDisplayLabel(role)}
              <LinkPendingDot />
            </span>
          </Link>
        );
      })}
    </nav>
  );
}
