/**
 * How much there is to see in each part of a screenshot, so a callout chip can be put where it
 * hides the least: over a margin rather than over a button. Detail is the change in brightness
 * between neighbouring pixels of a small copy of the image, summed in a table that answers for
 * any rectangle at once.
 */
export interface DetailMap {
    /**
     * The mean detail inside a rectangle given as fractions of the image's width and height,
     * against the image's own mean: 0 for a flat colour, 1 for a part as busy as the image is on
     * average, and more over text and controls.
     */
    at(left: number, top: number, width: number, height: number): number;
}

/** The width of the copy the detail is read from. Text and controls still show at this size. */
const SAMPLE_WIDTH = 240;

/** Builds the map from RGBA pixels, as `ImageData` holds them. */
export function detailFromPixels(pixels: ArrayLike<number>, width: number, height: number): DetailMap {
    const luminance = new Float32Array(width * height);
    for (let i = 0; i < width * height; i++) {
        luminance[i] = 0.299 * pixels[i * 4] + 0.587 * pixels[i * 4 + 1] + 0.114 * pixels[i * 4 + 2];
    }

    // Summed-area table, one row and column larger so the sums start at zero.
    const stride = width + 1;
    const sums = new Float64Array(stride * (height + 1));
    for (let y = 0; y < height; y++) {
        let row = 0;
        for (let x = 0; x < width; x++) {
            const here = luminance[y * width + x];
            const right = x + 1 < width ? luminance[y * width + x + 1] : here;
            const below = y + 1 < height ? luminance[(y + 1) * width + x] : here;
            const change = Math.abs(here - right) + Math.abs(here - below);
            row += change;
            sums[(y + 1) * stride + x + 1] = sums[y * stride + x + 1] + row;
        }
    }

    const mean = sums[height * stride + width] / (width * height);

    return {
        at(left, top, boxWidth, boxHeight) {
            const x0 = Math.max(0, Math.min(width, Math.floor(left * width)));
            const y0 = Math.max(0, Math.min(height, Math.floor(top * height)));
            const x1 = Math.max(x0, Math.min(width, Math.ceil((left + boxWidth) * width)));
            const y1 = Math.max(y0, Math.min(height, Math.ceil((top + boxHeight) * height)));
            const area = (x1 - x0) * (y1 - y0);
            if (area === 0 || mean === 0) return 0;
            const total = sums[y1 * stride + x1] - sums[y0 * stride + x1] - sums[y1 * stride + x0] + sums[y0 * stride + x0];
            return total / area / mean;
        },
    };
}

/** Reads the map from an image URL in the browser. Null when the image cannot be read. */
export async function loadDetailMap(src: string): Promise<DetailMap | null> {
    const image = new Image();
    image.decoding = "async";
    image.src = src;
    try {
        await image.decode();
    } catch {
        return null;
    }
    const width = SAMPLE_WIDTH;
    const height = Math.max(1, Math.round((image.naturalHeight / image.naturalWidth) * width));
    const canvas = document.createElement("canvas");
    canvas.width = width;
    canvas.height = height;
    const context = canvas.getContext("2d", { willReadFrequently: true });
    if (!context) return null;
    context.drawImage(image, 0, 0, width, height);
    return detailFromPixels(context.getImageData(0, 0, width, height).data, width, height);
}

/**
 * Reads one map for a screenshot taken in more than one theme: the detail of a part is the most
 * any theme shows there, since a border faint in one theme can be plain in another. Null when no
 * image can be read.
 */
export async function loadThemedDetailMap(sources: string[]): Promise<DetailMap | null> {
    const maps = (await Promise.all(sources.map(loadDetailMap))).filter((map) => map !== null);
    if (maps.length === 0) return null;
    return {
        at: (left, top, width, height) => Math.max(...maps.map((map) => map.at(left, top, width, height))),
    };
}
