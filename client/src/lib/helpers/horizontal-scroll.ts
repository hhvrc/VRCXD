// A row that scrolls sideways: the mouse wheel moves it left and right, and its edges fade where
// more is hidden. Upstream gives the game log sessions' filter row this (abf9e821, GameLogSessions'
// onFilterWheel and filterFadeStyle) and Explore Instances' shelf tabs (355fd3c2, onShelfWheel and
// shelfFadeStyle); here both rows share one action.

export type ScrollEdges = { left: boolean; right: boolean };

/** Whether more of the row is hidden to the left and to the right; the pixel of slack is upstream's. */
export function scrollEdges(scrollLeft: number, clientWidth: number, scrollWidth: number): ScrollEdges {
	return { left: scrollLeft > 0, right: scrollLeft + clientWidth < scrollWidth - 1 };
}

/** The mask that fades an edge with more beyond it over 2rem, or null when nothing is hidden. */
export function fadeMask(edges: ScrollEdges): string | null {
	if (!edges.left && !edges.right) return null;
	const left = edges.left ? 'transparent, black 2rem' : 'black';
	const right = edges.right ? 'black calc(100% - 2rem), transparent' : 'black';
	return `linear-gradient(to right, ${left}, ${right})`;
}

/**
 * How far a wheel turn moves the row, or null to leave it to the page: a row that does not
 * overflow, and a sideways gesture (a trackpad's), scroll as they would anyway.
 */
export function wheelScroll(deltaX: number, deltaY: number, clientWidth: number, scrollWidth: number): number | null {
	if (scrollWidth <= clientWidth || Math.abs(deltaX) > Math.abs(deltaY)) return null;
	return deltaY;
}

/** Upstream's scrollShelves step: most of a row's width, so one item stays in view. */
export const pageStep = (clientWidth: number, direction: 1 | -1) => direction * clientWidth * 0.8;

/** The Svelte action. `onedges` hears every change of which edges have more beyond them. */
export function horizontalScroll(node: HTMLElement, onedges?: (edges: ScrollEdges) => void) {
	let callback = onedges;
	let last = '';
	function update() {
		const edges = scrollEdges(node.scrollLeft, node.clientWidth, node.scrollWidth);
		const key = `${edges.left}:${edges.right}`;
		if (key === last) return;
		last = key;
		const mask = fadeMask(edges) ?? '';
		node.style.maskImage = mask;
		node.style.setProperty('-webkit-mask-image', mask);
		callback?.(edges);
	}
	function onWheel(event: WheelEvent) {
		const delta = wheelScroll(event.deltaX, event.deltaY, node.clientWidth, node.scrollWidth);
		if (delta === null) return;
		event.preventDefault();
		node.scrollLeft += delta;
	}
	node.addEventListener('wheel', onWheel, { passive: false });
	node.addEventListener('scroll', update, { passive: true });
	// The row's width changes with the window; what it holds changes when shelves or filters come.
	const resize = new ResizeObserver(update);
	resize.observe(node);
	const mutation = new MutationObserver(update);
	mutation.observe(node, { childList: true, subtree: true, characterData: true });
	update();
	return {
		update(next?: (edges: ScrollEdges) => void) {
			callback = next;
			last = '';
			update();
		},
		destroy() {
			node.removeEventListener('wheel', onWheel);
			node.removeEventListener('scroll', update);
			resize.disconnect();
			mutation.disconnect();
		}
	};
}
