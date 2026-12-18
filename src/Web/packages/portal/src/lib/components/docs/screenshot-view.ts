export interface Size {
    width: number;
    height: number;
}

export interface Point {
    x: number;
    y: number;
}

/**
 * How the inspector shows a screenshot. `zoom` is a multiple of the screenshot's true size, the
 * size the screen showed it at; `x` and `y` move the screenshot's centre away from the stage's.
 */
export interface View {
    zoom: number;
    x: number;
    y: number;
}

export const MIN_ZOOM = 0.1;
export const MAX_ZOOM = 4;
export const ZOOM_STEP = 1.25;

/**
 * Which way each arrow key moves the screenshot, in pan steps. Kept out of the component: the
 * translation catalog extracts string literals from it, and a translated key name never matches.
 */
export const ARROW_PAN: Readonly<Record<string, Point>> = {
    ArrowLeft: { x: 1, y: 0 },
    ArrowRight: { x: -1, y: 0 },
    ArrowUp: { x: 0, y: 1 },
    ArrowDown: { x: 0, y: -1 },
};

/** Space kept clear around a screenshot that fits the stage, in CSS pixels. */
const FIT_MARGIN = 32;

/** The size a screenshot was shown at on the screen it was captured from. */
export function trueSize(captured: Size, scale: number): Size {
    return { width: captured.width / scale, height: captured.height / scale };
}

export function clampZoom(zoom: number): number {
    return Math.min(MAX_ZOOM, Math.max(MIN_ZOOM, zoom));
}

/** The zoom that fits the whole screenshot in the stage, never above true size. */
export function fitZoom(image: Size, stage: Size): number {
    const width = Math.max(1, stage.width - FIT_MARGIN * 2);
    const height = Math.max(1, stage.height - FIT_MARGIN * 2);
    return clampZoom(Math.min(1, width / image.width, height / image.height));
}

/**
 * Keeps the screenshot on the stage: on an axis where it is smaller than the stage it is centred,
 * and where it is larger, no edge comes inside the stage's edge.
 */
export function clampPan(view: View, image: Size, stage: Size): View {
    const within = (offset: number, shown: number, room: number) => {
        const limit = (shown - room) / 2;
        return limit > 0 ? Math.min(limit, Math.max(-limit, offset)) : 0;
    };
    return {
        zoom: view.zoom,
        x: within(view.x, image.width * view.zoom, stage.width),
        y: within(view.y, image.height * view.zoom, stage.height),
    };
}

/**
 * Zooms to `zoom` while the part of the screenshot under `focus` stays under it. `focus` is
 * measured from the stage's centre, so the centre of the stage is `{ x: 0, y: 0 }`.
 */
export function zoomAt(view: View, zoom: number, focus: Point, image: Size, stage: Size): View {
    const next = clampZoom(zoom);
    const ratio = next / view.zoom;
    return clampPan(
        {
            zoom: next,
            x: focus.x - (focus.x - view.x) * ratio,
            y: focus.y - (focus.y - view.y) * ratio,
        },
        image,
        stage,
    );
}

export function panBy(view: View, delta: Point, image: Size, stage: Size): View {
    return clampPan({ zoom: view.zoom, x: view.x + delta.x, y: view.y + delta.y }, image, stage);
}
