import type { RouteView } from './types';
type SearchRoute = Extract<RouteView, {kind: 'search' | 'search_more'}>;

export function searchKey(view: SearchRoute, resultOnly = false) {
  return JSON.stringify(view.kind === 'search_more' && !resultOnly
    ? [view.kind, view.source, view.keyword, view.section]
    : ['search', view.source, view.keyword]);
}

export function switchSearch(stack: RouteView[], source: SearchRoute['source']) {
  const current = stack[stack.length - 1];
  if (current?.kind !== 'search' || current.source === source) return stack;
  return [...stack.slice(0, -1), {...current, source}];
}
