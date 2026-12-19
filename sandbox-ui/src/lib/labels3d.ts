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
