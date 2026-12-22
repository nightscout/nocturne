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
const compress = compression({
  flush: constants.Z_SYNC_FLUSH,
  brotli: { flush: constants.BROTLI_OPERATION_FLUSH },
  filter: (req, res) =>
    res.statusCode !== 206 &&
    !String(res.getHeader("Content-Type")).startsWith("text/event-stream") &&
    compression.filter(req, res),
});

/** @type {typeof compress} */
export const compressResponse = (req, res, next) =>
  compress(req, res, () => {
    waitOnceForDrain(res);
    next();
  });

/**
 * `compression` moves a `drain` listener from the response to its own stream, where `once` does not
 * look for it afterwards. SvelteKit waits once for each chunk of a large body that the client reads
 * slowly, so every wait would leave a listener behind for the rest of the response.
 *
 * @param {import("node:http").ServerResponse} res
 */
function waitOnceForDrain(res) {
  const once = res.once;
  res.once = function (type, listener) {
    if (type !== "drain") return once.call(this, type, listener);
    let fired = false;
    const drained = () => {
      if (fired) return;
      fired = true;
      emitter.removeListener("drain", drained);
      listener.call(this);
    };
    // The stream, once there is one.
    const emitter = this.on("drain", drained);
    return this;
  };
}
