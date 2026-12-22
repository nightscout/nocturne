import { constants } from "node:zlib";
import compression from "compression";

/**
 * Compresses what the build did not: the rendered documents, their data requests and the proxied
 * API's JSON. The hops in front of a hosted instance forward a body as it is sent. A response that
 * already names an encoding, as the precompressed static assets do, is left alone, and so is one a
 * proxy in front has asked not to have transformed.
 *
 * Every write is flushed: a document's first write holds the whole page, with the data it streams
 * still to come, so a compressor that waited for more input would hold the page back until then.
 */
export const compressResponse = compression({
  flush: constants.Z_SYNC_FLUSH,
  brotli: { flush: constants.BROTLI_OPERATION_FLUSH },
  filter: (req, res) =>
    !String(res.getHeader("Content-Type")).startsWith("text/event-stream") &&
    compression.filter(req, res),
});
