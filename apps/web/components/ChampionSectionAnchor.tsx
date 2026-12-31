"use client";

import { useEffect } from "react";

// The Next.js route shell can arrive before any of its hash targets. Resolve
// the initial jump once the champion sections above the target have streamed.
export function ChampionSectionAnchor() {
  useEffect(() => {
    const target = window.location.hash.slice(1);
    if (!["builds", "matchups", "synergies"].includes(target)) return;
    const frame = requestAnimationFrame(() => {
      if (window.location.hash === `#${target}` && window.scrollY === 0) {
        document.getElementById(target)?.scrollIntoView({ block: "start" });
      }
    });
    return () => cancelAnimationFrame(frame);
  }, []);
  return null;
}
