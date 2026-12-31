"use client";

import { useEffect } from "react";

// The Next.js route shell can arrive before any of its hash targets. Resolve
// the initial jump once the champion sections above the target have streamed.
export function ChampionSectionAnchor() {
  useEffect(() => {
    const target = window.location.hash.slice(1);
    if (!["builds", "matchups", "synergies", "setup", "runes"].includes(target)) return;
    const frame = requestAnimationFrame(() => {
      const section = document.getElementById(target) ??
        (target === "runes" || target === "setup" ? document.getElementById("builds") : null);
      if (!section || window.location.hash !== `#${target}` || document.activeElement !== document.body) return;
      // An earlier native jump can leave a nonzero scroll position when a
      // recommendation inserts content above the target. Check the target itself.
      const top = section.getBoundingClientRect().top;
      if (top < 64 || top > window.innerHeight / 3) section.scrollIntoView({ block: "start" });
    });
    return () => cancelAnimationFrame(frame);
  }, []);
  return null;
}
