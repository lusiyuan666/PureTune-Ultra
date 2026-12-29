// Size against the content column, including when the sidebar is open.
export function albumColumns(width: number): number {
  return Math.max(1, Math.min(8, Math.floor((width + 20) / 180)));
}
export function albumMoved(x: number, y: number, clientX: number, clientY: number) {
  return Math.hypot(x - clientX, y - clientY) > 5;
}
