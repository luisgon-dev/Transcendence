"use client";

import type { PointerEvent } from "react";

// Overlay a chart in a relative container with a visible focus-within outline.
// Pointer positions follow the plotted x coordinates. Keyboard steps always
// advance one recorded point, even across gaps in elapsed time.
export function ChartScrubber({
  points, selected, onSelect, label, valueText
}: {
  points: readonly { x: number }[];
  selected: number;
  onSelect: (index: number) => void;
  label: string;
  valueText: string;
}) {
  function seek(event: PointerEvent<HTMLInputElement>) {
    const rect = event.currentTarget.getBoundingClientRect();
    const fraction = (event.clientX - rect.left) / rect.width;
    onSelect(points.reduce((best, p, i) =>
      Math.abs(p.x - fraction) < Math.abs(points[best].x - fraction) ? i : best, 0));
  }

  return (
    <input type="range" min={0} max={points.length - 1} value={selected}
      aria-label={label} aria-valuetext={valueText}
      onChange={e => onSelect(Number(e.target.value))}
      onPointerDown={e => {
        e.preventDefault();
        e.currentTarget.focus({ preventScroll: true });
        e.currentTarget.setPointerCapture(e.pointerId);
        seek(e);
      }}
      onPointerMove={e => { if (e.pointerType === "mouse" || e.currentTarget.hasPointerCapture(e.pointerId)) seek(e); }}
      className="absolute inset-0 size-full cursor-crosshair touch-pan-y opacity-0" />
  );
}
