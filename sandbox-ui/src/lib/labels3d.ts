export interface LabelSpot { x: number; y: number; z: number }

/**
 * Simple collision avoidance for 3D labels: a label whose anchor is close to one already placed (labels are
 * about 2 units wide and 0.5 tall on screen) is lifted in steps until it clears every placed label.
 * Mutates `placed` (adds the result) and returns the adjusted spot.
 */
export function placeLabel(placed: LabelSpot[], at: LabelSpot, opts = { dx: 2.2, dz: 1.0, dy: 0.5, step: 0.55 }): LabelSpot {
  const spot = { ...at }
  const clash = () => placed.some((p) => Math.abs(p.x - spot.x) < opts.dx && Math.abs(p.z - spot.z) < opts.dz && Math.abs(p.y - spot.y) < opts.dy)
  for (let i = 0; i < 12 && clash(); i++) spot.y += opts.step
  placed.push(spot)
  return spot
}

/** A label's box on screen, in CSS pixels: top-left corner and size. */
export interface ScreenBox { x: number; y: number; w: number; h: number }

const overlaps = (a: ScreenBox, b: ScreenBox, gap: number) =>
  a.x < b.x + b.w + gap && b.x < a.x + a.w + gap && a.y < b.y + b.h + gap && b.y < a.y + a.h + gap

/**
 * Screen-space label layout: keeps every label inside the viewport (with a margin) and moves overlapping labels
 * up or down, the smallest distance that clears every label already placed. Labels are placed top to bottom, so
 * the result is stable as the camera moves. Returns the new top-left of each box, in input order.
 */
export function layoutLabels(boxes: ScreenBox[], view: { width: number; height: number }, opts: { margin?: number; gap?: number } = {}): { x: number; y: number }[] {
  const margin = opts.margin ?? 6
  const gap = opts.gap ?? 2
  const clamp = (v: number, lo: number, hi: number) => (hi < lo ? lo : Math.min(hi, Math.max(lo, v)))
  const fitX = (b: ScreenBox) => clamp(b.x, margin, view.width - margin - b.w)
  const fitY = (y: number, h: number) => clamp(y, margin, view.height - margin - h)
  const out: { x: number; y: number }[] = boxes.map((b) => ({ x: fitX(b), y: fitY(b.y, b.h) }))
  const order = boxes.map((_, i) => i).sort((a, b) => out[a].y - out[b].y || out[a].x - out[b].x)
  const placed: ScreenBox[] = []
  for (const i of order) {
    const b = boxes[i]
    const want = out[i]
    const at = (y: number): ScreenBox => ({ x: want.x, y, w: b.w, h: b.h })
    const free = (y: number) => !placed.some((p) => overlaps(at(y), p, gap))
    let y = want.y
    if (!free(y)) {
      // Candidate spots: just above or just below each label in the same columns, kept inside the viewport.
      const cands = placed
        .filter((p) => want.x < p.x + p.w + gap && p.x < want.x + b.w + gap)
        .flatMap((p) => [p.y - b.h - gap - 0.01, p.y + p.h + gap + 0.01])
        .filter((c) => c >= margin - 0.5 && c + b.h <= view.height - margin + 0.5)
        .sort((a, c) => Math.abs(a - want.y) - Math.abs(c - want.y))
      y = cands.find(free) ?? y
    }
    out[i] = { x: want.x, y }
    placed.push(at(y))
  }
  return out
}
